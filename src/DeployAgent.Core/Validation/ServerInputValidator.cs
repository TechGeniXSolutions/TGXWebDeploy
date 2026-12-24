using System.Text.RegularExpressions;
using DeployAgent.Core.Models;

namespace DeployAgent.Core.Validation;

public static class ServerInputValidator
{
    public static IReadOnlyList<ValidationIssue> Validate(ServerInput input, IEnumerable<string> otherServerNames)
    {
        var issues = new List<ValidationIssue>();
        if (InputRules.CheckName(input.Name, otherServerNames, "server") is { } nameProblem)
            issues.Add(new(nameof(input.Name), IssueSeverity.Error, nameProblem));
        if (input.Host.Trim().Length == 0)
            issues.Add(new(nameof(input.Host), IssueSeverity.Error, "Enter the server's network name or IP address."));
        else if (!InputRules.IsHost(input.Host.Trim()))
            issues.Add(new(nameof(input.Host), IssueSeverity.Error, "Enter only a network name or IP address, without http:// or a port."));
        if (!InputRules.IsPort(input.Port))
            issues.Add(new(nameof(input.Port), IssueSeverity.Error, "Enter a port from 1 to 65535."));
        if (!input.UseHttps)
            issues.Add(new(nameof(input.UseHttps), IssueSeverity.Warning, "HTTPS is preferred because it also verifies the server's identity."));
        return issues;
    }
}

/// <summary>Rules that several forms share.</summary>
public static partial class InputRules
{
    // Application pool names can have 64 characters; site names add "-api" or "-web" to the project name.
    private const int MaxNameLength = 50;

    // A project name becomes a folder name, a site name and part of firewall rule names.
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9 ._-]*[A-Za-z0-9_-])?\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\..*)?\z", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedNamePattern();

    public static bool IsPort(int? port) => port is >= 1 and <= 65535;

    public static bool IsHost(string host) => Uri.CheckHostName(host) != UriHostNameType.Unknown;

    [GeneratedRegex(@"^[A-Za-z]:(?:\\[^\\/:*?""<>|\x00-\x1f]*[^\\/:*?""<>|\x00-\x1f. ])+\z")]
    private static partial Regex FolderPattern();

    [GeneratedRegex(@"^[A-Za-z]:\\(?:Windows|Program Files|Program Files \(x86\)|ProgramData|Users|inetpub)\z|^[A-Za-z]:\\Windows\\", RegexOptions.IgnoreCase)]
    private static partial Regex SystemFolderPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.:-]*\z")]
    private static partial Regex KeyPattern();

    // The LinkFolders script accepts the same names.
    [GeneratedRegex(@"^[A-Za-z0-9_-](?:[A-Za-z0-9 ._-]*[A-Za-z0-9_-])?(?:\\[A-Za-z0-9_-](?:[A-Za-z0-9 ._-]*[A-Za-z0-9_-])?)*\z")]
    private static partial Regex RelativeFolderPattern();

    public static bool IsKey(string text) => KeyPattern().IsMatch(text);

    /// <summary>Returns what is wrong with a backend setting's name, or null.</summary>
    public static string? CheckSettingKey(string key, IEnumerable<SettingInput> all) =>
        !IsKey(key) ? $"\"{key}\" is not a setting name. Use a name such as Smtp:Host."
        : ToVariable(key).Equals("ASPNETCORE_ENVIRONMENT", StringComparison.OrdinalIgnoreCase) ? "Set the environment in its own field."
        : all.Count(s => ToVariable(s.Key).Equals(ToVariable(key), StringComparison.OrdinalIgnoreCase)) > 1 ? $"The setting {key} is listed twice."
        : null;

    /// <summary>Returns what is wrong with a persistent folder, or null.</summary>
    public static string? CheckPersistentFolder(string folder, IReadOnlyCollection<string> all) =>
        !RelativeFolderPattern().IsMatch(folder) || folder.Split('\\').Any(p => ReservedNamePattern().IsMatch(p)) ? $"\"{folder}\" is not a folder inside the backend. Use a name such as uploads."
        : all.Count(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase)) > 1 ? $"The folder {folder} is listed twice."
        : all.Any(f => folder.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase)) ? $"The folder {folder} is already inside another persistent folder."
        : null;

    /// <summary>Environment variables cannot contain colons; .NET reads two underscores as one.</summary>
    public static string ToVariable(string key) => key.Replace(":", "__");

    /// <summary>Returns what is wrong with a folder on the target, or null. The target may be another computer, so nothing is looked up.</summary>
    public static string? CheckInstallRoot(string path) =>
        !FolderPattern().IsMatch(path) ? "Enter a full folder path on the server, such as C:\\inetpub\\DeployAgent\\Shop."
        : SystemFolderPattern().IsMatch(path) ? "Windows uses this folder. Choose a folder of its own for the project."
        : path.Length > 120 ? "Choose a shorter path, so that long file names inside it still work."
        : null;

    /// <summary>Returns what is wrong with a name, or null.</summary>
    /// <param name="kind">What the name is for, such as "project".</param>
    public static string? CheckName(string name, IEnumerable<string> otherNames, string kind)
    {
        name = name.Trim();
        return name.Length == 0 ? $"Enter a {kind} name."
            : name.Length > MaxNameLength ? $"Use {MaxNameLength} characters or fewer."
            : !NamePattern().IsMatch(name) ? "Use letters, digits, spaces, dots, hyphens and underscores, starting with a letter or digit."
            : ReservedNamePattern().IsMatch(name) ? "Windows reserves this name. Choose another."
            : otherNames.Contains(name, StringComparer.OrdinalIgnoreCase) ? $"Another {kind} already has this name."
            : null;
    }
}
