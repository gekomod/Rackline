using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.ViewModels;

// ───────────────────────────── Alerts ─────────────────────────────

public sealed record FilterTab(string Key, string Label);

public sealed class AlertsViewModel : PageViewModel
{
    private FilterTab _filter;
    private Alert? _selected;

    public AlertsViewModel(ShellViewModel shell, Alert? select) : base(shell)
    {
        var scoped = Db.Alerts.Where(a => shell.InScope(a.Client)).ToList();
        int active = scoped.Count(a => !a.IsResolved), crit = scoped.Count(a => !a.IsResolved && a.Severity == StatusKind.Down);
        Subtitle = L.T($"{active} {Fmt.Pl(active, "aktywny", "aktywne", "aktywnych")} · {crit} {Fmt.Pl(crit, "krytyczny", "krytyczne", "krytycznych")} · ostatnie 24 h");
        Filters = new[]
        {
            new FilterTab("all", L.T($"Wszystkie {scoped.Count}")),
            new FilterTab("active", L.T($"Aktywne {active}")),
            new FilterTab("resolved", L.T($"Rozwiązane {scoped.Count - active}")),
        };
        _filter = select?.IsResolved == true ? Filters[0] : Filters[1];
        Apply();
        Selected = select != null && Items.Contains(select) ? select : Items.FirstOrDefault();

        AckCommand = new RelayCommand(Acknowledge, () => Shell.CanOperate && Selected != null && !Selected.IsResolved);
        MuteCommand = new RelayCommand(() => { if (Selected == null) return; Selected.Muted = !Selected.Muted; Shell.Save(); Shell.ShowToast(Selected.Muted ? L.T($"Wyciszono {Selected.Host} na 1 h") : L.T($"Wyłączono wyciszenie {Selected.Host}")); OnPropertyChanged(nameof(MuteText)); }, () => Selected != null);
        PingCommand = new RelayCommand(async () => await PingSelected(), () => Selected != null);
        RulesCommand = new RelayCommand(() => Shell.Navigate("settings", "Sondy"));
        DeleteCommand = new RelayCommand(() =>
        {
            if (Selected is not { } a) return;
            var i = Items.IndexOf(a);
            Db.Alerts.Remove(a);
            Shell.Save();
            Apply();
            Selected = Items.Count == 0 ? null : Items[Math.Min(i, Items.Count - 1)];
            Shell.ShowToast(L.T($"Usunięto alert {a.Host}"));
        }, () => Shell.CanOperate && Selected != null);
        ClearResolvedCommand = new RelayCommand(() =>
        {
            var n = Db.Alerts.Count(a => a.IsResolved && Shell.InScope(a.Client));
            Shell.Confirm(L.T($"Usunąć rozwiązane alerty ({n})?"), L.T("Rozwiązane alerty zostaną trwale usunięte z historii."), L.T("Usuń"), true, () =>
            {
                Db.Alerts.RemoveAll(a => a.IsResolved && Shell.InScope(a.Client));
                Shell.Save();
                Shell.Navigate("alerts");
                Shell.ShowToast(L.T($"Usunięto {n} {Fmt.Pl(n, "alert", "alerty", "alertów")}"));
            });
        }, () => Shell.CanOperate && Db.Alerts.Any(a => a.IsResolved && Shell.InScope(a.Client)));
        ClearAllCommand = new RelayCommand(() =>
        {
            var all = Db.Alerts.Where(a => Shell.InScope(a.Client)).ToList();
            var activeN = all.Count(a => !a.IsResolved);
            var scope = Shell.ClientFilter != null ? L.T($" klienta {Shell.ClientFilter}") : "";
            Shell.Confirm(L.T($"Usunąć wszystkie alerty{scope} ({all.Count})?"),
                L.T("Wszystkie alerty — także aktywne — zostaną trwale usunięte z listy. Historia w Zdarzeniach zostaje.") +
                (activeN > 0 ? L.T($" Problemy, które nadal występują ({activeN}), pojawią się ponownie przy następnym odczycie urządzeń.") : ""),
                L.T("Usuń wszystkie"), true, () =>
                {
                    var set = all.ToHashSet();
                    Db.Alerts.RemoveAll(set.Contains);
                    Shell.Save();
                    Shell.Navigate("alerts");
                    Shell.ShowToast(L.T($"Usunięto {all.Count} {Fmt.Pl(all.Count, "alert", "alerty", "alertów")}"));
                });
        }, () => Shell.CanOperate && Db.Alerts.Any(a => Shell.InScope(a.Client)));
    }

