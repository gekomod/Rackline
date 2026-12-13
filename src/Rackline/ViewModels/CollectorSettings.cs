using System.Text.Json;
using System.Windows;
using Rackline.Infrastructure;

namespace Rackline.ViewModels;

/// <summary>A collector on the list in Ustawienia → Serwer / Chmura Rackline.</summary>
public sealed record CollectorRow(string Id, string Name, string Seen, string Detail, Models.StatusKind State, string StateText);

/// <summary>
/// Ustawienia → Kolektory (3.20): a collector in the company's network polls its devices for the cloud (or for a Rackline
/// Server in another site). Here: the list, a new key with the ready command (shown once) and removal.
/// </summary>
public sealed partial class SettingsViewModel
{
    private IReadOnlyList<CollectorRow> _collectors = Array.Empty<CollectorRow>();
    private string? _collectorCommand;
    public IReadOnlyList<CollectorRow> Collectors { get => _collectors; private set { if (Set(ref _collectors, value)) OnPropertyChanged(nameof(HasCollectors)); } }
    public bool HasCollectors => Collectors.Count > 0;
    public bool ShowCollectors => Shell.IsRemote && Shell.IsAdmin;
    /// <summary>The command of a key just made (its secret is shown only now).</summary>
    public string? CollectorCommand { get => _collectorCommand; private set { if (Set(ref _collectorCommand, value)) OnPropertyChanged(nameof(HasCollectorCommand)); } }
    public bool HasCollectorCommand => CollectorCommand != null;
    /// <summary>3.21.1: LAN addresses the collectors reported, most recently seen first (NetFlow / sFlow target in the cloud).</summary>
    public static IReadOnlyList<string> CollectorLanIps { get; private set; } = Array.Empty<string>();
    public string CollectorsIntro => IsCloud
        ? L.T("Chmura nie łączy się z Twoją siecią: kolektor (mały program na komputerze lub serwerze w firmie, np. w Dockerze) odpytuje urządzenia i wysyła odczyty tutaj. Bez kolektora urządzenia w chmurze nie są monitorowane.")
        : L.T("Kolektor odpytuje urządzenia w innej lokalizacji (oddział, klient) i wysyła odczyty do tego serwera — bez VPN i przekierowań portów do tamtej sieci.");

    public RelayCommand AddCollectorCommand => _addCollector ??= new RelayCommand(AddCollector, () => ShowCollectors);
    public RelayCommand RemoveCollectorCommand => _removeCollector ??= new RelayCommand(p => { if (p is CollectorRow r) RemoveCollector(r); }, _ => ShowCollectors);
    public RelayCommand CopyCollectorCommand => _copyCollector ??= new RelayCommand(() =>
    {
        if (CollectorCommand is not { } c) return;
        try { Clipboard.SetText(c); Shell.ShowToast(L.T("Skopiowano polecenie kolektora")); }
        catch (System.Runtime.InteropServices.COMException) { Shell.ShowToast(L.T("Schowek jest zajęty — zaznacz tekst i skopiuj ręcznie."), true); }
    });
    public RelayCommand RefreshCollectorsCommand => _refreshCollectors ??= new RelayCommand(() => _ = LoadCollectorsAsync());
    private RelayCommand? _addCollector, _removeCollector, _copyCollector, _refreshCollectors;

