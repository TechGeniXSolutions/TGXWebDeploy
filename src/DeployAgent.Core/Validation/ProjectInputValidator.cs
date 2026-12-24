using DeployAgent.Core.Models;

namespace DeployAgent.Core.Validation;

public enum IssueSeverity { Warning, Error }

public sealed record ValidationIssue(string Field, IssueSeverity Severity, string Message);

public static class ProjectInputValidator
{
    // Ports that the WHATWG Fetch standard tells browsers to refuse.
    private static readonly HashSet<int> BrowserBlockedPorts =
    [
        1, 7, 9, 11, 13, 15, 17, 19, 20, 21, 22, 23, 25, 37, 42, 43, 53, 69, 77, 79, 87, 95, 101, 102, 103, 104, 109,
        110, 111, 113, 115, 117, 119, 123, 135, 137, 139, 143, 161, 179, 389, 427, 465, 512, 513, 514, 515, 526, 530,
        531, 532, 540, 548, 554, 556, 563, 587, 601, 636, 989, 990, 993, 995, 1719, 1720, 1723, 2049, 3659, 4045, 4190,
        5060, 5061, 6000, 6566, 6665, 6666, 6667, 6668, 6669, 6679, 6697, 10080
    ];

    public static IReadOnlyList<ValidationIssue> Validate(ProjectInput input, IEnumerable<string> otherProjectNames)
    {
        var issues = new List<ValidationIssue>();
        void Error(string field, string message) => issues.Add(new(field, IssueSeverity.Error, message));
        void Warn(string field, string message) => issues.Add(new(field, IssueSeverity.Warning, message));

        if (InputRules.CheckName(input.Name, otherProjectNames, "project") is { } nameProblem)
            Error(nameof(input.Name), nameProblem);
        if (input is { TargetKind: TargetKind.Remote, ServerId: null })
            Error(nameof(input.ServerId), "Choose a server, or add a new one.");

        CheckSiteName(nameof(input.BackendSiteName), input.BackendSiteName);
        CheckSiteName(nameof(input.FrontendSiteName), input.FrontendSiteName);
        if (input.BackendSiteName.Trim().Length > 0 && input.BackendSiteName.Trim().Equals(input.FrontendSiteName.Trim(), StringComparison.OrdinalIgnoreCase))
            Error(nameof(input.FrontendSiteName), "The two websites need different names.");
        if (input.HostName.Trim().Length > 0 && Uri.CheckHostName(input.HostName.Trim()) != UriHostNameType.Dns)
            Error(nameof(input.HostName), "Enter only a host name, such as shop.example.com, or leave this empty.");
        if (input.CertificateThumbprint.Length == 0 && (input.BackendProtocol == WebProtocol.Https || input.FrontendProtocol == WebProtocol.Https))
            Error(nameof(input.CertificateThumbprint), "HTTPS needs a certificate. Choose one.");
        if (!InputRules.IsKey(input.EnvironmentName.Trim()))
            Error(nameof(input.EnvironmentName), "Enter a name such as Production or Staging.");
        if (input.Settings.Select(s => InputRules.CheckSettingKey(s.Key, input.Settings)).FirstOrDefault(p => p is not null) is { } settingProblem)
            Error(nameof(input.Settings), settingProblem);
        if (input.PersistentFolders.Select(f => InputRules.CheckPersistentFolder(f, input.PersistentFolders)).FirstOrDefault(p => p is not null) is { } persistentProblem)
            Error(nameof(input.PersistentFolders), persistentProblem);
        issues.AddRange(DatabaseInputValidator.Validate(input.Database));
        if (input.Database.Mode != DatabaseMode.Skip && input.TargetKind == TargetKind.Remote && input.Database.RuntimeServer.Trim().Length == 0
            && DatabaseInputValidator.MeansThisComputer(input.Database.AdminServer))
        {
            Error(DatabaseInputValidator.Field(nameof(DatabaseInput.RuntimeServer)),
                $"On the web server, \"{input.Database.AdminServer.Trim()}\" would mean the web server itself. Enter the name under which it reaches this database server.");
        }
        if (input.Database.Mode != DatabaseMode.Skip
            && input.Settings.Any(s => InputRules.ToVariable(s.Key).Equals(InputRules.ToVariable(input.Database.ConnectionStringKey.Trim()), StringComparison.OrdinalIgnoreCase)))
            Error(nameof(input.Settings), $"The setting {input.Database.ConnectionStringKey} is already filled in by the Database step.");
        issues.AddRange(ConnectionInputValidator.Validate(input.Connection));
        if (input.Connection.Strategy != ApiUrlStrategy.ReverseProxy
            && input.Settings.Any(s => InputRules.ToVariable(s.Key).Equals(InputRules.ToVariable(input.Connection.CorsKey), StringComparison.OrdinalIgnoreCase)))
            Error(nameof(input.Settings), $"The setting {input.Connection.CorsKey} is already filled in by the Connection step.");
        if (input.InstallRoot.Trim().Length > 0 && InputRules.CheckInstallRoot(input.InstallRoot.Trim()) is { } folderProblem)
            Error(nameof(input.InstallRoot), folderProblem);

        CheckSitePort(nameof(input.BackendPort), input.BackendPort);
        CheckSitePort(nameof(input.FrontendPort), input.FrontendPort);
        if (InputRules.IsPort(input.BackendPort) && input.BackendPort == input.FrontendPort)
            Error(nameof(input.FrontendPort), "The frontend and backend need different ports.");

        var publicHost = input.PublicHost.Trim();
        if (publicHost.Length == 0)
            Error(nameof(input.PublicHost), "Enter the name or IP address that browsers will use.");
        else if (!InputRules.IsHost(publicHost))
            Error(nameof(input.PublicHost), "Enter only a host name or IP address, without http:// or a port.");
        else if (SiteUrl.IsLoopback(publicHost))
            Warn(nameof(input.PublicHost), input.TargetKind == TargetKind.Remote
                ? "This name points to the visitor's own computer, so the frontend will not reach the remote backend."
                : "The sites will work only in browsers on this computer.");

        if (input is { FrontendProtocol: WebProtocol.Https, BackendProtocol: WebProtocol.Http })
            Error(nameof(input.BackendProtocol), "Browsers block an HTTPS frontend from calling an HTTP backend. Use HTTPS for both.");

        return issues;

        void CheckSiteName(string field, string name)
        {
            // Empty means the default for the project name.
            if (name.Trim().Length > 0 && InputRules.CheckName(name, [], "website") is { } problem)
                Error(field, problem);
        }

        void CheckSitePort(string field, int? port)
        {
            if (!InputRules.IsPort(port))
                Error(field, "Enter a port from 1 to 65535.");
            else if (BrowserBlockedPorts.Contains(port!.Value))
                Warn(field, $"Browsers refuse to open port {port}. Choose another port.");
        }
    }
}
