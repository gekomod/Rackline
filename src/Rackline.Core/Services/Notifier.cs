using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Rackline.Data;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>One delivery attempt (shown in Ustawienia → Powiadomienia).</summary>
public sealed record NotificationLogEntry(DateTime Time, string Channel, bool Ok, string Text);

/// <summary>
/// Sends alerts outside the application: Windows notifications (tray), e-mail (SMTP), Telegram, Discord, Slack,
/// Microsoft Teams and a webhook with a template (3.21; one request per event, so other systems can follow each alert).
/// Alerts raised within a short window are grouped into one message; quiet hours, pause and minimum
/// severity are respected. Sending happens in the background and never blocks polling.
/// </summary>
public sealed class Notifier
{
    private sealed record Item(Alert Alert, Device Device, string Detail, bool Resolved, StatusKind Severity, DateTime Time);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly LocalStore _store;
    private readonly IUiContext _ui;
    private readonly List<Item> _pending = new();
    private readonly IUiTimer _flush;
    private readonly List<NotificationLogEntry> _log = new();

    /// <summary>Windows notification (set by the tray icon): (title, text, isError).</summary>
    public Action<string, string, bool>? ShowToast { get; set; }
    public event Action? LogChanged;
    public IReadOnlyList<NotificationLogEntry> Log { get { lock (_log) return _log.ToList(); } }

    public Notifier(LocalStore store, IUiContext ui)
    {
        _store = store;
        _ui = ui;
        _flush = ui.CreateTimer(TimeSpan.FromSeconds(20), () => { Flush(); return Task.CompletedTask; });
        _flush.Stop();
        Alerts.Changed += OnAlert;
    }

    /// <summary>Stops reacting to alerts (the hub is replaced, or Rackline Server sends the notifications).</summary>
    public void Detach() { Alerts.Changed -= OnAlert; _flush.Stop(); }

    private NotificationSettings S => _store.Db.Settings.Notify;

    private static int Rank(StatusKind k) => k switch { StatusKind.Down => 3, StatusKind.Warn => 2, StatusKind.Info => 1, _ => 0 };
    private static int Rank(string min) => min switch { "Down" => 3, "Info" => 1, _ => 2 };

    private void OnAlert(AppDatabase db, Alert alert, Device device, string detail, bool resolved)
    {
        if (!ReferenceEquals(db, _store.Db)) return;   // another company's alert (cloud)
        var severity = alert.Severity;
        if (resolved)
        {
            var parts = detail.Split('|');
            detail = parts[0];
            if (parts.Length > 1 && Enum.TryParse<StatusKind>(parts[^1], out var was)) severity = was;
            if (!S.NotifyResolved) return;
        }
        if (Rank(severity) < Rank(S.MinSeverity)) return;
        var item = new Item(alert, device, detail, resolved, severity, DateTime.Now);

        // Windows notification: immediately (unless paused / quiet).
        if (S.WindowsEnabled && Allowed(severity))
            ShowToast?.Invoke(Title(item), $"{device.Host} · {detail}", severity == StatusKind.Down && !resolved);

        lock (_pending) _pending.Add(item);
        if (!_flush.IsEnabled) _flush.Start();   // group everything raised in the next 20 s
    }

    /// <summary>Pause, quiet hours (critical alerts may pass) — applies to all channels.</summary>
    public bool Allowed(StatusKind severity, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        if (S.PausedUntil is { } p && p > t) return false;
        if (!S.QuietEnabled) return true;
        if (S.QuietAllowCritical && severity == StatusKind.Down) return true;
        return !InQuietHours(S.QuietFrom, S.QuietTo, t);
    }

    public static bool InQuietHours(string from, string to, DateTime t)
    {
        if (!TimeSpan.TryParse(from, CultureInfo.InvariantCulture, out var f) || !TimeSpan.TryParse(to, CultureInfo.InvariantCulture, out var e)) return false;
        var now = t.TimeOfDay;
        return f <= e ? now >= f && now < e : now >= f || now < e;   // window may cross midnight
    }