    private async Task LoadCollectorsAsync()
    {
        if (Shell.Remote is not { } r || !Shell.IsAdmin) return;
        try
        {
            var list = await r.GetJsonAsync("/api/collectors");
            var rows = new List<CollectorRow>();
            foreach (var c in list.EnumerateArray())
            {
                string? S(string n) => c.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var seen = c.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String ? ls.GetDateTime().ToLocalTime() : (DateTime?)null;
                var devices = c.GetProperty("devices").GetInt32();
                var failed = c.GetProperty("failed").GetInt32();
                var (state, text) = seen == null ? (Models.StatusKind.Muted, L.T("czeka na pierwsze połączenie"))
                    : DateTime.Now - seen > TimeSpan.FromMinutes(10) ? (Models.StatusKind.Down, L.T("nie odzywa się"))
                    : failed > 0 ? (Models.StatusKind.Warn, L.T($"{failed} z {devices} urządzeń nie odpowiada"))
                    : (Models.StatusKind.Ok, L.T("działa"));
                rows.Add(new CollectorRow(S("id") ?? "", S("name") ?? "",
                    seen is { } t ? L.T($"ostatnio {t:dd.MM HH:mm}") : L.T("jeszcze nie łączył się"),
                    string.Join(" · ", new[] { S("machine"), S("lanIp") is { } lan ? L.T($"w sieci {lan}") : null, S("lastIp"), S("version") is { } v ? "v" + v : null, seen != null ? L.T($"{devices} urządzeń") : null }.Where(x => !string.IsNullOrEmpty(x))),
                    state, text));
            }
            Collectors = rows;
            CollectorLanIps = list.EnumerateArray().Where(c => c.TryGetProperty("lanIp", out var l) && l.ValueKind == JsonValueKind.String)
                .OrderByDescending(c => c.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String ? ls.GetDateTime() : DateTime.MinValue)
                .Select(c => c.GetProperty("lanIp").GetString()!).ToList();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException) { }
    }

    private void AddCollector() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Dodaj kolektor"),
        L.T("Nazwij miejsce, w którym będzie działał (np. „Biuro Kraków”). Klucz i polecenie uruchomienia zobaczysz raz — zapisz je."), L.T("Utwórz klucz"),
        new[] { new FormField { Key = "name", Label = L.T("Nazwa"), Placeholder = L.T("np. Biuro, Magazyn, Klient X") } },
        values =>
        {
            var name = values["name"].Trim();
            if (name.Length == 0) return L.T("Podaj nazwę kolektora.");
            _ = CreateCollectorAsync(name);
            return null;
        }));

    private async Task CreateCollectorAsync(string name)
    {
        if (Shell.Remote is not { } r) return;
        try
        {
            var resp = await r.PostForJsonAsync("/api/collectors", new { name });
            var key = resp.GetProperty("key").GetString()!;
            var url = ServerAddressText.TrimEnd('/');
            var pin = IsServerConnection && App.Client.PinnedFingerprint is { Length: > 0 } fp ? fp : null;
            var env = $"-e RACKLINE_COLLECTOR_URL={url} -e RACKLINE_COLLECTOR_KEY={key}" + (pin != null ? $" -e RACKLINE_COLLECTOR_FINGERPRINT={pin}" : "");
            CollectorCommand =
                L.T("Docker (Linux, Synology, Raspberry Pi):") + "\n" +
                $"docker run -d --name rackline-collector --restart unless-stopped --no-healthcheck --network host {env} rackline-server:{AppInfo.Version} collector" + "\n\n" +
                L.T("Albo program rackline-server (Windows / Linux):") + "\n" +
                $"rackline-server collector --url {url} --key {key}" + (pin != null ? $" --fingerprint {pin}" : "");
            Shell.ShowToast(L.T($"Utworzono kolektor {name} — skopiuj polecenie poniżej"));
            await LoadCollectorsAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            Shell.ShowToast(ex.Message, true);
        }
    }

    private void RemoveCollector(CollectorRow row) => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Usuń kolektor {row.Name}"),
        L.T("Jego klucz przestanie działać od razu, a urządzenia z tamtej sieci nie będą odpytywane, dopóki nie uruchomisz kolektora z nowym kluczem."),
        L.T("Usuń"), Array.Empty<FormField>(), values =>
        {
            _ = Task.Run(async () =>
            {
                var err = Shell.Remote is { } r ? await r.DeleteAsync($"/api/collectors/{Uri.EscapeDataString(row.Id)}") : null;
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (err != null) Shell.ShowToast(err, true);
                    else { Shell.ShowToast(L.T($"Usunięto kolektor {row.Name}")); CollectorCommand = null; _ = LoadCollectorsAsync(); }
                });
            });
            return null;
        }));
}
