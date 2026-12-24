using System.Security.AccessControl;
using System.Security.Principal;

namespace DeployAgent.Infrastructure.Storage;

/// <summary>The folder that holds this tool's database, backups and logs.</summary>
public sealed class AppDataFolder
{
    private AppDataFolder(string root) => Root = root;

    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DeployAgent");

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "deployagent.db");
    public string BackupsPath => Path.Combine(Root, "backups");
    public string LogsPath => Path.Combine(Root, "logs");

    /// <summary>
    /// Creates the folder if needed and limits it to administrators, SYSTEM and the current user. The permissions of
    /// a custom folder that already exists are left alone, because it may hold other people's files.
    /// </summary>
    public static AppDataFolder Prepare(string? customRoot = null)
    {
        var root = Path.GetFullPath(customRoot ?? DefaultRoot);
        var directory = new DirectoryInfo(root);
        var existed = directory.Exists;
        if (existed && customRoot is null && directory.LinkTarget is not null)
            throw new InvalidOperationException($"{root} is a link to another folder. Remove the link and start again.");

        if (!existed)
            directory.Create(BuildSecurity());
        else if (customRoot is null)
            directory.SetAccessControl(BuildSecurity());

        var folder = new AppDataFolder(root);
        Directory.CreateDirectory(folder.BackupsPath);
        Directory.CreateDirectory(folder.LogsPath);
        return folder;
    }

    private static DirectorySecurity BuildSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // Any user can create folders in ProgramData, so take ownership from whoever created this one.
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            security.SetOwner(administrators);

        foreach (var sid in new[] { administrators, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), identity.User! })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        return security;
    }
}
