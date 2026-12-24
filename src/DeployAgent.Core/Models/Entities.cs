namespace DeployAgent.Core.Models;

/// <summary>A machine that sites are deployed to: this computer, or a saved server profile.</summary>
public class Target
{
    public int Id { get; set; }
    public TargetKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int WinRmPort { get; set; }
    public bool UseHttps { get; set; }
    /// <summary>No longer used, because it accepted any certificate. Removing the column would mean rebuilding the table.</summary>
    public bool AllowUntrustedCertificate { get; set; }
    /// <summary>Thumbprint of the one certificate that the user accepted although it cannot be verified.</summary>
    public string? AcceptedCertificate { get; set; }
    /// <summary>Key of the credential in the secret store. Never the credential itself.</summary>
    public string? CredentialReference { get; set; }
}

public class Project
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int TargetId { get; set; }
    public Target? Target { get; set; }

    public string BackendSiteName { get; set; } = "";
    public string FrontendSiteName { get; set; } = "";
    public WebProtocol BackendProtocol { get; set; }
    public int BackendPort { get; set; }
    public WebProtocol FrontendProtocol { get; set; }
    public int FrontendPort { get; set; }
    /// <summary>The name or IP address that browsers use to reach both sites.</summary>
    public string PublicHost { get; set; } = "";
    public string InstallRoot { get; set; } = "";
    public string HostName { get; set; } = "";
    public string CertificateThumbprint { get; set; } = "";
    public bool OpenFirewall { get; set; } = true;
    public string EnvironmentName { get; set; } = "Production";
    public string BackendSource { get; set; } = "";
    public string FrontendSource { get; set; } = "";
    public string? HealthPath { get; set; }
    public int ReleasesToKeep { get; set; } = 5;
    public List<string> PersistentFolders { get; set; } = [];

    public ApiUrlStrategy ApiUrlStrategy { get; set; }
    public string ApiPath { get; set; } = "";
    public string ConfigFile { get; set; } = "";
    public string ConfigKey { get; set; } = "";
    public List<string> ReplacedOrigins { get; set; } = [];
    public string ProxyPath { get; set; } = "/api";
    public bool AllowServerProxy { get; set; }
    public string CorsOriginKey { get; set; } = "Cors:AllowedOrigins:0";

    public DatabaseSettings Database { get; set; } = new();
    public List<ProjectSetting> Settings { get; set; } = [];
    public List<Deployment> Deployments { get; set; } = [];

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

public class DatabaseSettings
{
    public DatabaseMode Mode { get; set; } = DatabaseMode.Skip;
    public SchemaMode Schema { get; set; }
    public string SchemaSource { get; set; } = "";
    public bool BackupFirst { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
    public bool AllowSchemaChanges { get; set; }
    /// <summary>The SQL Server name as seen from this PC.</summary>
    public string? AdminServer { get; set; }
    /// <summary>The SQL Server name as seen from the IIS server.</summary>
    public string? RuntimeServer { get; set; }
    public string? DatabaseName { get; set; }
    public RuntimeAuthentication RuntimeAuthentication { get; set; }
    public string? RuntimeLogin { get; set; }
    public string? AdminCredentialReference { get; set; }
    public string? RuntimeCredentialReference { get; set; }
    public string ConnectionStringKey { get; set; } = "ConnectionStrings:DefaultConnection";
}

/// <summary>A custom backend configuration value. Secret values are stored only as references.</summary>
public class ProjectSetting
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Key { get; set; } = "";
    public bool IsSecret { get; set; }
    public string? Value { get; set; }
    public string? SecretReference { get; set; }
}

public class Deployment
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public string Version { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public DeploymentStatus Status { get; set; }
    public string WindowsUser { get; set; } = "";
    public string? BackendReleasePath { get; set; }
    public string? FrontendReleasePath { get; set; }
    /// <summary>JSON snapshot of the settings used, without secrets.</summary>
    public string? SettingsSnapshot { get; set; }
    public List<DeploymentStep> Steps { get; set; } = [];
    public List<DeploymentLog> Logs { get; set; } = [];
}

public class DeploymentStep
{
    public int Id { get; set; }
    public int DeploymentId { get; set; }
    public int Order { get; set; }
    public string StepId { get; set; } = "";
    public string Title { get; set; } = "";
    public StepStatus Status { get; set; }
    public long? DurationMilliseconds { get; set; }
    public string? Error { get; set; }
    /// <summary>JSON needed to undo the step after a crash. Secrets appear only as references.</summary>
    public string? UndoState { get; set; }
}

public class DeploymentLog
{
    public long Id { get; set; }
    public int DeploymentId { get; set; }
    public DateTime TimestampUtc { get; set; }
    public DeploymentLogLevel Level { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>Something this tool created on a target. Survives deletion of its project record.</summary>
public class ManagedResource
{
    public int Id { get; set; }
    public int TargetId { get; set; }
    public Target? Target { get; set; }
    public int? ProjectId { get; set; }
    public int? CreatedByDeploymentId { get; set; }
    public ManagedResourceType Type { get; set; }
    /// <summary>Scope for the name: the SQL Server for logins and databases, otherwise empty.</summary>
    public string Scope { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
}

public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
