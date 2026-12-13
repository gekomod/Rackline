using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>Runs everything at once on the calling thread; timers tick only when the test says so.</summary>
public sealed class ManualUi : IUiContext
{
    public sealed class Timer(Func<Task> tick) : IUiTimer
    {
        public bool IsEnabled { get; private set; }
        public void Start() => IsEnabled = true;
        public void Stop() => IsEnabled = false;
        public Task TickAsync() => tick();
    }

    public List<Timer> Timers { get; } = new();
    public Task<T> InvokeAsync<T>(Func<T> work) => Task.FromResult(work());
    public Task InvokeAsync(Action work) { work(); return Task.CompletedTask; }
    public void Invoke(Action work) => work();
    public void Post(Action work) => work();
    public IUiTimer CreateTimer(TimeSpan interval, Func<Task> tick) { var t = new Timer(tick); Timers.Add(t); return t; }
}

/// <summary>A local HTTP endpoint that records what was posted to it.</summary>
public sealed class Catcher : IDisposable
{
    private readonly HttpListener _listener = new();
    public string Url { get; }
    public List<(string Body, string? Auth, string? ContentType)> Posts { get; } = new();
    public SemaphoreSlim Received { get; } = new(0);
    public int Status { get; set; } = 200;

    public Catcher()
    {
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}/hook/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (Posts) Posts.Add((body, ctx.Request.Headers["Authorization"], ctx.Request.ContentType));
                ctx.Response.StatusCode = Status;
                ctx.Response.Close();
                Received.Release();
            }
        });
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task WaitAsync(int count)
    {
        for (var i = 0; i < count; i++)
            Assert.True(await Received.WaitAsync(TimeSpan.FromSeconds(10)), $"only {i} of {count} requests arrived");
    }

    public void Dispose() => _listener.Close();
}

