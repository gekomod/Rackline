using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>A plain SMTP server on 127.0.0.1 that keeps every message it receives (no TLS, no login).</summary>
public sealed class SmtpSink : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public int Port { get; }
    public List<string> Messages { get; } = new();
    public SemaphoreSlim Received { get; } = new(0);

    public SmtpSink()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Serve(c));
            }
        });
    }

    private async Task Serve(TcpClient c)
    {
        using var _ = c;
        var stream = c.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 sink ESMTP");
        while (await reader.ReadLineAsync() is { } line)
        {
            var cmd = line.Split(' ')[0].ToUpperInvariant();
            if (cmd is "EHLO" or "HELO") { await writer.WriteLineAsync("250-sink"); await writer.WriteLineAsync("250 8BITMIME"); }
            else if (cmd == "DATA")
            {
                await writer.WriteLineAsync("354 go on");
                var sb = new StringBuilder();
                while (await reader.ReadLineAsync() is { } l && l != ".") sb.AppendLine(l.StartsWith("..") ? l[1..] : l);
                lock (Messages) Messages.Add(sb.ToString());
                await writer.WriteLineAsync("250 queued");
                Received.Release();
            }
            else if (cmd == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
            else await writer.WriteLineAsync("250 ok");
        }
    }

    public void Dispose() => _listener.Stop();
}

