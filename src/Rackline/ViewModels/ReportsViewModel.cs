using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

/// <summary>Raporty: monthly PDF report for a client (availability, incidents, WAN, backups).</summary>
public sealed class ReportsViewModel : PageViewModel
{
    private const string All = "Wszyscy klienci";
    private string _client, _period = "Poprzedni miesiąc";
    private bool _busy;
    private string? _last;

    public ReportsViewModel(ShellViewModel shell) : base(shell)
    {
        Clients = new[] { All }.Concat(shell.VisibleClients.Select(c => c.Name)).ToList();
        _client = shell.ClientFilter ?? All;
        GenerateCommand = new RelayCommand(async () => await Generate(), () => !Busy);
        OpenLastCommand = new RelayCommand(() => { if (_last != null) Process.Start(new ProcessStartInfo(_last) { UseShellExecute = true }); }, () => _last != null);
        AddScheduleCommand = new RelayCommand(() => EditSchedule(null), () => Shell.IsAdmin);
        EditScheduleCommand = new RelayCommand(p => { if (p is ScheduleRow r) EditSchedule(r.Schedule); }, _ => Shell.IsAdmin);
        DeleteScheduleCommand = new RelayCommand(p =>
        {
            if (p is not ScheduleRow r) return;
            Shell.Confirm(L.T("Usunąć wysyłkę?"), L.T($"Raport dla „{r.ClientText}” nie będzie już wysyłany do {r.Schedule.Recipients}."), L.T("Usuń"), true, () =>
            {
                Db.ReportSchedules.Remove(r.Schedule);
                Shell.Save();
                BuildSchedules();
            });
        }, _ => Shell.IsAdmin);
        SendNowCommand = new RelayCommand(async p =>
        {
            if (p is not ScheduleRow r || Busy) return;
            Busy = true;
            Shell.ShowToast(L.T($"Wysyłanie raportu do {r.Schedule.Recipients}…"));
            var error = await Hub.Scheduler.SendReportAsync(r.Schedule);
            Busy = false;
            BuildSchedules();
            Shell.ShowToast(error == null ? L.T($"Wysłano raport do {r.Schedule.Recipients}") : L.T($"Wysyłka nieudana: {error}"), error != null);
        }, _ => !Busy && Shell.IsAdmin);
        BuildSchedules();
    }

    // ── Scheduled e-mail reports ──
    public IReadOnlyList<ScheduleRow> Schedules { get; private set; } = Array.Empty<ScheduleRow>();
    public bool HasSchedules => Schedules.Count > 0;
    public string SmtpInfo => Db.Settings.Notify.SmtpHost.Length > 0
        ? L.T($"Wysyłka przez serwer SMTP {Db.Settings.Notify.SmtpHost} (Ustawienia → Powiadomienia) o 7:00 w wybranym dniu.")
        : L.T("Najpierw skonfiguruj serwer SMTP w Ustawienia → Powiadomienia — z niego wysyłane są raporty.");
    public RelayCommand AddScheduleCommand { get; }
    public RelayCommand EditScheduleCommand { get; }
    public RelayCommand DeleteScheduleCommand { get; }
    public RelayCommand SendNowCommand { get; }

    private void BuildSchedules()
    {
        Schedules = Db.ReportSchedules.Where(r => r.Client.Length == 0 ? Shell.AllowedClients == null && Shell.ClientFilter == null : Shell.InScope(r.Client))
            .Select(r => new ScheduleRow(r)).ToList();
        OnPropertyChanged(nameof(Schedules));
        OnPropertyChanged(nameof(HasSchedules));
        OnPropertyChanged(nameof(SmtpInfo));
    }

    private static readonly string[] PeriodOptions = { "Co miesiąc — poprzedni miesiąc", "Co tydzień (poniedziałek) — poprzednie 7 dni" };

    private void EditSchedule(ReportSchedule? existing)
    {
        var fields = new List<FormField>
        {
            new() { Key = "client", Label = L.T("Klient"), Options = Clients, Value = existing == null ? Client : existing.Client.Length > 0 ? existing.Client : All },
            new() { Key = "period", Label = L.T("Okres i częstotliwość"), Options = PeriodOptions, Value = existing?.Period == "weekly" ? PeriodOptions[1] : PeriodOptions[0] },
            new() { Key = "day", Label = L.T("Dzień miesiąca wysyłki (1–28, dla raportu miesięcznego)"), Value = (existing?.Day ?? 1).ToString() },
            new() { Key = "to", Label = L.T("Adresaci (po przecinku)"), Placeholder = L.T("np. it@klient.pl, kierownik@klient.pl"), Value = existing?.Recipients ?? "" },
            new() { Key = "on", Label = L.T("Wysyłka"), Options = new[] { "Włączona", "Wstrzymana" }, Value = existing?.Enabled == false ? "Wstrzymana" : "Włączona" },
        };
        Shell.ShowDialog(new FormDialogViewModel(Shell, existing == null ? L.T("Automatyczna wysyłka raportu") : L.T("Edytuj wysyłkę raportu"),
            L.T("Raport PDF (SLA, incydenty, WAN, kopie) trafi e-mailem do klienta lub do Ciebie — bez pamiętania o tym co miesiąc."), existing == null ? L.T("Dodaj") : L.T("Zapisz"), fields, v =>
            {
                var to = v["to"].Split(',', ';', ' ').Where(x => x.Length > 0).ToList();
                if (to.Count == 0 || to.Any(x => !System.Net.Mail.MailAddress.TryCreate(x, out _))) return L.T("Podaj poprawne adresy e-mail, oddzielone przecinkami.");
                if (!int.TryParse(v["day"], out var day) || day is < 1 or > 28) return L.T("Dzień miesiąca: 1–28.");
                var r = existing ?? new ReportSchedule();
                r.Client = v["client"] == All ? "" : v["client"];
                r.Period = v["period"] == PeriodOptions[1] ? "weekly" : "monthly";
                r.Day = day;
                r.Recipients = string.Join(", ", to);
                r.Enabled = v["on"] == "Włączona";
                if (existing == null)
                {
                    // Start with the next period: do not send the report for the period that already passed.
                    r.LastSent = DateTime.Now;
                    Db.ReportSchedules.Add(r);
                }
                Shell.Save();
                BuildSchedules();
                return null;
            }));
    }

