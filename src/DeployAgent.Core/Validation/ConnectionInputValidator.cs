using DeployAgent.Core.Models;

namespace DeployAgent.Core.Validation;

/// <summary>Checks the connection details. Field names start with "Connection." to keep them apart from the project's.</summary>
public static class ConnectionInputValidator
{
    public static string Field(string name) => $"Connection.{name}";

    /// <summary>An undecided connection is no error here, so that a project can be saved before its files are known.</summary>
    public static IReadOnlyList<ValidationIssue> Validate(ConnectionInput input)
    {
        var issues = new List<ValidationIssue>();
        void Error(string field, string message) => issues.Add(new(Field(field), IssueSeverity.Error, message));

        switch (input.Strategy)
        {
            case ApiUrlStrategy.RuntimeConfigFile:
                if (input.ConfigFile.Length == 0 || input.ConfigKey.Length == 0)
                    Error(nameof(input.ConfigKey), "Choose the setting that holds the backend's address.");
                if (input.ApiPath.Length > 0 && !IsPath(input.ApiPath))
                    Error(nameof(input.ApiPath), "Enter a path such as /api, or leave this empty.");
                break;
            case ApiUrlStrategy.ReplaceInBundles when input.Origins.Count == 0:
                Error(nameof(input.Origins), "Select the address to replace.");
                break;
            case ApiUrlStrategy.ReverseProxy when !IsPath(input.ProxyPath) || input.ProxyPath.Trim('/').Length == 0:
                Error(nameof(input.ProxyPath), "Enter the path that the frontend calls, such as /api.");
                break;
        }
        if (input.Strategy != ApiUrlStrategy.ReverseProxy && !InputRules.IsKey(input.CorsKey))
            Error(nameof(input.CorsKey), "Enter the setting that the backend reads, such as Cors:AllowedOrigins:0.");
        if (input.HealthPath.Length > 0 && !IsPath(input.HealthPath))
            Error(nameof(input.HealthPath), "Enter a path such as /health, or leave this empty.");
        return issues;
    }

    private static bool IsPath(string path) => path.StartsWith('/') && !path.StartsWith("//") && !path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '?' or '#' or '\\' or '"' or '<' or '>');
}