public class TicketTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-tickets-").FullName;
    private readonly LocalStore _store;
    private readonly ManualUi _ui = new();
    private readonly Notifier _notifier;
    private readonly TicketService _tickets;
    private readonly List<(TicketMail? Mail, string? Json)> _sent = new();
    private readonly Device _dev = new() { Host = "fw-hotel", Ip = "10.5.0.1", Client = "Hotel", Model = "FortiGate 60F" };

    public TicketTests()
    {
        _store = new LocalStore(_dir);
        _store.Load();
        _store.Db.Devices.Add(_dev);
        _store.Db.Clients.Add(new Client { Name = "Hotel" });
        _store.Db.Clients.Add(new Client { Name = "Biuro", TicketEmail = "biuro@helpdesk.example" });
        var t = _store.Db.Settings.Tickets;
        t.Enabled = true; t.Email = "support@helpdesk.example"; t.DelayMinutes = 5;
        _notifier = new Notifier(_store, _ui);
        _tickets = new TicketService(_store, _ui, _notifier) { Send = (m, j) => { _sent.Add((m, j)); return Task.CompletedTask; } };
    }

    public void Dispose()
    {
        _notifier.Detach();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private Alert Raise(StatusKind severity = StatusKind.Down, Device? d = null)
    {
        Alerts.Raise(_store.Db, d ?? _dev, severity, "Brak odpowiedzi", "Urządzenie nie odpowiada", "ping bez odpowiedzi");
        return _store.Db.Alerts.First(a => a.Host == (d ?? _dev).Host && !a.IsResolved);
    }

    [Fact]
    public async Task Opens_only_after_the_delay_and_only_once()
    {
        var a = Raise();
        await _tickets.TickAsync(a.Raised!.Value.AddMinutes(2));
        Assert.Empty(_sent);
        await _tickets.TickAsync(a.Raised.Value.AddMinutes(6));
        var mail = Assert.Single(_sent).Mail!;
        Assert.Equal("support@helpdesk.example", mail.To);
        Assert.StartsWith($"[Rackline {a.Id[..8]}] AWARIA: fw-hotel — Urządzenie nie odpowiada · Hotel", mail.Subject);
        Assert.Contains("10.5.0.1", mail.Body);
        Assert.Contains("FortiGate 60F", mail.Body);
        Assert.Contains(a.Id, mail.Body);
        Assert.NotNull(a.TicketOpened);
        await _tickets.TickAsync(a.Raised.Value.AddMinutes(9));
        Assert.Single(_sent);
    }

    [Fact]
    public async Task Resolution_sends_a_reply_in_the_same_thread()
    {
        var a = Raise();
        await _tickets.TickAsync(a.Raised!.Value.AddMinutes(6));
        Alerts.Resolve(_store.Db, _dev, "Brak odpowiedzi", "Odpowiada ponownie");
        await _tickets.TickAsync(a.Raised.Value.AddMinutes(8));
        Assert.Equal(2, _sent.Count);
        var open = _sent[0].Mail!;
        var close = _sent[1].Mail!;
        Assert.Equal("Re: " + open.Subject, close.Subject);
        Assert.Equal(open.MessageId, close.InReplyTo);
        Assert.Contains("Odpowiada ponownie", close.Body);
        Assert.NotNull(a.TicketClosed);
        await _tickets.TickAsync(a.Raised.Value.AddMinutes(12));
        Assert.Equal(2, _sent.Count);
    }

    [Fact]
    public async Task Short_problems_never_open_a_ticket()
    {
        var a = Raise();
        Alerts.Resolve(_store.Db, _dev, "Brak odpowiedzi", "Odpowiada ponownie");
        await _tickets.TickAsync(a.Raised!.Value.AddMinutes(30));
        Assert.Empty(_sent);
    }

    [Fact]
    public async Task Severity_old_alerts_and_muted_alerts_are_skipped()
    {
        var warn = Raise(StatusKind.Warn);
        var old = new Alert { Host = "x", Severity = StatusKind.Down, Message = "sprzed 3.21" };   // no Raised
        _store.Db.Alerts.Add(old);
        await _tickets.TickAsync(DateTime.Now.AddHours(1));
        Assert.Empty(_sent);

        _store.Db.Settings.Tickets.MinSeverity = "Warn";
        warn.Muted = true;
        await _tickets.TickAsync(DateTime.Now.AddHours(1));
        Assert.Empty(_sent);
        warn.Muted = false;
        await _tickets.TickAsync(DateTime.Now.AddHours(1));
        Assert.Single(_sent);
        Assert.Contains("Ostrzeżenie", _sent[0].Mail!.Subject);
    }

    [Fact]
    public async Task Client_address_and_webhook()
    {
        _store.Db.Settings.Tickets.WebhookUrlEnc = Secrets.Protect("https://example.invalid/tickets");
        var office = new Device { Host = "nas-biuro", Ip = "10.9.0.3", Client = "Biuro" };
        _store.Db.Devices.Add(office);
        var a = Raise(d: office);
        await _tickets.TickAsync(a.Raised!.Value.AddMinutes(10));
        var (mail, json) = Assert.Single(_sent);
        Assert.Equal("biuro@helpdesk.example", mail!.To);
        using var doc = JsonDocument.Parse(json!);
        Assert.Equal("ticket_open", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal("nas-biuro", doc.RootElement.GetProperty("host").GetString());
        Assert.Equal(a.Id, doc.RootElement.GetProperty("alert_id").GetString());
    }

    [Fact]
    public async Task Failure_is_recorded_and_retried_later()
    {
        var a = Raise();
        var fail = true;
        _tickets.Send = (m, j) => { if (fail) throw new InvalidOperationException("SMTP 550"); _sent.Add((m, j)); return Task.CompletedTask; };
        var t0 = a.Raised!.Value.AddMinutes(6);
        await _tickets.TickAsync(t0);
        Assert.Null(a.TicketOpened);
        Assert.Equal("SMTP 550", a.TicketError);
        Assert.False(_notifier.Log[0].Ok);
        fail = false;
        await _tickets.TickAsync(t0.AddMinutes(3));
        Assert.Empty(_sent);                                   // waits for the retry interval
        await _tickets.TickAsync(t0.AddMinutes(11));
        Assert.Single(_sent);
        Assert.Null(a.TicketError);
        Assert.NotNull(a.TicketOpened);
    }

    [Fact]
    public async Task Real_mail_carries_the_thread_headers()
    {
        using var smtp = new SmtpSink();
        var n = _store.Db.Settings.Notify;
        n.SmtpHost = "127.0.0.1"; n.SmtpPort = smtp.Port; n.SmtpSecurity = "Brak"; n.EmailFrom = "rackline@firma.example";
        _tickets.Send = null;   // the real delivery through Notifier.SendMailAsync
        var a = Raise();
        await _tickets.TickAsync(a.Raised!.Value.AddMinutes(6));
        Alerts.Resolve(_store.Db, _dev, "Brak odpowiedzi", "Odpowiada ponownie");
        await _tickets.TickAsync(a.Raised.Value.AddMinutes(7));
        Assert.True(await smtp.Received.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await smtp.Received.WaitAsync(TimeSpan.FromSeconds(10)));
        var id = TicketService.MessageId(a);
        Assert.Contains($"Message-Id: <{id}>", smtp.Messages[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"In-Reply-To: <{id}>", smtp.Messages[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"References: <{id}>", smtp.Messages[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("To: support@helpdesk.example", smtp.Messages[0]);
    }
}
