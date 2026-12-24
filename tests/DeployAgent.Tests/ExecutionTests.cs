using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using DeployAgent.Core.Models;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Execution;

namespace DeployAgent.Tests;

/// <summary>One real Windows PowerShell 5.1 session, shared by the tests to save start-up time.</summary>
public sealed class LocalPowerShell : IAsyncLifetime
{
    public ITargetExecutor Executor { get; } = new TargetExecutorFactory(new SecretMasker()).Create(TargetConnection.Local);
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => Executor.DisposeAsync();
}

/// <summary>These run real scripts, but only ones that read, or that must refuse before changing anything.</summary>
public class LocalExecutorTests(LocalPowerShell shell) : IClassFixture<LocalPowerShell>
{
    private readonly ITargetExecutor _executor = shell.Executor;

    private static Dictionary<string, object?> With(params (string Name, object? Value)[] parameters) =>
        parameters.ToDictionary(p => p.Name, p => p.Value);

    private async Task<string> FailAsync(TargetScript script, params (string, object?)[] parameters)
    {
        var error = await Assert.ThrowsAsync<TargetException>(() => _executor.RunAsync<object>(script, With(parameters)));
        Assert.Equal(TargetProblem.ScriptFailed, error.Problem);
        return error.Message;
    }

    [Fact]
    public async Task Reads_server_information_with_windows_powershell()
    {
        var server = await _executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo);
        Assert.Equal(Environment.MachineName, server.ComputerName, ignoreCase: true);
        Assert.StartsWith("5.1.", server.PowerShellVersion);
        Assert.Equal(Environment.OSVersion.Version.Build, server.Build);
        Assert.Equal(Environment.IsPrivilegedProcess, server.IsAdministrator);
    }

    [Fact]
    public async Task Reads_the_facts_that_the_evaluator_needs()
    {
        var facts = await _executor.RunAsync<PrerequisiteFacts>(TargetScript.GetPrerequisites);
        var names = facts.IisFeatures.Select(f => f.Name).ToHashSet();
        Assert.All(PrerequisiteEvaluator.RequiredIisFeatures, name => Assert.Contains(name, names));
        Assert.Contains(facts.AspNetCoreRuntimes, v => v.StartsWith("10."));
        Assert.InRange(facts.FreeBytes, 1, facts.TotalBytes);
        Assert.Equal(6, PrerequisiteEvaluator.Evaluate(facts).Count);
    }

    [Fact]
    public async Task Refuses_feature_names_that_are_not_iis_features()
    {
        Assert.Contains("is not an IIS feature", await FailAsync(TargetScript.EnableIisFeatures,
            ("FeatureNames", new[] { "IIS-StaticContent; Remove-Item x" })));
        Assert.Contains("is not an IIS feature", await FailAsync(TargetScript.EnableIisFeatures, ("FeatureNames", new[] { "TelnetClient" })));
    }

    [Fact]
    public async Task Refuses_installers_that_are_unsigned_or_something_else()
    {
        var unsigned = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.exe");
        await File.WriteAllTextAsync(unsigned, "not a program");
        try
        {
            Assert.Contains("not signed by Microsoft", await FailAsync(TargetScript.InstallPackage, ("Path", unsigned), ("Kind", "HostingBundle"), ("Repair", false)));
        }
        finally
        {
            File.Delete(unsigned);
        }
        var signed = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.Contains("not the ASP.NET Core Hosting Bundle", await FailAsync(TargetScript.InstallPackage, ("Path", signed), ("Kind", "HostingBundle"), ("Repair", false)));
        Assert.Contains("not the URL Rewrite installer", await FailAsync(TargetScript.InstallPackage, ("Path", signed), ("Kind", "UrlRewrite"), ("Repair", false)));
    }

    [Fact]
    public async Task Uploads_a_file_to_a_private_folder_and_removes_it()
    {
        // The name contains characters that would break out of a script if it were pasted into one.
        var source = Path.Combine(Path.GetTempPath(), $"it's $(1) {Guid.NewGuid():N}.bin");
        var content = RandomNumberGenerator.GetBytes(2_500_000);
        await File.WriteAllBytesAsync(source, content);
        try
        {
            var progress = new List<double>();
            var file = await _executor.UploadFileAsync(source, new SyncProgress(progress.Add));
            var folder = new FileInfo(file.TargetPath).Directory!;
            Assert.Equal(Path.GetFileName(source), Path.GetFileName(file.TargetPath));
            Assert.Equal(content, await File.ReadAllBytesAsync(file.TargetPath));
            Assert.True(folder.GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected);
            Assert.Equal(3, progress.Count);
            Assert.Equal(1, progress[^1]);

            Assert.Contains("damaged", await FailAsync(TargetScript.CompleteUpload, ("Path", file.TargetPath), ("Sha256", new string('0', 64))));
            await file.DisposeAsync();
            Assert.False(Directory.Exists(folder.FullName));
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task Without_iis_there_are_no_other_websites()
    {
        Assert.SkipWhen(File.Exists(Environment.ExpandEnvironmentVariables(@"%windir%\System32\inetsrv\Microsoft.Web.Administration.dll")), "IIS is installed here.");
        Assert.Empty(await OtherSites.ReadAsync(_executor, [], CancellationToken.None));
    }

    [Fact]
    public async Task Removes_only_upload_folders()
    {
        var folder = Directory.CreateTempSubdirectory("DeployAgentTests");
        var path = Path.Combine(folder.FullName, "keep.txt");
        await File.WriteAllTextAsync(path, "keep");
        try
        {
            Assert.Contains("not an upload folder", await FailAsync(TargetScript.RemoveUpload, ("Path", path)));
            Assert.True(File.Exists(path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Cancelling_stops_the_script_and_keeps_the_session_usable()
    {
        await _executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo);
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _executor.RunAsync<PrerequisiteFacts>(TargetScript.GetPrerequisites, ct: cancel.Token));
        Assert.NotNull(await _executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo));
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

/// <summary>A real session whose process a test can end, as if the network or the server had failed.</summary>
public sealed class FragileSessions : ISessionSource
{
    private System.Management.Automation.Runspaces.PowerShellProcessInstance? _process;
    public int Opened { get; private set; }
    public bool IsReachable { get; set; } = true;

    public Task<Session> OpenAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!IsReachable)
            throw new TargetException(TargetProblem.Unreachable, "no answer");
        Opened++;
        _process = new System.Management.Automation.Runspaces.PowerShellProcessInstance(new Version(5, 1), null, null, useWow64: false);
        var runspace = System.Management.Automation.Runspaces.RunspaceFactory.CreateOutOfProcessRunspace(null, _process);
        runspace.Open();
        return new Session(runspace, _process, _process.Process.WaitForExitAsync(CancellationToken.None));
    }, ct);

    public void Break()
    {
        _process!.Process.Kill();
    }
}

public class LostConnectionTests
{
    private sealed class NoProgress : IProgress<DeployAgent.Core.Deployment.DeploymentUpdate>
    {
        public void Report(DeployAgent.Core.Deployment.DeploymentUpdate value) { }
    }

    private sealed class Planner(params DeployAgent.Core.Deployment.IDeploymentStep[] steps) : DeployAgent.Core.Deployment.IDeploymentPlanner
    {
        public IReadOnlyList<DeployAgent.Core.Deployment.IDeploymentStep> CreateSteps(DeployAgent.Core.Deployment.DeploymentRequest request) => steps;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lost_connection_is_opened_again_to_undo_the_changes(bool comesBack)
    {
        var sessions = new FragileSessions();
        await using var executor = new PowerShellExecutor(sessions, new SecretMasker());
        using var store = await TestStore.CreateAsync();
        var project = await store.Projects.SaveAsync(new ProjectInput { Name = "Shop", PublicHost = "a" });
        List<string> journal = [];
        FakeStep first = new("a", journal), second = new("b", journal)
        {
            Work = async (_, ct) =>
            {
                await executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo, ct: ct);
                sessions.IsReachable = comesBack;
                sessions.Break();
                await executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo, ct: ct);
            }
        };
        // Other tests use the real lock at the same time, so this one leaves it out. It passes the waiting time quickly.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        var engine = new DeployAgent.Core.Deployment.DeploymentEngine(new Planner(first, second), new IisExpressExecutor(executor, ""), store.Recorder, new FakeVerifier(), new SecretMasker(), time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeployAgent.Core.Deployment.DeploymentEngine>.Instance);
        var run = engine.RunAsync(Requests.Create(project), new NoProgress(), _ => Task.FromResult(false));
        while (!run.IsCompleted)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
        var outcome = await run;
        Assert.Equal((DeploymentStatus.Failed, "Step b", !comesBack), (outcome.Status, outcome.FailedStep, outcome.RollbackIncomplete));
        Assert.Equal(comesBack ? ["do a", "do b", "undo b", "undo a"] : ["do a", "do b"], journal);
        Assert.Equal(comesBack ? 2 : 1, sessions.Opened);
    }
}

