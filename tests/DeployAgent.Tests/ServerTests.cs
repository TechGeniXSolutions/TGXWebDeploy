using System.Text;
using DeployAgent.App.Services;
using DeployAgent.App.ViewModels;
using DeployAgent.Core.Models;
using DeployAgent.Core.Monitoring;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;
using DeployAgent.Infrastructure.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Serilog;

namespace DeployAgent.Tests;

public static class Facts
{
    public static readonly PrerequisiteFacts Ready = new()
    {
        Server = new ServerInfo("WEB01", "Windows Server 2022", 20348, true, "5.1", true),
        IisFeatures = [.. PrerequisiteEvaluator.RequiredIisFeatures.Select(n => new FeatureState(n, true))],
        AspNetCoreRuntimes = ["9.0.4", "10.0.11"],
        AspNetCoreModuleInstalled = true,
        AspNetCoreModuleRegistered = true,
        UrlRewriteVersion = "7.2",
        Drive = "C",
        FreeBytes = 50L << 30,
        TotalBytes = 100L << 30
    };

    public static readonly PrerequisiteFacts NoIis = Ready with
    {
        IisFeatures = [], AspNetCoreModuleInstalled = false, AspNetCoreModuleRegistered = null, UrlRewriteVersion = null
    };
}

public class PrerequisiteEvaluatorTests
{
    private static PrerequisiteResult Get(PrerequisiteFacts facts, string id, string? required = null) =>
        PrerequisiteEvaluator.Evaluate(facts, required is null ? null : Version.Parse(required)).Single(r => r.Id == id);

    [Fact]
    public void A_prepared_server_passes() => Assert.All(PrerequisiteEvaluator.Evaluate(Facts.Ready), r =>
        Assert.Equal((CheckState.Passed, PrerequisiteFix.None), (r.Result.State, r.Fix)));

    [Fact]
    public void Without_iis_everything_that_plugs_into_it_waits()
    {
        Assert.Equal(PrerequisiteFix.EnableIisFeatures, Get(Facts.NoIis, "iis").Fix);
        Assert.Equal("Waiting for IIS", Get(Facts.NoIis, "hosting-bundle").Result.Detail);
        Assert.Equal((CheckState.Failed, PrerequisiteFix.None), (Get(Facts.NoIis, "url-rewrite").Result.State, Get(Facts.NoIis, "url-rewrite").Fix));
    }

    [Fact]
    public void One_missing_feature_is_named()
    {
        var facts = Facts.Ready with { IisFeatures = [.. Facts.Ready.IisFeatures.Where(f => f.Name != "IIS-StaticContent")] };
        Assert.Equal(["IIS-StaticContent"], PrerequisiteEvaluator.MissingFeatures(facts));
        Assert.Equal("1 feature missing", Get(facts, "iis").Result.Detail);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, false)]
    public void A_hosting_bundle_installed_before_iis_needs_a_repair(bool installed, bool? registered) =>
        Assert.Equal(PrerequisiteFix.RepairHostingBundle,
            Get(Facts.Ready with { AspNetCoreModuleInstalled = installed, AspNetCoreModuleRegistered = registered }, "hosting-bundle").Fix);

    [Fact]
    public void A_missing_runtime_needs_an_install()
    {
        Assert.Equal(PrerequisiteFix.InstallHostingBundle, Get(Facts.Ready with { AspNetCoreRuntimes = [] }, "hosting-bundle").Fix);
        Assert.Equal(PrerequisiteFix.InstallHostingBundle, Get(Facts.Ready with { UrlRewriteVersion = null, AspNetCoreRuntimes = [] }, "hosting-bundle").Fix);
        Assert.Equal(PrerequisiteFix.InstallUrlRewrite, Get(Facts.Ready with { UrlRewriteVersion = null }, "url-rewrite").Fix);
    }

    [Theory]
    [InlineData("10.0", CheckState.Passed)]
    [InlineData("9.0", CheckState.Passed)]
    [InlineData("8.0", CheckState.Failed)]
    [InlineData("10.1", CheckState.Failed)]
    public void The_runtime_must_match_the_backend(string required, CheckState expected) =>
        Assert.Equal(expected, Get(Facts.Ready, "hosting-bundle", required).Result.State);

    [Fact]
    public void Preview_runtimes_are_understood() =>
        Assert.Equal(CheckState.Passed, Get(Facts.Ready with { AspNetCoreRuntimes = ["11.0.0-rc.1.25451.107"] }, "hosting-bundle", "11.0").Result.State);

    [Theory]
    [InlineData(20348, true, CheckState.Passed)]
    [InlineData(26100, false, CheckState.Info)]
    [InlineData(9600, true, CheckState.Failed)]
    public void Windows_versions(int build, bool isServer, CheckState expected) =>
        Assert.Equal(expected, Get(Facts.Ready with { Server = Facts.Ready.Server with { Build = build, IsServer = isServer } }, "windows").Result.State);
}

