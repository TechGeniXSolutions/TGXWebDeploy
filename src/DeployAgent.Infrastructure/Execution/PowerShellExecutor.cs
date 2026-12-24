using System.Management.Automation;
using System.Management.Automation.Remoting;
using System.Management.Automation.Runspaces;
using System.Security.Cryptography;
using System.Text.Json;
using DeployAgent.Core.Models;
using DeployAgent.Core.Secrets;
using DeployAgent.Core.Targets;

namespace DeployAgent.Infrastructure.Execution;

/// <summary>Opens a Windows PowerShell 5.1 session, on this computer or another.</summary>
public interface ISessionSource
{
    /// <exception cref="TargetException">The session could not be opened.</exception>
    Task<Session> OpenAsync(CancellationToken ct);
}

/// <param name="lost">Completes when the session ends unexpectedly, if that can be noticed from outside.</param>
public sealed class Session(Runspace runspace, IDisposable? host = null, Task? lost = null) : IDisposable
{
    private static readonly Task Never = new TaskCompletionSource().Task;

    public Runspace Runspace => runspace;
    public Task Lost => lost ?? Never;

    public void Dispose()
    {
        runspace.Dispose();
        host?.Dispose();
    }
}

public sealed class TargetExecutorFactory(ISecretMasker masker) : ITargetExecutorFactory
{
    public ITargetExecutor Create(TargetConnection connection) => new PowerShellExecutor(
        connection.Kind == TargetKind.Local ? new LocalSessionSource() : new WinRmSessionSource(connection), masker);
}

/// <summary>Runs the embedded scripts in one session, which opens on first use.</summary>
public sealed class PowerShellExecutor(ISessionSource source, ISecretMasker masker) : ITargetExecutor
{
    private const int ChunkSize = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;

