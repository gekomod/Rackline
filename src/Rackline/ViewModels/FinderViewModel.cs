using System.Net;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record FinderPlace(string Where, string Port, string How, string Seen, bool Uplink, bool Current, Device? Device)
{
    /// <summary>How, translated for display (How itself stays Polish: it is matched when sorting).</summary>
    public string HowText { get; init; } = How;
}
public sealed record FinderResult(string Mac, string Vendor, string Ips, string Names, Device? Inventory, IReadOnlyList<FinderPlace> Places, string Summary)
{
    public bool InInventory => Inventory != null;
    public string InventoryText => Inventory != null ? L.T($"w inwentarzu: {Inventory.Host}") : L.T("spoza inwentarza");
}

/// <summary>"Where is this device?": MAC / IP / name → switch port, router ARP, Wi-Fi client, since when.</summary>
public sealed class FinderViewModel : PageViewModel
{
    private string _query;
    private static readonly Regex MacFull = new(@"^([0-9a-f]{2})[:\-\.]?([0-9a-f]{2})[:\-\.]?([0-9a-f]{2})[:\-\.]?([0-9a-f]{2})[:\-\.]?([0-9a-f]{2})[:\-\.]?([0-9a-f]{2})$", RegexOptions.IgnoreCase);
    private static readonly Regex MacCisco = new(@"^([0-9a-f]{4})\.([0-9a-f]{4})\.([0-9a-f]{4})$", RegexOptions.IgnoreCase);
    private static readonly Regex MacPartial = new(@"^[0-9a-f]{2}([:\-][0-9a-f]{2}){1,4}$", RegexOptions.IgnoreCase);

    public FinderViewModel(ShellViewModel shell, string? query) : base(shell)
    {
        _query = query ?? "";
        SearchCommand = new RelayCommand(Run);
        OpenDeviceCommand = new RelayCommand(p => { if (p is Device d) Shell.Navigate("device", d); });
        if (_query.Length > 0) Run();
    }

    public override string Title => L.T("Wyszukaj MAC / IP");
    public override string NavKey => "finder";
    public string Query { get => _query; set => Set(ref _query, value); }
    public IReadOnlyList<FinderResult> Results { get; private set; } = Array.Empty<FinderResult>();
    public string Status { get; private set; } = L.T("Wpisz adres MAC (dowolny format, także fragment), adres IP albo nazwę urządzenia.");
    public RelayCommand SearchCommand { get; }
    public RelayCommand OpenDeviceCommand { get; }

    public static bool LooksLikeAddress(string q) => IPAddress.TryParse(q.Trim(), out _) || MacFull.IsMatch(q.Trim()) || MacCisco.IsMatch(q.Trim()) || MacPartial.IsMatch(q.Trim());

    /// <summary>Any MAC notation (aa:bb…, aa-bb…, aabb.ccdd.eeff, aabbccddeeff) → aa:bb:cc:dd:ee:ff; partial → lower-case with colons.</summary>
    public static string? NormalizeMac(string q)
    {
        q = q.Trim().ToLowerInvariant();
        if (MacCisco.Match(q) is { Success: true } c) q = string.Concat(c.Groups[1].Value, c.Groups[2].Value, c.Groups[3].Value);
        if (MacFull.Match(q) is { Success: true } m) return string.Join(":", Enumerable.Range(1, 6).Select(i => m.Groups[i].Value));
        if (MacPartial.IsMatch(q)) return q.Replace('-', ':');
        return null;
    }