    public override string Title => L.T("Alerty");
    public override string NavKey => "alerts";
    public string Subtitle { get; }
    public IReadOnlyList<FilterTab> Filters { get; }
    public FilterTab Filter { get => _filter; set { if (Set(ref _filter, value)) { Apply(); Selected = Items.FirstOrDefault(); } } }
    public ObservableCollection<Alert> Items { get; } = new();

    public Alert? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            foreach (var p in new[] { nameof(Device), nameof(DetailSubtitle), nameof(AckText), nameof(MuteText), nameof(HasTimeline), nameof(Duration), nameof(Impact) }) OnPropertyChanged(p);
        }
    }

    public Device? Device => Selected == null ? null : Db.Devices.FirstOrDefault(d => d.Host == Selected.Host);
    public string DetailSubtitle => Selected == null ? "" :
        Device is { } d ? $"{d.Host} · {d.Model} · {d.Ip}\n{Selected.Location ?? Selected.Client}" : $"{Selected.Host}\n{Selected.Location ?? Selected.Client}";
    public string Duration => Selected?.Duration ?? Selected?.Time ?? "—";
    public string Impact => Selected?.Impact ?? L.T("1 urządzenie");
    public bool HasTimeline => Selected?.Timeline.Count > 0;
    public string AckText => Selected?.State == Fmt.ShortName(Shell.User.Name) ? L.T("Oznacz jako rozwiązany") : L.T("Potwierdź i przejmij");
    public string MuteText => Selected?.Muted == true ? L.T("Wyłącz wyciszenie") : L.T("Wycisz 1 h");

    public RelayCommand AckCommand { get; }
    public RelayCommand MuteCommand { get; }
    public RelayCommand PingCommand { get; }
    public RelayCommand RulesCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ClearResolvedCommand { get; }
    public RelayCommand ClearAllCommand { get; }

    private void Apply()
    {
        Items.Clear();
        foreach (var a in Db.Alerts.Where(a => Shell.InScope(a.Client)).Where(a => Filter.Key switch { "active" => !a.IsResolved, "resolved" => a.IsResolved, _ => true }))
            Items.Add(a);
    }

    private void Acknowledge()
    {
        if (Selected == null) return;
        var me = Fmt.ShortName(Shell.User.Name);
        var a = Selected;
        if (a.State == me)
        {
            a.Severity = StatusKind.Ok;
            a.State = "Rozwiązany";
            a.Timeline.Add(new TimelineEntry { Time = Fmt.Now, Message = L.T($"Rozwiązano ({me})"), Kind = StatusKind.Ok });
            Shell.ShowToast(L.T($"Alert {a.Host} oznaczono jako rozwiązany"));
        }
        else
        {
            a.State = me;
            a.Timeline.Add(new TimelineEntry { Time = Fmt.Now, Message = L.T($"Potwierdzono i przejęto ({me})"), Kind = StatusKind.Info });
            Shell.ShowToast(L.T($"Przejęto alert {a.Host}"));
        }
        Shell.Save();
        var keep = a;
        Apply();
        Selected = Items.Contains(keep) ? keep : Items.FirstOrDefault();
        OnPropertyChanged(nameof(AckText)); OnPropertyChanged(nameof(HasTimeline));
    }

    private async Task PingSelected()
    {
        var target = Device?.Ip;
        if (target == null) { Shell.ShowToast(L.T($"{Selected!.Host} nie ma adresu IP w inwentarzu"), true); return; }
        Shell.ShowToast($"Ping {target}…");
        using var ping = new Ping();
        int ok = 0; long total = 0;
        for (int i = 0; i < 4; i++)
        {
            try
            {
                var r = await ping.SendPingAsync(target, 1000);
                if (r.Status == IPStatus.Success) { ok++; total += r.RoundtripTime; }
            }
            catch (PingException) { }
        }
        Shell.ShowToast(ok == 0 ? L.T($"{target}: brak odpowiedzi (4/4 utracone)") : L.T($"{target}: {ok}/4 odpowiedzi · średnio {total / ok} ms"), ok == 0);
    }
}
