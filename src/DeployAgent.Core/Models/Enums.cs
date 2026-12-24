namespace DeployAgent.Core.Models;

public enum TargetKind { Local, Remote }

public enum WebProtocol { Http, Https }

public enum DeploymentStatus { Pending, Running, Succeeded, Failed, Cancelled, RolledBack, Interrupted, NeedsAttention }

public enum StepStatus { Pending, Running, Succeeded, Skipped, Failed, RolledBack, RollbackFailed }

public enum DeploymentLogLevel { Debug, Information, Warning, Error }

public enum ManagedResourceType { Site, ApplicationPool, FirewallRule, SqlLogin, Database, Certificate }

public enum DatabaseMode { CreateNew, UseExisting, Skip }

public enum SchemaMode { None, SqlScript, MigrationBundle, RestoreBackup }

public enum RuntimeAuthentication { SqlLogin, Windows }

public enum ApiUrlStrategy { Undecided, RuntimeConfigFile, ReplaceInBundles, ReverseProxy, AlreadySet }