    private void Run()
    {
        var q = Query.Trim();
        if (q.Length < 2) { Results = Array.Empty<FinderResult>(); Status = L.T("Wpisz co najmniej 2 znaki."); Raise(); return; }
        var mac = NormalizeMac(q);
        var ip = IPAddress.TryParse(q, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? q : null;
        var name = mac == null && ip == null ? q : null;

        var sightings = Hub.History.FindSightings(mac, ip, name);
        // Also this computer's ARP cache and the discovery list.
        var arp = Discovery.ArpCache();
        var extra = new List<HistoryStore.Sighting>();
        foreach (var (aIp, aMac) in arp.Where(kv => (ip != null && kv.Key == ip) || (mac != null && kv.Value.Contains(mac))))
            extra.Add(new HistoryStore.Sighting(aMac, aIp, "ten komputer", "", "ARP Windows", null, DateTime.Now, DateTime.Now, 0));
        foreach (var d in Db.Discovered.Where(x => x.Mac != null && ((ip != null && x.Ip == ip) || (mac != null && x.Mac!.Contains(mac)) || (name != null && x.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))))
            extra.Add(new HistoryStore.Sighting(d.Mac!.ToLowerInvariant(), d.Ip, "wykrywanie sieci", "", d.Source, d.Name.Length > 0 && d.Name != d.Ip ? d.Name : null, d.FirstSeen, d.LastSeen, 0));
        // Inventory devices by name / IP (even without a known MAC).
        var inventoryHits = Db.Devices.Where(d => !d.IsDemo && Shell.InScope(d.Client) &&
            ((ip != null && d.Ip == ip) || (name != null && (d.Host.Contains(name, StringComparison.OrdinalIgnoreCase) || d.Ip.Contains(name))) || (mac != null && (d.Mac?.Contains(mac) == true || d.Live?.OwnMacs.Any(m => m.Contains(mac)) == true))))
            .ToList();
        foreach (var d in inventoryHits)
            if (WakeOnLan.MacFor(Db, d) is { } dm && !sightings.Concat(extra).Any(s => s.Mac == dm))
                extra.Add(new HistoryStore.Sighting(dm, d.Ip, d.Host, "", "inwentarz", d.Host, DateTime.Now, DateTime.Now, 0));

        var all = sightings.Concat(extra).ToList();
        // When searching by IP / name, include everything else known about the MACs found.
        foreach (var m in all.Select(s => s.Mac).Distinct().ToList())
            all.AddRange(Hub.History.FindSightings(m, null, null).Where(s => !all.Contains(s)));

        var devicesByHost = Db.Devices.ToDictionary(d => d.Host, d => d, StringComparer.OrdinalIgnoreCase);
        Results = all.GroupBy(s => s.Mac).Select(g =>
        {
            var m = g.Key;
            var ips = g.Select(s => s.Ip).Where(x => x.Length > 0).Distinct().ToList();
            var inv = Db.Devices.FirstOrDefault(d => !d.IsDemo && (ips.Contains(d.Ip) || d.Mac == m || d.Live?.OwnMacs.Contains(m) == true));
            var newest = g.Max(s => s.Last);
            var places = g.Where(s => s.Source != "inwentarz" || g.Count() == 1)
                .GroupBy(s => (s.SeenBy, s.Port)).Select(p =>
                {
                    var s = p.OrderByDescending(x => x.Last).First();
                    var first = p.Min(x => x.First);
                    var uplink = s.PortMacs > 5 && s.Source == "tablica MAC";
                    var current = (newest - s.Last).TotalMinutes < 15;
                    return new FinderPlace(s.SeenBy, s.Port.Length > 0 ? s.Port : "—", s.Source + (uplink ? $" · łącze w górę ({s.PortMacs} adresów)" : ""),
                        L.T($"od {first:dd.MM.yyyy HH:mm} · ostatnio {Ago(s.Last)}"), uplink, current, devicesByHost.GetValueOrDefault(s.SeenBy))
                    { HowText = L.T(s.Source) + (uplink ? L.T($" · łącze w górę ({s.PortMacs} adresów)") : "") };
                })
                // Most precise first: access port on a switch, then router clients, then ARP.
                .OrderByDescending(p => p.Current).ThenBy(p => p.How.StartsWith("tablica MAC") && !p.Uplink ? 0 : p.How.StartsWith("klient") ? 1 : p.Uplink ? 3 : 2)
                .ToList();
            var access = places.FirstOrDefault(p => p.How.StartsWith("tablica MAC") && !p.Uplink && p.Current);
            var summary = access != null ? L.T($"Podłączone do {L.T(access.Where)}, port {access.Port}")
                : places.FirstOrDefault(p => p.How.StartsWith("klient") && p.Current) is { } wifi ? L.T($"Klient routera {L.T(wifi.Where)} ({wifi.Port})")
                : places.FirstOrDefault() is { } any ? L.T($"Widziane przez {L.T(any.Where)}") : "";
            return new FinderResult(m.ToUpperInvariant(), Discovery.VendorFromMac(m) ?? L.T("producent nieznany"), ips.Count > 0 ? string.Join(", ", ips) : "—",
                string.Join(", ", g.Select(s => s.Name).Where(n => n is { Length: > 0 }).Distinct()), inv, places, summary);
        }).Where(r => r.Inventory == null || Shell.InScope(r.Inventory.Client) || Shell.AllowedClients == null)
          .OrderByDescending(r => r.Places.Any(p => p.Current)).ToList();

        Status = Results.Count == 0
            ? L.T("Nic nie znaleziono. Dane zbierają się przy odczytach routerów i switchy (ARP, tablice MAC, klienci) — urządzenie musi być widziane przez coś w inwentarzu.")
            : $"{Results.Count} {Fmt.Pl(Results.Count, "wynik", "wyniki", "wyników")}";
        Raise();
    }

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        return d.TotalMinutes < 2 ? L.T("teraz") : d.TotalHours < 1 ? L.T($"{(int)d.TotalMinutes} min temu") : d.TotalDays < 1 ? L.T($"{(int)d.TotalHours} h temu") : t.ToString("dd.MM HH:mm");
    }

    private void Raise() { OnPropertyChanged(nameof(Results)); OnPropertyChanged(nameof(Status)); }
}
