using System.Text.Json;
using System.Windows;
using Rackline.Infrastructure;

namespace Rackline.ViewModels;

/// <summary>
/// Ustawienia → Prometheus / Grafana (3.21): tokens for the server's <c>/metrics</c>. Same flow as the collectors: the list,
/// a new token with the ready prometheus.yml part (shown once) and removal.
/// </summary>
public sealed partial class SettingsViewModel
{
    private IReadOnlyList<CollectorRow> _metricsKeys = Array.Empty<CollectorRow>();
    private string? _metricsConfig;
    public IReadOnlyList<CollectorRow> MetricsKeys { get => _metricsKeys; private set { if (Set(ref _metricsKeys, value)) OnPropertyChanged(nameof(HasMetricsKeys)); } }
    public bool HasMetricsKeys => MetricsKeys.Count > 0;
    public string? MetricsConfig { get => _metricsConfig; private set { if (Set(ref _metricsConfig, value)) OnPropertyChanged(nameof(HasMetricsConfig)); } }
    public bool HasMetricsConfig => MetricsConfig != null;

    public RelayCommand AddMetricsKeyCommand => _addMetrics ??= new RelayCommand(AddMetricsKey, () => ShowCollectors);
    public RelayCommand RemoveMetricsKeyCommand => _removeMetrics ??= new RelayCommand(p => { if (p is CollectorRow r) RemoveMetricsKey(r); }, _ => ShowCollectors);
    public RelayCommand CopyMetricsConfigCommand => _copyMetrics ??= new RelayCommand(() =>
    {
        if (MetricsConfig is not { } c) return;
        try { Clipboard.SetText(c); Shell.ShowToast(L.T("Skopiowano konfigurację Prometheus")); }
        catch (System.Runtime.InteropServices.COMException) { Shell.ShowToast(L.T("Schowek jest zajęty — zaznacz tekst i skopiuj ręcznie."), true); }
    });
    private RelayCommand? _addMetrics, _removeMetrics, _copyMetrics;

    private async Task LoadMetricsKeysAsync()
    {
        if (Shell.Remote is not { } r || !Shell.IsAdmin) return;
        try
        {
            var list = await r.GetJsonAsync("/api/metrics-keys");
            var rows = new List<CollectorRow>();
            foreach (var k in list.EnumerateArray())
            {
                string? S(string n) => k.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var seen = k.TryGetProperty("lastSeen", out var ls) && ls.ValueKind == JsonValueKind.String ? ls.GetDateTime().ToLocalTime() : (DateTime?)null;
                var (state, text) = seen == null ? (Models.StatusKind.Muted, L.T("jeszcze nie użyty"))
                    : DateTime.Now - seen > TimeSpan.FromMinutes(15) ? (Models.StatusKind.Warn, L.T("od dawna nie pobiera"))
                    : (Models.StatusKind.Ok, L.T("pobiera dane"));
                rows.Add(new CollectorRow(S("id") ?? "", S("name") ?? "",
                    seen is { } t ? L.T($"ostatnio {t:dd.MM HH:mm}") : L.T($"utworzony {k.GetProperty("created").GetDateTime().ToLocalTime():dd.MM.yyyy}"),
                    string.Join(" · ", new[] { S("lastIp"), S("version") }.Where(x => !string.IsNullOrEmpty(x))),
                    state, text));
            }
            MetricsKeys = rows;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException) { }
    }

    /// <summary>The prometheus.yml part for a new token. Own server: its certificate is self-signed, so TLS is not verified
    /// by Prometheus (the token still travels encrypted); the cloud has a trusted certificate.</summary>
    public static string ScrapeConfig(string serverUrl, string token, bool selfSigned)
    {
        var u = new Uri(serverUrl);
        var target = u.IsDefaultPort ? u.Host + (u.Scheme == "https" ? ":443" : ":80") : $"{u.Host}:{u.Port}";
        var lines = new List<string>
        {
            "scrape_configs:",
            "  - job_name: rackline",
            "    scrape_interval: 60s",
            $"    scheme: {u.Scheme}",
            "    metrics_path: /metrics",
            "    authorization:",
            "      type: Bearer",
            $"      credentials: {token}",
        };
        if (selfSigned)
        {
            lines.Add("    tls_config:");
            lines.Add("      insecure_skip_verify: true   # " + L.T("certyfikat własnego serwera Rackline jest samopodpisany"));
        }
        lines.Add("    static_configs:");
        lines.Add($"      - targets: ['{target}']");
        return string.Join("\n", lines);
    }

    private void AddMetricsKey() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Token Prometheus"),
        L.T("Nazwij narzędzie, które będzie pobierać dane (np. „Prometheus biuro”). Token zobaczysz raz — zapisz go."), L.T("Utwórz token"),
        new[] { new FormField { Key = "name", Label = L.T("Nazwa"), Placeholder = L.T("np. Prometheus, Grafana Cloud") } },
        values =>
        {
            var name = values["name"].Trim();
            if (name.Length == 0) return L.T("Podaj nazwę tokenu.");
            _ = CreateMetricsKeyAsync(name);
            return null;
        }));

    private async Task CreateMetricsKeyAsync(string name)
    {
        if (Shell.Remote is not { } r) return;
        try
        {
            var resp = await r.PostForJsonAsync("/api/metrics-keys", new { name });
            var key = resp.GetProperty("key").GetString()!;
            MetricsConfig = ScrapeConfig(ServerAddressText.TrimEnd('/'), key, IsServerConnection && App.Client.PinnedFingerprint is { Length: > 0 });
            Shell.ShowToast(L.T($"Utworzono token {name} — skopiuj konfigurację poniżej"));
            await LoadMetricsKeysAsync();
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException or UriFormatException)
        {
            Shell.ShowToast(ex.Message, true);
        }
    }

    private void RemoveMetricsKey(CollectorRow row) => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T($"Usuń token {row.Name}"),
        L.T("Prometheus z tym tokenem od razu przestanie pobierać dane."),
        L.T("Usuń"), Array.Empty<FormField>(), values =>
        {
            _ = Task.Run(async () =>
            {
                var err = Shell.Remote is { } r ? await r.DeleteAsync($"/api/metrics-keys/{Uri.EscapeDataString(row.Id)}") : null;
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    if (err != null) Shell.ShowToast(err, true);
                    else { Shell.ShowToast(L.T($"Usunięto token {row.Name}")); MetricsConfig = null; _ = LoadMetricsKeysAsync(); }
                });
            });
            return null;
        }));
}
