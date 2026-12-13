using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>One poll result. Traffic is in bits per second. <see cref="Up"/> = device answered (availability / SLA).</summary>
public sealed record MetricSample(long T, double? Cpu, double? Mem, double? Temp, double? Poe, double? WanIn, double? WanOut, bool? Up = null, double? Power = null, double? Latency = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(T).LocalDateTime;
}

/// <summary>One entry of the event timeline (alerts, backups, syslog, traps, actions, SSH sessions, inventory).</summary>
/// <summary>Data a router client used in a period (bytes).</summary>
public sealed record UsageRow(string Mac, string Name, long Down, long Up)
{
    public long Total => Down + Up;
}

/// <summary>One link-quality measurement (or an average of several): response time and its jitter (ms), packet loss (%).</summary>
public sealed record QualitySample(long T, double? Rtt, double? Jitter, double Loss)
{
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(T).LocalDateTime;
}

public sealed record EventEntry(long Id, DateTime Time, string Host, string Client, string Kind, StatusKind Severity, string Message, string? Detail);

/// <summary>Availability of a device in a period: polls answered / all polls, and the downtime estimate.</summary>
public sealed record Availability(long Up, long Total)
{
    public double? Percent => Total == 0 ? null : Up * 100.0 / Total;
}

/// <summary>
/// History database %LOCALAPPDATA%\Rackline\history.db (SQLite, separate from the main database):
/// raw samples for 48 h, 15-minute averages (with availability counts) for 400 days, and the event timeline.
/// Older per-device JSON files from metrics\ are imported once (the folder is kept as metrics.imported).
/// </summary>
/// <summary>History kept somewhere else (Rackline Server, 3.18).</summary>
public interface IHistorySource
{
    List<MetricSample> Range(string host, DateTime from, DateTime to);
    List<MetricSample> Query(string host, TimeSpan window, int maxPoints);
    Availability AvailabilityOf(string host, DateTime from, DateTime to);
    List<EventEntry> Events(DateTime from, DateTime to, string? host, string? kind, string? client, string? search, int limit);
    List<HistoryStore.Sighting> FindSightings(string? mac, string? ip, string? name, int limit);
    List<UsageRow> Usage(string host, DateTime from, DateTime to);
    List<QualitySample> Quality(string target, TimeSpan window, int maxPoints);
    List<SpeedResult> SpeedTests(TimeSpan window);
    FlowReport Flows(string host, DateTime from, DateTime to);
}

public sealed class HistoryStore : IDisposable
{
    private const long Bucket = 15 * 60;
    private static readonly TimeSpan RawKeep = TimeSpan.FromHours(48);
    private static readonly TimeSpan AggKeep = TimeSpan.FromDays(400);
    private static readonly TimeSpan EventKeep = TimeSpan.FromDays(400);
    /// <summary>3.21: NetFlow / sFlow conversations.</summary>
    public static readonly TimeSpan FlowKeep = TimeSpan.FromDays(7);
    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private DateTime _lastCompact = DateTime.MinValue;

    /// <summary>Rackline Server (3.18): history is read from the server; the app records nothing locally.</summary>
    public IHistorySource? Remote { get; set; }

    public event Action<EventEntry>? EventAdded;
    public string FilePath { get; }

