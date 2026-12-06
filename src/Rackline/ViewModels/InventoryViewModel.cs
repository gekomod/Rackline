using System.Globalization;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record DeadlineRow(DeadlineItem Item, string ExpiresText, string DaysText, StatusKind Status, string StatusText)
{
    public string Kind => Item.Kind;
    public string Name => Item.Name;
    public string Client => Item.Client.Length > 0 ? Item.Client : "—";
    public string Source => Item.Source;
    public string? Note => Item.Error ?? Item.Note;
    public bool HasNote => Note != null;
    public bool NoteIsError => Item.Error != null;
    public bool IsManual => Item.Entry != null;
    public bool HasDevice => Item.Device != null;
}

public sealed record FirmwareRow(Device Device, string Host, string Model, string Version, string Detail, StatusKind Status, string StatusText);
public sealed record FirmwareGroup(string Name, string Summary, StatusKind Status, IReadOnlyList<FirmwareRow> Rows);

/// <summary>Inwentarz: deadlines (warranties, licences, domains, certificates) and firmware versions across servers.</summary>
public sealed class InventoryViewModel : PageViewModel
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private string _tab;
    private string _filter = "Wszystkie";
    private bool _busy;

    public InventoryViewModel(ShellViewModel shell, string? tab) : base(shell)
    {
        _tab = tab == "firmware" ? "Firmware" : "Terminy";
        AddCommand = new RelayCommand(() => Edit(null), () => Shell.CanEdit);
        EditCommand = new RelayCommand(p => { if (p is DeadlineRow { Item.Entry: { } e }) Edit(e); else if (p is DeadlineRow { Item.Device: { } d }) Shell.Navigate("device", d); });
        DeleteCommand = new RelayCommand(p =>
        {
            if (p is not DeadlineRow { Item.Entry: { } e } || !Shell.CanEdit) return;
            Shell.Confirm(L.T("Usunąć termin?"), L.T($"{L.T(e.Kind)} „{e.Name}” zostanie usunięty z listy."), L.T("Usuń"), true, () =>
            {
                Db.Deadlines.Remove(e);
                Hub.Scheduler.ApplyDeadlineAlerts();
                Shell.Save();
                Build();
            });
        }, _ => Shell.CanEdit);
        OpenDeviceCommand = new RelayCommand(p => { if (p is FirmwareRow r) Shell.Navigate("device", r.Device); else if (p is DeadlineRow { Item.Device: { } d }) Shell.Navigate("device", d); });
        CheckCommand = new RelayCommand(async () =>
        {
            Busy = true;
            try { await Hub.Scheduler.CheckDeadlinesAsync(force: true); Shell.ShowToast(L.T("Terminy sprawdzone — daty domen odczytane z RDAP")); }
            finally { Busy = false; Build(); Shell.RefreshCounts(); }
        }, () => !Busy);
        SettingsCommand = new RelayCommand(EditSettings, () => Shell.IsAdmin);
        Hub.Scheduler.Changed += OnChanged;
        Build();
    }

    public override string Title => L.T("Inwentarz i terminy");
    public override string NavKey => "inventory";
    public override void OnPolled() => Build();
    public override void OnLeave() => Hub.Scheduler.Changed -= OnChanged;
    private void OnChanged() => Build();

    public IReadOnlyList<string> Tabs { get; } = new[] { "Terminy", "Firmware" };
    public string Tab { get => _tab; set { if (Set(ref _tab, value)) { OnPropertyChanged(nameof(IsDeadlines)); OnPropertyChanged(nameof(IsFirmware)); } } }
    public bool IsDeadlines => Tab == "Terminy";
    public bool IsFirmware => Tab == "Firmware";
    public IReadOnlyList<string> Filters { get; } = new[] { "Wszystkie", "Wygasające", "Gwarancje", "Licencje", "Domeny", "Certyfikaty", "Umowy" };
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) Build(); } }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }

    public IReadOnlyList<DeadlineRow> Rows { get; private set; } = Array.Empty<DeadlineRow>();
    public bool HasRows => Rows.Count > 0;
    public string Summary { get; private set; } = "";
    public string RulesText => L.T($"Alert: ostrzeżenie {Db.Settings.DeadlineWarnDays} dni, krytyczny {Db.Settings.DeadlineCriticalDays} dni przed terminem · sprawdzane dwa razy dziennie");
    public IReadOnlyList<FirmwareGroup> Firmware { get; private set; } = Array.Empty<FirmwareGroup>();
    public bool HasFirmware => Firmware.Count > 0;
    public string FirmwareSummary { get; private set; } = "";

    public RelayCommand AddCommand { get; }
    public RelayCommand EditCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand OpenDeviceCommand { get; }
    public RelayCommand CheckCommand { get; }
    public RelayCommand SettingsCommand { get; }

    private void Build()
    {
        var s = Db.Settings;
        var all = Scheduler.Items(Db).Where(i => i.Client.Length == 0 && Shell.ClientFilter == null || Shell.InScope(i.Client)).ToList();
        var list = Filter switch
        {
            "Wygasające" => all.Where(i => i.DaysLeft is { } d && d <= s.DeadlineWarnDays),
            "Gwarancje" => all.Where(i => i.Kind == "Gwarancja"),
            "Licencje" => all.Where(i => i.Kind == "Licencja"),
            "Domeny" => all.Where(i => i.Kind == "Domena"),
            "Certyfikaty" => all.Where(i => i.Kind == "Certyfikat"),
            "Umowy" => all.Where(i => i.Kind == "Umowa"),
            _ => all,
        };
        Rows = list.Select(i =>
        {
            var days = i.DaysLeft;
            var status = days is not { } d ? StatusKind.Muted : d < 0 || d <= s.DeadlineCriticalDays ? StatusKind.Down : d <= s.DeadlineWarnDays ? StatusKind.Warn : StatusKind.Ok;
            var text = days is not { } dd ? L.T("Brak daty") : dd < 0 ? L.T("Wygasło") : dd <= s.DeadlineCriticalDays ? L.T("Pilne") : dd <= s.DeadlineWarnDays ? L.T("Wkrótce") : "OK";
            var daysText = days is not { } x ? (i.Error != null ? L.T("błąd odczytu") : "—") : x < 0 ? L.T($"{-x} {Fmt.Pl(-x, "dzień", "dni", "dni")} temu") : x == 0 ? L.T("dziś") : L.T($"za {x} {Fmt.Pl(x, "dzień", "dni", "dni")}");
            return new DeadlineRow(i, i.Expires?.ToString("dd.MM.yyyy") ?? "—", daysText, status, text);
        }).ToList();
        var soon = all.Count(i => i.DaysLeft is { } d && d <= s.DeadlineWarnDays && d >= 0);
        var expired = all.Count(i => i.DaysLeft is < 0);
        Summary = L.T($"{all.Count} {Fmt.Pl(all.Count, "termin", "terminy", "terminów")} · wygasa w ciągu {s.DeadlineWarnDays} dni: {soon} · po terminie: {expired}");
        BuildFirmware();
        OnPropertyChanged(string.Empty);
    }

    private static readonly Regex Num = new(@"\d+");

    /// <summary>Compares dotted versions numerically ("2.10" > "2.9"); text without digits compares as equal.</summary>
    internal static int CompareVersions(string a, string b)
    {
        var x = Num.Matches(a).Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        var y = Num.Matches(b).Select(m => long.TryParse(m.Value, out var v) ? v : 0).ToList();
        for (var i = 0; i < Math.Max(x.Count, y.Count); i++)
        {
            var c = (i < x.Count ? x[i] : 0).CompareTo(i < y.Count ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    private void BuildFirmware()
    {
        var items = Db.Devices.Where(d => !d.IsDemo && Shell.InScope(d.Client) && d.Live != null)
            .SelectMany(d => d.Live!.Hardware.Where(h => h.Kind == "fw" && h.Value.Length > 0).Select(h => (Device: d, Fw: h)))
            .ToList();
        // Same component on servers of the same model is compared (e.g. "iLO 5" on all DL380 Gen10).
        var groups = items.GroupBy(x => x.Fw.Name.Trim()).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).Select(g =>
        {
            var newest = g.Select(x => x.Fw.Value).Aggregate((a, b) => CompareVersions(a, b) >= 0 ? a : b);
            var versions = g.Select(x => x.Fw.Value).Distinct().Count();
            var rows = g.OrderBy(x => x.Device.Host, StringComparer.CurrentCultureIgnoreCase).Select(x =>
            {
                var older = versions > 1 && CompareVersions(x.Fw.Value, newest) < 0;
                var st = x.Fw.Status is "critical" ? StatusKind.Down : older || x.Fw.Status == "warn" ? StatusKind.Warn : StatusKind.Ok;
                return new FirmwareRow(x.Device, x.Device.Host, x.Device.Live?.HardwareModel ?? x.Device.Model, x.Fw.Value, x.Fw.Detail, st,
                    older ? "Starsza" : x.Fw.Status == "warn" ? "Aktualizacja" : versions > 1 ? "Najnowsza" : "OK");
            }).ToList();
            var outdated = rows.Count(r => r.StatusText == "Starsza");
            return new FirmwareGroup(g.Key, g.Count() == 1 ? L.T($"1 urządzenie · {newest}") : versions == 1 ? L.T($"{g.Count()} urządzenia · wszędzie {newest}") : L.T($"{versions} wersje · najnowsza {newest} · starsza na {outdated}"),
                outdated > 0 ? StatusKind.Warn : StatusKind.Ok, rows);
        }).OrderByDescending(g => g.Status == StatusKind.Warn).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Firmware = groups;
        var devices = items.Select(x => x.Device).Distinct().Count();
        FirmwareSummary = items.Count == 0
            ? L.T("Brak danych o firmware. Wersje odczytywane są z iLO / iDRAC (Redfish, co 6 h), Synology DSM, Proxmox, VMware i Hyper-V.")
            : L.T($"{groups.Count} {Fmt.Pl(groups.Count, "komponent", "komponenty", "komponentów")} na {devices} {Fmt.Pl(devices, "urządzeniu", "urządzeniach", "urządzeniach")} · różne wersje: {groups.Count(g => g.Status == StatusKind.Warn)}");
    }

    private static readonly string[] Kinds = { "Licencja", "Domena", "Gwarancja", "Certyfikat", "Umowa", "Inne" };

    private void Edit(Deadline? existing)
    {
        const string NoClient = "— bez klienta —";
        var clients = new[] { NoClient }.Concat(Shell.VisibleClients.Select(c => c.Name)).ToList();
        var fields = new List<FormField>
        {
            new() { Key = "kind", Label = L.T("Rodzaj"), Options = Kinds, Value = existing?.Kind ?? "Licencja" },
            new() { Key = "name", Label = L.T("Nazwa"), Placeholder = L.T("np. Microsoft 365 Business — 25 licencji, firma.pl, Veeam"), Value = existing?.Name ?? "" },
            new() { Key = "client", Label = L.T("Klient"), Options = clients, Value = existing?.Client is { Length: > 0 } c && clients.Contains(c) ? c : Shell.ClientFilter ?? NoClient },
            new() { Key = "expires", Label = L.T("Data wygaśnięcia (dd.mm.rrrr)"), Placeholder = L.T("dla domeny można zostawić puste — data z RDAP"), Value = existing?.Expires?.ToString("dd.MM.yyyy") ?? "" },
            new() { Key = "rdap", Label = L.T("Domena: odczytuj datę z rejestru (RDAP)"), Options = new[] { "Tak", "Nie" }, Value = existing == null || existing.AutoRdap ? "Tak" : "Nie" },
            new() { Key = "note", Label = L.T("Notatka"), Placeholder = L.T("np. numer umowy, dostawca, kto odnawia"), Value = existing?.Note ?? "" },
        };
        Shell.ShowDialog(new FormDialogViewModel(Shell, existing == null ? L.T("Nowy termin") : L.T($"Edytuj · {existing.Name}"),
            L.T("Rackline przypomni alertem i powiadomieniem przed wygaśnięciem. Gwarancje serwerów ustawisz też w edycji urządzenia."),
            existing == null ? L.T("Dodaj") : L.T("Zapisz"), fields, v =>
            {
                if (v["name"].Length == 0) return L.T("Podaj nazwę.");
                DateTime? date = null;
                if (v["expires"].Length > 0)
                {
                    if (!DateTime.TryParseExact(v["expires"], new[] { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd", "dd.MM.yy" }, Pl, DateTimeStyles.None, out var dt)) return L.T("Data w formacie dd.mm.rrrr, np. 31.12.2027.");
                    date = dt;
                }
                var rdap = v["kind"] == "Domena" && v["rdap"] == "Tak";
                if (date == null && !rdap) return L.T("Podaj datę wygaśnięcia.");
                var e = existing ?? new Deadline();
                e.Kind = v["kind"]; e.Name = v["name"]; e.Client = v["client"] == NoClient ? "" : v["client"]; e.Note = v["note"];
                if (date != null || !rdap) e.Expires = date;
                if (e.AutoRdap != rdap || e.Name != existing?.Name) e.CheckedAt = null;
                e.AutoRdap = rdap;
                if (existing == null) Db.Deadlines.Add(e);
                Hub.Scheduler.ApplyDeadlineAlerts();
                Shell.Save();
                Build();
                if (rdap && e.CheckedAt == null) _ = CheckOne(e);
                return null;
            }));
    }

    private async Task CheckOne(Deadline e)
    {
        try { e.Expires = await Scheduler.RdapExpiryAsync(e.Name); e.CheckError = null; }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException) { e.CheckError = ex.Message; }
        e.CheckedAt = DateTime.Now;
        Hub.Scheduler.ApplyDeadlineAlerts();
        Shell.Save();
        Build();
        Shell.ShowToast(e.CheckError == null ? L.T($"{e.Name}: domena ważna do {e.Expires:dd.MM.yyyy}") : $"{e.Name}: {e.CheckError}", e.CheckError != null);
    }

    private void EditSettings()
    {
        var s = Db.Settings;
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przypomnienia o terminach"), L.T("Kiedy otworzyć alert przed wygaśnięciem gwarancji, licencji, domeny lub certyfikatu."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "warn", Label = L.T("Ostrzeżenie — dni przed terminem"), Value = s.DeadlineWarnDays.ToString() },
                new FormField { Key = "crit", Label = L.T("Alert krytyczny — dni przed terminem"), Value = s.DeadlineCriticalDays.ToString() },
            }, v =>
            {
                if (!int.TryParse(v["warn"], out var w) || w is < 1 or > 365) return L.T("Ostrzeżenie: 1–365 dni.");
                if (!int.TryParse(v["crit"], out var c) || c < 0 || c >= w) return L.T("Alert krytyczny: od 0 do liczby dni ostrzeżenia.");
                s.DeadlineWarnDays = w; s.DeadlineCriticalDays = c;
                Hub.Scheduler.ApplyDeadlineAlerts();
                Shell.Save();
                Build();
                return null;
            }));
    }
}
