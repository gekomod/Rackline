using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Hypervisors (Access "hv"): Proxmox VE (REST API :8006), VMware ESXi / vCenter (vSphere Web Services, SOAP /sdk) and
/// Microsoft Hyper-V (WMI root\virtualization\v2). Host CPU / memory go to <see cref="DeviceLive.Cpu"/> /
/// <see cref="DeviceLive.Memory"/>, virtual machines become components of kind "vm", datastores / storages "vol".
/// HTTPS certificates are trusted on first use and pinned, like the other HTTPS APIs.
/// </summary>
public static class HypervisorProbe
{
    public static string KindLabel(string? kind) => kind switch { "proxmox" => "Proxmox VE", "vmware" => "VMware ESXi / vCenter", "hyperv" => "Hyper-V", _ => L.T("hiperwizor") };
    public static int DefaultPort(string? kind) => kind == "proxmox" ? 8006 : 443;

    /// <summary>Hyper-V is read over WMI, which exists only on Windows (a Rackline Server on Linux cannot monitor it).</summary>
    internal static Func<bool> IsWindows = OperatingSystem.IsWindows;

    public static async Task<DeviceProbe.Result> CollectAsync(Device d, CredentialProfile? cred, Action<string> onTrusted, int timeoutMs)
    {
        var user = cred?.Username ?? "";
        var pass = Secrets.Unprotect(cred?.PasswordEnc);
        if (user.Length == 0 && d.HvKind != "hyperv") throw new RestException(L.T("Podaj login i hasło (albo token API) hiperwizora w edycji urządzenia."));
        var live = new DeviceLive { Time = DateTime.Now, SysName = d.Host };
        string descr = d.HvKind switch
        {
            "proxmox" => await ProxmoxAsync(d, user, pass, onTrusted, timeoutMs, live),
            "vmware" => await VmwareAsync(d, user, pass, onTrusted, timeoutMs, live),
            "hyperv" when !IsWindows() => throw new RestException(L.T("Monitoring Hyper-V wymaga serwera Rackline na Windows")),
            "hyperv" => await Task.Run(() => HyperV(d, user, pass, live)),
            _ => throw new RestException(L.T("Wybierz rodzaj hiperwizora w edycji urządzenia.")),
        };
        var vms = live.Hardware.Where(h => h.Kind == "vm").ToList();
        live.VmTotal = vms.Count;
        live.VmRunning = vms.Count(v => v.Number2 == 1);
        var bad = live.Hardware.Count(h => h.Status is "warn" or "critical");
        live.HardwareStatus ??= live.Hardware.Any(h => h.Status == "critical") ? "critical" : bad > 0 ? "warn" : "ok";
        return new DeviceProbe.Result(live, descr);
    }