public class SecretTests
{
    private const string Password = "S3cret\"pa;ss<&>";

    [Fact]
    public void Masks_known_secrets_and_connection_string_passwords()
    {
        var masker = new SecretMasker();
        masker.Register("abc");
        masker.Register("abcdef");
        masker.Register(Password);
        Assert.Equal($"x{SecretMasker.Hidden}y {SecretMasker.Hidden}", masker.Mask("xabcdefy abc"));
        Assert.DoesNotContain("S3cret", masker.Mask($"text {Password} json {System.Text.Json.JsonSerializer.Serialize(Password)}"));
        Assert.Equal($"Server=a;User Id=sa;Password={SecretMasker.Hidden};Encrypt=true", masker.Mask("Server=a;User Id=sa;Password=never seen;Encrypt=true"));
        Assert.Equal($"pwd = {SecretMasker.Hidden};x", masker.Mask("pwd = 'a;b';x"));
        Assert.Equal("nothing here", masker.Mask("nothing here"));
    }

    [Fact]
    public async Task Secrets_are_encrypted_bound_to_their_reference_and_cleaned_up()
    {
        using var store = await TestStore.CreateAsync();
        var secrets = new DpapiSecretStore(store.Folder);
        var first = await secrets.SaveAsync(Password);
        var second = await secrets.SaveAsync("other");
        Assert.Equal(Password, await secrets.GetAsync(first));

        var folder = Path.Combine(store.Folder.Root, "secrets");
        string File(string reference) => Path.Combine(folder, reference + ".secret");
        Assert.DoesNotContain("S3cret", Encoding.UTF8.GetString(await System.IO.File.ReadAllBytesAsync(File(first))));

        System.IO.File.Copy(File(first), File(second), overwrite: true);
        Assert.Null(await secrets.GetAsync(second));

        await secrets.DeleteUnusedAsync([first]);
        Assert.Equal([File(first)], Directory.GetFiles(folder));
        await Assert.ThrowsAsync<ArgumentException>(() => secrets.GetAsync(@"..\deployagent"));
    }

    [Fact]
    public async Task A_saved_sign_in_is_used_by_connections_and_removed_with_its_server()
    {
        using var store = await TestStore.CreateAsync();
        var vault = new CredentialVault(new DpapiSecretStore(store.Folder), new SecretMasker(), store.Projects);
        var reference = await vault.SaveAsync(new TargetCredential(@"WEB01\admin", Password));
        var id = await store.Servers.SaveAsync(
            new ServerInput { Name = "Production", Host = "web01", AcceptedCertificate = "AB12" }, new CredentialChange(reference));
        await vault.CleanUpAsync();

        var connection = await new ConnectionResolver(store.Servers, vault).ResolveAsync(id);
        Assert.Equal(new TargetCredential(@"WEB01\admin", Password), connection.Credential);
        Assert.Equal("AB12", connection.AcceptedCertificate);
        Assert.DoesNotContain("S3cret", connection.ToString());

        await store.Servers.DeleteAsync(id);
        await vault.CleanUpAsync();
        Assert.Null(await vault.GetAsync(reference));
    }

    [Fact]
    public async Task No_password_reaches_the_database_or_the_log_file()
    {
        using var store = await TestStore.CreateAsync();
        var masker = new SecretMasker();
        var vault = new CredentialVault(new DpapiSecretStore(store.Folder), masker, store.Projects);
        var reference = await vault.SaveAsync(new TargetCredential("admin", "Un1quePassw0rd"));
        await store.Servers.SaveAsync(new ServerInput { Name = "a", Host = "a" }, new CredentialChange(reference));
        using (var log = new LoggerConfiguration().WriteTo.File(new MaskingFormatter(masker), Path.Combine(store.Folder.LogsPath, "test.log")).CreateLogger())
            log.Error(new InvalidOperationException("Un1quePassw0rd was refused"), "Signing in with {Password}", "Un1quePassw0rd");

        foreach (var path in Directory.GetFiles(store.Folder.Root, "*", SearchOption.AllDirectories))
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var content = new MemoryStream();
            await file.CopyToAsync(content);
            Assert.False(Encoding.Latin1.GetString(content.ToArray()).Contains("Un1quePassw0rd"), path);
        }
        Assert.Contains("was refused", await File.ReadAllTextAsync(Path.Combine(store.Folder.LogsPath, "test.log")));
    }
}