    private static string Title(Item i) => i.Resolved ? L.T("Rozwiązano") : i.Severity switch
    {
        StatusKind.Down => L.T("AWARIA"), StatusKind.Warn => L.T("Ostrzeżenie"), _ => L.T("Informacja"),
    };

    private void Flush()
    {
        _flush.Stop();
        List<Item> items;
        lock (_pending) { items = _pending.Where(i => Allowed(i.Severity)).ToList(); _pending.Clear(); }
        if (items.Count == 0) return;
        var s = S;
        var channels = new List<(string Name, Func<string, string, Task> Send)>();
        if (s.EmailEnabled) channels.Add(("E-mail", SendEmailAsync));
        if (s.TelegramEnabled) channels.Add(("Telegram", (subject, body) => SendTelegramAsync(subject + "\n\n" + body)));
        if (s.DiscordEnabled) channels.Add(("Discord", (subject, body) => SendDiscordAsync($"**{subject}**\n{body}")));
        if (s.SlackEnabled) channels.Add(("Slack", SendSlackAsync));
        var worst = Worst(items);
        if (s.TeamsEnabled) channels.Add(("Microsoft Teams", (subject, body) => SendTeamsAsync(subject, body, worst)));

        if (channels.Count > 0)
        {
            var (subj, text) = Compose(items);
            foreach (var (name, send) in channels)
                _ = Task.Run(async () =>
                {
                    try { await send(subj, text); AddLog(name, true, subj); }
                    catch (Exception ex) { AddLog(name, false, $"{subj} — {Describe(ex)}"); }
                });
        }
        // Webhook: one request per event, in order (an "alert" always reaches the other side before its "resolved").
        if (s.WebhookEnabled)
        {
            var events = items.Select(i => NotifyEvent.From(i.Alert, i.Device, i.Detail, i.Resolved, i.Severity, i.Time)).ToList();
            _ = Task.Run(async () =>
            {
                foreach (var e in events)
                    try { await SendWebhookAsync(e); AddLog("Webhook", true, e.Line); }
                    catch (Exception ex) { AddLog("Webhook", false, $"{e.Line} — {Describe(ex)}"); }
            });
        }
    }

    /// <summary>Worst open severity of a batch; Ok when the batch only resolves problems.</summary>
    private static StatusKind Worst(IReadOnlyList<Item> items) =>
        items.Where(i => !i.Resolved).Select(i => i.Severity).DefaultIfEmpty(StatusKind.Ok).MaxBy(Rank);

    private static (string Subject, string Body) Compose(IReadOnlyList<Item> items)
    {
        var worst = Worst(items);
        string subject;
        if (items.Count == 1)
        {
            var i = items[0];
            subject = $"[Rackline] {Title(i)}: {i.Device.Host} — {(i.Resolved ? i.Alert.Message + L.T(" (rozwiązano)") : i.Alert.Message)}";
        }
        else subject = L.T($"[Rackline] {items.Count} zdarzeń{(worst == StatusKind.Down ? L.T(" — AWARIA") : "")}: {string.Join(", ", items.Select(i => i.Device.Host).Distinct().Take(4))}");

        var sb = new StringBuilder();
        foreach (var i in items)
        {
            sb.AppendLine($"{(i.Resolved ? "✅" : i.Severity == StatusKind.Down ? "🔴" : i.Severity == StatusKind.Warn ? "🟠" : "🔵")} {Title(i)} · {i.Time:dd.MM HH:mm}");
            sb.AppendLine($"{i.Device.Host} ({i.Device.Ip}) · {i.Device.Client}");
            sb.AppendLine(i.Resolved ? $"{i.Alert.Message} — {i.Detail}" : $"{i.Alert.Message}{(i.Detail != i.Alert.Message ? " — " + i.Detail : "")}");
            sb.AppendLine();
        }
        sb.Append("— Rackline · ").Append(Environment.MachineName);
        return (subject, sb.ToString());
    }

