using System.Text;
using System.Text.RegularExpressions;
using Rackline.Models;
using Renci.SshNet;

namespace Rackline.Services;

/// <summary>Runs one shell command on a server (SSH, or a fake in tests); <paramref name="stdin"/> is written to the command's input.</summary>
public interface IShellRunner
{
    (int Exit, string Output) Run(string command, string? stdin, int timeoutSeconds);
}

public enum PackageManager { Apt, Dnf, Yum }

/// <param name="Name">apt: package name; dnf / yum: name.arch (what the upgrade command takes).</param>
public sealed record PackageUpdate(string Name, string Current, string Available, bool Security);

public sealed class LinuxUpdateInfo
{
    public PackageManager Manager { get; init; }
    public string Os { get; init; } = "";
    public bool Root { get; init; }
    public IReadOnlyList<PackageUpdate> Packages { get; init; } = Array.Empty<PackageUpdate>();
    /// <summary>null = unknown (no /var/run/reboot-required mechanism or needs-restarting).</summary>
    public bool? RebootRequired { get; init; }
    /// <summary>Non-fatal problem, e.g. the package lists could not be refreshed (the list comes from the cache).</summary>
    public string? Warning { get; init; }
    public DateTime Checked { get; init; } = DateTime.Now;
}

public sealed record LinuxUpgradeResult(bool Ok, int Exit, string Log, bool? RebootRequired);

/// <summary>
/// Package updates of Linux servers over SSH: apt (Debian, Ubuntu, Proxmox) and dnf / yum (RHEL, Rocky, Alma, Fedora, CentOS).
/// Reading the list needs no root; refreshing (apt) and installing run through sudo with the SSH password on stdin.
/// Upgrades never remove packages and keep existing configuration files.
/// </summary>
public static class LinuxUpdates
{
    private const string Marker = "__RL__";
    private static readonly string[] LinuxWords = { "linux", "ubuntu", "debian", "fedora", "centos", "red hat", "rhel", "rocky", "almalinux", "proxmox" };
    private static readonly string[] NotManaged = { "windows", "synology", "dsm ", "unifi", "routeros", "qnap", "esxi", "vmware" };

    public static bool Supported(Device d)
    {
        if (d.IsDemo) return false;
        var s = $"{d.SysDescr} {d.System} {d.Model}".ToLowerInvariant();
        return !NotManaged.Any(s.Contains) && LinuxWords.Any(s.Contains);
    }

    public static PackageManager? Detect(string commandV)
    {
        var paths = commandV.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        bool Has(string tool) => paths.Any(p => p.EndsWith("/" + tool, StringComparison.Ordinal));
        return Has("apt-get") ? PackageManager.Apt : Has("dnf") ? PackageManager.Dnf : Has("yum") ? PackageManager.Yum : null;
    }

