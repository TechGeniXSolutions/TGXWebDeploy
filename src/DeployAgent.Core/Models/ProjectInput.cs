namespace DeployAgent.Core.Models;

/// <summary>The project details a user edits. Ports are null while the typed text is not a number.</summary>
public sealed record ProjectInput
{
    public int? Id { get; init; }
    public string Name { get; init; } = "";
    public TargetKind TargetKind { get; init; }
    /// <summary>The saved server to deploy to, when the target is remote.</summary>
    public int? ServerId { get; init; }
    public WebProtocol BackendProtocol { get; init; }
    public int? BackendPort { get; init; } = 5000;
    public WebProtocol FrontendProtocol { get; init; }
    public int? FrontendPort { get; init; } = 8080;
    public string PublicHost { get; init; } = "";
    public string BackendSiteName { get; init; } = "";
    public string FrontendSiteName { get; init; } = "";
    /// <summary>Limits both websites to this host name; empty accepts every name.</summary>
    public string HostName { get; init; } = "";
    public string CertificateThumbprint { get; init; } = "";
    public bool OpenFirewall { get; init; } = true;
    public string EnvironmentName { get; init; } = "Production";
    public ValueList<SettingInput> Settings { get; init; } = [];
    public ValueList<string> PersistentFolders { get; init; } = [];
    public DatabaseInput Database { get; init; } = new();
    public ConnectionInput Connection { get; init; } = new();
    /// <summary>The folder on the target that holds all releases. Empty means the default for the project name.</summary>
    public string InstallRoot { get; init; } = "";
    /// <summary>The publish output that was used last, to start the next deployment from.</summary>
    public string BackendSource { get; init; } = "";
    public string FrontendSource { get; init; } = "";
    /// <summary>Set by storage: releases exist on the target, so the folder can no longer change.</summary>
    public bool IsDeployed { get; init; }

    public static string DefaultBackendSite(string projectName) => $"{projectName.Trim()}-api";
    public static string DefaultFrontendSite(string projectName) => $"{projectName.Trim()}-web";
    public static string DefaultInstallRoot(string projectName) => $@"C:\inetpub\DeployAgent\{projectName.Trim()}";
}

/// <summary>How the frontend finds the backend, as the user edits it.</summary>
public sealed record ConnectionInput
{
    public ApiUrlStrategy Strategy { get; init; }
    /// <summary>What follows the backend's address in the settings file, such as "/api".</summary>
    public string ApiPath { get; init; } = "";
    public string ConfigFile { get; init; } = "";
    public string ConfigKey { get; init; } = "";
    /// <summary>The compiled addresses to replace.</summary>
    public ValueList<string> Origins { get; init; } = [];
    public string ProxyPath { get; init; } = "/api";
    public bool AllowServerProxy { get; init; }
    public string CorsKey { get; init; } = "Cors:AllowedOrigins:0";
    public string HealthPath { get; init; } = "";
}

/// <summary>The database details a user edits. Passwords appear only as references into the secret store.</summary>
public sealed record DatabaseInput
{
    public DatabaseMode Mode { get; init; } = DatabaseMode.Skip;
    public string AdminServer { get; init; } = "";
    /// <summary>The sign-in for creating and migrating, or null for the current Windows account.</summary>
    public string? AdminCredentialReference { get; init; }
    public bool TrustServerCertificate { get; init; }
    public string Name { get; init; } = "";
    public SchemaMode Schema { get; init; }
    public string SchemaSource { get; init; } = "";
    public bool BackupFirst { get; init; } = true;
    /// <summary>The server's name as seen from the web server; empty means the same name.</summary>
    public string RuntimeServer { get; init; } = "";
    public RuntimeAuthentication RuntimeAuthentication { get; init; } = RuntimeAuthentication.Windows;
    public string RuntimeLogin { get; init; } = "";
    public string? RuntimeCredentialReference { get; init; }
    public bool AllowSchemaChanges { get; init; }
    public string ConnectionStringKey { get; init; } = "ConnectionStrings:DefaultConnection";
}

/// <param name="Value">The value, or null for a secret, which is stored elsewhere under its reference.</param>
public sealed record SettingInput(string Key, string? Value, string? SecretReference = null)
{
    public bool IsSecret => SecretReference is not null;
}

public sealed record ProjectSummary(
    int Id, string Name, TargetKind TargetKind, int? ServerId, string TargetName, string BackendUrl, string FrontendUrl,
    DeploymentStatus? LastStatus, DateTime? LastDeployedUtc);

public sealed record DeploymentSummary(
    int Id, string Version, DateTime StartedUtc, DateTime? EndedUtc, DeploymentStatus Status, string WindowsUser);