    public HistoryStore(string dataDirectory, byte[]? key = null)
    {
        Directory.CreateDirectory(dataDirectory);
        FilePath = Path.Combine(dataDirectory, "history.db");
        _db = Data.SqlCipher.Open(FilePath, key);
        Exec("""
            PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS samples (host TEXT NOT NULL, t INTEGER NOT NULL, cpu REAL, mem REAL, temp REAL, poe REAL, wan_in REAL, wan_out REAL, up INTEGER, PRIMARY KEY (host, t));
            CREATE TABLE IF NOT EXISTS agg (host TEXT NOT NULL, t INTEGER NOT NULL, cpu REAL, mem REAL, temp REAL, poe REAL, wan_in REAL, wan_out REAL,
                                            wan_in_max REAL, wan_out_max REAL, up_n INTEGER NOT NULL DEFAULT 0, n INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (host, t));
            CREATE TABLE IF NOT EXISTS events (id INTEGER PRIMARY KEY AUTOINCREMENT, t INTEGER NOT NULL, host TEXT NOT NULL, client TEXT NOT NULL,
                                               kind TEXT NOT NULL, severity INTEGER NOT NULL, message TEXT NOT NULL, detail TEXT);
            CREATE INDEX IF NOT EXISTS ix_events_t ON events(t);
            CREATE INDEX IF NOT EXISTS ix_events_host ON events(host, t);
            CREATE TABLE IF NOT EXISTS sightings (mac TEXT NOT NULL, ip TEXT NOT NULL DEFAULT '', seen_by TEXT NOT NULL, port TEXT NOT NULL DEFAULT '',
                                                  source TEXT NOT NULL, name TEXT, first INTEGER NOT NULL, last INTEGER NOT NULL, PRIMARY KEY (mac, ip, seen_by, port));
            CREATE INDEX IF NOT EXISTS ix_sight_ip ON sightings(ip);
            CREATE TABLE IF NOT EXISTS usage (host TEXT NOT NULL, mac TEXT NOT NULL, day TEXT NOT NULL, down INTEGER NOT NULL DEFAULT 0, up INTEGER NOT NULL DEFAULT 0,
                                              name TEXT, PRIMARY KEY (host, mac, day));
            CREATE TABLE IF NOT EXISTS speedtest (t INTEGER PRIMARY KEY, down REAL, up REAL, ping REAL, source TEXT NOT NULL DEFAULT '', error TEXT);
            CREATE TABLE IF NOT EXISTS quality (target TEXT NOT NULL, t INTEGER NOT NULL, rtt REAL, jitter REAL, loss REAL NOT NULL, PRIMARY KEY (target, t));
            CREATE TABLE IF NOT EXISTS flows (host TEXT NOT NULL, t INTEGER NOT NULL, src TEXT NOT NULL, dst TEXT NOT NULL, proto INTEGER NOT NULL, port INTEGER NOT NULL,
                                              bytes INTEGER NOT NULL, packets INTEGER NOT NULL, PRIMARY KEY (host, t, src, dst, proto, port));
            """);
        // 3.8: server power draw (W) from iLO / iDRAC
        foreach (var table in new[] { "samples", "agg" })
        {
            if (!HasColumn(table, "pwr")) Exec($"ALTER TABLE {table} ADD COLUMN pwr REAL;");
            // 3.9: response time of service checks (ms)
            if (!HasColumn(table, "lat")) Exec($"ALTER TABLE {table} ADD COLUMN lat REAL;");
        }
        ImportLegacy(Path.Combine(dataDirectory, "metrics"));
    }

    private bool HasColumn(string table, string column)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    private void Exec(string sql, params (string, object?)[] args)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    // ── Metrics ────────────────────────────────────────────────

    /// <summary>History key of one client of a router (its traffic: <see cref="MetricSample.WanIn"/> = download, WanOut = upload).</summary>
    public static string ClientKey(string host, string mac) => host + ClientSep + mac.ToLowerInvariant();
    private const string ClientSep = "#client:";

    public void Add(string host, MetricSample s)
    {
        if (Remote != null) return;
        Exec("INSERT OR REPLACE INTO samples(host, t, cpu, mem, temp, poe, wan_in, wan_out, up, pwr, lat) VALUES ($h, $t, $c, $m, $te, $p, $i, $o, $u, $w, $l);",
            ("$h", host), ("$t", s.T), ("$c", s.Cpu), ("$m", s.Mem), ("$te", s.Temp), ("$p", s.Poe), ("$i", s.WanIn), ("$o", s.WanOut), ("$u", s.Up is { } u ? (u ? 1 : 0) : null), ("$w", s.Power), ("$l", s.Latency));
        if (DateTime.Now - _lastCompact > TimeSpan.FromMinutes(30)) Compact();
    }

