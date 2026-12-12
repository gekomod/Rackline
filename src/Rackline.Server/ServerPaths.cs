using System.Security.AccessControl;
using System.Security.Principal;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// Where the server keeps its data and keys. Windows: %ProgramData%\Rackline\Server (keys in its "keys" folder, the machine
/// key DPAPI-protected for this computer). Linux: /var/lib/rackline and /etc/rackline (machine key 0600). Configuration
/// Rackline:DataDir / Rackline:KeyDir or the environment variables RACKLINE_DATA / RACKLINE_KEYS override them.
/// </summary>
public sealed record ServerPaths(string DataDir, string KeyDir)
{
    public const int DefaultPort = 8743;

    public string DatabaseFile => Path.Combine(DataDir, "rackline.db");
    /// <summary>The cloud's index of companies and e-mails (3.19, Rackline:Cloud:Enabled).</summary>
    public string CloudFile => Path.Combine(DataDir, "cloud.db");
    public string RecoveryFile => Path.Combine(DataDir, "dek.recovery");
    public string TrialFile => Path.Combine(DataDir, "license-trial");
    public string CertificateFile => Path.Combine(DataDir, "server.pfx");
    public string MachineKeyFile => Path.Combine(KeyDir, "machine.key");

    public static ServerPaths From(IConfiguration config)
    {
        var data = config["Rackline:DataDir"] ?? Environment.GetEnvironmentVariable("RACKLINE_DATA")
            ?? (OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rackline", "Server") : "/var/lib/rackline");
        var keys = config["Rackline:KeyDir"] ?? Environment.GetEnvironmentVariable("RACKLINE_KEYS")
            ?? (OperatingSystem.IsWindows() ? Path.Combine(data, "keys") : "/etc/rackline");
        return new ServerPaths(data, keys);
    }

    public IMachineSecret MachineSecret() =>
        OperatingSystem.IsWindows() ? new DpapiMachineSecret(MachineKeyFile) : new FileMachineSecret(MachineKeyFile);

    public KeyStore Keys()
    {
        Secure(DataDir);
        Secure(KeyDir);
        return new(KeyDir, RecoveryFile, MachineSecret());
    }

    /// <summary>Windows service account (virtual account of the RacklineServer service, created by the setup or the MSI).</summary>
    public const string ServiceAccount = @"NT SERVICE\RacklineServer";

    /// <summary>
    /// Who may open the folder: SYSTEM, Administrators, the service account and — only when this process is not an elevated
    /// administrator — the account running it (a console run by a normal account). An administrator's own SID is never
    /// added, or their everyday non-elevated session could read the keys too.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static List<SecurityIdentifier> AllowedOn(SecurityIdentifier me, bool elevatedAdmin, SecurityIdentifier? service)
    {
        var allowed = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        if (service != null) allowed.Add(service);
        if (!elevatedAdmin && !allowed.Contains(me)) allowed.Add(me);
        return allowed;
    }

    /// <summary>
    /// Windows: the folder stops inheriting from %ProgramData% (where every user may read) and is open only to SYSTEM,
    /// Administrators, the service account (and a normal account running it, see AllowedOn) — the DPAPI machine key can be opened by any
    /// account of this computer that can read the file. Linux: the packages create the folders 0750/0700 for the
    /// rackline account.
    /// </summary>
    public static void Secure(string folder)
    {
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) return;
        var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? service = null;
        try { service = (SecurityIdentifier)new NTAccount(ServiceAccount).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { /* the service is not installed (console run, tests) */ }
        var allowed = AllowedOn(identity.User!, new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), service);

        var dir = new DirectoryInfo(folder);
        var current = dir.GetAccessControl();
        var present = current.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => (SecurityIdentifier)r.IdentityReference).ToHashSet();
        if (current.AreAccessRulesProtected && present.SetEquals(allowed)) return;

        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in allowed.Distinct())
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        try { dir.SetAccessControl(acl); }
        catch (UnauthorizedAccessException) { /* not ours to change (created by another account): left as it is */ }
    }
}
