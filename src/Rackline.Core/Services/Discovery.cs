using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>One host found by a scan, before it is merged into the "discovered" list.</summary>
public sealed class ScanResult
{
    public string Ip { get; init; } = "";
    public string? Mac { get; set; }
    public string? DnsName { get; set; }
    public string? SysName { get; set; }
    public string SysDescr { get; set; } = "";
    public string? CredentialId { get; set; }
    public bool SnmpOk { get; set; }
    public long? RttMs { get; set; }
    public List<string> Sources { get; } = new();
    public string Name => SysName is { Length: > 0 } s ? s.Split('.')[0] : DnsName is { Length: > 0 } d ? d.Split('.')[0] : MeshName ?? Ip;
    public bool IsGateway { get; set; }
    public bool Winbox { get; set; }
    public string? SshBanner { get; set; }
    /// <summary>Xiaomi / Redmi router model (from the MiWiFi login page), e.g. "BE6500".</summary>
    public string? XiaomiModel { get; set; }
    /// <summary>Xiaomi Mesh node: the IP of the main router that reports it (its model is in <see cref="XiaomiModel"/>).</summary>
    public string? MeshOf { get; set; }
    public string? MeshName { get; set; }
    public bool IsMikroTik => Winbox || SshBanner?.Contains("ROSSSH") == true || SysDescr.Contains("RouterOS") || Discovery.VendorFromMac(Mac) == "MikroTik";

    /// <summary>Type and model: from SNMP when it answered, otherwise a guess from gateway role / MAC vendor / name.</summary>
    public (DeviceType Type, string Model) Kind
    {
        get
        {
            if (MeshOf != null) return (DeviceType.AccessPoint, L.T($"Xiaomi {XiaomiModel} · węzeł mesh"));
            if (XiaomiModel != null) return (DeviceType.Router, "Xiaomi " + XiaomiModel);
            if (SnmpOk) return Discovery.Classify(SysDescr + " " + SysName + " " + DnsName);
            var vendor = IsMikroTik ? "MikroTik" : Discovery.VendorFromMac(Mac);
            if (IsGateway) return (DeviceType.Router, vendor != null ? L.T($"{vendor} · brama sieci") : L.T("brama sieci"));
            if (IsMikroTik) return (DeviceType.Router, Winbox ? "MikroTik (Winbox)" : SshBanner?.Contains("ROSSSH") == true ? "MikroTik (SSH)" : L.T("MikroTik (wg adresu MAC)"));
            if (SshBanner?.Contains("OpenSSH") == true) return (DeviceType.Server, SshBanner.Replace("SSH-2.0-", ""));
            if (vendor == "Ubiquiti") return (DeviceType.AccessPoint, L.T("Ubiquiti (wg adresu MAC)"));
            var (type, _) = Discovery.Classify(DnsName ?? "");
            return (type, vendor ?? "");
        }
    }

    /// <summary>True when the type is only a guess (no SNMP answer and no gateway / vendor hint).</summary>
    public bool TypeUnknown => !SnmpOk && XiaomiModel == null && !IsGateway && !IsMikroTik && SshBanner == null && Discovery.VendorFromMac(Mac) == null && Discovery.Classify(DnsName ?? "").Type == DeviceType.Server;
}

/// <summary>
/// Finds devices that are not in the inventory yet: ping sweep + ARP cache of the configured ranges
/// (by default the local subnets of this computer), SNMP identification with the vault credentials,
/// and neighbours reported over LLDP / CDP by monitored devices.
/// </summary>
public sealed class Discovery
{
    private readonly LocalStore _store;
    private readonly IUiContext _ui;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Discovery(LocalStore store, IUiContext ui)
    {
        _store = store;
        _ui = ui;
    }

    /// <summary>Raised on the UI thread after a discovery round; argument = number of newly found devices.</summary>
    public event Action<int>? Completed;
    public bool IsRunning { get; private set; }
    public string Progress { get; private set; } = "";

    // ── Networks ────────────────────────────────────────────────

