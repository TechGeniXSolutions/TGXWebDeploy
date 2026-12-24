using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAgent.Infrastructure.Storage;

public sealed class DatabaseInitializer(
    IDbContextFactory<DeployAgentDbContext> contexts, AppDataFolder folder, ILogger<DatabaseInitializer> logger)
{
    public const int BackupsToKeep = 10;

    /// <summary>Applies pending migrations, backing up an existing database first.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0)
            return;

        if (File.Exists(folder.DatabasePath) && new FileInfo(folder.DatabasePath).Length > 0)
        {
            var backup = await Task.Run(Backup, ct);
            logger.LogInformation("Backed up the database to {Backup}", backup);
        }

        logger.LogInformation("Applying {Count} database migration(s)", pending.Count);
        await db.Database.MigrateAsync(ct);
    }

    private string Backup()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var path = Path.Combine(folder.BackupsPath, $"deployagent-{stamp}.db");

        // SQLite's own backup includes changes still in the write-ahead log, which a file copy would miss.
        using (var source = Open(folder.DatabasePath, SqliteOpenMode.ReadWrite))
        using (var destination = Open(path, SqliteOpenMode.ReadWriteCreate))
            source.BackupDatabase(destination);

        foreach (var old in Directory.GetFiles(folder.BackupsPath, "deployagent-*.db").OrderDescending().Skip(BackupsToKeep))
            File.Delete(old);
        return path;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}