public class WinRmSessionTests
{
    private static async Task<TargetException> FailAsync(string host, int port, bool https = true)
    {
        var watch = Stopwatch.StartNew();
        await using var executor = new TargetExecutorFactory(new SecretMasker()).Create(new TargetConnection(TargetKind.Remote, host, port, https));
        var error = await Assert.ThrowsAsync<TargetException>(() => executor.RunAsync<ServerInfo>(TargetScript.GetServerInfo));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 12);
        return error;
    }

    [Fact]
    public async Task A_closed_port_and_an_unknown_name_are_told_apart_quickly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.Equal(TargetProblem.Unreachable, (await FailAsync("127.0.0.1", port)).Problem);
        Assert.Equal(TargetProblem.NameNotFound, (await FailAsync("no-such-server.invalid", 5986)).Problem);
    }

    private static X509Certificate2 CreateCertificate(int validDays = 1)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=web01", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var temporary = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-9), DateTimeOffset.Now.AddDays(validDays));
        return X509CertificateLoader.LoadPkcs12(temporary.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public async Task Only_the_accepted_certificate_is_let_through()
    {
        using var certificate = CreateCertificate();
        using var expired = CreateCertificate(validDays: -1);
        async Task<(bool Accepted, TargetException? Error)> LookAsync(X509Certificate2 shown, string accepted)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var tls = new SslStream(client.GetStream());
                try { await tls.AuthenticateAsServerAsync(shown); _ = await tls.ReadAsync(new byte[1]); }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
            });
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var source = new WinRmSessionSource(new TargetConnection(TargetKind.Remote, "127.0.0.1", port, true, accepted));
            try { return (await source.CheckEndpointAsync(CancellationToken.None), null); }
            catch (TargetException ex) { return (false, ex); }
            finally
            {
                await server;
                listener.Stop();
            }
        }

        Assert.Equal((true, null), await LookAsync(certificate, certificate.Thumbprint.ToLowerInvariant()));
        var unknown = (await LookAsync(certificate, "")).Error!;
        Assert.Equal((TargetProblem.CertificateNotTrusted, certificate.Thumbprint), (unknown.Problem, unknown.Certificate));
        var changed = (await LookAsync(certificate, new string('0', 40))).Error!;
        Assert.Equal((TargetProblem.CertificateChanged, certificate.Thumbprint), (changed.Problem, changed.Certificate));
        var old = (await LookAsync(expired, expired.Thumbprint)).Error!;
        Assert.Null(old.Certificate);
        Assert.Contains("expired", old.Message);
    }

    [Fact]
    public async Task An_untrusted_certificate_is_refused_with_its_details()
    {
        using var certificate = CreateCertificate();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var tls = new SslStream(client.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(certificate);
                return await tls.ReadAsync(new byte[1]);
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
            {
                return 0;
            }
        });

        var error = await FailAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        Assert.Equal(TargetProblem.CertificateNotTrusted, error.Problem);
        Assert.Contains(certificate.Thumbprint, error.Message);
        Assert.Contains("different name", error.Message);
        // Nothing may be sent to a server that was not verified.
        Assert.Equal(0, await server);
    }

    [Theory]
    [InlineData(5, TargetProblem.AccessDenied)]
    [InlineData(1326, TargetProblem.AccessDenied)]
    [InlineData(-2144108316, TargetProblem.HostNotTrusted)]
    [InlineData(-2144108526, TargetProblem.Unreachable)]
    [InlineData(12175, TargetProblem.CertificateNotTrusted)]
    [InlineData(42, TargetProblem.ConnectionFailed)]
    public void Classifies_winrm_errors(int code, TargetProblem expected) => Assert.Equal(expected, WinRmSessionSource.Classify(code));
}