    /// <summary>Root runs the command as is; anyone else through <c>sudo -S</c>, which reads the password from stdin.</summary>
    public static string Elevate(string command, bool root) =>
        root ? command : "sudo -S -p '' sh -c '" + command.Replace("'", "'\\''") + "'";

    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9.+_:~@-]*$");

    /// <param name="packages">null = everything that can be upgraded.</param>
    public static string UpgradeCommand(PackageManager m, IReadOnlyList<string>? packages)
    {
        if (packages != null)
        {
            if (packages.Count == 0) throw new ArgumentException("Nie wybrano pakietów.");
            foreach (var p in packages)
                if (!SafeName.IsMatch(p)) throw new ArgumentException($"Nieprawidłowa nazwa pakietu: „{p}”.");
        }
        var list = packages == null ? "" : " " + string.Join(" ", packages);
        return m switch
        {
            // --with-new-pkgs installs new dependencies (e.g. a new kernel) but never removes anything; old config files are kept.
            PackageManager.Apt => "DEBIAN_FRONTEND=noninteractive apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold "
                                  + (packages == null ? "upgrade --with-new-pkgs" : "install --only-upgrade" + list),
            PackageManager.Dnf => "dnf -y upgrade" + list,
            _ => "yum -y update" + list,
        };
    }

    /// <returns>A message when sudo refused (wrong password, not in sudoers, password needed), else null.</returns>
    public static string? SudoError(string output)
    {
        if (output.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) || output.Contains("Sorry, try again", StringComparison.Ordinal))
            return "sudo odrzucił hasło — sprawdź hasło w danych logowania urządzenia.";
        if (output.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) || output.Contains("is not allowed to run sudo", StringComparison.OrdinalIgnoreCase))
            return "Użytkownik nie może używać sudo — dodaj go do grupy sudo / wheel albo zaloguj się jako root.";
        if (output.Contains("a password is required", StringComparison.OrdinalIgnoreCase) || output.Contains("a terminal is required", StringComparison.OrdinalIgnoreCase))
            return "sudo wymaga hasła — podaj hasło w danych logowania urządzenia.";
        return null;
    }

    // ── Parsers ────────────────────────────────────────────────

    private static IEnumerable<string> Lines(string s) => s.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Trim().Length > 0);

    /// <summary>"apt list --upgradable": <c>name/origin[,origin] new arch [upgradable from: old]</c>.</summary>
    public static IReadOnlyList<PackageUpdate> ParseApt(string text)
    {
        var rx = new Regex(@"^(\S+?)/(\S+)\s+(\S+)\s+\S+\s+\[upgradable from:\s*([^\]]+)\]");
        return Lines(text).Select(l => rx.Match(l.Trim())).Where(m => m.Success)
            .Select(m => new PackageUpdate(m.Groups[1].Value, m.Groups[4].Value.Trim(), m.Groups[3].Value,
                m.Groups[2].Value.Split(',').Any(o => o.Contains("-security", StringComparison.Ordinal))))
            .ToList();
    }

    /// <summary>"dnf check-update" (name.arch version repo; long names wrap), "rpm -qa" for installed versions, "updateinfo list security".</summary>
    public static IReadOnlyList<PackageUpdate> ParseDnf(string checkUpdate, string rpmQa, string security)
    {
        var installed = new Dictionary<string, string>();
        foreach (var l in Lines(rpmQa))
        {
            var p = l.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 2) installed[p[0]] = p[1].Replace("(none):", "");
        }
        var secure = new HashSet<string>();
        foreach (var l in Lines(security))
        {
            // NEVRA: name-[epoch:]version-release.arch
            var nevra = l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            var m = Regex.Match(nevra, @"^(.+)-[^-]+-[^-]+\.([^.]+)$");
            if (m.Success) secure.Add(m.Groups[1].Value + "." + m.Groups[2].Value);
        }
        var result = new List<PackageUpdate>();
        string? pending = null;
        foreach (var raw in Lines(checkUpdate))
        {
            if (raw.StartsWith("Obsoleting", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("Security:", StringComparison.Ordinal)) break;
            var cols = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (pending != null) { cols = new[] { pending }.Concat(cols).ToArray(); pending = null; }
            if (cols.Length == 1 && Regex.IsMatch(cols[0], @"^\S+\.[A-Za-z0-9_]+$") && !char.IsDigit(cols[0][0])) { pending = cols[0]; continue; }
            if (cols.Length != 3 || !cols[0].Contains('.') || !char.IsDigit(cols[1][0])) continue;
            result.Add(new PackageUpdate(cols[0], installed.GetValueOrDefault(cols[0], "?"), cols[1], secure.Contains(cols[0])));
        }
        return result;
    }

    // ── Check / upgrade ────────────────────────────────────────

    private static string Password(string? pw) => (pw ?? "") + "\n";

    public static LinuxUpdateInfo Check(IShellRunner r, string? password)
    {
        var probe = r.Run($"echo {Marker}uid; id -u; echo {Marker}pm; command -v apt-get dnf yum 2>/dev/null; echo {Marker}os; (. /etc/os-release 2>/dev/null && echo \"$PRETTY_NAME\")", null, 20).Output;
        var sec = Sections(probe);
        var root = sec.GetValueOrDefault("uid")?.Trim() == "0";
        var os = sec.GetValueOrDefault("os")?.Trim() ?? "";
        var pm = Detect(sec.GetValueOrDefault("pm") ?? "")
                 ?? throw new InvalidOperationException("Na serwerze nie znaleziono apt-get, dnf ani yum — aktualizacje obsługują Debian / Ubuntu / Proxmox oraz RHEL / Rocky / Alma / Fedora / CentOS.");
        string? stdin = root ? null : Password(password);

        if (pm == PackageManager.Apt)
        {
            string? warning = null;
            var refresh = r.Run(Elevate("apt-get update -qq", root), stdin, 300);
            if (refresh.Exit != 0)
            {
                if (SudoError(refresh.Output) is { } e) throw new InvalidOperationException(e);
                warning = "Nie udało się odświeżyć list pakietów (lista z pamięci podręcznej): " + Tail(refresh.Output, 3);
            }
            var list = ParseApt(r.Run("apt list --upgradable 2>/dev/null", null, 60).Output);
            var reboot = r.Run("test -f /var/run/reboot-required && echo yes || echo no", null, 10).Output.Trim();
            return new LinuxUpdateInfo { Manager = pm, Os = os, Root = root, Packages = list, RebootRequired = reboot == "yes" ? true : reboot == "no" ? false : null, Warning = warning };
        }

        var tool = pm == PackageManager.Dnf ? "dnf" : "yum";
        var check = r.Run($"{tool} -q check-update", null, 300);
        if (check.Exit is not (0 or 100)) throw new InvalidOperationException($"{tool} check-update nie powiódł się: {Tail(check.Output, 4)}");
        var rpm = r.Run("rpm -qa --qf '%{NAME}.%{ARCH} %{EPOCH}:%{VERSION}-%{RELEASE}\\n'", null, 60).Output;
        var security = r.Run(pm == PackageManager.Dnf ? "dnf -q updateinfo list --updates security 2>/dev/null" : "yum -q updateinfo list security 2>/dev/null", null, 120).Output;
        var packages = check.Exit == 100 ? ParseDnf(check.Output, rpm, security) : Array.Empty<PackageUpdate>();
        return new LinuxUpdateInfo { Manager = pm, Os = os, Root = root, Packages = packages, RebootRequired = DnfReboot(r) };
    }

    /// <param name="packages">null = upgrade everything.</param>
    public static LinuxUpgradeResult Upgrade(IShellRunner r, string? password, PackageManager m, bool root, IReadOnlyList<string>? packages)
    {
        var (exit, output) = r.Run(Elevate(UpgradeCommand(m, packages), root), root ? null : Password(password), 1800);
        if (exit != 0 && SudoError(output) is { } e) return new LinuxUpgradeResult(false, exit, e, null);
        bool? reboot;
        if (m == PackageManager.Apt)
        {
            var t = r.Run("test -f /var/run/reboot-required && echo yes || echo no", null, 10).Output.Trim();
            reboot = t == "yes" ? true : t == "no" ? false : null;
        }
        else reboot = DnfReboot(r);
        return new LinuxUpgradeResult(exit == 0, exit, Tail(output, 40), reboot);
    }

    /// <summary>Restart in one minute (<c>shutdown -r +1</c>): the command returns cleanly before the SSH session drops.</summary>
    /// <returns>Error message, or null when the restart is scheduled.</returns>
    public static string? Reboot(IShellRunner r, string? password, bool root)
    {
        var (exit, output) = r.Run(Elevate("shutdown -r +1 'Rackline: restart po aktualizacji'", root), root ? null : Password(password), 30);
        if (exit == 0) return null;
        return SudoError(output) ?? $"Restart nie powiódł się: {Tail(output, 3)}";
    }

    public static string Headline(LinuxUpdateInfo info)
    {
        var n = info.Packages.Count;
        if (n == 0) return "System jest aktualny";
        var noun = n == 1 ? "pakiet" : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? "pakiety" : "pakietów";
        var sec = info.Packages.Count(p => p.Security);
        return $"{n} {noun} do aktualizacji" + (sec > 0 ? $" · {sec} z poprawkami bezpieczeństwa" : "");
    }

    /// <summary>"needs-restarting -r" (dnf-utils / yum-utils): exit 1 = reboot needed, 0 = not, anything else = unknown.</summary>
    private static bool? DnfReboot(IShellRunner r) =>
        r.Run("needs-restarting -r >/dev/null 2>&1; echo $?", null, 30).Output.Trim() switch { "1" => true, "0" => false, _ => null };

    private static Dictionary<string, string> Sections(string text)
    {
        var d = new Dictionary<string, string>();
        string? cur = null;
        foreach (var l in text.Replace("\r", "").Split('\n'))
        {
            if (l.StartsWith(Marker, StringComparison.Ordinal)) { cur = l[Marker.Length..].Trim(); d[cur] = ""; }
            else if (cur != null && l.Trim().Length > 0) d[cur] += l + "\n";
        }
        return d;
    }

    private static string Tail(string text, int lines) => string.Join("\n", Lines(text).TakeLast(lines));
}

/// <summary><see cref="IShellRunner"/> over a connected SSH client.</summary>
public sealed class SshRunner : IShellRunner
{
    private readonly SshClient _client;
    public SshRunner(SshClient client) => _client = client;

    public (int Exit, string Output) Run(string command, string? stdin, int timeoutSeconds)
    {
        using var cmd = _client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds);
        var ar = cmd.BeginExecute();
        if (stdin != null)
            using (var input = cmd.CreateInputStream())
            {
                var bytes = Encoding.UTF8.GetBytes(stdin);
                input.Write(bytes, 0, bytes.Length);
            }
        cmd.EndExecute(ar);
        return (cmd.ExitStatus ?? -1, cmd.Result + cmd.Error);
    }
}