    /// <summary>Adds a line to the delivery log (Ustawienia → Powiadomienia), also for tickets.</summary>
    public void AddLog(string channel, bool ok, string text)
    {
        lock (_log)
        {
            _log.Insert(0, new NotificationLogEntry(DateTime.Now, channel, ok, text));
            if (_log.Count > 100) _log.RemoveAt(_log.Count - 1);
        }
        _ui.Post(() => LogChanged?.Invoke());
    }

    private static string Describe(Exception ex) => ex switch
    {
        AuthenticationException => L.T("logowanie do serwera SMTP odrzucone — sprawdź użytkownika i hasło (dla Gmail/Microsoft 365 hasło aplikacji)"),
        SslHandshakeException => L.T("błąd SSL/TLS — sprawdź port i tryb zabezpieczeń (587 = STARTTLS, 465 = SSL)"),
        HttpRequestException h => L.T($"błąd połączenia: {h.Message}"),
        TaskCanceledException => L.T("przekroczono czas"),
        TimeoutException or System.IO.IOException => L.T("serwer nie odpowiada w czasie — sprawdź adres, port i tryb zabezpieczeń (zapora / antywirus mogą blokować SMTP)"),
        System.Net.Sockets.SocketException so => L.T($"nie można połączyć: {so.Message}"),
        _ => ex.Message,
    };

    // ── Channels ───────────────────────────────────────────────

    private Task SendEmailAsync(string subject, string body) => SendMailAsync(S.EmailTo, subject, body, null);

    /// <summary>E-mail through the SMTP server from the notification settings (also used for scheduled reports).</summary>
    public async Task SendMailAsync(string recipients, string subject, string body, string? attachment, Action<MimeMessage>? customize = null)
    {
        var s = S;
        var to = recipients.Split(',', ';', ' ').Where(x => x.Contains('@')).ToList();
        if (s.SmtpHost.Length == 0) throw new InvalidOperationException(L.T("Skonfiguruj serwer SMTP w Ustawienia → Powiadomienia."));
        if (to.Count == 0) throw new InvalidOperationException(L.T("Podaj adresatów."));
        var msg = new MimeMessage();
        var from = s.EmailFrom.Trim().Length > 0 ? s.EmailFrom.Trim() : s.SmtpUser.Trim();
        if (!from.Contains('@') || !MailboxAddress.TryParse(from, out var sender))
            throw new InvalidOperationException(L.T("Podaj adres nadawcy (pole „Od”) w Ustawienia → Powiadomienia."));
        msg.From.Add(sender);
        foreach (var t in to) msg.To.Add(MailboxAddress.Parse(t));
        msg.Subject = subject;
        if (attachment == null) msg.Body = new TextPart("plain") { Text = body };
        else
        {
            var builder = new BodyBuilder { TextBody = body };
            await builder.Attachments.AddAsync(attachment);
            msg.Body = builder.ToMessageBody();
        }
        customize?.Invoke(msg);
        using var smtp = new SmtpClient { Timeout = 20000 };
        var security = s.SmtpSecurity switch { "SSL" => SecureSocketOptions.SslOnConnect, "Brak" => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls };
        await smtp.ConnectAsync(s.SmtpHost, s.SmtpPort, security);
        if (s.SmtpUser.Length > 0) await smtp.AuthenticateAsync(s.SmtpUser, Secrets.Unprotect(s.SmtpPasswordEnc));
        await smtp.SendAsync(new MailKit.SendRequest(msg));
        await smtp.DisconnectAsync(true);
    }