public class NotifyChannelsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-notify-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void Webhook_template_escapes_values_and_gives_valid_json()
    {
        var e = NotifyFormats.Sample with { Detail = "linia 1\nlinia \"2\" \\ koniec" };
        var json = NotifyFormats.Render(NotifyFormats.RacklineTemplate, e);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("alert", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal("critical", doc.RootElement.GetProperty("severity").GetString());
        Assert.Equal("Hotel \"Bałtyk\"", doc.RootElement.GetProperty("client").GetString());
        Assert.Equal("linia 1\nlinia \"2\" \\ koniec", doc.RootElement.GetProperty("detail").GetString());
        Assert.True(DateTimeOffset.TryParse(doc.RootElement.GetProperty("time").GetString(), out _));

        using var text = JsonDocument.Parse(NotifyFormats.Render(NotifyFormats.TextTemplate, e));
        Assert.Contains("sw-core-01", text.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void Custom_template_is_checked_before_saving()
    {
        Assert.Null(NotifyFormats.Validate("""{"title": "{{host}}: {{message}}", "level": "{{severity}}"}"""));
        Assert.NotNull(NotifyFormats.Validate("""{"title": "{{hots}}"}"""));       // unknown field
        Assert.NotNull(NotifyFormats.Validate("""{"title": {{host}}}"""));          // value outside quotes: not JSON
        Assert.NotNull(NotifyFormats.Validate("   "));
    }

    [Fact]
    public void Slack_and_Teams_payloads()
    {
        using var slack = JsonDocument.Parse(NotifyFormats.Slack("[Rackline] AWARIA: sw <1>", "a & b\nc"));
        Assert.Equal("*[Rackline] AWARIA: sw &lt;1&gt;*\na &amp; b\nc", slack.RootElement.GetProperty("text").GetString());

        using var teams = JsonDocument.Parse(NotifyFormats.Teams("Temat", "🔴 AWARIA\nsw-01\n\n✅ Rozwiązano", StatusKind.Down));
        var att = teams.RootElement.GetProperty("attachments")[0];
        Assert.Equal("application/vnd.microsoft.card.adaptive", att.GetProperty("contentType").GetString());
        var body = att.GetProperty("content").GetProperty("body");
        Assert.Equal(4, body.GetArrayLength());                 // subject + three non-empty lines
        Assert.Equal("Attention", body[0].GetProperty("color").GetString());
        Assert.Equal("None", body[2].GetProperty("spacing").GetString());
        Assert.Equal("Medium", body[3].GetProperty("spacing").GetString());   // a new event after a blank line
    }

    [Fact]
    public void Header_line_parsing()
    {
        Assert.Equal(("Authorization", "Bearer abc"), NotifyFormats.Header("Authorization: Bearer abc"));
        Assert.Equal(("X-Key", "a:b"), NotifyFormats.Header("X-Key: a:b"));
        Assert.Null(NotifyFormats.Header(""));
        Assert.Null(NotifyFormats.Header("no colon"));
        Assert.Null(NotifyFormats.Header("Bad Name: x"));
    }

    [Fact]
    public async Task Webhook_gets_one_request_per_event_with_the_header()
    {
        using var hook = new Catcher();
        var store = new LocalStore(_dir);
        store.Load();
        var n = store.Db.Settings.Notify;
        n.WindowsEnabled = false;
        n.WebhookEnabled = true;
        n.WebhookUrlEnc = Secrets.Protect(hook.Url);
        n.WebhookHeaderEnc = Secrets.Protect("Authorization: Bearer t0ken");
        n.MinSeverity = "Warn";
        var ui = new ManualUi();
        var notifier = new Notifier(store, ui);
        try
        {
            var d = new Device { Host = "sw-07", Ip = "10.1.1.7", Client = "Hotel" };
            store.Db.Devices.Add(d);
            Alerts.Raise(store.Db, d, StatusKind.Down, "Brak odpowiedzi", "Urządzenie nie odpowiada", "ping 3×");
            Alerts.Raise(store.Db, d, StatusKind.Info, "Info", "Tylko informacja", "pominięte: poniżej progu");
            Alerts.Resolve(store.Db, d, "Brak odpowiedzi", "Odpowiada ponownie");
            await ui.Timers.Single().TickAsync();
            await hook.WaitAsync(2);

            Assert.Equal(2, hook.Posts.Count);
            Assert.All(hook.Posts, p => Assert.Equal("Bearer t0ken", p.Auth));
            Assert.All(hook.Posts, p => Assert.StartsWith("application/json", p.ContentType));
            using var first = JsonDocument.Parse(hook.Posts[0].Body);
            using var second = JsonDocument.Parse(hook.Posts[1].Body);
            Assert.Equal("alert", first.RootElement.GetProperty("event").GetString());
            Assert.Equal("resolved", second.RootElement.GetProperty("event").GetString());
            Assert.Equal("critical", second.RootElement.GetProperty("severity").GetString());   // the severity it had
            Assert.Equal(first.RootElement.GetProperty("alert_id").GetString(), second.RootElement.GetProperty("alert_id").GetString());
            Assert.Equal("10.1.1.7", first.RootElement.GetProperty("ip").GetString());
        }
        finally { notifier.Detach(); }
    }

    [Fact]
    public async Task Webhook_test_and_error_reporting()
    {
        using var hook = new Catcher { Status = 500 };
        var store = new LocalStore(_dir);
        store.Load();
        var n = store.Db.Settings.Notify;
        n.WebhookUrlEnc = Secrets.Protect(hook.Url);
        n.WebhookFormat = NotifyFormats.FormatText;
        var notifier = new Notifier(store, new ManualUi());
        try
        {
            var error = await notifier.TestAsync("Webhook");
            Assert.NotNull(error);
            Assert.Contains("HTTP 500", error);
            Assert.False(notifier.Log[0].Ok);

            hook.Status = 204;
            Assert.Null(await notifier.TestAsync("Webhook"));
            Assert.True(JsonDocument.Parse(hook.Posts[^1].Body).RootElement.TryGetProperty("text", out _));
        }
        finally { notifier.Detach(); }
    }
}