    /// <summary>IPv4 subnets of this computer's active network adapters (largest scanned block: /22).</summary>
    public static List<string> LocalSubnets()
    {
        var list = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var props = nic.GetIPProperties();
            if (props.GatewayAddresses.Count == 0 && nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet) continue;
            foreach (var u in props.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                var b = u.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // APIPA
                var prefix = Math.Max(u.PrefixLength, 22);
                var cidr = $"{Network(u.Address, prefix)}/{prefix}";
                if (!list.Contains(cidr)) list.Add(cidr);
            }
        }
        return list;
    }

    private static IPAddress Network(IPAddress ip, int prefix)
    {
        var v = ToUInt(ip) & (prefix == 0 ? 0 : uint.MaxValue << (32 - prefix));
        return FromUInt(v);
    }

    private static uint ToUInt(IPAddress ip) { var b = ip.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    private static IPAddress FromUInt(uint v) => new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    /// <summary>Parses "a.b.c.d/nn" (prefix 20–32) or a single IP. Returns null when invalid.</summary>
    public static List<string>? Hosts(string cidr, out string? error)
    {
        error = null;
        var parts = cidr.Trim().Split('/');
        if (!IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) { error = L.T("Podaj sieć IPv4, np. 192.168.1.0/24."); return null; }
        var prefix = 32;
        if (parts.Length > 1 && (!int.TryParse(parts[1], out prefix) || prefix is < 0 or > 32)) { error = L.T("Nieprawidłowa maska (np. /24)."); return null; }
        if (prefix < 20) { error = L.T("Zakres zbyt duży — maksymalnie /20 (4094 adresy)."); return null; }
        var net = ToUInt(Network(ip, prefix));
        var size = 1u << (32 - prefix);
        if (prefix >= 31) return Enumerable.Range(0, (int)size).Select(i => FromUInt(net + (uint)i).ToString()).ToList();
        return Enumerable.Range(1, (int)size - 2).Select(i => FromUInt(net + (uint)i).ToString()).ToList();
    }

    private static readonly Regex ArpLine = new(@"^\s*(\d{1,3}(?:\.\d{1,3}){3})\s+([0-9a-fA-F]{2}(?:[-:][0-9a-fA-F]{2}){5})\s", RegexOptions.Multiline);

    /// <summary>Windows ARP cache (IP → MAC), without broadcast / multicast entries.</summary>
    public static Dictionary<string, string> ArpCache()
    {
        var map = new Dictionary<string, string>();
        try
        {
            using var p = Process.Start(new ProcessStartInfo("arp", "-a") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (Match m in ArpLine.Matches(text))
            {
                var mac = m.Groups[2].Value.Replace('-', ':').ToLowerInvariant();
                if (mac == "ff:ff:ff:ff:ff:ff" || mac.StartsWith("01:00:5e") || mac == "00:00:00:00:00:00") continue;
                map[m.Groups[1].Value] = mac;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return map;
    }

    private static HashSet<string> OwnAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => u.Address.ToString()).ToHashSet();

    // ── Scan ───────────────────────────────────────────────────

    /// <summary>
    /// Scans one range: ping sweep, ARP cache, reverse DNS and SNMP identification.
    /// <paramref name="onProgress"/> receives (done, total).
    /// </summary>
    public static async Task<List<ScanResult>> ScanAsync(string cidr, IReadOnlyList<CredentialProfile> creds, int snmpPort,
        Action<int, int>? onProgress, CancellationToken ct)
    {
        var hosts = Hosts(cidr, out var error) ?? throw new ArgumentException(error);
        var own = OwnAddresses();
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, ScanResult>();
        int done = 0;
        using var gate = new SemaphoreSlim(64);

        await Task.WhenAll(hosts.Select(async h =>
        {
            await gate.WaitAsync(ct);
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(h, 600);
                if (reply.Status == IPStatus.Success && !own.Contains(h))
                {
                    var r = results.GetOrAdd(h, ip => new ScanResult { Ip = ip });
                    r.RttMs = reply.RoundtripTime;
                    lock (r.Sources) r.Sources.Add("ping");
                }
            }
            catch (PingException) { }
            finally
            {
                gate.Release();
                onProgress?.Invoke(Interlocked.Increment(ref done), hosts.Count + 1);
            }
        }));

        // Hosts that block ICMP still answer ARP — the sweep has filled the cache.
        var inRange = hosts.ToHashSet();
        foreach (var (ip, mac) in ArpCache())
        {
            if (!inRange.Contains(ip) || own.Contains(ip)) continue;
            var r = results.GetOrAdd(ip, x => new ScanResult { Ip = x });
            r.Mac = mac;
            lock (r.Sources) if (!r.Sources.Contains("ping")) r.Sources.Add("ARP");
        }

        var gateways = Gateways();
        foreach (var r in results.Values) r.IsGateway = gateways.Contains(r.Ip);
        await Task.WhenAll(results.Values.Select(r => IdentifyAsync(r, creds, snmpPort, ct, probePorts: true)));
        // Gateways without SNMP: Xiaomi / Redmi routers expose their model on the MiWiFi login page.
        await Task.WhenAll(results.Values.Where(r => r.IsGateway && !r.SnmpOk).Select(async r =>
        {
            if (await XiaomiRouter.ProbeAsync(r.Ip, 3000, ct) is { } page) r.XiaomiModel = XiaomiRouter.ModelName(page.Hardware);
        }));
        // Xiaomi Mesh: the main router lists its nodes (they mostly answer only to ping).
        foreach (var gw in results.Values.Where(r => r.XiaomiModel != null && r.MeshOf == null).ToList())
            foreach (var node in await XiaomiRouter.MeshNodesAsync(gw.Ip, 3000, ct))
            {
                if (!inRange.Contains(node.Ip) || own.Contains(node.Ip)) continue;
                var r = results.GetOrAdd(node.Ip, x => new ScanResult { Ip = x });
                r.XiaomiModel = node.Model;
                r.MeshOf = gw.Ip;
                r.MeshName = node.Name;
                lock (r.Sources) r.Sources.Add("Mesh Xiaomi");
            }
        onProgress?.Invoke(hosts.Count + 1, hosts.Count + 1);
        return results.Values.OrderBy(r => ToUInt(IPAddress.Parse(r.Ip))).ToList();
    }

    /// <summary>Reverse DNS + SNMP sysDescr/sysName with each vault credential (then "public").</summary>
    public static async Task IdentifyAsync(ScanResult r, IReadOnlyList<CredentialProfile> creds, int snmpPort, CancellationToken ct,
        bool skipDns = false, bool tryPublic = true, bool probePorts = false)
    {
        if (!skipDns)
        {
            var dns = Dns.GetHostEntryAsync(r.Ip);
            if (await Task.WhenAny(dns, Task.Delay(1500, ct)) == dns && dns.Status == TaskStatus.RanToCompletion && dns.Result.HostName != r.Ip)
                r.DnsName = dns.Result.HostName;
        }
        if (probePorts)
        {
            // Cheap hints for hosts without SNMP: Winbox port = MikroTik, SSH banner reveals the system.
            var winbox = Detect.PortOpenAsync(r.Ip, 8291, 700, ct);
            var banner = Detect.BannerAsync(r.Ip, 22, 1200, ct);
            r.Winbox = await winbox;
            r.SshBanner = await banner;
            lock (r.Sources)
            {
                if (r.Winbox) r.Sources.Add("Winbox");
                if (r.SshBanner != null) r.Sources.Add("SSH");
            }
        }

        var attempts = creds.Where(c => c.SnmpVersion == "v3" || c.CommunityEnc != null).Cast<CredentialProfile?>().ToList();
        if (tryPublic) attempts.Add(null);
        foreach (var cred in attempts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var vars = await Task.Run(() => new SnmpSession(r.Ip, snmpPort, cred, 900).Walk("1.3.6.1.2.1.1"), ct);
                var map = vars.Where(v => v.IsValue()).ToDictionary(v => v.Id.ToString(), v => v);
                if (map.Count == 0) continue;
                r.SnmpOk = true;
                r.CredentialId = cred?.Id;
                r.SysDescr = map.TryGetValue("1.3.6.1.2.1.1.1.0", out var d) ? d.Text().Trim() : "";
                r.SysName = map.TryGetValue("1.3.6.1.2.1.1.5.0", out var n) ? n.Text().Trim() : null;
                lock (r.Sources) r.Sources.Add("SNMP");
                return;
            }
            catch (Exception ex) when (ex is Lextm.SharpSnmpLib.Messaging.TimeoutException or SnmpException or SocketException or SnmpAccessException or Lextm.SharpSnmpLib.Security.DecryptionException) { }
        }
    }

    // MAC prefixes (OUI) of network-gear vendors common in MSP networks — only a hint for hosts without SNMP.
    private static readonly Dictionary<string, string> Oui = new(StringComparer.OrdinalIgnoreCase)
    {
        // MikroTik
        ["4c:5e:0c"] = "MikroTik", ["64:d1:54"] = "MikroTik", ["6c:3b:6b"] = "MikroTik", ["74:4d:28"] = "MikroTik", ["b8:69:f4"] = "MikroTik",
        ["cc:2d:e0"] = "MikroTik", ["d4:ca:6d"] = "MikroTik", ["dc:2c:6e"] = "MikroTik", ["e4:8d:8c"] = "MikroTik", ["2c:c8:1b"] = "MikroTik",
        ["48:8f:5a"] = "MikroTik", ["18:fd:74"] = "MikroTik", ["c4:ad:34"] = "MikroTik", ["08:55:31"] = "MikroTik", ["78:9a:18"] = "MikroTik",
        ["d4:01:c3"] = "MikroTik", ["48:a9:8a"] = "MikroTik",
        ["e0:1a:ea"] = "Allied Telesis", ["00:09:41"] = "Allied Telesis", ["00:15:77"] = "Allied Telesis", ["00:1a:eb"] = "Allied Telesis",
        ["00:00:cd"] = "Allied Telesis", ["00:00:f4"] = "Allied Telesis", ["ec:cd:6d"] = "Allied Telesis",
        // Ubiquiti
        ["24:a4:3c"] = "Ubiquiti", ["44:d9:e7"] = "Ubiquiti", ["68:72:51"] = "Ubiquiti", ["74:83:c2"] = "Ubiquiti", ["78:8a:20"] = "Ubiquiti",
        ["80:2a:a8"] = "Ubiquiti", ["b4:fb:e4"] = "Ubiquiti", ["e0:63:da"] = "Ubiquiti", ["f0:9f:c2"] = "Ubiquiti", ["fc:ec:da"] = "Ubiquiti",
        ["18:e8:29"] = "Ubiquiti", ["74:ac:b9"] = "Ubiquiti", ["24:5a:4c"] = "Ubiquiti", ["60:22:32"] = "Ubiquiti", ["70:a7:41"] = "Ubiquiti",
        ["9c:05:d6"] = "Ubiquiti", ["d8:b3:70"] = "Ubiquiti", ["e4:38:83"] = "Ubiquiti",
    };

    public static string? VendorFromMac(string? mac) => mac is { Length: >= 8 } && Oui.TryGetValue(mac[..8], out var v) ? v : null;

    /// <summary>Default gateways of this computer's adapters.</summary>
    public static HashSet<string> Gateways() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses).Select(g => g.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).Select(a => a.ToString()).ToHashSet();

    /// <summary>Device type and short model from sysDescr / platform / names.</summary>
    public static (DeviceType Type, string Model) Classify(string text)
    {
        var t = text.ToLowerInvariant();
        var model = text.Split('\n', '\r').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
        if (model.Length > 48) model = model[..48] + "…";
        bool Has(params string[] words) => words.Any(t.Contains);

        if (Has("routeros", "mikrotik")) return (Has("crs", "css", "switch") ? DeviceType.Switch : DeviceType.Router, model);
        if (Has("u6-", "uap", "unifi ap", "access point", "aironet", "airmax", "wap", "omada eap", "eap2", "eap6", " ap ")) return (DeviceType.AccessPoint, model);
        if (Has("catalyst", "cat9k", "c9300", "c9200", "c2960", "nexus", "switch", "procurve", "aruba", "aos-cx", "ex2300", "ex3400", "ex4", "usw", "sg3", "cbs", "tl-sg", "sw-")) return (DeviceType.Switch, model);
        if (Has("isr", "asr", "router", "srx", "fortigate", "fortios", "fgt", "pfsense", "opnsense", "edgeos", "edgerouter", "udm", "usg", "gateway", "rt-", "fw-")) return (DeviceType.Router, model);
        return (DeviceType.Server, model);
    }

    // ── Background discovery ───────────────────────────────────

    public bool IsDue
    {
        get
        {
            var s = _store.Db.Settings;
            return s.DiscoveryEnabled && (s.LastDiscovery == null || DateTime.Now - s.LastDiscovery >= TimeSpan.FromMinutes(Math.Max(5, s.DiscoveryIntervalMinutes)));
        }
    }

    /// <summary>Scans all configured ranges and merges new devices into the "discovered" list.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return 0;
        try
        {
            IsRunning = true;
            var (ranges, creds, inventory) = await _ui.InvokeAsync(() =>
            {
                var s = _store.Db.Settings;
                var r = new List<(string Cidr, string? Client)>();
                if (s.DiscoveryLocalSubnets) r.AddRange(LocalSubnets().Select(c => (c, (string?)null)));
                r.AddRange(s.DiscoveryRanges.Where(x => x.Enabled).Select(x => (x.Cidr, x.Client)));
                return (r.DistinctBy(x => x.Item1).ToList(), _store.Db.Credentials.ToList(), _store.Db.Devices.Select(d => d.Ip).ToHashSet());
            });

            var found = new List<(ScanResult R, string? Client)>();
            foreach (var (cidr, client) in ranges)
            {
                Progress = L.T($"Skanowanie {cidr}…");
                try { found.AddRange((await ScanAsync(cidr, creds, 161, null, ct)).Select(r => (r, client))); }
                catch (ArgumentException) { }
            }

            var added = await _ui.InvokeAsync(() => Merge(found));
            Progress = "";
            await _ui.InvokeAsync(() =>
            {
                _store.Db.Settings.LastDiscovery = DateTime.Now;
                _store.Save();
                Completed?.Invoke(added);
            });
            return added;
        }
        finally
        {
            IsRunning = false;
            _gate.Release();
        }
    }

    /// <summary>Merges scan results and LLDP/CDP neighbours into Db.Discovered (UI thread). Returns the number of new entries.</summary>
    private int Merge(List<(ScanResult R, string? Client)> found)
    {
        var db = _store.Db;
        var inventoryIps = db.Devices.Select(d => d.Ip).ToHashSet();
        var inventoryNames = db.Devices.Select(d => d.Host.ToLowerInvariant()).ToHashSet();
        int added = 0;

        DiscoveredDevice Upsert(string ip, string? mac)
        {
            var e = db.Discovered.FirstOrDefault(x => x.Ip == ip) ?? (mac != null ? db.Discovered.FirstOrDefault(x => x.Mac == mac) : null);
            if (e == null)
            {
                e = new DiscoveredDevice { Ip = ip, FirstSeen = DateTime.Now };
                db.Discovered.Add(e);
                added++;
            }
            e.Ip = ip;
            e.LastSeen = DateTime.Now;
            if (mac != null) e.Mac = mac;
            return e;
        }

        foreach (var (r, client) in found)
        {
            if (inventoryIps.Contains(r.Ip) || inventoryNames.Contains(r.Name.ToLowerInvariant())) continue;
            var e = Upsert(r.Ip, r.Mac);
            e.Name = r.Name;
            var (type, model) = r.Kind;
            if (r.SnmpOk) { e.Type = type; e.Model = model; e.SysDescr = r.SysDescr; e.CredentialId = r.CredentialId; e.SnmpOk = true; e.TypeUnknown = false; }
            else if (!e.SnmpOk) { e.Type = type; e.Model = model; e.TypeUnknown = r.TypeUnknown; }
            e.Source = string.Join(", ", r.Sources.Distinct());
            e.Client ??= client;
        }

        // Neighbours reported by monitored devices (LLDP / CDP / MNDP) with a management IP.
        foreach (var d in db.Devices.Where(d => d.Live != null))
            foreach (var nb in d.Live!.Neighbors.Where(n => n.Ip != null))
            {
                if (inventoryIps.Contains(nb.Ip!) || inventoryNames.Contains(nb.Name.Split('.')[0].ToLowerInvariant())) continue;
                var e = Upsert(nb.Ip!, nb.Mac);
                if (e.Name.Length == 0 || e.Name == e.Ip) e.Name = nb.Name.Split('.')[0];
                if (!e.SnmpOk && nb.Protocol == "Mesh") { e.Type = DeviceType.AccessPoint; e.Model = L.T($"{nb.Platform} · węzeł mesh"); e.TypeUnknown = false; }
                else if (!e.SnmpOk) { var (type, model) = Classify(nb.Platform + " " + nb.Name); e.Type = type; e.Model = nb.Platform.Length > 0 ? nb.Platform : model; e.TypeUnknown = false; }
                if (!e.Source.Contains(nb.Protocol)) e.Source = string.Join(", ", new[] { e.Source, nb.Protocol }.Where(s => s.Length > 0));
                e.SeenBy = $"{d.Host} {nb.LocalPort}".Trim();
                e.Client ??= d.Client;
            }

        // Forget entries that joined the inventory or were not seen for 30 days.
        db.Discovered.RemoveAll(x => inventoryIps.Contains(x.Ip) || x.LastSeen < DateTime.Now.AddDays(-30));
        return added;
    }
}
