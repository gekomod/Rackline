using System.Globalization;
using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>/system script entry; <see cref="Invalid"/> = RouterOS found a syntax error in the source.</summary>
public sealed record RosScript(string Id, string Name, string Owner, string LastStarted, int RunCount, bool Invalid, string Source, string Comment);

/// <summary>/system scheduler entry; <see cref="OnEvent"/> is the script name or a RouterOS command.</summary>
public sealed record RosSchedule(string Id, string Name, string OnEvent, string StartDate, string StartTime, string Interval, string NextRun, int RunCount,
    bool Disabled, string Comment);

/// <summary>Scripts stored on the router and the scheduler that runs them.</summary>
public static class Scripts
{
    public const string Menu = "system/script", Scheduler = "system/scheduler";
    /// <summary>Longest source sent as one SSH command line; longer scripts go through REST.</summary>
    public const int SshMaxSource = 4000;

    private static readonly Regex SafeName = new(@"^[A-Za-z0-9_.-]{1,64}$");
    private static readonly Regex Units = new(@"^(?:(\d+)w)?(?:(\d+)d)?(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?$");
    private static readonly Regex Clock = new(@"^(?:(\d+)w)?\s*(?:(\d+)d)?\s*(\d{1,2}):(\d{2})(?::(\d{2}))?$");
    private static readonly Regex Time = new(@"^(\d{1,2}):(\d{2})(?::(\d{2}))?$");

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";
    private static int I(Dictionary<string, string> d, string k) => int.TryParse(G(d, k), out var v) ? v : 0;
    private static bool Flag(Dictionary<string, string> d, char f) => G(d, "flags").Contains(f);

    public static RosScript ParseScript(Dictionary<string, string> d) =>
        new(G(d, ".id"), G(d, "name"), G(d, "owner"), G(d, "last-started"), I(d, "run-count"), B(d, "invalid") || Flag(d, 'I'), G(d, "source"), G(d, "comment"));

    public static RosSchedule ParseSchedule(Dictionary<string, string> d) =>
        new(G(d, ".id"), G(d, "name"), G(d, "on-event"), G(d, "start-date"), G(d, "start-time"), G(d, "interval"), G(d, "next-run"), I(d, "run-count"),
            B(d, "disabled") || Flag(d, 'X'), G(d, "comment"));

