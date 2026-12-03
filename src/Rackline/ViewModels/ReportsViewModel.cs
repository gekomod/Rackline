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
    }

    public override string Title => "Raporty";
    public override string NavKey => "reports";
    public IReadOnlyList<string> Clients { get; }
    public string Client { get => _client; set => Set(ref _client, value); }
    public IReadOnlyList<string> Periods { get; } = new[] { "Poprzedni miesiąc", "Bieżący miesiąc", "Ostatnie 7 dni", "Ostatnie 30 dni", "Ostatnie 90 dni", "Bieżący rok" };
    public string Period { get => _period; set { if (Set(ref _period, value)) OnPropertyChanged(nameof(RangeText)); } }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string? LastFile { get => _last; private set { if (Set(ref _last, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    public string HistoryInfo => "Historia metryk i dostępności: 15-minutowe średnie przez 400 dni (history.db). Raport za okres sprzed instalacji wersji 3.6 nie zawiera danych o dostępności.";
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
        var dlg = new SaveFileDialog { Title = "Zapisz raport PDF", Filter = "PDF (*.pdf)|*.pdf", FileName = $"Rackline-raport-{safe}-{from:yyyy-MM}.pdf" };
        if (dlg.ShowDialog() != true) return;
        Busy = true;
        Shell.ShowToast("Generowanie raportu…");
        try
        {
            var data = ReportGenerator.Collect(Db, Hub.History, Client == All ? null : Client, from, to, Shell.AllowedClients);
            await Task.Run(() => ReportGenerator.WritePdf(data, dlg.FileName));
            LastFile = dlg.FileName;
            Shell.ShowToast($"Zapisano raport: {Path.GetFileName(dlg.FileName)}");
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Shell.ShowToast("Nie udało się zapisać raportu: " + ex.Message, true);
        }
        finally { Busy = false; }
    }
}