    private static HttpClient Client(Device d, Action<string> onTrusted, int timeoutMs, CookieContainer? cookies = null)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies ?? new CookieContainer(),
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            {
                if (cert == null) return false;
                var tp = Convert.ToHexString(SHA256.HashData(cert.RawData));
                if (d.CertThumbprint == null) { onTrusted(tp); return true; }   // hypervisors usually have self-signed certificates
                return d.CertThumbprint == tp;
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 8000)) };
    }

    private static RestException Unreachable(string what, Exception ex) =>
        ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException }
            ? new RestException(L.T($"Certyfikat {what} zmienił się — sprawdź serwer i zresetuj zapamiętany certyfikat w edycji urządzenia."), ex) { Unreachable = true, CertRejected = true }
            : new RestException(L.T($"{what} nie odpowiada: {ex.Message}"), ex) { Unreachable = true };

    private static string Gb(double bytes) => (bytes / (1L << 30)).ToString(bytes < 10.0 * (1L << 30) ? "0.0" : "0", CultureInfo.GetCultureInfo("pl-PL"));
    private static string Size(double bytes) => bytes >= 1L << 40 ? (bytes / (1L << 40)).ToString("0.0#", CultureInfo.GetCultureInfo("pl-PL")) + " TB" : Gb(bytes) + " GB";

    private static HwComponent Vm(string name, bool running, string state, int? vcpu, double? cpuPct, double? memBytes, double? memUsedBytes, string extra, string status = "ok")
    {
        var parts = new List<string>();
        if (vcpu is > 0) parts.Add($"{vcpu} vCPU");
        if (memBytes is > 0) parts.Add($"{Gb(memBytes.Value)} GB RAM");
        if (running && cpuPct != null) parts.Add($"CPU {cpuPct:0}%");
        if (running && memUsedBytes is > 0 && memBytes is > 0) parts.Add(L.T($"pamięć {memUsedBytes / memBytes * 100:0}%"));
        if (extra.Length > 0) parts.Add(extra);
        return new HwComponent
        {
            Kind = "vm", Name = name, Value = state, Detail = string.Join(" · ", parts), Status = status,
            Number = cpuPct, Number2 = running ? 1 : 0, Max = memBytes,
        };
    }

    private static HwComponent Store(string name, string type, double total, double used, bool active = true) => new()
    {
        Kind = "vol", Name = name, Value = total > 0 ? $"{Size(used)} / {Size(total)}" : "—",
        Detail = string.Join(" · ", new[] { type, total > 0 ? L.T($"zajęte {used / total * 100:0}%") : "", active ? "" : L.T("nieaktywny") }.Where(x => x.Length > 0)),
        Number = total / (1L << 30), UsedPercent = total > 0 ? Math.Round(used / total * 100, 1) : null,
        Status = !active ? "warn" : total > 0 && used / total >= 0.95 ? "critical" : total > 0 && used / total >= 0.9 ? "warn" : "ok",
    };

    // ── Proxmox VE ──────────────────────────────────────────────

    private static async Task<string> ProxmoxAsync(Device d, string user, string pass, Action<string> onTrusted, int timeoutMs, DeviceLive live)
    {
        var port = d.RestPort is > 0 and not 443 ? d.RestPort : 8006;
        var api = $"https://{d.Ip}:{port}/api2/json";
        using var http = Client(d, onTrusted, timeoutMs);
        if (!user.Contains('@')) user += "@pam";
        if (user.Contains('!'))
            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"PVEAPIToken={user}={pass}");   // user@realm!tokenid = secret
        else
        {
            HttpResponseMessage login;
            try { login = await http.PostAsync(api + "/access/ticket", new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user, ["password"] = pass })); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw Unreachable("Proxmox VE (port " + port + ")", ex); }
            using (login)
            {
                if (login.StatusCode == HttpStatusCode.Unauthorized || !login.IsSuccessStatusCode)
                    throw new RestException(L.T("Proxmox VE: nieprawidłowy login lub hasło (np. root@pam, monitor@pve) albo token API (użytkownik@realm!token).")) { AuthFailed = true };
                var t = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("data");
                http.DefaultRequestHeaders.Add("Cookie", "PVEAuthCookie=" + t.GetProperty("ticket").GetString());
            }
        }

        async Task<JsonElement> Get(string path)
        {
            HttpResponseMessage r;
            try { r = await http.GetAsync(api + path); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw Unreachable("Proxmox VE", ex); }
            using (r)
            {
                if (r.StatusCode == HttpStatusCode.Unauthorized) throw new RestException(L.T("Proxmox VE: nieprawidłowy login, hasło lub token API.")) { AuthFailed = true };
                if (r.StatusCode == HttpStatusCode.Forbidden) throw new RestException(L.T($"Proxmox VE: brak uprawnień do {path} — nadaj rolę PVEAuditor na „/”.")) { AuthFailed = true };
                if (!r.IsSuccessStatusCode) throw new RestException(L.T($"Proxmox VE: HTTP {(int)r.StatusCode} dla {path}"));
                return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("data").Clone();
            }
        }
        static double Nm(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
        static string St(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";

        var version = await Get("/version");
        var nodes = (await Get("/nodes")).EnumerateArray().ToList();
        var online = nodes.Where(n => St(n, "status") == "online").ToList();
        double maxMem = online.Sum(n => Nm(n, "maxmem")), mem = online.Sum(n => Nm(n, "mem"));
        double cores = online.Sum(n => Nm(n, "maxcpu"));
        if (online.Count > 0)
        {
            live.Cpu = Math.Round(online.Sum(n => Nm(n, "cpu") * Nm(n, "maxcpu")) / Math.Max(1, cores) * 100, 1);
            live.Memory = maxMem > 0 ? Math.Round(mem / maxMem * 100) : null;
            live.MemoryText = $"{Gb(mem)} / {Gb(maxMem)} GB";
            live.UptimeSeconds = (long)online.Max(n => Nm(n, "uptime"));
        }
        foreach (var n in nodes)
        {
            var up = St(n, "status") == "online";
            live.Hardware.Add(new HwComponent
            {
                Kind = "node", Name = St(n, "node"), Value = up ? $"CPU {Nm(n, "cpu") * 100:0}% · RAM {(Nm(n, "maxmem") > 0 ? Nm(n, "mem") / Nm(n, "maxmem") * 100 : 0):0}%" : "offline",
                Detail = up ? L.T($"{Nm(n, "maxcpu"):0} rdzeni · {Gb(Nm(n, "maxmem"))} GB · uptime {PollingService.FormatUptime((long)Nm(n, "uptime"))}") : L.T("węzeł klastra niedostępny"),
                Status = up ? "ok" : "critical", Number = Nm(n, "cpu") * 100,
            });
        }

        foreach (var vm in (await Get("/cluster/resources?type=vm")).EnumerateArray().OrderBy(v => Nm(v, "vmid")))
        {
            if (St(vm, "template") == "1") continue;
            var status = St(vm, "status");
            var running = status == "running";
            var type = St(vm, "type") == "lxc" ? "LXC" : "VM";
            live.Hardware.Add(Vm($"{St(vm, "name")} ({Nm(vm, "vmid"):0})", running,
                status switch { "running" => L.T("Uruchomiona"), "stopped" => L.T("Zatrzymana"), "paused" => L.T("Wstrzymana"), _ => status },
                (int)Nm(vm, "maxcpu"), Nm(vm, "cpu") * 100, Nm(vm, "maxmem"), Nm(vm, "mem"),
                string.Join(" · ", new[] { type, nodes.Count > 1 ? St(vm, "node") : "", running ? "uptime " + PollingService.FormatUptime((long)Nm(vm, "uptime")) : "" }.Where(x => x.Length > 0)),
                St(vm, "lock") is { Length: > 0 } lck ? "warn" : status == "paused" ? "warn" : "ok"));
        }

        foreach (var s in (await Get("/cluster/resources?type=storage")).EnumerateArray().Where(s => Nm(s, "maxdisk") > 0)
                     .GroupBy(s => St(s, "shared") == "1" ? St(s, "storage") : St(s, "id")).Select(g => g.First()))
            live.Hardware.Add(Store(nodes.Count > 1 && St(s, "shared") != "1" ? $"{St(s, "storage")} ({St(s, "node")})" : St(s, "storage"),
                St(s, "plugintype"), Nm(s, "maxdisk"), Nm(s, "disk"), St(s, "status") is "available" or ""));

        var ver = St(version, "version");
        live.HardwareModel = nodes.Count > 1 ? L.T($"Klaster Proxmox VE · {nodes.Count} węzłów") : "Proxmox VE";
        live.Hardware.Add(new HwComponent { Kind = "fw", Name = "Proxmox VE", Value = ver, Detail = St(version, "release") is { Length: > 0 } rel ? L.T($"wydanie {rel}") : "" });
        return $"Proxmox VE {ver}";
    }

    // ── VMware ESXi / vCenter (vim25 SOAP) ──────────────────────

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Vim = "urn:vim25";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private static async Task<string> VmwareAsync(Device d, string user, string pass, Action<string> onTrusted, int timeoutMs, DeviceLive live)
    {
        var url = $"https://{d.Ip}:{(d.RestPort is > 0 ? d.RestPort : 443)}/sdk";
        using var http = Client(d, onTrusted, timeoutMs, new CookieContainer());
        async Task<XElement> Call(string body)
        {
            var env = $"<soapenv:Envelope xmlns:soapenv=\"{Soap}\" xmlns:xsi=\"{Xsi}\" xmlns=\"urn:vim25\"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>";
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(env, Encoding.UTF8, "text/xml") };
            req.Headers.Add("SOAPAction", "urn:vim25/8.0");
            HttpResponseMessage r;
            try { r = await http.SendAsync(req); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { throw Unreachable("VMware (HTTPS /sdk)", ex); }
            using (r)
            {
                var text = await r.Content.ReadAsStringAsync();
                XElement doc;
                try { doc = XElement.Parse(text); }
                catch (System.Xml.XmlException) { throw new RestException(L.T($"VMware: HTTP {(int)r.StatusCode} — to nie wygląda na ESXi ani vCenter (brak usługi /sdk).")); }
                var fault = doc.Descendants(Soap + "Fault").FirstOrDefault();
                if (fault != null)
                {
                    var msg = fault.Element("faultstring")?.Value ?? L.T("błąd SOAP");
                    var invalidLogin = fault.Descendants().Any(e => e.Name.LocalName == "InvalidLogin" || (string?)e.Attribute(Xsi + "type") == "InvalidLogin");
                    throw new RestException(invalidLogin ? L.T("VMware: nieprawidłowy login lub hasło (np. root albo konto tylko do odczytu).") : "VMware: " + msg) { AuthFailed = invalidLogin };
                }
                return doc.Descendants(Soap + "Body").First().Elements().First();
            }
        }
        static string E(string s) => System.Security.SecurityElement.Escape(s) ?? "";

        var sc = (await Call("<RetrieveServiceContent><_this type=\"ServiceInstance\">ServiceInstance</_this></RetrieveServiceContent>")).Element(Vim + "returnval")!;
        string Ref(string name) => sc.Element(Vim + name)?.Value ?? throw new RestException(L.T($"VMware: odpowiedź bez {name}"));
        var about = sc.Element(Vim + "about");
        var product = about?.Element(Vim + "fullName")?.Value ?? "VMware";
        var isVc = about?.Element(Vim + "apiType")?.Value == "VirtualCenter";
        var session = Ref("sessionManager");
        var pc = Ref("propertyCollector");
        await Call($"<Login><_this type=\"SessionManager\">{session}</_this><userName>{E(user)}</userName><password>{E(pass)}</password></Login>");
        try
        {
            async Task<List<(string Type, string Id, Dictionary<string, XElement> Props)>> Objects(string type, params string[] paths)
            {
                var view = (await Call($"<CreateContainerView><_this type=\"ViewManager\">{Ref("viewManager")}</_this><container type=\"Folder\">{Ref("rootFolder")}</container><type>{type}</type><recursive>true</recursive></CreateContainerView>"))
                    .Element(Vim + "returnval")!.Value;
                var props = string.Concat(paths.Select(p => $"<pathSet>{p}</pathSet>"));
                var spec = $"<specSet><propSet><type>{type}</type>{props}</propSet><objectSet><obj type=\"ContainerView\">{view}</obj><skip>true</skip>" +
                           $"<selectSet xsi:type=\"TraversalSpec\"><name>v</name><type>ContainerView</type><path>view</path><skip>false</skip></selectSet></objectSet></specSet>";
                var list = new List<(string, string, Dictionary<string, XElement>)>();
                var res = (await Call($"<RetrievePropertiesEx><_this type=\"PropertyCollector\">{pc}</_this>{spec}<options><maxObjects>1000</maxObjects></options></RetrievePropertiesEx>")).Element(Vim + "returnval");
                while (res != null)
                {
                    foreach (var o in res.Elements(Vim + "objects"))
                        list.Add((type, o.Element(Vim + "obj")!.Value,
                            o.Elements(Vim + "propSet").GroupBy(p => p.Element(Vim + "name")!.Value).ToDictionary(g => g.Key, g => g.First().Element(Vim + "val")!)));
                    var token = res.Element(Vim + "token")?.Value;
                    res = token == null ? null : (await Call($"<ContinueRetrievePropertiesEx><_this type=\"PropertyCollector\">{pc}</_this><token>{token}</token></ContinueRetrievePropertiesEx>")).Element(Vim + "returnval");
                }
                try { await Call($"<DestroyView><_this type=\"ContainerView\">{view}</_this></DestroyView>"); } catch (RestException) { }
                return list;
            }
            static string V(Dictionary<string, XElement> p, string k) => p.TryGetValue(k, out var x) ? x.Value : "";
            static double Dn(Dictionary<string, XElement> p, string k) => double.TryParse(V(p, k), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
            static string Color(string c) => c switch { "red" => "critical", "yellow" => "warn", _ => "ok" };

            var hosts = await Objects("HostSystem", "name", "summary.hardware.model", "summary.hardware.vendor", "summary.hardware.cpuMhz", "summary.hardware.numCpuCores",
                "summary.hardware.memorySize", "summary.quickStats.overallCpuUsage", "summary.quickStats.overallMemoryUsage", "summary.quickStats.uptime",
                "summary.overallStatus", "runtime.connectionState", "runtime.inMaintenanceMode", "summary.config.product.fullName", "summary.hardware.otherIdentifyingInfo");
            double cpuCap = 0, cpuUsed = 0, memCap = 0, memUsed = 0;
            foreach (var (_, _, p) in hosts)
            {
                var connected = V(p, "runtime.connectionState") == "connected";
                double cap = Dn(p, "summary.hardware.cpuMhz") * Dn(p, "summary.hardware.numCpuCores"), used = Dn(p, "summary.quickStats.overallCpuUsage");
                double mcap = Dn(p, "summary.hardware.memorySize"), mused = Dn(p, "summary.quickStats.overallMemoryUsage") * 1024 * 1024;
                if (connected) { cpuCap += cap; cpuUsed += used; memCap += mcap; memUsed += mused; }
                live.UptimeSeconds = Math.Max(live.UptimeSeconds, (long)Dn(p, "summary.quickStats.uptime"));
                var maint = V(p, "runtime.inMaintenanceMode") == "true";
                if (hosts.Count == 1 || !isVc)
                {
                    live.HardwareModel = $"{V(p, "summary.hardware.vendor")} {V(p, "summary.hardware.model")}".Trim();
                    if (live.HardwareStatus == null) live.HardwareStatus = Color(V(p, "summary.overallStatus"));
                }
                live.Hardware.Add(new HwComponent
                {
                    Kind = "node", Name = V(p, "name"),
                    Value = !connected ? L.T("rozłączony") : $"CPU {(cap > 0 ? used / cap * 100 : 0):0}% · RAM {(mcap > 0 ? mused / mcap * 100 : 0):0}%" + (maint ? L.T(" · serwis") : ""),
                    Detail = L.T($"{V(p, "summary.hardware.vendor")} {V(p, "summary.hardware.model")} · {Dn(p, "summary.hardware.numCpuCores"):0} rdzeni · {Gb(mcap)} GB · {V(p, "summary.config.product.fullName")}"),
                    Status = !connected ? "critical" : maint ? "warn" : Color(V(p, "summary.overallStatus")), Number = cap > 0 ? used / cap * 100 : null,
                });
                live.Hardware.Add(new HwComponent { Kind = "fw", Name = "ESXi", Value = V(p, "summary.config.product.fullName"), Detail = isVc || hosts.Count > 1 ? V(p, "name") : "" });
            }
            if (cpuCap > 0) live.Cpu = Math.Round(cpuUsed / cpuCap * 100, 1);
            if (memCap > 0) { live.Memory = Math.Round(memUsed / memCap * 100); live.MemoryText = $"{Gb(memUsed)} / {Gb(memCap)} GB"; }

            var vms = await Objects("VirtualMachine", "name", "runtime.powerState", "summary.config.numCpu", "summary.config.memorySizeMB", "summary.config.template",
                "summary.quickStats.overallCpuUsage", "summary.quickStats.guestMemoryUsage", "summary.runtime.maxCpuUsage", "guest.ipAddress", "guest.toolsRunningStatus",
                "summary.overallStatus", "summary.config.guestFullName", "summary.quickStats.uptimeSeconds");
            foreach (var (_, _, p) in vms.OrderBy(v => V(v.Props, "name"), StringComparer.CurrentCultureIgnoreCase))
            {
                if (V(p, "summary.config.template") == "true") continue;
                var state = V(p, "runtime.powerState");
                var running = state == "poweredOn";
                var maxMhz = Dn(p, "summary.runtime.maxCpuUsage");
                var mem = Dn(p, "summary.config.memorySizeMB") * 1024 * 1024;
                live.Hardware.Add(Vm(V(p, "name"), running, state switch { "poweredOn" => L.T("Uruchomiona"), "poweredOff" => L.T("Zatrzymana"), "suspended" => L.T("Wstrzymana"), _ => state },
                    (int)Dn(p, "summary.config.numCpu"), running && maxMhz > 0 ? Dn(p, "summary.quickStats.overallCpuUsage") / maxMhz * 100 : null,
                    mem, Dn(p, "summary.quickStats.guestMemoryUsage") * 1024 * 1024,
                    string.Join(" · ", new[] { V(p, "guest.ipAddress"), V(p, "summary.config.guestFullName"), running && V(p, "guest.toolsRunningStatus") == "guestToolsNotRunning" ? L.T("VMware Tools nie działa") : "" }.Where(x => x.Length > 0)),
                    Color(V(p, "summary.overallStatus"))));
            }

            foreach (var (_, _, p) in await Objects("Datastore", "summary.name", "summary.type", "summary.capacity", "summary.freeSpace", "summary.accessible"))
            {
                var cap = Dn(p, "summary.capacity");
                live.Hardware.Add(Store(V(p, "summary.name"), V(p, "summary.type"), cap, cap - Dn(p, "summary.freeSpace"), V(p, "summary.accessible") != "false"));
            }
            if (isVc) live.HardwareModel = $"vCenter · {hosts.Count} {(hosts.Count == 1 ? "host" : L.T("hostów"))}";
        }
        finally
        {
            try { await Call($"<Logout><_this type=\"SessionManager\">{session}</_this></Logout>"); } catch (RestException) { }
        }
        return product;
    }

    // ── Hyper-V (WMI) ───────────────────────────────────────────

    private static string HyperV(Device d, string user, string pass, DeviceLive live)
    {
        var local = d.Ip is "127.0.0.1" or "localhost" or "::1" || d.Ip.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        var options = new System.Management.ConnectionOptions { Timeout = TimeSpan.FromSeconds(20), Impersonation = System.Management.ImpersonationLevel.Impersonate, Authentication = System.Management.AuthenticationLevel.PacketPrivacy };
        if (!local && user.Length > 0) { options.Username = user; options.Password = pass; }
        System.Management.ManagementScope Scope(string ns)
        {
            var s = new System.Management.ManagementScope(local ? $@"\\.\{ns}" : $@"\\{d.Ip}\{ns}", options);
            try { s.Connect(); }
            catch (UnauthorizedAccessException) { throw new RestException(L.T("Hyper-V: odmowa dostępu WMI — podaj konto administratora hosta (DOMENA\\użytkownik).")) { AuthFailed = true }; }
            catch (System.Runtime.InteropServices.COMException ex) { throw new RestException(L.T($"Hyper-V: brak połączenia WMI z {d.Ip} ({ex.Message.Trim()}) — sprawdź zaporę (WMI / RPC) i nazwę hosta.")) { Unreachable = true }; }
            catch (System.Management.ManagementException ex) when (ex.ErrorCode == System.Management.ManagementStatus.InvalidNamespace)
            { throw new RestException(L.T($"Hyper-V: na {d.Ip} nie ma roli Hyper-V (brak przestrzeni WMI {ns}).")) ; }
            return s;
        }
        List<System.Management.ManagementObject> Query(System.Management.ManagementScope s, string wql)
        {
            using var q = new System.Management.ManagementObjectSearcher(s, new System.Management.ObjectQuery(wql));
            return q.Get().Cast<System.Management.ManagementObject>().ToList();
        }
        static double Dv(object? o) => o == null ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture);

        var cim = Scope(@"root\cimv2");
        var os = Query(cim, "SELECT Caption, Version, TotalVisibleMemorySize, FreePhysicalMemory, LastBootUpTime, CSName FROM Win32_OperatingSystem").FirstOrDefault();
        var cpus = Query(cim, "SELECT LoadPercentage FROM Win32_Processor");
        if (cpus.Count > 0) live.Cpu = Math.Round(cpus.Average(c => Dv(c["LoadPercentage"])));
        string caption = "Windows";
        if (os != null)
        {
            double total = Dv(os["TotalVisibleMemorySize"]) * 1024, free = Dv(os["FreePhysicalMemory"]) * 1024;
            if (total > 0) { live.Memory = Math.Round((total - free) / total * 100); live.MemoryText = $"{Gb(total - free)} / {Gb(total)} GB"; }
            if (os["LastBootUpTime"] is string boot) live.UptimeSeconds = (long)(DateTime.Now - System.Management.ManagementDateTimeConverter.ToDateTime(boot)).TotalSeconds;
            caption = $"{os["Caption"]} ({os["Version"]})";
            live.SysName = os["CSName"]?.ToString() ?? d.Host;
        }
        var cs = Query(cim, "SELECT Manufacturer, Model FROM Win32_ComputerSystem").FirstOrDefault();
        if (cs != null) live.HardwareModel = $"{cs["Manufacturer"]} {cs["Model"]}".Trim();
        foreach (var disk in Query(cim, "SELECT DeviceID, VolumeName, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3"))
        {
            double size = Dv(disk["Size"]), free = Dv(disk["FreeSpace"]);
            if (size <= 0) continue;
            live.Hardware.Add(Store($"{disk["DeviceID"]} {disk["VolumeName"]}".Trim(), "NTFS", size, size - free));
        }

        var virt = Scope(@"root\virtualization\v2");
        var mgmt = Query(virt, "SELECT * FROM Msvm_VirtualSystemManagementService").FirstOrDefault();
        var systems = Query(virt, "SELECT * FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'");
        var info = new Dictionary<string, System.Management.ManagementBaseObject>();
        if (mgmt != null && systems.Count > 0)
        {
            var inParams = mgmt.GetMethodParameters("GetSummaryInformation");
            inParams["SettingData"] = systems.Select(s => s.Path.Path).ToArray();
            inParams["RequestedInformation"] = new uint[] { 0, 1, 4, 100, 101, 103, 105, 109, 112 };
            var outParams = mgmt.InvokeMethod("GetSummaryInformation", inParams, null);
            if (outParams?["SummaryInformation"] is System.Management.ManagementBaseObject[] summaries)
                foreach (var s in summaries) if (s["Name"] is string n) info[n] = s;
        }
        foreach (var vm in Query(virt, "SELECT ElementName, Name, EnabledState, OnTimeInMilliseconds, HealthState FROM Msvm_ComputerSystem WHERE Caption = 'Virtual Machine'")
                     .OrderBy(v => v["ElementName"]?.ToString(), StringComparer.CurrentCultureIgnoreCase))
        {
            var state = (ushort)Dv(vm["EnabledState"]);
            var running = state == 2;
            info.TryGetValue(vm["Name"]?.ToString() ?? "", out var si);
            var memMb = si != null ? Dv(si["MemoryUsage"]) : 0;
            live.Hardware.Add(Vm(vm["ElementName"]?.ToString() ?? "?", running,
                state switch { 2 => L.T("Uruchomiona"), 3 => L.T("Zatrzymana"), 6 => L.T("Zapisana"), 9 => L.T("Wstrzymana"), 10 => L.T("Uruchamianie"), 32768 => L.T("Wstrzymana"), 32769 => L.T("Zapisana"), _ => L.T($"stan {state}") },
                si != null ? (int)Dv(si["NumberOfProcessors"]) : null, si != null && running ? Dv(si["ProcessorLoad"]) : null,
                memMb > 0 ? memMb * 1024 * 1024 : null, null,
                running && Dv(vm["OnTimeInMilliseconds"]) > 0 ? "uptime " + PollingService.FormatUptime((long)(Dv(vm["OnTimeInMilliseconds"]) / 1000)) : "",
                Dv(vm["HealthState"]) is 20 or 25 ? "critical" : "ok"));
        }
        live.Hardware.Add(new HwComponent { Kind = "fw", Name = "Windows Server", Value = caption });
        return "Hyper-V · " + caption;
    }
}