    private static string Name(string s, string what, IEnumerable<string> taken)
    {
        s = s.Trim();
        if (s.Length == 0) throw new ArgumentException(L.T($"Podaj nazwę {L.T(what)}."));
        if (!SafeName.IsMatch(s)) throw new ArgumentException(L.T($"Nazwa {L.T(what)} może zawierać litery, cyfry oraz _ . - (bez spacji): „{s}”."));
        if (taken.Any(t => string.Equals(t, s, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException(L.T($"Nazwa „{s}” jest już zajęta."));
        return s;
    }

    /// <summary>Source with Unix line ends; refuses an empty script and, over SSH, one too long for a command line.</summary>
    private static string Source(string s, bool ssh)
    {
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        if (s.Trim().Length == 0) throw new ArgumentException(L.T("Skrypt jest pusty."));
        if (s.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            throw new ArgumentException(L.T("Skrypt zawiera niewidoczny znak sterujący (np. z wklejonego tekstu) — usuń go i spróbuj ponownie."));
        // Over SSH the source goes escaped in one command line: \n, ", $, ?, \ and tabs take two characters each.
        var sent = s.Length + s.Count(c => c is '\n' or '\t' or '"' or '$' or '?' or '\\');
        if (ssh && sent > SshMaxSource)
            throw new ArgumentException(L.T($"Skrypt jest za długi do wysłania przez SSH ({sent} znaków po zakodowaniu, najwyżej {SshMaxSource}). Zmień dostęp na REST w edycji urządzenia."));
        return s;
    }

    public static RosOp Add(string name, string source, string comment, IEnumerable<RosScript> existing, bool ssh) =>
        new($"{Menu}/add", RosValidate.Args(("name", Name(name, "skryptu", existing.Select(x => x.Name))), ("source", Source(source, ssh)), ("comment", RosValidate.Comment(comment))));

    public static RosOp SetSource(string id, string source) =>
        new($"{Menu}/set", new Dictionary<string, string> { [".id"] = id, ["source"] = Source(source, ssh: false) });

    /// <summary>Starts the script in the background (/execute): a long script (backup, :delay) would otherwise hit the command timeout.</summary>
    public static RosOp Run(string id) => new("execute", new Dictionary<string, string> { ["script"] = $"/system script run {id}" });
    public static RosOp Remove(string id) => Firewall.Remove(Menu, id);

    /// <summary>First <paramref name="lines"/> lines of the source, "…" when there is more.</summary>
    public static string Preview(string source, int lines = 3)
    {
        var all = source.Replace("\r", "").Split('\n');
        return all.Length <= lines ? string.Join("\n", all) : string.Join("\n", all.Take(lines)) + "\n…";
    }

    // ── Scheduler ──

    /// <summary>RouterOS duration in seconds: "0", "5m", "1h30m", "1d", "00:05:00", "1d00:00:00", "1w2d 03:00:00"; null when not a duration.</summary>
    public static long? Seconds(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return null;
        if (s == "0") return 0;
        var u = Units.Match(s);
        if (u.Success)
            return N(u, 1) * 604800 + N(u, 2) * 86400 + N(u, 3) * 3600 + N(u, 4) * 60 + N(u, 5);
        var c = Clock.Match(s);
        if (c.Success)
            return N(c, 1) * 604800 + N(c, 2) * 86400 + N(c, 3) * 3600 + N(c, 4) * 60 + N(c, 5);
        return null;
    }

    private static long N(Match m, int g) => m.Groups[g].Success ? long.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;

    private static string Pl(long n, string one, string few, string many) =>
        n == 1 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many;

    /// <summary>"co 5 min", "co 1 h 30 min", "co 2 dni", "jednorazowo"; the raw text when it is not a duration.</summary>
    public static string Every(string interval)
    {
        if (Seconds(interval) is not long s) return interval;
        if (s == 0) return L.T("jednorazowo");
        var parts = new List<string>();
        if (s / 604800 is var w and > 0) parts.Add($"{w} {L.T(Pl(w, "tydzień", "tygodnie", "tygodni"))}");
        if (s % 604800 / 86400 is var d and > 0) parts.Add($"{d} {L.T(Pl(d, "dzień", "dni", "dni"))}");
        if (s % 86400 / 3600 is var h and > 0) parts.Add($"{h} h");
        if (s % 3600 / 60 is var m and > 0) parts.Add($"{m} min");
        if (s % 60 is var sec and > 0) parts.Add($"{sec} s");
        return L.T($"co {string.Join(" ", parts)}");
    }

    public static string StartText(RosSchedule s) =>
        s.StartTime.Equals("startup", StringComparison.OrdinalIgnoreCase) ? L.T("przy starcie routera") : $"{s.StartDate} {s.StartTime}".Trim();

    private static string Interval(string s)
    {
        s = s.Trim();
        if (s.Length == 0) s = "0";
        if (Seconds(s) is null) throw new ArgumentException(L.T($"Nieprawidłowy interwał: „{s}” — podaj np. 5m, 1h, 1d, 1w albo 0 (jednorazowo)."));
        return s;
    }

    private static string StartTime(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s.Equals("startup", StringComparison.OrdinalIgnoreCase)) return "startup";
        var m = Time.Match(s);
        if (!m.Success || N(m, 1) > 23 || N(m, 2) > 59 || N(m, 3) > 59)
            throw new ArgumentException(L.T($"Nieprawidłowa godzina startu: „{s}” — podaj np. 03:00 albo „startup” (przy starcie routera)."));
        return $"{N(m, 1):00}:{N(m, 2):00}:{N(m, 3):00}";
    }

    /// <summary>What the scheduler runs for a script: its name, or an explicit run command when the name is not a plain word.</summary>
    public static string EventFor(string script) =>
        SafeName.IsMatch(script) ? script : $"/system script run \"{script.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    public static RosOp AddSchedule(string name, string script, string startTime, string interval, string comment, IEnumerable<RosSchedule> existing)
    {
        name = Name(name, "zadania", existing.Select(x => x.Name));
        script = script.Trim();
        if (script.Length == 0) throw new ArgumentException(L.T("Wybierz skrypt, który zadanie ma uruchamiać."));
        return new RosOp($"{Scheduler}/add", RosValidate.Args(("name", name), ("on-event", EventFor(script)), ("start-time", StartTime(startTime)),
            ("interval", Interval(interval)), ("comment", RosValidate.Comment(comment))));
    }

    public static RosOp SetSchedule(string id, string startTime, string interval) =>
        new($"{Scheduler}/set", new Dictionary<string, string> { [".id"] = id, ["start-time"] = StartTime(startTime), ["interval"] = Interval(interval) });

    public static RosOp SetScheduleDisabled(string id, bool disabled) => Firewall.SetDisabled(Scheduler, id, disabled);
    public static RosOp RemoveSchedule(string id) => Firewall.Remove(Scheduler, id);

    /// <summary>Scheduler entries that run this script (by name or "/system script run name").</summary>
    public static IEnumerable<RosSchedule> UsedBy(string script, IEnumerable<RosSchedule> schedules) =>
        schedules.Where(s => s.OnEvent.Trim() == script || s.OnEvent.Trim() == EventFor(script)
            || Regex.IsMatch(s.OnEvent, $@"script\s+run\s+(""{Regex.Escape(script)}""|{Regex.Escape(script)})(\s|$)"));
}