public sealed class MemorySecrets : ISecretStore
{
    public Dictionary<string, string> Items { get; } = [];

    public Task<string> SaveAsync(string secret, CancellationToken ct = default)
    {
        var reference = $"ref{Items.Count + 1}";
        Items[reference] = secret;
        return Task.FromResult(reference);
    }

    public Task<string?> GetAsync(string reference, CancellationToken ct = default) => Task.FromResult(Items.GetValueOrDefault(reference));

    public Task DeleteUnusedAsync(IReadOnlyCollection<string> usedReferences, CancellationToken ct = default)
    {
        foreach (var reference in Items.Keys.Except(usedReferences).ToList())
            Items.Remove(reference);
        return Task.CompletedTask;
    }
}

public sealed class FakeServers : IServerService
{
    public List<TargetConnection> Connections { get; } = [];
    public List<string> Actions { get; } = [];
    public PrerequisiteFacts Facts { get; set; } = Tests.Facts.Ready;
    public TargetException? Error { get; set; }
    public Func<CancellationToken, Task>? Delay { get; set; }

    private async Task UseAsync(TargetConnection connection, CancellationToken ct)
    {
        Connections.Add(connection);
        if (Delay is not null)
            await Delay(ct);
        if (Error is not null)
            throw Error;
    }

    public int Websites { get; set; }
    public Task<int> CountWebsitesAsync(TargetConnection connection, CancellationToken ct = default) => Task.FromResult(Websites);
    public IReadOnlyList<ServerCertificate> Certificates { get; set; } = [];
    public Task<IReadOnlyList<ServerCertificate>> GetCertificatesAsync(TargetConnection connection, CancellationToken ct = default) => Task.FromResult(Certificates);
    public Task<string> ImportCertificateAsync(TargetConnection connection, string path, string password, CancellationToken ct = default) => Task.FromResult("AA");

    public async Task<ConnectionReport> TestConnectionAsync(TargetConnection connection, CancellationToken ct = default)
    {
        try
        {
            await UseAsync(connection, ct);
        }
        catch (TargetException ex)
        {
            return ConnectionHelp.Explain(connection, ex);
        }
        return new(CheckState.Passed, "Connected", "", []);
    }

    public async Task<PrerequisiteFacts> GetFactsAsync(TargetConnection connection, CancellationToken ct = default)
    {
        await UseAsync(connection, ct);
        return Facts;
    }

    public async Task<FeatureChange> EnableIisFeaturesAsync(TargetConnection connection, IReadOnlyList<string> features, CancellationToken ct = default)
    {
        await UseAsync(connection, ct);
        Actions.Add($"enable {features.Count}");
        Facts = Tests.Facts.Ready with { UrlRewriteVersion = null };
        return new(false);
    }

    public async Task<PackageInstall> InstallAsync(TargetConnection connection, PrerequisiteFix package, string installerPath,
        IProgress<double>? upload = null, CancellationToken ct = default)
    {
        await UseAsync(connection, ct);
        Actions.Add($"{package} {installerPath}");
        Facts = Tests.Facts.Ready;
        return new(3010);
    }
}

public class ServerViewModelTests
{
    private sealed class Ui : IDialogService, IFilePicker, ILinkOpener
    {
        public bool Answer { get; set; }
        public string? File { get; set; }
        public string? Opened { get; private set; }
        public int Errors { get; private set; }
        public Task<bool> ConfirmAsync(string title, string question) => Task.FromResult(Answer);
        public Task ShowErrorAsync(string title, string message) { Errors++; return Task.CompletedTask; }
        public string? PickSaveFile(string title, string fileName, string filter) => null;
        public string? PickOpenFile(string title, string filter) => File;
        public string? PickFolder(string title) => null;
        public void Open(string url) => Opened = url;
    }

    private readonly Ui _ui = new();
    private readonly FakeServers _servers = new();
    private readonly FakeServerStore _store = new();
    private int? _serverId;
    private readonly RecordingNotifier _notifier = new();
    private readonly MemorySecrets _secrets = new();
    private readonly StatusMonitor _monitor;

    public ServerViewModelTests()
    {
        _monitor = new StatusMonitor([], new FakeProbe(), _store, new FakeTimeProvider(), NullLogger<StatusMonitor>.Instance);
    }

