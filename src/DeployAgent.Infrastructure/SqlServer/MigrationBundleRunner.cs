using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using DeployAgent.Core.Databases;

namespace DeployAgent.Infrastructure.SqlServer;

public sealed class MigrationBundleRunner : IMigrationBundleRunner
{
    public async Task RunAsync(string bundlePath, string connectionString, string environment, Action<string> log, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(bundlePath)
        {
            // The bundle looks for appsettings.json in its working folder.
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(bundlePath))!,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // The only way that is sure to reach the chosen database. Any other way could silently migrate the one from the
        // app's own settings. A SQL login's password is visible to administrators of this computer while the bundle runs.
        start.ArgumentList.Add("--connection");
        start.ArgumentList.Add(connectionString);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        start.Environment["DOTNET_ENVIRONMENT"] = environment;

        using var process = new Process { StartInfo = start };
        var recent = new ConcurrentQueue<string>();
        void Read(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;
            recent.Enqueue(e.Data);
            log(e.Data);
        }
        process.OutputDataReceived += Read;
        process.ErrorDataReceived += Read;
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new DatabaseException(DatabaseProblem.Failed, $"The migration bundle could not be started. {ex.Message}", ex);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new DatabaseException(DatabaseProblem.Failed, $"The migration bundle failed with exit code {process.ExitCode}. {string.Join(" ", recent.TakeLast(3))}");
    }
}
