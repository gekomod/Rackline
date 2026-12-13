using System.Text;
using MimeKit;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>A ticket message: subject and body, plus the Message-ID that threads the closing message to the opening one.</summary>
public sealed record TicketMail(string To, string Subject, string Body, string MessageId, string? InReplyTo);

/// <summary>
/// 3.21: a ticket in the helpdesk / PSA for each problem that lasts (Ustawienia → Powiadomienia → Zgłoszenia).
/// The ticket is an e-mail to the helpdesk's intake address (any helpdesk turns those into tickets: HaloPSA, Freshdesk,
/// Zendesk, Jira Service Management, osTicket, Autotask / ConnectWise e-mail processing…) and / or a JSON webhook. When
/// the alert is resolved the closing message goes out as a reply (In-Reply-To / References), so the helpdesk adds it to
/// the same ticket. Unlike the chat channels, quiet hours and pauses do not apply: the helpdesk keeps its own hours.
/// </summary>
public sealed class TicketService
{
    /// <summary>A failed send is tried again after this long.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(10);

    private readonly LocalStore _store;
    private readonly IUiContext _ui;
    private readonly Notifier _notifier;
    private readonly IUiTimer _timer;
    private readonly HashSet<string> _inFlight = new();
    private readonly Dictionary<string, DateTime> _failedAt = new();

    /// <summary>Delivery, replaceable in tests: (mail or null, webhook json or null).</summary>
    public Func<TicketMail?, string?, Task>? Send { get; set; }

