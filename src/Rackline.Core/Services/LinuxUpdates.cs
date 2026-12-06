using System.Text;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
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
        // Monitored through an API (Proxmox, HTTP check, Xiaomi): the stored credential is not an SSH login.
        if (d.IsDemo || d.Access is "hv" or "check" or "xiaomi") return false;
        var s = $"{d.SysDescr} {d.System} {d.Model}".ToLowerInvariant();
        return !NotManaged.Any(s.Contains) && LinuxWords.Any(s.Contains);
    }

    public static PackageManager? Detect(string commandV)
    {
        var paths = commandV.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        bool Has(string tool) => paths.Any(p => p.EndsWith("/" + tool, StringComparison.Ordinal));
        return Has("apt-get") ? PackageManager.Apt : Has("dnf") ? PackageManager.Dnf : Has("yum") ? PackageManager.Yum : null;
    }

    /// <summary>English output whatever the server's locale: the parsers and <see cref="SudoError"/> read English text.</summary>
    private const string CLocale = "export LC_ALL=C LANG=C; ";

    private static string Plain(string command) => CLocale + command;

    /// <summary>
    /// Root runs the command directly; anyone else through <c>sudo -S</c>, which reads the password from stdin.
    /// The command itself gets no stdin, so the password never reaches apt / dpkg when sudo does not ask for it (NOPASSWD, cached).
    /// </summary>
    public static string Elevate(string command, bool root)
    {
        var inner = CLocale + "{ " + command + "; } </dev/null";
        return root ? inner : "LC_ALL=C sudo -S -p '' sh -c '" + inner.Replace("'", "'\\''") + "'";
    }

    private static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9.+_:~@-]*$");

    /// <param name="packages">null = everything that can be upgraded.</param>
    public static string UpgradeCommand(PackageManager m, IReadOnlyList<string>? packages)
    {
        if (packages != null)
        {
            if (packages.Count == 0) throw new ArgumentException(L.T("Nie wybrano pakietów."));
            foreach (var p in packages)
                if (!SafeName.IsMatch(p)) throw new ArgumentException(L.T($"Nieprawidłowa nazwa pakietu: „{p}”."));
        }
        var list = packages == null ? "" : " " + string.Join(" ", packages);
        return m switch
        {
            // --with-new-pkgs installs new dependencies (e.g. a new kernel) but never removes anything; old config files are kept.
            // DPkg::Lock::Timeout: wait up to 5 min for unattended-upgrades instead of failing at once.
            PackageManager.Apt => "DEBIAN_FRONTEND=noninteractive apt-get -y -o DPkg::Lock::Timeout=300 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold "
                                  + (packages == null ? "upgrade --with-new-pkgs" : "install --only-upgrade" + list),
            PackageManager.Dnf => "dnf -y upgrade" + list,
            _ => "yum -y update" + list,
        };
    }

    /// <returns>A message when sudo refused (wrong password, not in sudoers, password needed), else null.</returns>
    public static string? SudoError(string output)
    {
        if (output.Contains("incorrect password", StringComparison.OrdinalIgnoreCase) || output.Contains("Sorry, try again", StringComparison.Ordinal))
            return L.T("sudo odrzucił hasło — sprawdź hasło w danych logowania urządzenia.");
        if (output.Contains("not in the sudoers", StringComparison.OrdinalIgnoreCase) || output.Contains("is not allowed to run sudo", StringComparison.OrdinalIgnoreCase))
            return L.T("Użytkownik nie może używać sudo — dodaj go do grupy sudo / wheel albo zaloguj się jako root.");
        if (output.Contains("a password is required", StringComparison.OrdinalIgnoreCase) || output.Contains("a terminal is required", StringComparison.OrdinalIgnoreCase))
            return L.T("sudo wymaga hasła — podaj hasło w danych logowania urządzenia.");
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

    /// <summary>sudo reads one line; a password with a line break would leak its rest into the command.</summary>
    private static string Password(string? pw) =>
        pw != null && (pw.Contains('\n') || pw.Contains('\r'))
            ? throw new InvalidOperationException(L.T("Hasło urządzenia zawiera znak nowej linii — sudo nie może go użyć. Zmień hasło albo zaloguj się jako root."))
            : (pw ?? "") + "\n";

    private const string UpgradeLog = "/var/log/rackline-upgrade.log", UpgradeRc = "/var/log/rackline-upgrade.rc";
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(5);

    public static LinuxUpdateInfo Check(IShellRunner r, string? password)
    {
        var probe = r.Run(Plain($"echo {Marker}uid; id -u; echo {Marker}pm; command -v apt-get dnf yum 2>/dev/null; echo {Marker}os; (. /etc/os-release 2>/dev/null && echo \"$PRETTY_NAME\")"), null, 20).Output;
        var sec = Sections(probe);
        var root = sec.GetValueOrDefault("uid")?.Trim() == "0";
        var os = sec.GetValueOrDefault("os")?.Trim() ?? "";
        var pm = Detect(sec.GetValueOrDefault("pm") ?? "")
                 ?? throw new InvalidOperationException(L.T("Na serwerze nie znaleziono apt-get, dnf ani yum — aktualizacje obsługują Debian / Ubuntu / Proxmox oraz RHEL / Rocky / Alma / Fedora / CentOS."));
        string? stdin = root ? null : Password(password);

        if (pm == PackageManager.Apt)
        {
            string? warning = null;
            var refresh = r.Run(Elevate("apt-get update -qq -o DPkg::Lock::Timeout=300", root), stdin, 400);
            if (refresh.Exit != 0)
            {
                if (SudoError(refresh.Output) is { } e) throw new InvalidOperationException(e);
                warning = L.T($"Nie udało się odświeżyć list pakietów (lista z pamięci podręcznej): {Tail(refresh.Output, 3)}");
            }
            var list = ParseApt(r.Run(Plain("apt list --upgradable 2>/dev/null"), null, 60).Output);
            return new LinuxUpdateInfo { Manager = pm, Os = os, Root = root, Packages = list, RebootRequired = AptReboot(r), Warning = warning };
        }

        var tool = pm == PackageManager.Dnf ? "dnf" : "yum";
        var check = r.Run(Plain($"{tool} -q check-update"), null, 300);
        if (check.Exit is not (0 or 100)) throw new InvalidOperationException(L.T($"{tool} check-update nie powiódł się: {Tail(check.Output, 4)}"));
        var rpm = r.Run(Plain("rpm -qa --qf '%{NAME}.%{ARCH} %{EPOCH}:%{VERSION}-%{RELEASE}\\n'"), null, 60).Output;
        var security = r.Run(Plain(pm == PackageManager.Dnf ? "dnf -q updateinfo list --updates security 2>/dev/null" : "yum -q updateinfo list security 2>/dev/null"), null, 120).Output;
        var packages = check.Exit == 100 ? ParseDnf(check.Output, rpm, security) : Array.Empty<PackageUpdate>();
        return new LinuxUpdateInfo { Manager = pm, Os = os, Root = root, Packages = packages, RebootRequired = DnfReboot(r) };
    }

    /// <summary>
    /// Starts the upgrade detached on the server (output in <c>/var/log/rackline-upgrade.log</c>, exit code in <c>.rc</c>) and polls it,
    /// so a dropped connection or closing Rackline never interrupts dpkg / rpm halfway.
    /// </summary>
    /// <param name="packages">null = upgrade everything.</param>
    /// <param name="maxWait">How long to poll (default 30 min); after that the upgrade keeps running on the server.</param>
    public static LinuxUpgradeResult Upgrade(IShellRunner r, string? password, PackageManager m, bool root, IReadOnlyList<string>? packages,
        Action<TimeSpan>? sleep = null, TimeSpan? maxWait = null)
    {
        var start = $"rm -f {UpgradeRc}; ( trap '' HUP; {UpgradeCommand(m, packages)}; echo $? > {UpgradeRc} ) </dev/null > {UpgradeLog} 2>&1 & echo started";
        var (exit, output) = r.Run(Elevate(start, root), root ? null : Password(password), 60);
        if (exit != 0 || !output.Contains("started", StringComparison.Ordinal))
            return new LinuxUpgradeResult(false, exit == 0 ? -1 : exit, SudoError(output) ?? L.T($"Nie udało się uruchomić aktualizacji: {Tail(output, 4)}"), null);

        sleep ??= Thread.Sleep;
        var polls = (int)Math.Ceiling((maxWait ?? TimeSpan.FromMinutes(30)) / PollEvery);
        int? rc = null;
        var log = "";
        for (var i = 0; i < polls && rc == null; i++)
        {
            sleep(PollEvery);
            var poll = r.Run(Plain($"cat {UpgradeRc} 2>/dev/null; echo {Marker}log; tail -n 40 {UpgradeLog} 2>/dev/null"), null, 30).Output.Replace("\r", "");
            var cut = poll.IndexOf(Marker + "log\n", StringComparison.Ordinal);
            var head = cut < 0 ? poll : poll[..cut];
            log = cut < 0 ? "" : poll[(cut + Marker.Length + 4)..];
            if (int.TryParse(head.Trim(), out var v)) rc = v;
        }
        if (rc == null)
            return new LinuxUpgradeResult(false, -1, L.T($"Aktualizacja nadal trwa na serwerze (dziennik: {UpgradeLog}) — sprawdź ponownie za kilka minut.\n{Tail(log, 40)}"), null);
        return new LinuxUpgradeResult(rc == 0, rc.Value, Tail(log, 40), m == PackageManager.Apt ? AptReboot(r) : DnfReboot(r));
    }

    private static bool? AptReboot(IShellRunner r) =>
        r.Run(Plain("test -f /var/run/reboot-required && echo yes || echo no"), null, 10).Output.Trim() switch { "yes" => true, "no" => false, _ => null };

    /// <summary>Restart in one minute (<c>shutdown -r +1</c>): the command returns cleanly before the SSH session drops.</summary>
    /// <returns>Error message, or null when the restart is scheduled.</returns>
    public static string? Reboot(IShellRunner r, string? password, bool root)
    {
        var (exit, output) = r.Run(Elevate("shutdown -r +1 'Rackline: restart po aktualizacji'", root), root ? null : Password(password), 30);
        if (exit == 0) return null;
        return SudoError(output) ?? L.T($"Restart nie powiódł się: {Tail(output, 3)}");
    }

    public static string Headline(LinuxUpdateInfo info)
    {
        var n = info.Packages.Count;
        if (n == 0) return L.T("System jest aktualny");
        var noun = Rackline.ViewModels.Fmt.Pl(n, "pakiet", "pakiety", "pakietów");
        var sec = info.Packages.Count(p => p.Security);
        return L.T($"{n} {noun} do aktualizacji") + (sec > 0 ? L.T($" · {sec} z poprawkami bezpieczeństwa") : "");
    }

    /// <summary>"needs-restarting -r" (dnf-utils / yum-utils): exit 1 = reboot needed, 0 = not, anything else = unknown.</summary>
    private static bool? DnfReboot(IShellRunner r) =>
        r.Run(Plain("needs-restarting -r >/dev/null 2>&1; echo $?"), null, 30).Output.Trim() switch { "1" => true, "0" => false, _ => null };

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