    private async Task SendTelegramAsync(string text)
    {
        var token = Secrets.Unprotect(S.TelegramTokenEnc);
        if (token.Length == 0 || S.TelegramChatId.Length == 0) throw new InvalidOperationException(L.T("Uzupełnij token bota i Chat ID."));
        var payload = JsonSerializer.Serialize(new { chat_id = S.TelegramChatId, text, disable_web_page_preview = true });
        using var resp = await Http.PostAsync($"https://api.telegram.org/bot{token}/sendMessage", new StringContent(payload, Encoding.UTF8, "application/json"));
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync();
            var desc = err.Contains("\"description\"") ? JsonDocument.Parse(err).RootElement.GetProperty("description").GetString() : err;
            throw new InvalidOperationException($"Telegram HTTP {(int)resp.StatusCode}: {desc}");
        }
    }

    private async Task SendDiscordAsync(string text)
    {
        var url = Secrets.Unprotect(S.DiscordWebhookEnc);
        if (!url.StartsWith("https://")) throw new InvalidOperationException(L.T("Uzupełnij adres webhooka Discord."));
        var payload = JsonSerializer.Serialize(new { content = text.Length > 1900 ? text[..1900] + "…" : text, username = "Rackline" });
        using var resp = await Http.PostAsync(url, new StringContent(payload, Encoding.UTF8, "application/json"));
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Discord HTTP {(int)resp.StatusCode}: {await resp.Content.ReadAsStringAsync()}");
    }

    private static async Task PostJsonAsync(string what, string url, string json, (string Name, string Value)? header = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (header is { } h) req.Headers.TryAddWithoutValidation(h.Name, h.Value);
        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"{what} HTTP {(int)resp.StatusCode}: {(err.Length > 300 ? err[..300] + "…" : err)}");
        }
    }

    private async Task SendSlackAsync(string subject, string body)
    {
        var url = Secrets.Unprotect(S.SlackWebhookEnc);
        if (!url.StartsWith("https://")) throw new InvalidOperationException(L.T("Uzupełnij adres webhooka Slack."));
        await PostJsonAsync("Slack", url, NotifyFormats.Slack(subject, body));
    }

    private async Task SendTeamsAsync(string subject, string body, StatusKind worst)
    {
        var url = Secrets.Unprotect(S.TeamsWebhookEnc);
        if (!url.StartsWith("https://")) throw new InvalidOperationException(L.T("Uzupełnij adres webhooka Microsoft Teams."));
        await PostJsonAsync("Teams", url, NotifyFormats.Teams(subject, body, worst));
    }

    /// <summary>One event through the webhook, rendered with the chosen template.</summary>
    public static Task PostAsync(string what, string url, string json) => PostJsonAsync(what, url, json);

    public async Task SendWebhookAsync(NotifyEvent e)
    {
        var url = Secrets.Unprotect(S.WebhookUrlEnc);
        if (!url.StartsWith("https://") && !url.StartsWith("http://")) throw new InvalidOperationException(L.T("Uzupełnij adres webhooka."));
        var header = NotifyFormats.Header(Secrets.Unprotect(S.WebhookHeaderEnc));
        await PostJsonAsync("Webhook", url, NotifyFormats.Render(NotifyFormats.TemplateFor(S.WebhookFormat, S.WebhookTemplate), e), header);
    }

    /// <summary>Sends a test message through one channel right away (ignores quiet hours); returns null or the error.</summary>
    public async Task<string?> TestAsync(string channel)
    {
        var subject = L.T("[Rackline] Test powiadomień");
        var body = L.T($"To jest wiadomość testowa z Rackline ({Environment.MachineName}, {DateTime.Now:dd.MM.yyyy HH:mm}).\nJeśli ją widzisz, kanał „{channel}” działa.");
        try
        {
            switch (channel)
            {
                case "E-mail": await SendEmailAsync(subject, body); break;
                case "Telegram": await SendTelegramAsync(subject + "\n\n" + body); break;
                case "Discord": await SendDiscordAsync($"**{subject}**\n{body}"); break;
                case "Slack": await SendSlackAsync(subject, body); break;
                case "Microsoft Teams": await SendTeamsAsync(subject, body, StatusKind.Info); break;
                case "Webhook": await SendWebhookAsync(NotifyFormats.Sample with { Event = "test", Severity = "info", Message = subject, Detail = body.Replace("\n", " ") }); break;
                default: ShowToast?.Invoke(L.T("Test powiadomień"), L.T("Powiadomienia Windows działają."), false); break;
            }
            AddLog(channel, true, subject);
            return null;
        }
        catch (Exception ex)
        {
            AddLog(channel, false, $"{subject} — {Describe(ex)}");
            return Describe(ex);
        }
    }
}