    public override string Title => L.T("Raporty");
    public override string NavKey => "reports";
    public IReadOnlyList<string> Clients { get; }
    public string Client { get => _client; set => Set(ref _client, value); }
    public IReadOnlyList<string> Periods { get; } = new[] { "Poprzedni miesiąc", "Bieżący miesiąc", "Ostatnie 7 dni", "Ostatnie 30 dni", "Ostatnie 90 dni", "Bieżący rok" };
    public string Period { get => _period; set { if (Set(ref _period, value)) OnPropertyChanged(nameof(RangeText)); } }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string? LastFile { get => _last; private set { if (Set(ref _last, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string HistoryInfo => L.T("Historia metryk i dostępności: 15-minutowe średnie przez 400 dni (history.db). Raport za okres sprzed instalacji wersji 3.6 nie zawiera danych o dostępności.");
    public RelayCommand GenerateCommand { get; }
    public RelayCommand OpenLastCommand { get; }

    private (DateTime From, DateTime To) Range()
    {
        var now = DateTime.Now; var month = new DateTime(now.Year, now.Month, 1);
        return Period switch
        {
            "Bieżący miesiąc" => (month, month.AddMonths(1)),
            "Ostatnie 7 dni" => (now.Date.AddDays(-6), now.Date.AddDays(1)),
            "Ostatnie 30 dni" => (now.Date.AddDays(-29), now.Date.AddDays(1)),
            "Ostatnie 90 dni" => (now.Date.AddDays(-89), now.Date.AddDays(1)),
            "Bieżący rok" => (new DateTime(now.Year, 1, 1), new DateTime(now.Year + 1, 1, 1)),
            _ => (month.AddMonths(-1), month),
        };
    }

    public string RangeText { get { var (f, t) = Range(); return $"{f:dd.MM.yyyy} – {t.AddSeconds(-1):dd.MM.yyyy}"; } }

    private async Task Generate()
    {
        var (from, to) = Range();
        var safe = string.Concat((Client == All ? "wszyscy" : Client).Split(Path.GetInvalidFileNameChars())).Replace(' ', '-');
        var dlg = new SaveFileDialog { Title = L.T("Zapisz raport PDF"), Filter = "PDF (*.pdf)|*.pdf", FileName = $"Rackline-raport-{safe}-{from:yyyy-MM}.pdf" };
        if (dlg.ShowDialog() != true) return;
        Busy = true;
        Shell.ShowToast(L.T("Generowanie raportu…"));
        try
        {
            var data = ReportGenerator.Collect(Db, Hub.History, Client == All ? null : Client, from, to, Shell.AllowedClients);
            await Task.Run(() => ReportGenerator.WritePdf(data, dlg.FileName));
            LastFile = dlg.FileName;
            Shell.ShowToast(L.T($"Zapisano raport: {Path.GetFileName(dlg.FileName)}"));
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Shell.ShowToast(L.T($"Nie udało się zapisać raportu: {ex.Message}"), true);
        }
        finally { Busy = false; }
    }
}

public sealed record ScheduleRow(ReportSchedule Schedule)
{
    public string ClientText => Schedule.Client.Length > 0 ? Schedule.Client : L.T("Wszyscy klienci");
    public string When => Schedule.Period == "weekly" ? L.T("co tydzień, poniedziałek 7:00 — poprzednie 7 dni") : L.T($"co miesiąc, {Schedule.Day}. dnia o 7:00 — poprzedni miesiąc");
    public string Next
    {
        get
        {
            if (!Schedule.Enabled) return L.T("wstrzymana");
            var now = DateTime.Now;
            var (_, _, due) = Rackline.Services.Scheduler.LatestPeriod(Schedule, now);
            var next = Schedule.LastSent == null || Schedule.LastSent < due ? due : Schedule.Period == "weekly" ? due.AddDays(7) : due.AddMonths(1);
            if (next < now) next = now;
            return L.T($"następna: {next:dd.MM.yyyy HH:mm}");
        }
    }
    public string Last => Schedule.LastError is { } e ? L.T($"Błąd: {e}") : Schedule.LastSent is { } t ? L.T($"ostatnio: {t:dd.MM.yyyy HH:mm}") : "";
    public bool Failed => Schedule.LastError != null;
}
