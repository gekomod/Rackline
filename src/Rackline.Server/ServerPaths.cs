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

    public KeyStore Keys() => new(KeyDir, RecoveryFile, MachineSecret());
}