    private async Task<ServerViewModel> OpenAsync()
    {
        var page = new ServerViewModel(new ConnectionResolver(_store, new CredentialVault(_secrets, new SecretMasker(), new FakeProjects())),
            _servers, _monitor, _ui, _ui, _ui, _notifier, new FakeTimeProvider(), NullLogger<ServerViewModel>.Instance);
        await page.OnNavigatedToAsync(new ServerParameter(_serverId, _serverId is null ? "This computer" : "web01"));
        if (_servers.Delay is null)
            await page.CheckCommand.ExecutionTask!;
        return page;
    }

    private static PrerequisiteItem Item(ServerViewModel page, string name) => page.Results.Single(r => r.Name == name);

    [Fact]
    public async Task Shows_results_on_the_page_and_in_the_checks_panel()
    {
        var page = await OpenAsync();
        Assert.Equal(6, page.Results.Count);
        Assert.False(page.IsBusy);
        await _monitor.RefreshAsync();
        Assert.Equal(6, _monitor.Current.Checks.Count);
        Assert.StartsWith("This computer · ", _monitor.Current.Checks[0].Name);

        await page.CheckCommand.ExecuteAsync(null);
        Assert.Equal(6, _monitor.Current.Checks.Count);
    }

    [Fact]
    public async Task Iis_is_enabled_only_after_confirmation_and_checked_again()
    {
        _servers.Facts = Facts.NoIis;
        var page = await OpenAsync();
        await page.FixCommand.ExecuteAsync(Item(page, "IIS"));
        Assert.Empty(_servers.Actions);

        _ui.Answer = true;
        await page.FixCommand.ExecuteAsync(Item(page, "IIS"));
        Assert.Equal(["enable 8"], _servers.Actions);
        Assert.Equal(CheckState.Passed, Item(page, "IIS").State);
        Assert.Equal(NotificationKind.Success, Assert.Single(_notifier.Sent).Kind);
    }

    [Fact]
    public async Task An_installer_needs_a_file_and_a_confirmation()
    {
        _servers.Facts = Facts.Ready with { UrlRewriteVersion = null };
        var page = await OpenAsync();
        var item = Item(page, "IIS URL Rewrite");
        page.OpenDownloadPageCommand.Execute(item);
        Assert.Equal(PrerequisiteEvaluator.UrlRewritePage, _ui.Opened);

        _ui.Answer = true;
        await page.FixCommand.ExecuteAsync(item);
        (_ui.Answer, _ui.File) = (false, @"C:\rewrite.msi");
        await page.FixCommand.ExecuteAsync(item);
        Assert.Empty(_servers.Actions);

        _ui.Answer = true;
        await page.FixCommand.ExecuteAsync(item);
        Assert.Equal([@"InstallUrlRewrite C:\rewrite.msi"], _servers.Actions);
        Assert.Contains("Restart", Assert.Single(_notifier.Sent).Detail);
    }

    [Fact]
    public async Task Leaving_cancels_a_check_but_waits_for_a_change()
    {
        _servers.Delay = ct => Task.Delay(Timeout.Infinite, ct);
        var page = await OpenAsync();
        Assert.True(page.IsBusy);
        var check = page.CheckCommand.ExecutionTask!;
        Assert.True(await page.CanLeaveAsync());
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(page.IsBusy);

        (_servers.Delay, _servers.Facts, _ui.Answer) = (null, Facts.NoIis, true);
        await page.CheckCommand.ExecuteAsync(null);
        var release = new TaskCompletionSource();
        _servers.Delay = _ => release.Task;
        var fix = page.FixCommand.ExecuteAsync(Item(page, "IIS"));
        Assert.False(await page.CanLeaveAsync());
        Assert.Equal(1, _ui.Errors);
        release.SetResult();
        await fix;
        Assert.True(await page.CanLeaveAsync());
    }

    [Fact]
    public async Task Problems_are_explained_on_the_page()
    {
        _servers.Error = new TargetException(TargetProblem.ScriptFailed, "boom");
        var page = await OpenAsync();
        Assert.Equal("boom", page.Problem!.Detail);
        Assert.False(page.IsBusy);

        _serverId = _store.Add("web01");
        _servers.Error = new TargetException(TargetProblem.AccessDenied, "raw");
        page = await OpenAsync();
        Assert.Equal("Server check: web01", page.Title);
        Assert.Equal("web01.local", _servers.Connections[^1].Host);
        Assert.Equal("Sign-in was refused", page.Problem!.Title);

        _store.Credentials[1] = "gone";
        await page.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Password needed", page.Problem!.Title);
    }
}