    public async Task<T> RunAsync<T>(TargetScript script, IReadOnlyDictionary<string, object?>? parameters = null,
        IProgress<string>? log = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = _session ??= await OpenAsync(ct).ConfigureAwait(false);
            var shell = PowerShell.Create();
            using var cleanUp = new CleanUp(shell);
            shell.Runspace = session.Runspace;
            shell.AddScript(ScriptLibrary.Get(script), useLocalScope: true);
            foreach (var (name, value) in parameters ?? new Dictionary<string, object?>())
                shell.AddParameter(name, value);
            shell.AddCommand("ConvertTo-Json").AddParameter("Depth", 6).AddParameter("Compress");
            if (log is not null)
            {
                shell.Streams.Information.DataAdded += (sender, e) =>
                    log.Report(masker.Mask(((PSDataCollection<InformationRecord>)sender!)[e.Index].MessageData?.ToString() ?? ""));
            }

            await using var stop = ct.Register(() => shell.BeginStop(null, null));
            var invoke = shell.InvokeAsync();
            if (await Task.WhenAny(invoke, session.Lost).ConfigureAwait(false) != invoke)
            {
                // PowerShell itself would notice only after a minute, and ending the script would wait as long.
                cleanUp.InBackground = true;
                _ = invoke.ContinueWith(t => t.Exception, TaskScheduler.Default);
                Drop();
                ct.ThrowIfCancellationRequested();
                throw new TargetException(TargetProblem.ConnectionLost, "The PowerShell process ended unexpectedly.");
            }
            var output = await invoke.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize<T>(string.Concat(output), Json)
                ?? throw new TargetException(TargetProblem.ScriptFailed, $"The script {script} returned no result.");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PSRemotingTransportException ex)
        {
            Drop();
            throw new TargetException(TargetProblem.ConnectionLost, masker.Mask(ex.Message), ex);
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidRunspaceStateException or JsonException)
        {
            var isLost = _session?.Runspace.RunspaceStateInfo.State != RunspaceState.Opened;
            if (isLost)
                Drop();
            throw new TargetException(isLost ? TargetProblem.ConnectionLost : TargetProblem.ScriptFailed, masker.Mask(ex.Message), ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IUploadedFile> UploadFileAsync(string localPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, useAsync: true);
        var start = await RunAsync<UploadPath>(TargetScript.StartUpload,
            new Dictionary<string, object?> { ["FileName"] = Path.GetFileName(localPath) }, ct: ct).ConfigureAwait(false);
        var uploaded = new UploadedFile(this, start.Path);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[ChunkSize];
            long sent = 0;
            int read;
            while ((read = await file.ReadAtLeastAsync(buffer, ChunkSize, throwOnEndOfStream: false, ct).ConfigureAwait(false)) > 0)
            {
                var chunk = buffer.AsSpan(0, read).ToArray();
                hash.AppendData(chunk);
                await RunAsync<UploadPath>(TargetScript.AddUploadChunk,
                    new Dictionary<string, object?> { ["Path"] = start.Path, ["Bytes"] = chunk }, ct: ct).ConfigureAwait(false);
                sent += read;
                progress?.Report((double)sent / file.Length);
            }
            await RunAsync<UploadPath>(TargetScript.CompleteUpload,
                new Dictionary<string, object?> { ["Path"] = start.Path, ["Sha256"] = Convert.ToHexString(hash.GetHashAndReset()) }, ct: ct).ConfigureAwait(false);
            return uploaded;
        }
        catch
        {
            await uploaded.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var session = _session;
        _session = null;
        if (session is not null)
            await Task.Run(session.Dispose).ConfigureAwait(false);
    }

    private async Task<Session> OpenAsync(CancellationToken ct)
    {
        try
        {
            return await source.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (TargetException ex)
        {
            throw new TargetException(ex.Problem, masker.Mask(ex.Message), ex) { Certificate = ex.Certificate };
        }
    }

    private void Drop()
    {
        var session = _session;
        _session = null;
        if (session is not null)
            _ = Task.Run(session.Dispose);
    }

    private sealed class CleanUp(PowerShell shell) : IDisposable
    {
        public bool InBackground { get; set; }

        public void Dispose()
        {
            if (InBackground)
                _ = Task.Run(shell.Dispose);
            else
                shell.Dispose();
        }
    }

    private sealed record UploadPath(string Path);

    private sealed class UploadedFile(PowerShellExecutor executor, string path) : IUploadedFile
    {
        public string TargetPath => path;

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await executor.RunAsync<UploadPath>(TargetScript.RemoveUpload,
                    new Dictionary<string, object?> { ["Path"] = path }, ct: timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TargetException or OperationCanceledException)
            {
                // The copy sits in a private temporary folder. Failing to delete it must not hide the real result.
            }
        }
    }
}

internal static class ScriptLibrary
{
    private const string IncludeIis = "#include IisCommon";

    public static string Get(TargetScript script)
    {
        var text = Read(script.ToString());
        return text.Contains(IncludeIis) ? text.Replace(IncludeIis, Read("IisCommon")) : text;
    }

    private static string Read(string script)
    {
        using var stream = typeof(ScriptLibrary).Assembly.GetManifestResourceStream($"Scripts.{script}.ps1")
            ?? throw new InvalidOperationException($"The script {script} is missing from the app.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>A Windows PowerShell 5.1 process on this computer.</summary>
public sealed class LocalSessionSource : ISessionSource
{
    public Task<Session> OpenAsync(CancellationToken ct) => Task.Run(() =>
    {
        PowerShellProcessInstance? process = null;
        Runspace? runspace = null;
        try
        {
            process = new PowerShellProcessInstance(new Version(5, 1), null, null, useWow64: false);
            runspace = RunspaceFactory.CreateOutOfProcessRunspace(null, process);
            runspace.Open();
            return new Session(runspace, process, process.Process.WaitForExitAsync(CancellationToken.None));
        }
        catch (Exception ex) when (ex is RuntimeException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            runspace?.Dispose();
            process?.Dispose();
            throw new TargetException(TargetProblem.ConnectionFailed, ex.Message, ex);
        }
    }, ct);
}
