using System.IO;
using System.Text;
using Microsoft.Win32;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record AuditRow(string Host, string Ip, StatusKind Severity, string SeverityText, string Category, string Title, string Detail, string Fix, Device Device)
{
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>Audyt bezpieczeństwa: read-only checks of all devices in scope, grouped by severity.</summary>
public sealed class AuditViewModel : PageViewModel
{
    private static List<AuditFinding>? _last;      // keep the last result while the app runs
    private static DateTime? _lastRun;
    private bool _busy;
    private double _progress;
    private string _status = "";
    private string _filter = "Wszystkie";

    public AuditViewModel(ShellViewModel shell) : base(shell)
    {
        RunCommand = new RelayCommand(async () => await Run(), () => !Busy);
        ExportCommand = new RelayCommand(Export, () => _last is { Count: > 0 });
        OpenDeviceCommand = new RelayCommand(p => { if (p is AuditRow r) Shell.Navigate("device", r.Device); });
        Status = _lastRun is { } t ? L.T($"Ostatni audyt: {t:dd.MM HH:mm}") : L.T("Audyt tylko odczytuje dane (porty, certyfikaty, SNMP, konfigurację MikroTik przez REST) — niczego nie zmienia.");
        Build();
    }

    public override string Title => L.T("Audyt bezpieczeństwa");
    public override string NavKey => "audit";
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public IReadOnlyList<string> Filters { get; } = new[] { "Wszystkie", "Krytyczne", "Ostrzeżenia", "Informacje" };
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) Build(); } }
    public IReadOnlyList<AuditRow> Rows { get; private set; } = Array.Empty<AuditRow>();
    public string Score { get; private set; } = "—";
    public string Counts { get; private set; } = "";
    public bool HasResults => _last != null;
    public RelayCommand RunCommand { get; }
    public RelayCommand ExportCommand { get; }
    public RelayCommand OpenDeviceCommand { get; }

    private async Task Run()
    {
        var devices = Db.Devices.Where(d => !d.IsDemo && Shell.InScope(d.Client)).ToList();
        if (devices.Count == 0) { Shell.ShowToast(L.T("Brak urządzeń do sprawdzenia."), true); return; }
        Busy = true; Progress = 0;
        try
        {
            _last = await SecurityAudit.RunAsync(Db, devices, Hub.CredentialFor, (done, total, host) =>
                System.Windows.Application.Current.Dispatcher.BeginInvoke(() => { Progress = done * 100.0 / total; Status = L.T($"Sprawdzono {done}/{total} · {host}"); }));
            _lastRun = DateTime.Now;
            var crit = _last.Count(f => f.Severity == StatusKind.Down); var warn = _last.Count(f => f.Severity == StatusKind.Warn);
            Status = L.T($"Audyt zakończony {_lastRun:HH:mm} · {devices.Count} {Fmt.Pl(devices.Count, "urządzenie", "urządzenia", "urządzeń")}");
            foreach (var d in devices.Where(d => _last.Any(f => f.Device == d && f.Severity == StatusKind.Down)))
                Hub.Event(d, "action", StatusKind.Warn, L.T("Audyt bezpieczeństwa: problemy krytyczne"), string.Join("; ", _last.Where(f => f.Device == d && f.Severity == StatusKind.Down).Select(f => f.Title)));
            Shell.ShowToast(L.T($"Audyt: krytyczne {crit}, ostrzeżenia {warn}"), crit > 0);
        }
        finally { Busy = false; Build(); }
    }

    private void Build()
    {
        var list = (_last ?? new()).Where(f => Shell.InScope(f.Device.Client));
        list = Filter switch
        {
            "Krytyczne" => list.Where(f => f.Severity == StatusKind.Down),
            "Ostrzeżenia" => list.Where(f => f.Severity == StatusKind.Warn),
            "Informacje" => list.Where(f => f.Severity is StatusKind.Info or StatusKind.Muted),
            _ => list,
        };
        Rows = list.Select(f => new AuditRow(f.Device.Host, f.Device.Ip, f.Severity,
            L.T(f.Severity switch { StatusKind.Down => "Krytyczne", StatusKind.Warn => "Ostrzeżenie", StatusKind.Info => "Informacja", _ => "Uwaga" }),
            f.Category, f.Title, f.Detail, f.Fix, f.Device)).ToList();
        if (_last != null)
        {
            var all = _last.Where(f => Shell.InScope(f.Device.Client)).ToList();
            var crit = all.Count(f => f.Severity == StatusKind.Down); var warn = all.Count(f => f.Severity == StatusKind.Warn); var info = all.Count(f => f.Severity == StatusKind.Info);
            Score = Math.Max(0, 100 - crit * 15 - warn * 5 - info).ToString();
            Counts = L.T($"krytyczne {crit} · ostrzeżenia {warn} · informacje {info}");
        }
        foreach (var p in new[] { nameof(Rows), nameof(Score), nameof(Counts), nameof(HasResults) }) OnPropertyChanged(p);
    }

    private void Export()
    {
        var dlg = new SaveFileDialog { Title = L.T("Eksport audytu"), Filter = "CSV (*.csv)|*.csv", FileName = $"rackline-audyt-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (dlg.ShowDialog() != true) return;
        static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder(L.T("urządzenie;adres;klient;ważność;kategoria;problem;szczegóły;zalecenie") + "\r\n");
        foreach (var f in _last!.Where(f => Shell.InScope(f.Device.Client)))
            sb.Append(Q(f.Device.Host)).Append(';').Append(f.Device.Ip).Append(';').Append(Q(f.Device.Client)).Append(';').Append(L.T(f.Severity switch { StatusKind.Down => "krytyczne", StatusKind.Warn => "ostrzeżenie", _ => "informacja" }))
              .Append(';').Append(Q(f.Category)).Append(';').Append(Q(f.Title)).Append(';').Append(Q(f.Detail)).Append(';').Append(Q(f.Fix)).Append("\r\n");
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        Shell.ShowToast(L.T($"Zapisano: {Path.GetFileName(dlg.FileName)}"));
    }
}