public class ConnectionHelpTests
{
    private static ConnectionReport Explain(TargetProblem problem, bool https = true, string host = "web01") =>
        ConnectionHelp.Explain(new TargetConnection(TargetKind.Remote, host, https ? 5986 : 5985, https), new TargetException(problem, "raw"));

    [Fact]
    public void Every_problem_has_an_explanation_and_the_raw_message()
    {
        foreach (var problem in Enum.GetValues<TargetProblem>())
        {
            var report = Explain(problem);
            Assert.False(report.IsConnected);
            Assert.NotEmpty(report.Title);
            Assert.Equal("raw", report.Technical);
        }
    }

    [Fact]
    public void Commands_match_the_transport()
    {
        Assert.Equal("Enable-PSRemoting -Force", Assert.Single(Explain(TargetProblem.Unreachable, https: false).Commands).Command);
        var https = Assert.Single(Explain(TargetProblem.Unreachable).Commands).Command;
        Assert.Contains("-DnsName 'web01'", https);
        Assert.Contains("-Port 5986", https);
        var trust = Assert.Single(Explain(TargetProblem.HostNotTrusted, https: false).Commands);
        Assert.Equal("On this computer", trust.Where);
        Assert.Contains("-Value 'web01' -Concatenate", trust.Command);
    }

    [Fact]
    public void Host_names_are_quoted_in_commands() =>
        Assert.Contains("'a''; Remove-Item x'", Explain(TargetProblem.Unreachable, host: "a'; Remove-Item x").Commands[0].Command);
}