    /// <summary>Moves complete 15-minute buckets older than 48 h into the aggregate table and prunes old data.</summary>
    public void Compact()
    {
        _lastCompact = DateTime.Now;
        var cutoff = DateTimeOffset.Now.Add(-RawKeep).ToUnixTimeSeconds() / Bucket * Bucket;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using (var cmd = _db.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    INSERT INTO agg(host, t, cpu, mem, temp, poe, wan_in, wan_out, wan_in_max, wan_out_max, up_n, n, pwr, lat)
                    SELECT host, (t / {Bucket}) * {Bucket}, AVG(cpu), AVG(mem), AVG(temp), AVG(poe), AVG(wan_in), AVG(wan_out), MAX(wan_in), MAX(wan_out),
                           SUM(CASE WHEN up = 1 OR (up IS NULL AND (cpu IS NOT NULL OR mem IS NOT NULL OR wan_in IS NOT NULL)) THEN 1 ELSE 0 END), COUNT(*), AVG(pwr), AVG(lat)
                    FROM samples WHERE t < $cut GROUP BY host, t / {Bucket}
                    ON CONFLICT(host, t) DO UPDATE SET
                        cpu = CASE WHEN excluded.cpu IS NULL THEN agg.cpu WHEN agg.cpu IS NULL THEN excluded.cpu ELSE (agg.cpu * agg.n + excluded.cpu * excluded.n) / (agg.n + excluded.n) END,
                        mem = CASE WHEN excluded.mem IS NULL THEN agg.mem WHEN agg.mem IS NULL THEN excluded.mem ELSE (agg.mem * agg.n + excluded.mem * excluded.n) / (agg.n + excluded.n) END,
                        temp = CASE WHEN excluded.temp IS NULL THEN agg.temp WHEN agg.temp IS NULL THEN excluded.temp ELSE (agg.temp * agg.n + excluded.temp * excluded.n) / (agg.n + excluded.n) END,
                        poe = CASE WHEN excluded.poe IS NULL THEN agg.poe WHEN agg.poe IS NULL THEN excluded.poe ELSE (agg.poe * agg.n + excluded.poe * excluded.n) / (agg.n + excluded.n) END,
                        wan_in = CASE WHEN excluded.wan_in IS NULL THEN agg.wan_in WHEN agg.wan_in IS NULL THEN excluded.wan_in ELSE (agg.wan_in * agg.n + excluded.wan_in * excluded.n) / (agg.n + excluded.n) END,
                        wan_out = CASE WHEN excluded.wan_out IS NULL THEN agg.wan_out WHEN agg.wan_out IS NULL THEN excluded.wan_out ELSE (agg.wan_out * agg.n + excluded.wan_out * excluded.n) / (agg.n + excluded.n) END,
                        pwr = CASE WHEN excluded.pwr IS NULL THEN agg.pwr WHEN agg.pwr IS NULL THEN excluded.pwr ELSE (agg.pwr * agg.n + excluded.pwr * excluded.n) / (agg.n + excluded.n) END,
                        lat = CASE WHEN excluded.lat IS NULL THEN agg.lat WHEN agg.lat IS NULL THEN excluded.lat ELSE (agg.lat * agg.n + excluded.lat * excluded.n) / (agg.n + excluded.n) END,
                        wan_in_max = MAX(COALESCE(agg.wan_in_max, 0), COALESCE(excluded.wan_in_max, 0)),
                        wan_out_max = MAX(COALESCE(agg.wan_out_max, 0), COALESCE(excluded.wan_out_max, 0)),
                        up_n = agg.up_n + excluded.up_n, n = agg.n + excluded.n;
                    DELETE FROM samples WHERE t < $cut;
                    DELETE FROM agg WHERE t < $aggcut;
                    DELETE FROM events WHERE t < $evcut;
                    DELETE FROM quality WHERE t < $qcut;
                    DELETE FROM usage WHERE day < $ucut;
                    DELETE FROM flows WHERE t < $fcut;
                    """;
                cmd.Parameters.AddWithValue("$cut", cutoff);
                cmd.Parameters.AddWithValue("$aggcut", DateTimeOffset.Now.Add(-AggKeep).ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$evcut", DateTimeOffset.Now.Add(-EventKeep).ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$qcut", DateTimeOffset.Now.AddDays(-90).ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$ucut", DateTime.Today.AddDays(-400).ToString("yyyy-MM-dd"));
                cmd.Parameters.AddWithValue("$fcut", DateTimeOffset.Now.Add(-FlowKeep).ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    private static double? D(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    /// <summary>All samples (15-minute averages beyond 48 h) between two times, oldest first.</summary>
    public List<MetricSample> Range(string host, DateTime from, DateTime to)
    {
        if (Remote != null) return Remote.Range(host, from, to);
        var f = new DateTimeOffset(from).ToUnixTimeSeconds();
        var t = new DateTimeOffset(to).ToUnixTimeSeconds();
        var list = new List<MetricSample>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT t, cpu, mem, temp, poe, wan_in, wan_out, CASE WHEN n > 0 THEN up_n * 1.0 / n END, pwr, lat FROM agg WHERE host = $h AND t >= $f AND t <= $t
                UNION ALL
                SELECT t, cpu, mem, temp, poe, wan_in, wan_out, up, pwr, lat FROM samples WHERE host = $h AND t >= $f AND t <= $t
                ORDER BY 1;
                """;
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$f", f);
            cmd.Parameters.AddWithValue("$t", t);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new MetricSample(r.GetInt64(0), D(r, 1), D(r, 2), D(r, 3), D(r, 4), D(r, 5), D(r, 6), r.IsDBNull(7) ? null : r.GetDouble(7) >= 0.5, D(r, 8), D(r, 9)));
        }
        return list;
    }

    /// <summary>Samples in the time window, averaged down to at most <paramref name="maxPoints"/>.</summary>
    public List<MetricSample> Query(string host, TimeSpan window, int maxPoints = 240)
    {
        if (Remote != null) return Remote.Query(host, window, maxPoints);
        var inWindow = Range(host, DateTime.Now - window, DateTime.Now.AddMinutes(1));
        if (inWindow.Count <= maxPoints) return inWindow;
        var step = Math.Max(1, (long)Math.Ceiling(window.TotalSeconds / maxPoints));
        return inWindow.GroupBy(s => s.T / step).Select(g => new MetricSample(g.Key * step,
            Avg(g.Select(s => s.Cpu)), Avg(g.Select(s => s.Mem)), Avg(g.Select(s => s.Temp)), Avg(g.Select(s => s.Poe)),
            Avg(g.Select(s => s.WanIn)), Avg(g.Select(s => s.WanOut)), null, Avg(g.Select(s => s.Power)), Avg(g.Select(s => s.Latency)))).OrderBy(s => s.T).ToList();
    }

    private static double? Avg(IEnumerable<double?> xs)
    {
        var v = xs.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return v.Count == 0 ? null : v.Average();
    }

    /// <summary>Polls answered / all polls in the period (raw + aggregated).</summary>
    public Availability AvailabilityOf(string host, DateTime from, DateTime to)
    {
        if (Remote != null) return Remote.AvailabilityOf(host, from, to);
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(SUM(up_n), 0), COALESCE(SUM(n), 0) FROM agg WHERE host = $h AND t >= $f AND t < $t;
                """;
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$f", new DateTimeOffset(from).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(to).ToUnixTimeSeconds());
            long up = 0, total = 0;
            using (var r = cmd.ExecuteReader()) if (r.Read()) { up = r.GetInt64(0); total = r.GetInt64(1); }
            cmd.CommandText = """
                SELECT COALESCE(SUM(CASE WHEN up = 1 OR (up IS NULL AND (cpu IS NOT NULL OR mem IS NOT NULL OR wan_in IS NOT NULL)) THEN 1 ELSE 0 END), 0), COUNT(*)
                FROM samples WHERE host = $h AND t >= $f AND t < $t;
                """;
            using (var r = cmd.ExecuteReader()) if (r.Read()) { up += r.GetInt64(0); total += r.GetInt64(1); }
            return new Availability(up, total);
        }
    }

    /// <summary>3.21: availability per day (status pages): index 0 is the day of <paramref name="firstDay"/>. Engine side only.</summary>
    public Availability[] DailyAvailability(string host, DateTime firstDay, int days)
    {
        var result = Enumerable.Range(0, days).Select(_ => new Availability(0, 0)).ToArray();
        if (Remote != null) return result;
        var from = firstDay.Date;
        var to = from.AddDays(days);
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$f", new DateTimeOffset(from).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(to).ToUnixTimeSeconds());
            void Read(string sql)
            {
                cmd.CommandText = sql;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var day = (int)r.GetInt64(0);
                    if (day < 0 || day >= days) continue;
                    result[day] = new Availability(result[day].Up + r.GetInt64(1), result[day].Total + r.GetInt64(2));
                }
            }
            Read("SELECT (t - $f) / 86400, COALESCE(SUM(up_n), 0), COALESCE(SUM(n), 0) FROM agg WHERE host = $h AND t >= $f AND t < $t GROUP BY (t - $f) / 86400;");
            Read("""
                SELECT (t - $f) / 86400, COALESCE(SUM(CASE WHEN up = 1 OR (up IS NULL AND (cpu IS NOT NULL OR mem IS NOT NULL OR wan_in IS NOT NULL)) THEN 1 ELSE 0 END), 0), COUNT(*)
                FROM samples WHERE host = $h AND t >= $f AND t < $t GROUP BY (t - $f) / 86400;
                """);
        }
        return result;
    }

    /// <summary>CSV export (semicolon, Polish decimal comma — opens directly in Excel).</summary>
    public int ExportCsv(string host, DateTime from, DateTime to, string path)
    {
        var rows = Range(host, from, to);
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        string N(double? v, string fmt = "0.##") => v?.ToString(fmt, pl) ?? "";
        var sb = new StringBuilder("czas;cpu_%;pamiec_%;temperatura_C;poe_W;wan_pobieranie_Mbps;wan_wysylanie_Mbps;dostepny;pobor_mocy_W;czas_odpowiedzi_ms\r\n");
        foreach (var s in rows)
            sb.Append(s.Time.ToString("yyyy-MM-dd HH:mm:ss")).Append(';').Append(N(s.Cpu)).Append(';').Append(N(s.Mem)).Append(';').Append(N(s.Temp)).Append(';')
              .Append(N(s.Poe)).Append(';').Append(N(s.WanIn / 1e6, "0.###")).Append(';').Append(N(s.WanOut / 1e6, "0.###")).Append(';')
              .Append(s.Up switch { true => "tak", false => "nie", _ => "" }).Append(';').Append(N(s.Power, "0")).Append(';').Append(N(s.Latency, "0")).Append("\r\n");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        return rows.Count;
    }

    public void Delete(string host)
    {
        if (Remote != null) return;
        Exec("DELETE FROM samples WHERE host = $h OR substr(host, 1, length($p)) = $p; DELETE FROM agg WHERE host = $h OR substr(host, 1, length($p)) = $p; DELETE FROM usage WHERE host = $h; DELETE FROM flows WHERE host = $h;", ("$h", host), ("$p", host + ClientSep));
    }

    /// <summary>Kept for compatibility: SQLite writes immediately; this compacts old samples.</summary>
    public void Flush() => Compact();

    // ── Events ─────────────────────────────────────────────────

    public void AddEvent(string host, string client, string kind, StatusKind severity, string message, string? detail = null, DateTime? time = null)
    {
        if (Remote != null) return;   // the server records its own timeline
        var when = time ?? DateTime.Now;
        long id;
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT INTO events(t, host, client, kind, severity, message, detail) VALUES ($t, $h, $c, $k, $s, $m, $d); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(when).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$c", client);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$s", (int)severity);
            cmd.Parameters.AddWithValue("$m", message.Length > 2000 ? message[..2000] : message);
            cmd.Parameters.AddWithValue("$d", (object?)(detail is { Length: > 4000 } ? detail[..4000] : detail) ?? DBNull.Value);
            id = (long)cmd.ExecuteScalar()!;
        }
        EventAdded?.Invoke(new EventEntry(id, when, host, client, kind, severity, message, detail));
    }

    public List<EventEntry> Events(DateTime from, DateTime to, string? host = null, string? kind = null, string? client = null, string? search = null, int limit = 1000)
    {
        if (Remote != null) return Remote.Events(from, to, host, kind, client, search, limit);
        var sql = new StringBuilder("SELECT id, t, host, client, kind, severity, message, detail FROM events WHERE t >= $f AND t <= $t");
        if (host != null) sql.Append(" AND host = $h");
        if (kind != null) sql.Append(" AND kind = $k");
        if (client != null) sql.Append(" AND client = $c");
        if (search is { Length: > 0 }) sql.Append(" AND (message LIKE $q OR detail LIKE $q OR host LIKE $q)");
        sql.Append(" ORDER BY t DESC, id DESC LIMIT $l;");
        var list = new List<EventEntry>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql.ToString();
            cmd.Parameters.AddWithValue("$f", new DateTimeOffset(from).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(to).ToUnixTimeSeconds());
            if (host != null) cmd.Parameters.AddWithValue("$h", host);
            if (kind != null) cmd.Parameters.AddWithValue("$k", kind);
            if (client != null) cmd.Parameters.AddWithValue("$c", client);
            if (search is { Length: > 0 }) cmd.Parameters.AddWithValue("$q", "%" + search + "%");
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new EventEntry(r.GetInt64(0), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)).LocalDateTime, r.GetString(2), r.GetString(3),
                    r.GetString(4), (StatusKind)r.GetInt32(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return list;
    }

    // ── MAC / IP sightings (Wyszukaj MAC / IP) ─────────────────

    public sealed record Sighting(string Mac, string Ip, string SeenBy, string Port, string Source, string? Name, DateTime First, DateTime Last, int PortMacs);

    /// <summary>Records where MAC addresses were seen in one poll of a device (ARP, bridge FDB, router clients, LLDP).</summary>
    public void RecordSightings(string seenBy, IEnumerable<(string Mac, string Ip, string Port, string Source, string? Name)> items)
    {
        if (Remote != null) return;
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sightings(mac, ip, seen_by, port, source, name, first, last) VALUES ($m, $i, $s, $p, $src, $n, $t, $t)
                ON CONFLICT(mac, ip, seen_by, port) DO UPDATE SET last = excluded.last, source = excluded.source, name = COALESCE(excluded.name, name);
                """;
            var pm = cmd.Parameters.Add("$m", SqliteType.Text); var pi = cmd.Parameters.Add("$i", SqliteType.Text); var ps = cmd.Parameters.Add("$s", SqliteType.Text);
            var pp = cmd.Parameters.Add("$p", SqliteType.Text); var psrc = cmd.Parameters.Add("$src", SqliteType.Text); var pn = cmd.Parameters.Add("$n", SqliteType.Text);
            cmd.Parameters.AddWithValue("$t", now);
            foreach (var x in items)
            {
                if (x.Mac.Length != 17) continue;
                pm.Value = x.Mac.ToLowerInvariant(); pi.Value = x.Ip; ps.Value = seenBy; pp.Value = x.Port; psrc.Value = x.Source; pn.Value = (object?)x.Name ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>Sightings matching a MAC (full or partial), an IP or a client name. PortMacs = MACs seen on that port in the last hour (uplink detection).</summary>
    public List<Sighting> FindSightings(string? mac, string? ip, string? name, int limit = 300)
    {
        if (Remote != null) return Remote.FindSightings(mac, ip, name, limit);
        var where = new List<string>();
        if (mac != null) where.Add("s.mac LIKE $m");
        if (ip != null) where.Add("s.ip = $i");
        if (name != null) where.Add("s.name LIKE $n");
        if (where.Count == 0) return new();
        var list = new List<Sighting>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"""
                SELECT s.mac, s.ip, s.seen_by, s.port, s.source, s.name, s.first, s.last,
                       (SELECT COUNT(DISTINCT x.mac) FROM sightings x WHERE x.seen_by = s.seen_by AND x.port = s.port AND x.port <> '' AND x.last >= $recent)
                FROM sightings s WHERE {string.Join(" OR ", where)} ORDER BY s.last DESC LIMIT $l;
                """;
            if (mac != null) cmd.Parameters.AddWithValue("$m", "%" + mac + "%");
            if (ip != null) cmd.Parameters.AddWithValue("$i", ip);
            if (name != null) cmd.Parameters.AddWithValue("$n", "%" + name + "%");
            cmd.Parameters.AddWithValue("$recent", DateTimeOffset.Now.AddHours(-1).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$l", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new Sighting(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
                    DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)).LocalDateTime, DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)).LocalDateTime, r.GetInt32(8)));
        }
        return list;
    }

    // ── NetFlow / sFlow (3.21) ─────────────────────────────────

    /// <summary>Adds one minute of conversations of an exporter (rows of the same minute are summed).</summary>
    public void AddFlows(string host, long t, IReadOnlyList<(string Src, string Dst, int Proto, int Port, long Bytes, long Packets)> rows)
    {
        if (Remote != null || rows.Count == 0) return;
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO flows(host, t, src, dst, proto, port, bytes, packets) VALUES ($h, $t, $s, $d, $p, $o, $b, $k)
                ON CONFLICT(host, t, src, dst, proto, port) DO UPDATE SET bytes = bytes + excluded.bytes, packets = packets + excluded.packets;
                """;
            var ps = new[] { "$h", "$t", "$s", "$d", "$p", "$o", "$b", "$k" }.Select(n => cmd.Parameters.Add(new SqliteParameter(n, null))).ToArray();
            ps[0].Value = host; ps[1].Value = t;
            foreach (var r in rows)
            {
                ps[2].Value = r.Src; ps[3].Value = r.Dst; ps[4].Value = r.Proto; ps[5].Value = r.Port; ps[6].Value = r.Bytes; ps[7].Value = r.Packets;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>Top hosts, conversations and services seen by one exporter in a period.</summary>
    public FlowReport Flows(string host, DateTime from, DateTime to)
    {
        if (Remote != null) return Remote.Flows(host, from, to);
        var rows = new List<(string, string, int, int, long, long)>();
        long? first = null, last = null;
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT src, dst, proto, port, SUM(bytes), SUM(packets), MIN(t), MAX(t) FROM flows WHERE host = $h AND t >= $f AND t <= $t
                GROUP BY src, dst, proto, port;
                """;
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$f", new DateTimeOffset(from).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(to).ToUnixTimeSeconds());
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add((r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4), r.GetInt64(5)));
                first = Math.Min(first ?? long.MaxValue, r.GetInt64(6));
                last = Math.Max(last ?? 0, r.GetInt64(7));
            }
        }
        static DateTime? Local(long? s) => s is { } v ? DateTimeOffset.FromUnixTimeSeconds(v).LocalDateTime : null;
        return FlowReport.Build(rows, Local(first), Local(last));
    }

    // ── Data usage of router clients (3.20) ────────────────────

    /// <summary>Adds bytes a client used to its day.</summary>
    public void AddUsage(string host, string mac, string? name, DateTime day, long down, long up)
    {
        if (Remote != null || (down <= 0 && up <= 0)) return;
        Exec("""
            INSERT INTO usage(host, mac, day, down, up, name) VALUES ($h, $m, $d, $dn, $up, $n)
            ON CONFLICT(host, mac, day) DO UPDATE SET down = down + excluded.down, up = up + excluded.up, name = COALESCE(excluded.name, usage.name);
            """, ("$h", host), ("$m", mac.ToLowerInvariant()), ("$d", day.ToString("yyyy-MM-dd")), ("$dn", Math.Max(0, down)), ("$up", Math.Max(0, up)), ("$n", string.IsNullOrEmpty(name) ? null : name));
    }

    /// <summary>Usage per client of one router between two days (inclusive), busiest first.</summary>
    public List<UsageRow> Usage(string host, DateTime from, DateTime to)
    {
        if (Remote != null) return Remote.Usage(host, from, to);
        var list = new List<UsageRow>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT mac, MAX(name), SUM(down), SUM(up) FROM usage WHERE host = $h AND day >= $f AND day <= $t
                GROUP BY mac ORDER BY SUM(down) + SUM(up) DESC;
                """;
            cmd.Parameters.AddWithValue("$h", host);
            cmd.Parameters.AddWithValue("$f", from.ToString("yyyy-MM-dd"));
            cmd.Parameters.AddWithValue("$t", to.ToString("yyyy-MM-dd"));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new UsageRow(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.GetInt64(2), r.GetInt64(3)));
        }
        return list;
    }

    /// <summary>True when the MAC was ever seen by a monitored device (ARP, MAC table, router clients…).</summary>
    public bool KnownMac(string mac)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sightings WHERE mac = $m LIMIT 1;";
            cmd.Parameters.AddWithValue("$m", mac.ToLowerInvariant());
            return cmd.ExecuteScalar() != null;
        }
    }

    // ── Link quality (3.20) ────────────────────────────────────

    public void AddSpeed(SpeedResult r)
    {
        if (Remote != null) return;
        Exec("INSERT OR REPLACE INTO speedtest(t, down, up, ping, source, error) VALUES ($t, $d, $u, $p, $s, $e);",
            ("$t", r.T), ("$d", r.DownBps), ("$u", r.UpBps), ("$p", r.PingMs), ("$s", r.Source), ("$e", r.Error));
    }

    /// <summary>Speed tests in the window, oldest first.</summary>
    public List<SpeedResult> SpeedTests(TimeSpan window)
    {
        if (Remote != null) return Remote.SpeedTests(window);
        var list = new List<SpeedResult>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT t, down, up, ping, source, error FROM speedtest WHERE t >= $f ORDER BY t;";
            cmd.Parameters.AddWithValue("$f", DateTimeOffset.Now.Add(-window).ToUnixTimeSeconds());
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new SpeedResult(r.GetInt64(0), D(r, 1), D(r, 2), D(r, 3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    public void AddQuality(string target, QualitySample s)
    {
        if (Remote != null) return;
        Exec("INSERT OR REPLACE INTO quality(target, t, rtt, jitter, loss) VALUES ($g, $t, $r, $j, $l);",
            ("$g", target), ("$t", s.T), ("$r", s.Rtt), ("$j", s.Jitter), ("$l", s.Loss));
    }

    /// <summary>Measurements of one target in the window, averaged into at most <paramref name="maxPoints"/> buckets (loss: average, rtt: average).</summary>
    public List<QualitySample> Quality(string target, TimeSpan window, int maxPoints)
    {
        if (Remote != null) return Remote.Quality(target, window, maxPoints);
        var from = DateTimeOffset.Now.Add(-window).ToUnixTimeSeconds();
        var step = Math.Max(1, (long)window.TotalSeconds / Math.Max(1, maxPoints));
        var list = new List<QualitySample>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT (t / {step}) * {step}, AVG(rtt), AVG(jitter), AVG(loss) FROM quality WHERE target = $g AND t >= $f GROUP BY t / {step} ORDER BY 1;";
            cmd.Parameters.AddWithValue("$g", target);
            cmd.Parameters.AddWithValue("$f", from);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(new QualitySample(r.GetInt64(0), D(r, 1), D(r, 2), r.IsDBNull(3) ? 0 : r.GetDouble(3)));
        }
        return list;
    }

    public void RenameHost(string oldHost, string newHost)
    {
        if (Remote != null) return;
        Exec("UPDATE samples SET host = $n || substr(host, length($o) + 1) WHERE substr(host, 1, length($p)) = $p; UPDATE agg SET host = $n || substr(host, length($o) + 1) WHERE substr(host, 1, length($p)) = $p;",
            ("$n", newHost), ("$o", oldHost), ("$p", oldHost + ClientSep));
        Exec("UPDATE OR IGNORE usage SET host = $n WHERE host = $o;", ("$n", newHost), ("$o", oldHost));
        Exec("UPDATE samples SET host = $n WHERE host = $o; UPDATE agg SET host = $n WHERE host = $o; UPDATE events SET host = $n WHERE host = $o; UPDATE OR IGNORE sightings SET seen_by = $n WHERE seen_by = $o;", ("$n", newHost), ("$o", oldHost));
    }

    // ── Import of the JSON metric files used up to 3.5 ─────────

    private sealed class LegacyHistory
    {
        public List<MetricSample> Raw { get; set; } = new();
        public List<MetricSample> Agg { get; set; } = new();
    }

    private void ImportLegacy(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var files = Directory.GetFiles(dir, "*.json");
        if (files.Length == 0) return;
        foreach (var file in files)
        {
            LegacyHistory? h;
            try { h = JsonSerializer.Deserialize<LegacyHistory>(File.ReadAllText(file)); }
            catch (JsonException) { continue; }
            if (h == null) continue;
            var host = Path.GetFileNameWithoutExtension(file);
            lock (_gate)
            {
                using var tx = _db.BeginTransaction();
                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT OR IGNORE INTO samples(host, t, cpu, mem, temp, poe, wan_in, wan_out, up) VALUES ($h, $t, $c, $m, $te, $p, $i, $o, 1);";
                foreach (var s in h.Raw.Concat(h.Agg))
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$h", host); cmd.Parameters.AddWithValue("$t", s.T);
                    cmd.Parameters.AddWithValue("$c", (object?)s.Cpu ?? DBNull.Value); cmd.Parameters.AddWithValue("$m", (object?)s.Mem ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$te", (object?)s.Temp ?? DBNull.Value); cmd.Parameters.AddWithValue("$p", (object?)s.Poe ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$i", (object?)s.WanIn ?? DBNull.Value); cmd.Parameters.AddWithValue("$o", (object?)s.WanOut ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        Compact();
        try
        {
            var target = dir + ".imported";
            if (!Directory.Exists(target)) Directory.Move(dir, target);
        }
        catch (IOException) { /* folder in use — import is idempotent (INSERT OR IGNORE) */ }
    }

    public void Dispose()
    {
        lock (_gate) _db.Dispose();
    }
}
