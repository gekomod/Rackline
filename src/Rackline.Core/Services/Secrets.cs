using System.Security.Cryptography;
using System.Text;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>
/// Encrypts vault secrets. The app uses Windows DPAPI bound to the current Windows user (the database file is useless on
/// another account or machine); Rackline Server sets <see cref="Protector"/> to its AES-GCM key (3.18). Reading picks the
/// method by the cipher's form, so a database moved from the app to the server still reads its DPAPI secrets on Windows.
/// </summary>
public static class Secrets
{
    private static readonly DpapiUserProtector Dpapi = new();

    private static ISecretProtector _protector = Dpapi;

    /// <summary>The company scope's protector (3.19 cloud), otherwise the process one.</summary>
    public static ISecretProtector Protector { get => TenantScope.Current?.Protector ?? _protector; set => _protector = value; }

    public static string? Protect(string? plain) => Protector.Protect(plain);

    public static string Unprotect(string? cipher) =>
        string.IsNullOrEmpty(cipher) ? ""
        : cipher.StartsWith(AesGcmProtector.Prefix, StringComparison.Ordinal) || Rackline.Data.RecordSync.IsNewSecret(cipher) ? Protector.Unprotect(cipher)
        : TenantScope.Current?.Protector != null ? ""   // a company in the cloud has no DPAPI secrets
        : Dpapi.Unprotect(cipher);
}

public static class Creds
{
    /// <summary>Effective credentials of a device: its own login/password, otherwise the vault profile.</summary>
    public static CredentialProfile? For(AppDatabase db, Device d) =>
        d.OwnCredential ?? db.Credentials.FirstOrDefault(c => c.Id == d.CredentialId);

    public static bool HasSsh(CredentialProfile? c) => c is { Username.Length: > 0 } && (c.PasswordEnc != null || c.PrivateKeyPath != null);
}

public static class Vendors
{
    /// <summary>Best-effort vendor detection from sysDescr, model and system strings.</summary>
    public static string Detect(Device d)
    {
        var s = $"{d.SysDescr} {d.Model} {d.System}".ToLowerInvariant();
        if (s.Contains("routeros") || s.Contains("mikrotik")) return "MikroTik";
        // 3.21: before Cisco — "fortios" contains "ios"; pfSense / OPNsense run on FreeBSD.
        if (s.Contains("fortigate") || s.Contains("fortios") || s.Contains("fortinet") || System.Text.RegularExpressions.Regex.IsMatch(s, @"\bfgt[-_ ]?\d")) return "FortiGate";
        if (s.Contains("pfsense")) return "pfSense";
        if (s.Contains("opnsense")) return "OPNsense";
        if (s.Contains("junos") || s.Contains("juniper")) return "Juniper";
        if (s.Contains("aruba") || s.Contains("procurve") || s.Contains("aos-cx") || s.Contains("hpe")) return "Aruba";
        if (s.Contains("cisco") || s.Contains("ios")) return "Cisco";
        if (s.Contains("windows")) return "Windows";
        if (s.Contains("linux") || s.Contains("ubuntu") || s.Contains("debian") || s.Contains("synology") || s.Contains("unifi")) return "Linux";
        return d.Type == DeviceType.Server ? "Linux" : "Cisco";
    }

    /// <summary>Command that prints the running configuration, by vendor.</summary>
    public static string BackupCommand(Device d) => d.BackupCommand is { Length: > 0 } custom ? custom : Detect(d) switch
    {
        "MikroTik" => "/export terse",
        "Juniper" => "show configuration | display set | no-more",
        "FortiGate" => "show",
        "pfSense" or "OPNsense" => "cat /conf/config.xml",
        "Aruba" => "show running-config",
        "Linux" => LinuxBackup,
        _ => "show running-config",
    };

    /// <summary>Linux servers: key configuration files, cron and the installed package list (read-only).</summary>
    private const string LinuxBackup =
        "for f in /etc/hostname /etc/hosts /etc/fstab /etc/resolv.conf /etc/network/interfaces /etc/network/interfaces.d/* /etc/netplan/*.yaml " +
        "/etc/ssh/sshd_config /etc/crontab /etc/sysctl.conf /etc/systemd/network/*; do [ -r \"$f\" ] && [ -f \"$f\" ] && { echo \"### $f\"; cat \"$f\"; }; done; " +
        "echo '### crontab -l'; crontab -l 2>/dev/null; " +
        "echo '### systemctl enabled'; systemctl list-unit-files --state=enabled --no-legend 2>/dev/null; " +
        "echo '### packages'; (dpkg-query -W -f='${Package} ${Version}\\n' 2>/dev/null || rpm -qa --qf '%{NAME} %{VERSION}\\n' 2>/dev/null) | sort";

    /// <summary>What a backup of this device contains (shown in the backups page).</summary>
    public static string BackupDescription(Device d) => d.BackupCommand is { Length: > 0 } ? L.T("wynik polecenia ustawionego w edycji urządzenia") : Detect(d) switch
    {
        "MikroTik" => L.T("pełna konfiguracja RouterOS w formie poleceń (/export terse) — bez haseł użytkowników"),
        "Juniper" => L.T("pełna konfiguracja JunOS (show configuration | display set)"),
        "FortiGate" => L.T("konfiguracja FortiOS (show) — jak kopia z panelu; hasła i klucze są w niej zaszyfrowane przez FortiGate"),
        "pfSense" or "OPNsense" => L.T("plik /conf/config.xml — cała konfiguracja zapory, do przywrócenia w panelu (Diagnostyka → Kopia); zawiera klucze VPN, przechowuj kopie bezpiecznie"),
        "Aruba" or "Cisco" => L.T("konfiguracja bieżąca (show running-config)"),
        "Linux" => L.T("pliki konfiguracyjne z /etc (hostname, hosts, fstab, sieć, sshd, cron, sysctl), crontab, włączone usługi i lista pakietów"),
        _ => L.T("konfiguracja bieżąca urządzenia"),
    };

    /// <summary>Snippet group shown in the console for this device.</summary>
    public static string SnippetGroup(Device d) => Detect(d) switch
    {
        "MikroTik" => "MikroTik",
        "Linux" or "Windows" or "pfSense" or "OPNsense" => "Linux",
        _ => "Cisco",
    };
}
