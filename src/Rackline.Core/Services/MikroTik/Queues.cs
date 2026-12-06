using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>/queue simple entry; limits, rates and byte counters are split into upload (target sends) and download (target receives).</summary>
public sealed record SimpleQueue(string Id, string Name, string Target, long MaxUp, long MaxDown, long RateUp, long RateDown, long BytesUp, long BytesDown,
    bool Disabled, bool Dynamic, string Comment);

/// <summary>Simple queues (bandwidth limits per address, network or interface); queue trees are only counted.</summary>
public static class Queues
{
    public const string Simple = "queue/simple", Tree = "queue/tree";
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly Regex Rate = new(@"^(\d+(?:\.\d+)?)([kKMG]?)$");

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";

    /// <summary>"10M" → 10 000 000 b/s, "512k", "1G", "2500000", "1.5M"; 0 = no limit; null when not a rate.</summary>
    public static long? ParseRate(string s)
    {
        var m = Rate.Match(s.Trim());
        if (!m.Success || m.Groups[1].Value.Length > 15) return null;
        var mult = m.Groups[2].Value switch { "k" or "K" => 1_000m, "M" => 1_000_000m, "G" => 1_000_000_000m, _ => 1m };
        var bps = decimal.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * mult;
        return bps > 1_000_000_000_000m ? null : (long)Math.Round(bps); // over 1 Tb/s is a typo
    }

    public static string FormatRate(long bps)
    {
        if (bps <= 0) return L.T("bez limitu");
        var (v, unit) = bps >= 1_000_000_000 ? (bps / 1_000_000_000m, "Gb/s") : bps >= 1_000_000 ? (bps / 1_000_000m, "Mb/s") : bps >= 1_000 ? (bps / 1_000m, "kb/s") : (bps, "b/s");
        return $"{v.ToString("0.#", Pl)} {unit}";
    }

    private static (long A, long B) Pair(string s, Func<string, long?> parse)
    {
        var p = s.Split('/');
        return p.Length == 2 ? (parse(p[0]) ?? 0, parse(p[1]) ?? 0) : (0, 0);
    }

    public static SimpleQueue Parse(Dictionary<string, string> d)
    {
        var (maxUp, maxDown) = Pair(G(d, "max-limit"), ParseRate);
        var (rateUp, rateDown) = Pair(G(d, "rate"), ParseRate);
        var (bUp, bDown) = Pair(G(d, "bytes"), x => long.TryParse(x, out var n) ? n : null);
        return new SimpleQueue(G(d, ".id"), G(d, "name"), G(d, "target"), maxUp, maxDown, rateUp, rateDown, bUp, bDown, B(d, "disabled"), B(d, "dynamic"), G(d, "comment"));
    }

    /// <summary>Validated limit as RouterOS takes it ("10M", "512k"); decimals become plain bits per second.</summary>
    private static string Limit(string s, string what)
    {
        s = s.Trim();
        if (ParseRate(s) is not long bps)
            throw new ArgumentException(L.T($"Nieprawidłowy limit {L.T(what)}: „{s}” — podaj np. 512k, 10M, 1G albo 0 (bez limitu)."));
        return s.Contains('.') ? bps.ToString(CultureInfo.InvariantCulture) : s.Replace('K', 'k');
    }

    private static string Target(string s)
    {
        var parts = s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new ArgumentException(L.T("Podaj cel kolejki: adres (192.168.88.50), sieć (192.168.88.0/24) albo interfejs (ether5)."));
        return string.Join(",", parts.Select(p =>
            p.Contains('-') && System.Text.RegularExpressions.Regex.IsMatch(p, @"^[\d./-]+$") ? throw new ArgumentException(L.T($"Zakres adresów nie jest celem kolejki: „{p}”."))
            // Digits, dots and "/" are an address or network (a typo like "192.168.1" is not an interface name).
            : System.Text.RegularExpressions.Regex.IsMatch(p, @"^[\d./]+$") ? Routing.CheckNetwork(p, "cel kolejki")
            : RosValidate.Interface(p)));
    }

    private static string Name(string s)
    {
        s = s.Trim();
        if (s.Length == 0) throw new ArgumentException(L.T("Podaj nazwę kolejki."));
        if (s.Length > 64 || s.Any(c => char.IsControl(c) || c is '"' or '\\')) throw new ArgumentException(L.T($"Nieprawidłowa nazwa kolejki: „{s}”."));
        return s;
    }

    public static RosOp Add(string name, string target, string up, string down, string comment, IEnumerable<SimpleQueue> existing)
    {
        name = Name(name);
        if (existing.Any(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException(L.T($"Kolejka „{name}” już istnieje."));
        return new RosOp($"{Simple}/add", RosValidate.Args(("name", name), ("target", Target(target)),
            ("max-limit", $"{Limit(up, "wysyłania")}/{Limit(down, "pobierania")}"), ("comment", RosValidate.Comment(comment))));
    }

    public static RosOp SetLimits(string id, string up, string down) =>
        new($"{Simple}/set", new Dictionary<string, string> { [".id"] = id, ["max-limit"] = $"{Limit(up, "wysyłania")}/{Limit(down, "pobierania")}" });

    public static RosOp SetDisabled(string id, bool disabled) => Firewall.SetDisabled(Simple, id, disabled);
    public static RosOp Remove(string id) => Firewall.Remove(Simple, id);

    /// <summary>"10M" for the edit form; "0" when there is no limit.</summary>
    public static string Short(long bps) =>
        bps <= 0 ? "0" : bps % 1_000_000_000 == 0 ? $"{bps / 1_000_000_000}G" : bps % 1_000_000 == 0 ? $"{bps / 1_000_000}M" : bps % 1_000 == 0 ? $"{bps / 1_000}k" : bps.ToString(CultureInfo.InvariantCulture);
}
