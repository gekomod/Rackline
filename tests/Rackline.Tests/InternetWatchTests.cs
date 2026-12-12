using System.Text.Json;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.20: data usage per router client, devices new to the network, Internet link quality.</summary>
public class InternetWatchTests : IDisposable
{
    private readonly string _dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rackline-inet-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { System.IO.Directory.Delete(_dir, true); } catch (System.IO.IOException) { }
    }

    private static NetClient C(string mac, long down, long up, string name = "") => new() { Mac = mac, Name = name, DownBytes = down, UpBytes = up };

    [Fact]
    public void Status_dev_totals_are_added_to_the_clients_by_mac()
    {
        // A real misystem/status of a BE6500 (dev[] carries byte totals; devicelist only speeds).
        using var doc = JsonDocument.Parse("""
            {"dev":[{"mac":"4A:22:58:F6:A2:B0","upload":"170802453464","download":"136966369890","online":"901612"}],"wan":{"download":"1"},"code":0}
            """);
        var clients = new List<NetClient> { C("4a:22:58:f6:a2:b0", 0, 0), C("aa:bb:cc:00:00:09", 0, 0) };
        XiaomiRouter.AddTotals(clients, doc.RootElement);
        Assert.Equal(136966369890, clients[0].DownBytes);
        Assert.Equal(170802453464, clients[0].UpBytes);
        Assert.Equal(0, clients[1].DownBytes);
    }

    [Fact]
    public void Usage_is_the_growth_of_the_counters_and_a_reset_counts_from_zero()
    {
        var before = new[] { C("aa:bb:cc:00:00:01", 1_000_000, 50_000), C("aa:bb:cc:00:00:02", 9_000_000, 9_000), C("aa:bb:cc:00:00:03", 5, 5) };
        var now = new[] { C("aa:bb:cc:00:00:01", 3_000_000, 60_000), C("aa:bb:cc:00:00:02", 400_000, 1_000), C("aa:bb:cc:00:00:03", 5, 5), C("aa:bb:cc:00:00:04", 7_000, 7) };
        var d = ClientWatch.UsageDeltas(before, now, 60).ToDictionary(x => x.Client.Mac, x => (x.Down, x.Up));
        Assert.Equal((2_000_000L, 10_000L), d["aa:bb:cc:00:00:01"]);
        Assert.Equal((400_000L, 1_000L), d["aa:bb:cc:00:00:02"]);      // reconnected: the counter started again
        Assert.False(d.ContainsKey("aa:bb:cc:00:00:03"));               // nothing moved
        Assert.False(d.ContainsKey("aa:bb:cc:00:00:04"));               // first reading of a client: no base
        Assert.Empty(ClientWatch.UsageDeltas(null, now, 60));            // first reading after start
    }

    [Fact]
    public void A_client_without_counters_is_estimated_from_its_speeds()
    {
        NetClient S(double down, double up) => new() { Mac = "aa:bb:cc:00:00:07", DownBps = down, UpBps = up };
        var d = ClientWatch.UsageDeltas(new[] { S(8e6, 0) }, new[] { S(24e6, 8e6) }, 60);
        Assert.Equal((120_000_000L, 30_000_000L), (d[0].Down, d[0].Up));     // (1 + 3) / 2 MB/s × 60 s; (0 + 1) / 2 × 60
        Assert.Empty(ClientWatch.UsageDeltas(new[] { S(8e6, 0) }, new[] { S(8e6, 0) }, 3600));   // too long a gap to guess
    }

    [Fact]
    public void An_impossible_jump_of_a_counter_is_ignored()
    {
        var d = ClientWatch.UsageDeltas(new[] { C("aa:bb:cc:00:00:01", 0, 0) }, new[] { C("aa:bb:cc:00:00:01", 5_000_000_000_000, 0) }, 60);
        Assert.Empty(d);
    }

    [Fact]
    public void A_new_device_is_one_not_on_the_last_reading_and_never_seen_before()
    {
        var before = new[] { C("aa:bb:cc:00:00:01", 0, 0) };
        var now = new[] { C("aa:bb:cc:00:00:01", 0, 0), C("aa:bb:cc:00:00:02", 0, 0), C("aa:bb:cc:00:00:03", 0, 0) };
        var fresh = ClientWatch.NewClients(before, now, mac => mac == "aa:bb:cc:00:00:03");
        Assert.Equal(new[] { "aa:bb:cc:00:00:02" }, fresh.Select(c => c.Mac));
        Assert.Empty(ClientWatch.NewClients(null, now, _ => false));   // no alerts for everything on the first reading
    }

    [Fact]
    public void Alerts_for_a_new_device_and_monthly_usage_are_raised_once()
    {
        var db = new AppDatabase();
        db.Settings.UsageAlertGb = 10;
        var router = new Device { Host = "192.168.31.1", Client = "Dom" };
        var tv = C("04:cb:01:70:f6:82", 0, 0, "Telewizor");
        ClientWatch.Alert(db, router, new[] { tv }, new[] { (tv, 12_000_000_000L) });
        ClientWatch.Alert(db, router, new[] { tv }, new[] { (tv, 13_000_000_000L) });
        Assert.Equal(2, db.Alerts.Count);
        Assert.Contains(db.Alerts, a => a.Key == ClientWatch.NewDeviceKey(tv.Mac) && a.Message.Contains("Telewizor"));
        var usage = db.Alerts.Single(a => a.Key == ClientWatch.UsageKey(tv.Mac, DateTime.Today));
        // Closed by the user: not raised again this month.
        usage.State = "Rozwiązany"; usage.Severity = StatusKind.Ok;
        ClientWatch.Alert(db, router, Array.Empty<NetClient>(), new[] { (tv, 14_000_000_000L) });
        Assert.Equal(2, db.Alerts.Count);

        db.Settings.AlertNewDevices = false;
        ClientWatch.Alert(db, router, new[] { C("aa:bb:cc:00:00:05", 0, 0) }, Array.Empty<(NetClient, long)>());
        Assert.Equal(2, db.Alerts.Count);
    }

    [Fact]
    public void Usage_is_summed_per_client_and_period_in_the_history()
    {
        using var h = new HistoryStore(_dir);
        var today = DateTime.Today;
        h.AddUsage("r1", "AA:BB:CC:00:00:01", "TV", today, 1000, 10);
        h.AddUsage("r1", "aa:bb:cc:00:00:01", null, today, 500, 5);
        h.AddUsage("r1", "aa:bb:cc:00:00:01", null, today.AddDays(-40), 9999, 0);
        h.AddUsage("r1", "aa:bb:cc:00:00:02", "Laptop", today, 5000, 0);
        h.AddUsage("r2", "aa:bb:cc:00:00:01", "TV", today, 7, 7);
        var rows = h.Usage("r1", today.AddDays(-6), today);
        Assert.Equal(new[] { "aa:bb:cc:00:00:02", "aa:bb:cc:00:00:01" }, rows.Select(r => r.Mac));
        Assert.Equal((1500L, 15L, "TV"), (rows[1].Down, rows[1].Up, rows[1].Name));
        h.RenameHost("r1", "r9");
        Assert.Equal(2, h.Usage("r9", today, today).Count);
        h.Delete("r9");
        Assert.Empty(h.Usage("r9", today.AddDays(-60), today));
    }

    [Fact]
    public void Ping_answers_give_response_time_jitter_and_loss()
    {
        var (rtt, jitter, loss) = LinkQuality.Summarize(new double[] { 10, 14, 12, 12 }, 5);
        Assert.Equal(12, rtt);
        Assert.Equal(2, jitter);           // |14-10|, |12-14|, |12-12| → 6 / 3
        Assert.Equal(20, loss);
        Assert.Equal((null, null, 100.0), LinkQuality.Summarize(Array.Empty<double>(), 5));
    }

    [Fact]
    public void Quality_samples_are_stored_and_averaged_into_buckets()
    {
        using var h = new HistoryStore(_dir);
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        h.AddQuality("1.1.1.1", new QualitySample(now - 120, 10, 1, 0));
        h.AddQuality("1.1.1.1", new QualitySample(now - 60, 30, 3, 40));
        h.AddQuality("8.8.8.8", new QualitySample(now - 60, 99, 9, 0));
        var all = h.Quality("1.1.1.1", TimeSpan.FromMinutes(10), 100);
        Assert.Equal(2, all.Count);
        var one = h.Quality("1.1.1.1", TimeSpan.FromMinutes(10), 1);
        Assert.Single(one);
        Assert.Equal(20, one[0].Rtt);
        Assert.Equal(20, one[0].Loss);
    }

    [Fact]
    public void The_daily_speed_test_runs_once_in_its_hour_and_at_most_three_hours_late()
    {
        var s = new AppSettings { SpeedTestEnabled = true, SpeedTestHour = 3 };
        var day = new DateTime(2026, 12, 12);
        Assert.False(SpeedTest.IsDue(s, null, day.AddHours(2.9)));
        Assert.True(SpeedTest.IsDue(s, null, day.AddHours(3.1)));
        Assert.True(SpeedTest.IsDue(s, day.AddDays(-1).AddHours(3), day.AddHours(5)));
        Assert.False(SpeedTest.IsDue(s, day.AddHours(3.05), day.AddHours(3.5)));     // already ran today
        Assert.False(SpeedTest.IsDue(s, null, day.AddHours(6.5)));                  // PC was off: not in the middle of the day
        s.SpeedTestEnabled = false;
        Assert.False(SpeedTest.IsDue(s, null, day.AddHours(3.1)));
    }

    [Fact]
    public void A_result_below_the_share_of_the_contract_is_reported()
    {
        var s = new AppSettings { ContractDownMbps = 2500, ContractUpMbps = 1000, SpeedAlertPercent = 50 };
        Assert.False(SpeedTest.Below(s, new SpeedResult(0, 2000e6, 900e6, 5, "pc")).Low);
        var (low, why) = SpeedTest.Below(s, new SpeedResult(0, 900e6, 900e6, 5, "pc"));
        Assert.True(low);
        Assert.Contains("2500", why);
        Assert.DoesNotContain("1000", why);
        Assert.False(SpeedTest.Below(new AppSettings(), new SpeedResult(0, 1e6, 1e6, 5, "pc")).Low);   // no contract: no alert
    }

    [Fact]
    public void Speed_tests_are_stored_in_the_history()
    {
        using var h = new HistoryStore(_dir);
        var now = DateTimeOffset.Now.ToUnixTimeSeconds();
        h.AddSpeed(new SpeedResult(now - 100, 900e6, 400e6, 12, "PC"));
        h.AddSpeed(new SpeedResult(now - 50, null, null, null, "PC", "brak sieci"));
        var all = h.SpeedTests(TimeSpan.FromDays(1));
        Assert.Equal(2, all.Count);
        Assert.True(all[0].Ok);
        Assert.False(all[1].Ok);
        Assert.Equal("brak sieci", all[1].Error);
    }

    [Fact]
    public void Targets_are_split_and_limited()
    {
        var s = new AppSettings { LinkQualityTargets = "1.1.1.1, 8.8.8.8;1.1.1.1  9.9.9.9" };
        Assert.Equal(new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" }, LinkQuality.Targets(s));
        Assert.Empty(LinkQuality.Targets(new AppSettings { LinkQualityTargets = "" }));
    }
}
