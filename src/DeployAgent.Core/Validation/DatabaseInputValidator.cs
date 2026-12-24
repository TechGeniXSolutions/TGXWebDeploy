using DeployAgent.Core.Models;

namespace DeployAgent.Core.Validation;

/// <summary>Checks the database details. Field names start with "Database." to keep them apart from the project's.</summary>
public static class DatabaseInputValidator
{
    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "tempdb"];

    /// <summary>Whether a server name points to whichever computer uses it.</summary>
    public static bool MeansThisComputer(string server)
    {
        // Leave out the instance, the port and a protocol prefix such as "tcp:".
        var host = server.Trim().Split('\\', ',')[0];
        if (host.Count(c => c == ':') == 1)
            host = host[(host.IndexOf(':') + 1)..];
        return host is "." || host.Equals("(local)", StringComparison.OrdinalIgnoreCase)
            || host.Equals("(localdb)", StringComparison.OrdinalIgnoreCase) || SiteUrl.IsLoopback(host);
    }

    public static string Field(string name) => $"Database.{name}";

    public static IReadOnlyList<ValidationIssue> Validate(DatabaseInput input)
    {
        var issues = new List<ValidationIssue>();
        if (input.Mode == DatabaseMode.Skip)
            return issues;
        void Error(string field, string message) => issues.Add(new(Field(field), IssueSeverity.Error, message));

        if (input.AdminServer.Trim().Length == 0)
            Error(nameof(input.AdminServer), @"Enter the database server, such as localhost\SQLEXPRESS.");
        var name = input.Name.Trim();
        if (name.Length == 0)
            Error(nameof(input.Name), "Enter the database name.");
        else if (name.Length > 100 || name.Any(char.IsControl))
            Error(nameof(input.Name), "Use 100 characters or fewer.");
        else if (SystemDatabases.Contains(name, StringComparer.OrdinalIgnoreCase))
            Error(nameof(input.Name), "This database belongs to SQL Server itself. Choose another one.");

        if (input.Schema != SchemaMode.None && input.SchemaSource.Trim().Length == 0)
        {
            Error(nameof(input.SchemaSource), input.Schema switch
            {
                SchemaMode.SqlScript => "Choose the .sql file.",
                SchemaMode.MigrationBundle => "Choose the migration bundle (efbundle.exe).",
                _ => "Enter the path of the .bak file as the database server sees it."
            });
        }
        if (input.RuntimeAuthentication == RuntimeAuthentication.SqlLogin)
        {
            var login = input.RuntimeLogin.Trim();
            if (login.Length == 0)
                Error(nameof(input.RuntimeLogin), "Enter a name for the backend's login.");
            else if (login.Length > 100 || login.Contains('\\') || login.Equals("sa", StringComparison.OrdinalIgnoreCase))
                Error(nameof(input.RuntimeLogin), "Choose a login of its own for the backend, without a backslash. Never use sa.");
        }
        else if (input.RuntimeLogin.Trim().Length > 0 && !input.RuntimeLogin.Contains('\\'))
        {
            Error(nameof(input.RuntimeLogin), @"Enter a Windows account as DOMAIN\name, or leave this empty.");
        }
        if (!InputRules.IsKey(input.ConnectionStringKey.Trim()))
            Error(nameof(input.ConnectionStringKey), "Enter the setting that the backend reads, such as ConnectionStrings:DefaultConnection.");
        return issues;
    }
}