    public TicketService(LocalStore store, IUiContext ui, Notifier notifier)
    {
        _store = store;
        _ui = ui;
        _notifier = notifier;
        _timer = ui.CreateTimer(TimeSpan.FromMinutes(1), () => TickAsync());
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private TicketSettings S => _store.Db.Settings.Tickets;

    private static int Rank(StatusKind k) => k switch { StatusKind.Down => 3, StatusKind.Warn => 2, StatusKind.Info => 1, _ => 0 };

    /// <summary>Alerts that should get a ticket now (UI thread).</summary>
    public static List<Alert> ToOpen(AppDatabase db, DateTime now)
    {
        var s = db.Settings.Tickets;
        if (!s.Enabled) return new();
        var min = s.MinSeverity == "Warn" ? 2 : 3;
        return db.Alerts.Where(a => !a.IsResolved && !a.Muted && a.TicketOpened == null && a.Raised is { } r
                && Rank(a.Severity) >= min && now - r >= TimeSpan.FromMinutes(Math.Max(0, s.DelayMinutes)))
            .ToList();
    }

    /// <summary>Resolved alerts whose ticket still waits for its closing message (UI thread).</summary>
    public static List<Alert> ToClose(AppDatabase db) =>
        db.Settings.Tickets is { Enabled: true, CloseOnResolve: true }
            ? db.Alerts.Where(a => a.IsResolved && a.TicketOpened != null && a.TicketClosed == null).ToList()
            : new();

    /// <summary>The helpdesk address for the alert's client.</summary>
    public static string Recipient(AppDatabase db, Alert a) =>
        db.Clients.FirstOrDefault(c => c.Name == a.Client)?.TicketEmail is { Length: > 0 } own ? own : db.Settings.Tickets.Email;

    public static string MessageId(Alert a) => $"rackline-{a.Id}@rackline.ticket";

    private static string Label(Alert a, StatusKind severity) => severity switch
    {
        StatusKind.Down => L.T("AWARIA"), StatusKind.Warn => L.T("Ostrzeżenie"), _ => L.T("Informacja"),
    };

    private static string Subject(Alert a, StatusKind severity) =>
        $"[Rackline {a.Id[..Math.Min(8, a.Id.Length)]}] {Label(a, severity)}: {a.Host} — {a.Message}{(a.Client.Length > 0 ? " · " + a.Client : "")}";

    /// <summary>The opening message of a ticket.</summary>
    public static TicketMail Opening(AppDatabase db, Alert a)
    {
        var d = db.Devices.FirstOrDefault(x => x.Host == a.Host);
        var sb = new StringBuilder();
        sb.AppendLine(L.T($"Problem: {a.Message}"));
        sb.AppendLine(L.T($"Ważność: {Label(a, a.Severity)}"));
        if (a.Client.Length > 0) sb.AppendLine(L.T($"Klient: {a.Client}"));
        sb.AppendLine(L.T($"Urządzenie: {a.Host}{(d is { Ip.Length: > 0 } ? $" ({d.Ip})" : "")}"));
        if (d is { Model.Length: > 0 }) sb.AppendLine(L.T($"Model: {d.Model}"));
        if (a.Location is { Length: > 0 } loc && loc != a.Client) sb.AppendLine(L.T($"Lokalizacja: {loc}"));
        if (a.Raised is { } r) sb.AppendLine(L.T($"Od: {r:dd.MM.yyyy HH:mm}"));
        if (a.Timeline.FirstOrDefault()?.Message is { Length: > 0 } detail && detail != a.Message) sb.AppendLine(L.T($"Szczegóły: {detail}"));
        sb.AppendLine();
        sb.AppendLine(L.T($"Identyfikator alertu: {a.Id}"));
        sb.AppendLine(L.T("Po rozwiązaniu problemu Rackline wyśle odpowiedź w tym samym wątku."));
        sb.Append("— Rackline · ").Append(Environment.MachineName);
        return new TicketMail(Recipient(db, a), Subject(a, a.Severity), sb.ToString(), MessageId(a), null);
    }

    /// <summary>The closing message: a reply to the opening one.</summary>
    public static TicketMail Closing(AppDatabase db, Alert a, StatusKind wasSeverity)
    {
        var resolvedAt = DateTime.Now;
        var sb = new StringBuilder();
        sb.AppendLine(L.T($"Rozwiązano: {a.Message}"));
        sb.AppendLine(L.T($"Urządzenie: {a.Host}"));
        if (a.Raised is { } r)
        {
            sb.AppendLine(L.T($"Od: {r:dd.MM.yyyy HH:mm} · do: {resolvedAt:dd.MM.yyyy HH:mm}"));
            sb.AppendLine(L.T($"Czas trwania: {Format.Minutes((resolvedAt - r).TotalMinutes)}"));
        }
        if (a.Timeline.LastOrDefault(t => t.Kind == StatusKind.Ok)?.Message is { Length: > 0 } last) sb.AppendLine(L.T($"Szczegóły: {last}"));
        sb.AppendLine();
        sb.AppendLine(L.T($"Identyfikator alertu: {a.Id}"));
        sb.Append("— Rackline · ").Append(Environment.MachineName);
        return new TicketMail(Recipient(db, a), "Re: " + Subject(a, wasSeverity), sb.ToString(), $"rackline-{a.Id}-closed@rackline.ticket", MessageId(a));
    }

    /// <summary>The webhook body for a ticket event (Rackline JSON, event ticket_open / ticket_close).</summary>
    public static string Webhook(AppDatabase db, Alert a, bool open, StatusKind severity)
    {
        var d = db.Devices.FirstOrDefault(x => x.Host == a.Host) ?? new Device { Host = a.Host, Client = a.Client };
        var detail = (open ? a.Timeline.FirstOrDefault() : a.Timeline.LastOrDefault(t => t.Kind == StatusKind.Ok))?.Message ?? "";
        var e = NotifyEvent.From(a, d, detail, !open, severity, DateTime.Now) with { Event = open ? "ticket_open" : "ticket_close" };
        return NotifyFormats.Render(NotifyFormats.RacklineTemplate, e);
    }

    /// <summary>Opens and closes what is due. Runs on the UI thread (timer); the sending happens in the background.</summary>
    public async Task TickAsync(DateTime? at = null)
    {
        var now = at ?? DateTime.Now;
        var db = _store.Db;
        var s = S;
        if (!s.Enabled) return;
        var hook = Secrets.Unprotect(s.WebhookUrlEnc);
        var jobs = new List<Task>();
        foreach (var a in ToOpen(db, now).Where(a => Ready(a, now)))
        {
            var mail = Recipient(db, a).Contains('@') ? Opening(db, a) : null;
            var json = hook.Length > 0 ? Webhook(db, a, true, a.Severity) : null;
            if (mail == null && json == null) continue;
            jobs.Add(Run(a, mail, json, open: true, now));
        }
        foreach (var a in ToClose(db).Where(a => Ready(a, now)))
        {
            var was = WasSeverity(a);
            var mail = Recipient(db, a).Contains('@') ? Closing(db, a, was) : null;
            var json = hook.Length > 0 ? Webhook(db, a, false, was) : null;
            if (mail == null && json == null) { a.TicketClosed = now; continue; }
            jobs.Add(Run(a, mail, json, open: false, now));
        }
        await Task.WhenAll(jobs);
    }

    /// <summary>The severity a resolved alert had (its last Down / Warn step).</summary>
    public static StatusKind WasSeverity(Alert a) =>
        a.Timeline.LastOrDefault(t => t.Kind is StatusKind.Down or StatusKind.Warn)?.Kind ?? StatusKind.Down;

    private bool Ready(Alert a, DateTime now) =>
        !_inFlight.Contains(a.Id) && (!_failedAt.TryGetValue(a.Id, out var failed) || now - failed >= Retry);

    private async Task Run(Alert a, TicketMail? mail, string? json, bool open, DateTime now)
    {
        _inFlight.Add(a.Id);
        string? error = null;
        try { await Task.Run(() => (Send ?? DeliverAsync)(mail, json)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex.Message; }
        await _ui.InvokeAsync(() =>
        {
            _inFlight.Remove(a.Id);
            var subject = mail?.Subject ?? $"{a.Host} — {a.Message}";
            if (error == null)
            {
                _failedAt.Remove(a.Id);
                if (open) a.TicketOpened = now; else a.TicketClosed = now;
                a.TicketError = null;
                a.Timeline.Add(new TimelineEntry { Time = Alerts.Now, Message = open ? L.T("Wysłano zgłoszenie do helpdesku") : L.T("Wysłano zamknięcie zgłoszenia"), Kind = StatusKind.Info });
                _notifier.AddLog(L.T("Zgłoszenia"), true, subject);
            }
            else
            {
                _failedAt[a.Id] = now;
                a.TicketError = error;
                _notifier.AddLog(L.T("Zgłoszenia"), false, $"{subject} — {error}");
            }
            _store.Save();
        });
    }

    private async Task DeliverAsync(TicketMail? mail, string? json)
    {
        if (json != null) await Notifier.PostAsync(L.T("Zgłoszenia"), Secrets.Unprotect(S.WebhookUrlEnc), json);
        if (mail != null)
            await _notifier.SendMailAsync(mail.To, mail.Subject, mail.Body, null, m =>
            {
                m.MessageId = mail.MessageId;
                if (mail.InReplyTo is { } parent)
                {
                    m.InReplyTo = parent;
                    m.References.Add(parent);
                }
            });
    }

    /// <summary>Sends a test ticket (opening and closing) right away; returns null or the error.</summary>
    public async Task<string?> TestAsync()
    {
        var db = _store.Db;
        var s = S;
        var probe = new Alert
        {
            Id = Guid.NewGuid().ToString("N"), Host = "rackline-test", Client = "", Severity = StatusKind.Down, Raised = DateTime.Now.AddMinutes(-1),
            Message = L.T("Test zgłoszeń Rackline — można zamknąć"),
        };
        probe.Timeline.Add(new TimelineEntry { Time = Alerts.Now, Message = L.T("Wiadomość testowa z Ustawienia → Powiadomienia → Zgłoszenia."), Kind = StatusKind.Down });
        var hook = Secrets.Unprotect(s.WebhookUrlEnc);
        var mail = s.Email.Contains('@') ? Opening(db, probe) with { To = s.Email } : null;
        var json = hook.Length > 0 ? Webhook(db, probe, true, StatusKind.Down) : null;
        if (mail == null && json == null) return L.T("Podaj adres helpdesku albo webhook.");
        try
        {
            await (Send ?? DeliverAsync)(mail, json);
            _notifier.AddLog(L.T("Zgłoszenia"), true, mail?.Subject ?? probe.Message);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _notifier.AddLog(L.T("Zgłoszenia"), false, ex.Message);
            return ex.Message;
        }
    }
}
