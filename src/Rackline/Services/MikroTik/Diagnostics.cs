using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>A diagnostic command: REST path + arguments, the same in the CLI, and how long it may run.</summary>
public sealed record RosTool(string Command, IReadOnlyDictionary<string, string> Args, string Cli, TimeSpan Timeout, bool RestOnly = false);

/// <summary>Rows (REST) or the text printed by the CLI (SSH).</summary>
public sealed record RosToolOutput(List<Dictionary<string, string>> Rows, string Text);

public sealed record PingReply(int Seq, string Host, string Time, int? Ttl, string Status);
public sealed record PingSummary(int Sent, int Received, int LossPercent, string Rtt);
public sealed record TraceHop(int Number, string Address, string Loss, string Last, string Avg, string Best, string Worst, string Status);
/// <summary>Average traffic of one flow during the Torch run, in bits per second; Tx = sent by <see cref="Src"/>.</summary>
public sealed record TorchFlow(string Src, string Dst, string Service, long Tx, long Rx);

/// <summary>Ping, traceroute and Torch on the router — they change nothing.</summary>
public static class Diagnostics
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly Regex V6 = new(@"^[0-9A-Fa-f:.]+(%[A-Za-z0-9._-]+)?$");
    private static readonly Regex Host = new(@"^[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9-]{1,63})*\.?$");

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static int I(Dictionary<string, string> d, string k) => int.TryParse(G(d, k), out var v) ? v : 0;

    private static string Target(string address)
    {
        address = address.Trim();
        // Only characters that are safe unquoted in the RouterOS CLI; digits-and-dots must be a full IPv4 address ("10", "1.2.3" are not).
        var ok = RosValidate.IsIPv4(address)
            || V6.IsMatch(address) && IPAddress.TryParse(address, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            || Host.IsMatch(address) && !Regex.IsMatch(address, @"^[\d.]+$");
        if (!ok)
            throw new ArgumentException(L.T($"Nieprawidłowy adres: „{address}” — podaj IP albo nazwę, np. 8.8.8.8 lub google.com."));
        return address;
    }

    public static RosTool Ping(string address, int count)
    {
        address = Target(address);
        if (count is < 1 or > 20) throw new ArgumentException(L.T("Liczba pakietów: 1–20."));
        return new RosTool("ping", new Dictionary<string, string> { ["address"] = address, ["count"] = count.ToString(CultureInfo.InvariantCulture) },
            $"/ping address={address} count={count}", TimeSpan.FromSeconds(count + 15));
    }

    public static RosTool Traceroute(string address)
    {
        address = Target(address);
        return new RosTool("tool/traceroute", new Dictionary<string, string> { ["address"] = address, ["count"] = "3" },
            $"/tool traceroute address={address} count=3", TimeSpan.FromSeconds(120));
    }

    /// <summary>Torch broken down by addresses, protocol and port; REST only (the CLI redraws a live screen).</summary>
    public static RosTool Torch(string iface, int seconds)
    {
        iface = RosValidate.Interface(iface);
        if (iface.Length == 0) throw new ArgumentException(L.T("Wybierz interfejs."));
        if (seconds is < 1 or > 30) throw new ArgumentException(L.T("Czas pomiaru: 1–30 s."));
        return new RosTool("tool/torch", new Dictionary<string, string>
        {
            ["interface"] = iface, ["duration"] = $"{seconds}s", ["src-address"] = "0.0.0.0/0", ["dst-address"] = "0.0.0.0/0", ["ip-protocol"] = "any", ["port"] = "any",
        }, $"/tool torch interface=\"{iface}\" duration={seconds}s", TimeSpan.FromSeconds(seconds + 15), RestOnly: true);
    }

    /// <summary>RouterOS durations "12ms450us", "11ms", "450us", "1s" or plain milliseconds "0.45" → "12,5 ms"; "" when empty.</summary>
    public static string Ms(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return "";
        decimal ms;
        if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var plain)) ms = plain;
        else
        {
            var parts = Regex.Matches(s, @"(\d+(?:\.\d+)?)(ms|us|s)");
            if (parts.Count == 0) return s;
            ms = parts.Sum(p => decimal.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture) * p.Groups[2].Value switch { "s" => 1000m, "ms" => 1m, _ => 0.001m });
        }
        return $"{ms.ToString(ms < 1 ? "0.##" : "0.#", Pl)} ms";
    }

    public static (List<PingReply> Replies, PingSummary? Summary) ParsePing(List<Dictionary<string, string>> rows)
    {
        var replies = rows.Where(r => G(r, "seq").Length > 0 || G(r, "host").Length > 0)
            .Select(r => new PingReply(I(r, "seq"), G(r, "host"), Ms(G(r, "time")), int.TryParse(G(r, "ttl"), out var t) ? t : null, G(r, "status"))).ToList();
        var last = rows.LastOrDefault(r => G(r, "sent").Length > 0);
        if (last == null) return (replies, null);
        var rtt = rows.LastOrDefault(r => G(r, "min-rtt").Length > 0) is { } x ? $"{Ms(G(x, "min-rtt"))} / {Ms(G(x, "avg-rtt"))} / {Ms(G(x, "max-rtt"))}" : "—";
        return (replies, new PingSummary(I(last, "sent"), I(last, "received"), I(last, "packet-loss"), rtt));
    }

    /// <summary>Traceroute repeats the whole path once per round (".section"); the last round has the totals.</summary>
    public static List<TraceHop> ParseTrace(List<Dictionary<string, string>> rows)
    {
        if (rows.Count == 0) return new();
        var lastSection = rows.Max(r => I(r, ".section"));
        return rows.Where(r => I(r, ".section") == lastSection).Select((r, i) => new TraceHop(i + 1, G(r, "address") is { Length: > 0 } a ? a : "*",
            G(r, "loss") is { Length: > 0 } l ? l + "%" : "", Ms(G(r, "last")), Ms(G(r, "avg")), Ms(G(r, "best")), Ms(G(r, "worst")), G(r, "status"))).ToList();
    }

    /// <summary>Torch prints the flows once per second (".section"); averages them over the run, largest first (25 at most).</summary>
    public static List<TorchFlow> ParseTorch(List<Dictionary<string, string>> rows)
    {
        var seconds = Math.Max(1, rows.Select(r => G(r, ".section")).Distinct().Count());
        return rows.Where(r => G(r, "src-address").Length > 0 || G(r, "dst-address").Length > 0)
            .GroupBy(r => (Src: G(r, "src-address"), Dst: G(r, "dst-address"), Proto: G(r, "ip-protocol"), Port: G(r, "dst-port")))
            .Select(g => new TorchFlow(g.Key.Src, g.Key.Dst, $"{g.Key.Proto}{(g.Key.Port.Length > 0 ? " " + g.Key.Port : "")}".Trim(),
                g.Sum(r => long.TryParse(G(r, "tx"), out var tx) ? tx : 0) / seconds, g.Sum(r => long.TryParse(G(r, "rx"), out var rx) ? rx : 0) / seconds))
            .OrderByDescending(f => f.Tx + f.Rx).Take(25).ToList();
    }

    private static readonly Regex Ansi = new(@"\x1b\[[0-9;?]*[A-Za-z]");

    /// <summary>CLI output without terminal control codes and trailing blank lines.</summary>
    public static string CleanCli(string text) =>
        string.Join("\n", Ansi.Replace(text, "").Replace("\r", "").Split('\n').Select(l => l.TrimEnd())).Trim();
}
