using System.IO;
using Microsoft.Data.Sqlite;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

public class StatusPageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-status-").FullName;
    private readonly HistoryStore _history;

    public StatusPageTests() => _history = new HistoryStore(_dir);

    public void Dispose()
    {
        _history.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static AppDatabase Db(string show = "checks")
    {
        var db = new AppDatabase();
        db.Clients.Add(new Client { Name = "Hotel", StatusPage = new StatusPage { Enabled = true, Slug = "abcdefghijkmnpqr", Show = show, Hosts = new() { "router-wan" } } });
        db.Devices.Add(new Device { Host = "www-hotel", Ip = "203.0.113.10", Client = "Hotel", Access = "check" });
        db.Devices.Add(new Device { Host = "poczta <b>", Ip = "203.0.113.11", Client = "Hotel", Access = "check", Status = StatusKind.Down });
        db.Devices.Add(new Device { Host = "router-wan", Ip = "10.0.0.1", Client = "Hotel", Model = "RB5009" });
        db.Devices.Add(new Device { Host = "obcy", Ip = "10.9.9.9", Client = "Inny", Access = "check" });
        return db;
    }

    [Fact]
    public void Finds_only_enabled_pages_by_their_slug()
    {
        var db = Db();
        Assert.Equal("Hotel", StatusPages.Find(db, "abcdefghijkmnpqr")?.Name);
        Assert.Null(StatusPages.Find(db, "abcdefghijkmnpqX"));
        Assert.Null(StatusPages.Find(db, ""));
        db.Clients[0].StatusPage!.Enabled = false;
        Assert.Null(StatusPages.Find(db, "abcdefghijkmnpqr"));
    }

    [Fact]
    public void Shows_the_chosen_devices_of_its_client_only()
    {
        var db = Db();
        var c = db.Clients[0];
        Assert.Equal(new[] { "poczta <b>", "www-hotel" }, StatusPages.Devices(db, c).Select(d => d.Host));
        c.StatusPage!.Show = "all";
        Assert.Equal(3, StatusPages.Devices(db, c).Count);
        c.StatusPage.Show = "list";
        Assert.Equal("router-wan", Assert.Single(StatusPages.Devices(db, c)).Host);
    }

    [Fact]
    public void Daily_availability_and_page_without_internal_details()
    {
        var db = Db();
        var now = DateTime.Now;
        // Yesterday: 3 of 4 readings answered; today: all.
        var y = new DateTimeOffset(now.Date.AddDays(-1).AddHours(10)).ToUnixTimeSeconds();
        for (var i = 0; i < 4; i++) _history.Add("www-hotel", new MetricSample(y + i * 60, null, null, null, null, null, null, i != 2));
        _history.Add("www-hotel", new MetricSample(new DateTimeOffset(now.AddMinutes(-1)).ToUnixTimeSeconds(), null, null, null, null, null, null, true));

        var days = _history.DailyAvailability("www-hotel", now.Date.AddDays(-1), 2);
        Assert.Equal(75, days[0].Percent);
        Assert.Equal(100, days[1].Percent);

        var data = StatusPages.Build(db, _history, db.Clients[0], now);
        Assert.Equal(StatusPages.Outage, data.Overall);
        var www = data.Items.Single(i => i.Name == "www-hotel");
        Assert.Equal(StatusPages.Days, www.Days.Count);
        Assert.Equal(80, www.Uptime);
        Assert.Null(www.Days[0]);

        var html = StatusPages.Html(data);
        Assert.Contains("poczta &lt;b&gt;", html);
        Assert.DoesNotContain("poczta <b>", html);
        Assert.DoesNotContain("203.0.113", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<title>Hotel", html);
    }

    [Fact]
    public void Slugs_are_long_and_random()
    {
        var a = StatusPage.NewSlug();
        Assert.Equal(16, a.Length);
        Assert.NotEqual(a, StatusPage.NewSlug());
        Assert.All(a, ch => Assert.Contains(ch, "abcdefghijkmnpqrstuvwxyz23456789"));
    }
}
