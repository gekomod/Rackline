using System.IO;
using System.Net.Http;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>One row of Inwentarz → Terminy: a manual entry or one taken from a device (warranty, certificate).</summary>
public sealed record DeadlineItem(string Kind, string Name, string Client, DateTime? Expires, string Source, string? Note, Deadline? Entry, Device? Device, string? Error)
{
    public int? DaysLeft => Expires is { } e ? (int)Math.Floor((e.Date - DateTime.Today).TotalDays) : null;
    public string Key => $"Termin · {Kind} · {Name}";
    /// <summary><see cref="Key"/> in the interface language (alert texts are created translated; matching accepts both).</summary>
    public string Title => $"{L.T("Termin")} · {L.T(Kind)} · {Name}";
}

/// <summary>Deadlines (alerts before expiry, domain dates from RDAP) and the scheduled e-mail reports.</summary>
public sealed class Scheduler
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly LocalStore _store;
    private readonly HistoryStore _history;
    private readonly IUiContext _ui;
    private readonly Dictionary<string, DateTime> _reportAttempts = new();
    private bool _busy;

    static Scheduler()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Rackline/" + Infrastructure.AppInfo.Version);
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/rdap+json, application/json");
    }

    public Scheduler(LocalStore store, HistoryStore history, IUiContext ui)
    {
        _store = store;
        _history = history;
        _ui = ui;
    }

    /// <summary>Raised on the UI thread when deadlines or report schedules changed (RDAP read, report sent).</summary>
    public event Action? Changed;

    // ── Deadlines ──────────────────────────────────────────────

    /// <summary>All deadlines: manual entries, device warranties and certificates seen by service checks / HTTPS devices.</summary>
    public static List<DeadlineItem> Items(AppDatabase db)
    {
        var list = db.Deadlines.Select(x => new DeadlineItem(x.Kind, x.Name, x.Client, x.Expires,
            x.AutoRdap ? "RDAP" + (x.CheckedAt is { } c ? $" · {c:dd.MM HH:mm}" : "") : L.T("ręcznie"), x.Note.Length > 0 ? x.Note : null, x, null, x.CheckError)).ToList();
        foreach (var d in db.Devices.Where(d => !d.IsDemo))
        {
            if (d.WarrantyUntil is { } w)
                list.Add(new DeadlineItem("Gwarancja", d.Host, d.Client, w, L.T("urządzenie"), d.Live?.HardwareModel ?? (d.Model.Length > 0 ? d.Model : null), null, d, null));
            if (d.Live?.CertExpires is { } ce && d.Access == "check")
                list.Add(new DeadlineItem("Certyfikat", d.Live.CertSubject is { Length: > 0 } cs ? cs : d.Host, d.Client, ce,
                    L.T($"test usługi {d.Host}"), d.Live.CertIssuer is { Length: > 0 } iss ? L.T($"wystawca: {iss}") : null, null, d, null));
            else if (d.Live?.CertExpires is { } de)
                // 3.21: the device's own HTTPS panel — named after the device, so two devices sharing a certificate keep apart.
                list.Add(new DeadlineItem("Certyfikat", d.Host + (d.Live.CertPort is { } p and not 443 ? $" :{p}" : ""), d.Client, de,
                    L.T("panel HTTPS urządzenia"), string.Join(" · ", new[] { d.Live.CertSubject, d.Live.CertIssuer is { Length: > 0 } iss2 ? L.T($"wystawca: {iss2}") : null }.Where(x => x is { Length: > 0 })) is { Length: > 0 } note ? note : null, null, d, null));
        }
        return list.OrderBy(i => i.Expires ?? DateTime.MaxValue).ToList();
    }

    /// <summary>Daily: domain dates from RDAP, then alerts for everything expiring soon (resolved when renewed).</summary>
    public async Task CheckDeadlinesAsync(bool force = false)
    {
        var s = _store.Db.Settings;
        if (!force && s.DeadlinesCheckedAt is { } last && DateTime.Now - last < TimeSpan.FromHours(12)) return;
        var domains = await _ui.InvokeAsync(() => _store.Db.Deadlines.Where(x => x.AutoRdap && (force || x.CheckedAt == null || DateTime.Now - x.CheckedAt > TimeSpan.FromHours(20))).ToList());
        foreach (var x in domains)
        {
            DateTime? expires = null; string? error = null;
            try { expires = await RdapExpiryAsync(x.Name); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { error = ex.Message; }
            await _ui.InvokeAsync(() =>
            {
                x.CheckedAt = DateTime.Now;
                x.CheckError = error;
                if (expires != null) x.Expires = expires;
            });
        }
        await _ui.InvokeAsync(() =>
        {
            ApplyDeadlineAlerts();
            s.DeadlinesCheckedAt = DateTime.Now;
            _store.Save();
            Changed?.Invoke();
        });
    }

    /// <summary>Opens / escalates / resolves the "Termin · …" alerts. UI thread.</summary>
    public void ApplyDeadlineAlerts()
    {
        var db = _store.Db;
        var s = db.Settings;
        var items = Items(db);
        var keys = items.Select(i => i.Key).ToHashSet();
        foreach (var i in items)
        {
            var host = i.Device ?? new Device { Host = i.Device?.Host ?? (i.Client.Length > 0 ? i.Client : "Terminy"), Client = i.Client };
            var days = i.DaysLeft;
            StatusKind? level = days is not { } dl ? null : dl <= s.DeadlineCriticalDays ? StatusKind.Down : dl <= s.DeadlineWarnDays ? StatusKind.Warn : null;
            var open = db.Alerts.FirstOrDefault(a => !a.IsResolved && Alerts.Matches(a, i.Key + " ·"));
            if (level is { } lv)
            {
                var text = $"{i.Title} · " + (days < 0 ? L.T($"wygasł {i.Expires:dd.MM.yyyy}") : days == 0 ? L.T("wygasa dziś") : days == 1 ? L.T($"wygasa za {days} dzień ({i.Expires:dd.MM.yyyy})") : L.T($"wygasa za {days} dni ({i.Expires:dd.MM.yyyy})"));
                if (open == null) Alerts.Raise(db, host, lv, i.Key + " ·", text, $"{L.T(i.Kind)} {i.Name}: {text[(i.Title.Length + 3)..]}" + (i.Client.Length > 0 ? L.T($" · klient {i.Client}") : ""));
                else if (open.Severity != lv || open.Message != text)
                {
                    open.Message = text;
                    if (open.Severity != lv) { open.Severity = lv; open.Timeline.Add(new TimelineEntry { Time = Alerts.Now, Message = text, Kind = lv }); }
                }
            }
            else if (open != null) Alerts.Resolve(db, host.Host == open.Host ? host : new Device { Host = open.Host, Client = open.Client }, i.Key + " ·", L.T($"{L.T(i.Kind)} {i.Name}: nowy termin {i.Expires:dd.MM.yyyy}"));
        }
        // Entries deleted meanwhile: close their alerts.
        foreach (var a in db.Alerts.Where(a => !a.IsResolved && (a.Key ?? a.Message).StartsWith("Termin · ", StringComparison.Ordinal)).ToList())
            if (!keys.Any(k => Alerts.Matches(a, k + " ·")))
            {
                a.Severity = StatusKind.Ok; a.State = "Rozwiązany";
                a.Timeline.Add(new TimelineEntry { Time = Alerts.Now, Message = L.T("Termin usunięty z listy"), Kind = StatusKind.Ok });
            }
    }

    /// <summary>Expiry date of a domain from the registry's RDAP service (rdap.org redirects to the right registry).</summary>
    public static async Task<DateTime> RdapExpiryAsync(string domain)
    {
        domain = domain.Trim().ToLowerInvariant().TrimEnd('.');
        if (domain.StartsWith("http")) domain = new Uri(domain).Host;
        if (domain.StartsWith("www.")) domain = domain[4..];
        var idn = new System.Globalization.IdnMapping().GetAscii(domain);
        using var resp = await Http.GetAsync("https://rdap.org/domain/" + Uri.EscapeDataString(idn));
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) throw new InvalidOperationException(L.T($"Rejestr nie zna domeny {domain} (albo nie udostępnia RDAP)."));
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"RDAP: HTTP {(int)resp.StatusCode}");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        if (doc.RootElement.TryGetProperty("events", out var events))
            foreach (var e in events.EnumerateArray())
                if (e.TryGetProperty("eventAction", out var a) && a.GetString() is "expiration" or "registration expiration"
                    && e.TryGetProperty("eventDate", out var date) && DateTime.TryParse(date.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
                    return dt.ToLocalTime();
        throw new InvalidOperationException(L.T("Rejestr nie podaje daty wygaśnięcia w RDAP — wpisz ją ręcznie."));
    }

    // ── Scheduled reports ──────────────────────────────────────

    /// <summary>Report period and the moment it becomes due (07:00) for the latest occurrence not after now.</summary>
    public static (DateTime From, DateTime To, DateTime Due) LatestPeriod(ReportSchedule r, DateTime now)
    {
        if (r.Period == "weekly")
        {
            var monday = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
            var due = monday.AddHours(7);
            if (now < due) { monday = monday.AddDays(-7); due = monday.AddHours(7); }
            return (monday.AddDays(-7), monday.AddSeconds(-1), due);
        }
        var day = Math.Clamp(r.Day, 1, 28);
        var month = new DateTime(now.Year, now.Month, 1);
        var dueM = month.AddDays(day - 1).AddHours(7);
        if (now < dueM) { month = month.AddMonths(-1); dueM = month.AddDays(day - 1).AddHours(7); }
        return (month.AddMonths(-1), month.AddSeconds(-1), dueM);
    }

    public async Task RunReportsAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var now = DateTime.Now;
            var due = await _ui.InvokeAsync(() => _store.Db.ReportSchedules.Where(r => r.Enabled && r.Recipients.Contains('@')
                && LatestPeriod(r, now) is var p && (r.LastSent == null || r.LastSent < p.Due)
                && (!_reportAttempts.TryGetValue(r.Id, out var at) || now - at > TimeSpan.FromHours(1))).ToList());
            foreach (var r in due) await SendReportAsync(r, auto: true);
        }
        finally { _busy = false; }
    }

    /// <summary>Generates the PDF for the schedule's latest period and e-mails it. Returns null or the error.</summary>
    public async Task<string?> SendReportAsync(ReportSchedule r, bool auto = false)
    {
        _reportAttempts[r.Id] = DateTime.Now;
        var (from, to, _) = LatestPeriod(r, DateTime.Now);
        string? error = null;
        // A folder of its own per report: two companies on one cloud server never share (or mail) each other's PDF.
        var dir = Path.Combine(Path.GetTempPath(), "Rackline-raporty", Guid.NewGuid().ToString("N"));
        try
        {
            var data = await _ui.InvokeAsync(() => ReportGenerator.Collect(_store.Db, _history, r.Client.Length > 0 ? r.Client : null, from, to));
            Directory.CreateDirectory(dir);
            var safe = string.Concat((r.Client.Length > 0 ? r.Client : "wszyscy").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var file = Path.Combine(dir, $"Raport {safe} {from:yyyy-MM-dd}_{to:yyyy-MM-dd}.pdf");
            await Task.Run(() => ReportGenerator.WritePdf(data, file));
            var period = r.Period == "weekly" ? $"{from:dd.MM} – {to:dd.MM.yyyy}" : from.ToString("MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo(L.IsPolish ? "pl-PL" : "en-GB"));
            var sla = data.Sla is { } s ? (L.IsPolish ? $"{s:0.###}%".Replace('.', ',') : s.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%") : L.T("brak danych");
            var body = L.T($"Dzień dobry,\n\nw załączniku raport z monitoringu infrastruktury {(r.Client.Length > 0 ? r.Client : L.T("wszystkich klientów"))} za okres {period}.\n\n") +
                       L.T($"Dostępność (SLA): {sla}\nUrządzenia: {data.Devices.Count}\nIncydenty: {data.Incidents.Count}\n\n— Rackline {Infrastructure.AppInfo.Version}");
            var subject = L.T($"Raport Rackline — {(r.Client.Length > 0 ? r.Client : L.T("wszyscy klienci"))} — {period}");
            await ServiceHub.Current.Notifier.SendMailAsync(r.Recipients, subject, body, file);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex.Message; }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        await _ui.InvokeAsync(() =>
        {
            if (error == null) { r.LastSent = DateTime.Now; r.LastError = null; }
            else r.LastError = $"{DateTime.Now:dd.MM HH:mm}: {error}";
            _store.Save();
            Changed?.Invoke();
            if (auto && error != null)
                Alerts.Raise(_store.Db, new Device { Host = "Rackline", Client = r.Client }, StatusKind.Warn, "Raport e-mail nieudany", L.T($"Raport e-mail nieudany ({(r.Client.Length > 0 ? r.Client : L.T("wszyscy"))})"), error);
            else if (error == null)
                Alerts.Resolve(_store.Db, new Device { Host = "Rackline", Client = r.Client }, "Raport e-mail nieudany", L.T("Raport wysłany"));
            ServiceHub.Current.Event(new Device { Host = "Rackline", Client = r.Client }, "report", error == null ? StatusKind.Ok : StatusKind.Warn,
                error == null ? L.T($"Raport wysłany do {r.Recipients}") : L.T("Raport e-mail nieudany"), error);
        });
        return error;
    }

    /// <summary>Called by the poller loop (about once a minute).</summary>
    public async Task TickAsync()
    {
        try { await CheckDeadlinesAsync(); } catch (Exception ex) when (ex is not OperationCanceledException) { BackgroundErrors.Report(ex, "scheduler deadlines"); }
        try { await RunReportsAsync(); } catch (Exception ex) when (ex is not OperationCanceledException) { BackgroundErrors.Report(ex, "scheduled reports"); }
    }
}
