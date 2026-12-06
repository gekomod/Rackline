using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// Hardware data from a server management controller (HPE iLO 4/5/6, Dell iDRAC, other BMCs) over the standard
/// Redfish HTTPS API, added on top of the SNMP snapshot: power draw with the controller's min / average / max, power
/// supplies with input voltage, temperatures and fans with thresholds, network adapters of the server and of the
/// controller itself, and the hardware logs (iLO IML / IEL, iDRAC SEL). Needs the controller login (read-only is enough).
/// </summary>
public static partial class RedfishProbe
{
    private static readonly TimeSpan NicEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(5);
    private const int MaxLogEntries = 300;

    /// <summary>Device has a controller login that Redfish can use.</summary>
    public static bool CanUse(Device d, CredentialProfile? cred) =>
        Redfish.Supported(d) && cred is { Username.Length: > 0, PasswordEnc: not null };

    /// <summary>
    /// Reads Redfish into <paramref name="live"/>. Sensors replace the SNMP ones of the same kind (Redfish names and
    /// thresholds are more precise); network adapters and logs are refreshed less often and otherwise copied from
    /// <paramref name="previous"/>. Errors are stored in <see cref="DeviceLive.RedfishError"/>, never thrown.
    /// </summary>
    public static async Task EnrichAsync(Device d, CredentialProfile cred, DeviceLive live, DeviceLive? previous, Action<string> onTrusted)
    {
        try
        {
            using var rf = new Redfish(d, cred, onTrusted, timeoutSeconds: 12);
            var root = await rf.GetJsonAsync("/redfish/v1/");
            var system = await FirstMember(rf, Link(root, "Systems"));
            var chassis = await FirstMember(rf, Link(root, "Chassis"));
            var manager = await FirstMember(rf, Link(root, "Managers"));

            JsonElement sys = default;
            if (system != null)
            {
                sys = await rf.GetJsonAsync(system);
                if (live.HardwareModel == null && S(sys, "Model") is { Length: > 0 } model)
                    live.HardwareModel = (S(sys, "Manufacturer") is { Length: > 0 } mf && !model.StartsWith(mf.Split(' ')[0], StringComparison.OrdinalIgnoreCase) ? mf.Split(' ')[0] + " " : "") + model;
                if (live.ServiceTag == null && (S(sys, "SKU") is { Length: > 0 } sku && sku != S(sys, "Model") ? sku : S(sys, "SerialNumber")) is { Length: > 0 } sn) live.ServiceTag = sn;
                if (live.HardwareStatus == null && Health(Obj(sys, "Status")) is { } h && h != "unknown") live.HardwareStatus = h;
            }

            var chassisDoc = chassis != null ? await rf.GetJsonAsync(chassis) : default;
            await ReadPower(rf, chassis, chassisDoc, live);
            await ReadThermal(rf, chassis, chassisDoc, live);

            // Network adapters — every 15 minutes (a handful of requests)
            if (previous?.NicTime is { } nt && DateTime.Now - nt < NicEvery && previous.Hardware.Any(h => h.Kind == "nic"))
            {
                live.Hardware.RemoveAll(h => h.Kind == "nic");
                live.Hardware.AddRange(previous.Hardware.Where(h => h.Kind == "nic"));
                live.NicTime = nt;
            }
            else
            {
                var nics = new List<HwComponent>();
                if (system != null) await ReadNics(rf, sys, system, chassis, chassisDoc, nics);
                if (manager != null) await ReadManagerNics(rf, manager, nics);
                live.Hardware.RemoveAll(h => h.Kind == "nic");
                live.Hardware.AddRange(nics);
                live.NicTime = DateTime.Now;
            }

            // Hardware logs — every 5 minutes
            var redfishLogFresh = previous?.HardwareLog.Any(e => e.Source.Length > 0) == true && previous.LogTime is { } lt && DateTime.Now - lt < LogEvery;
            if (redfishLogFresh)
            {
                live.HardwareLog = previous!.HardwareLog;
                live.LogTime = previous.LogTime;
            }
            else
            {
                var entries = new List<HwLogEntry>();
                if (system != null) await ReadLogs(rf, sys, entries);
                if (manager != null) await ReadLogs(rf, await rf.GetJsonAsync(manager), entries);
                if (entries.Count > 0)
                {
                    live.HardwareLog = entries.OrderByDescending(e => e.Time ?? DateTime.MinValue).Take(MaxLogEntries).ToList();
                    live.LogTime = DateTime.Now;
                }
            }

            // Drives / RAID (15 min) and firmware (6 h)
            await ReadInventory(rf, d, root, sys, system, live);

            live.RedfishTime = DateTime.Now;
            live.RedfishError = null;
        }
        catch (RestException ex) { Keep(live, previous, ex.Message); }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException)
        { Keep(live, previous, "Redfish: " + ex.Message); }
    }

    /// <summary>On error keep what the last successful Redfish read found (NICs, logs) and record the error.</summary>
    private static void Keep(DeviceLive live, DeviceLive? previous, string error)
    {
        live.RedfishError = error;
        if (previous == null) return;
        live.RedfishTime = previous.RedfishTime;
        if (!live.Hardware.Any(h => h.Kind == "nic")) { live.Hardware.AddRange(previous.Hardware.Where(h => h.Kind == "nic")); live.NicTime = previous.NicTime; }
        if (live.HardwareLog.Count == 0 && previous.HardwareLog.Count > 0) { live.HardwareLog = previous.HardwareLog; live.LogTime = previous.LogTime; }
    }

    // ── Power ──────────────────────────────────────────────────

    private static async Task ReadPower(Redfish rf, string? chassis, JsonElement chassisDoc, DeviceLive live)
    {
        var path = Link(chassisDoc, "Power") ?? (chassis != null ? chassis + "/Power" : null);
        if (path == null) return;
        JsonElement p;
        try { p = await rf.GetJsonAsync(path); }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { return; }   // older firmware without Power

        if (Arr(p, "PowerControl").FirstOrDefault() is { ValueKind: JsonValueKind.Object } pc)
        {
            if (N(pc, "PowerConsumedWatts") is { } w and > 0) live.PowerW = w;
            if (N(pc, "PowerCapacityWatts") is { } cap and > 0) live.PowerCapacityW = cap;
            if (Obj(pc, "PowerMetrics") is { ValueKind: JsonValueKind.Object } pm)
            {
                live.PowerMinW = N(pm, "MinConsumedWatts");
                live.PowerAvgW = N(pm, "AverageConsumedWatts");
                live.PowerMaxW = N(pm, "MaxConsumedWatts");
                live.PowerWindowMin = (int?)N(pm, "IntervalInMin");
            }
        }

        var psus = new List<HwComponent>();
        var i = 0;
        foreach (var ps in Arr(p, "PowerSupplies"))
        {
            i++;
            var st = Obj(ps, "Status");
            if (S(st, "State") == "Absent") continue;
            var bay = Obj(Obj(Obj(ps, "Oem"), "Hpe"), "BayNumber") is { ValueKind: JsonValueKind.Number } b ? b.GetInt32()
                    : Obj(Obj(Obj(ps, "Oem"), "Hp"), "BayNumber") is { ValueKind: JsonValueKind.Number } b2 ? b2.GetInt32() : i;
            var outW = N(ps, "LastPowerOutputWatts") ?? N(ps, "PowerOutputWatts");
            var inV = N(ps, "LineInputVoltage");
            var cap = N(ps, "PowerCapacityWatts");
            var name = S(ps, "Name") is { Length: > 0 } n && !n.Equals("HpeServerPowerSupply", StringComparison.OrdinalIgnoreCase) && !n.StartsWith("Hp", StringComparison.Ordinal) ? n : L.T($"Zasilacz {bay}");
            psus.Add(new HwComponent
            {
                Kind = "psu", Name = name,
                Value = outW is > 0 ? $"{outW:0} W" : "—",
                Detail = string.Join(" · ", new[]
                {
                    inV is > 0 ? L.T($"wejście {inV:0} V") : "", cap is > 0 ? L.T($"maks. {cap:0} W") : "", S(ps, "Model"), S(ps, "FirmwareVersion") is { Length: > 0 } fw ? "FW " + fw : "",
                }.Where(x => x.Length > 0)),
                Number = outW, Number2 = inV is > 0 ? inV : null, Max = cap is > 0 ? cap : null,
                Status = Health(st) ?? "unknown",
            });
        }
        if (psus.Count > 0)
        {
            live.Hardware.RemoveAll(h => h.Kind == "psu");
            live.Hardware.AddRange(psus);
            if (live.PowerW == null && psus.Sum(x => x.Number ?? 0) is var sum and > 0) live.PowerW = sum;
            if (live.PowerCapacityW == null && psus.Sum(x => x.Max ?? 0) is var capSum and > 0) live.PowerCapacityW = capSum;
        }

        var volts = new List<HwComponent>();
        foreach (var v in Arr(p, "Voltages"))
        {
            if (S(Obj(v, "Status"), "State") == "Absent" || N(v, "ReadingVolts") is not { } rv) continue;
            var crit = N(v, "UpperThresholdCritical");
            volts.Add(new HwComponent
            {
                Kind = "volt", Name = S(v, "Name"), Value = $"{rv:0.###} V", Number = rv, Max = crit,
                Detail = (N(v, "LowerThresholdCritical"), crit) is ({ } lo, { } hi) ? L.T($"zakres {lo:0.##}–{hi:0.##} V") : "",
                Status = Health(Obj(v, "Status")) ?? "unknown",
            });
        }
        if (volts.Count > 0) { live.Hardware.RemoveAll(h => h.Kind == "volt"); live.Hardware.AddRange(volts); }
    }

    // ── Temperatures and fans ──────────────────────────────────

    private static async Task ReadThermal(Redfish rf, string? chassis, JsonElement chassisDoc, DeviceLive live)
    {
        var path = Link(chassisDoc, "Thermal") ?? (chassis != null ? chassis + "/Thermal" : null);
        if (path == null) return;
        JsonElement t;
        try { t = await rf.GetJsonAsync(path); }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { return; }

        var temps = new List<HwComponent>();
        foreach (var s in Arr(t, "Temperatures"))
        {
            if (S(Obj(s, "Status"), "State") is "Absent" or "Disabled" || N(s, "ReadingCelsius") is not { } c || c <= 0) continue;
            var crit = N(s, "UpperThresholdCritical") is > 0 ? N(s, "UpperThresholdCritical") : N(s, "UpperThresholdFatal") is > 0 ? N(s, "UpperThresholdFatal") : null;
            temps.Add(new HwComponent
            {
                Kind = "temp", Name = S(s, "Name") is { Length: > 0 } n ? n : S(s, "PhysicalContext"),
                Value = $"{c:0.#} °C", Number = c, Max = crit, Number2 = crit,
                Detail = string.Join(" · ", new[] { crit is { } cr ? L.T($"próg {cr:0} °C") : "", Context(S(s, "PhysicalContext")) }.Where(x => x.Length > 0)),
                Status = Health(Obj(s, "Status")) ?? "unknown",
            });
        }
        if (temps.Count > 0)
        {
            live.Hardware.RemoveAll(h => h.Kind == "temp");
            live.Hardware.AddRange(temps);
            var cpu = temps.Where(x => x.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase)).ToList();
            live.Temperature = (cpu.Count > 0 ? cpu : temps).Max(x => x.Number!.Value);
        }

        var fans = new List<HwComponent>();
        foreach (var f in Arr(t, "Fans"))
        {
            if (S(Obj(f, "Status"), "State") == "Absent") continue;
            var r = N(f, "Reading") ?? N(f, "CurrentReading");
            var unit = S(f, "ReadingUnits");
            var pct = unit.Equals("Percent", StringComparison.OrdinalIgnoreCase) || (r is <= 100 && unit.Length == 0);
            fans.Add(new HwComponent
            {
                Kind = "fan", Name = S(f, "Name") is { Length: > 0 } n ? n : S(f, "FanName"),
                Value = r is null ? "—" : pct ? $"{r:0} %" : $"{r:N0} RPM", Number = r, Number2 = pct ? 1 : null,
                Status = Health(Obj(f, "Status")) ?? "unknown",
            });
        }
        if (fans.Count > 0) { live.Hardware.RemoveAll(h => h.Kind == "fan"); live.Hardware.AddRange(fans); }
    }

    private static string Context(string pc) => pc switch
    {
        "Intake" => L.T("wlot powietrza"), "Exhaust" => L.T("wylot"), "CPU" => L.T("procesor"), "SystemBoard" => L.T("płyta główna"), "PowerSupply" => L.T("zasilacz"),
        "Memory" => L.T("pamięć"), "StorageDevice" => L.T("dysk"), "NetworkingDevice" => L.T("karta sieciowa"), "Backplane" => "backplane", _ => "",
    };

    // ── Network adapters ───────────────────────────────────────

    private static async Task ReadNics(Redfish rf, JsonElement sys, string system, string? chassis, JsonElement chassisDoc, List<HwComponent> nics)
    {
        // 1. Standard: Systems/x/EthernetInterfaces (iLO 5/6 fills it when the OS or AMS reports, iDRAC always)
        if (Link(sys, "EthernetInterfaces") is { } eth)
            foreach (var e in await Members(rf, eth, 24))
            {
                var mac = S(e, "MACAddress") is { Length: > 0 } m ? m : S(e, "PermanentMACAddress");
                if (mac.Length == 0 && S(e, "Name").Length == 0) continue;
                nics.Add(Nic(S(e, "Name") is { Length: > 0 } n ? n : S(e, "Id"), mac, N(e, "SpeedMbps"), S(e, "LinkStatus"),
                    Ips(e), Health(Obj(e, "Status")), S(e, "Description")));
            }
        if (nics.Count > 0) return;

        // 2. HPE iLO 4/5: Systems/1/BaseNetworkAdapters — adapters with physical ports (also when no OS is running)
        var hpe = Obj(Obj(sys, "Oem"), "Hpe").ValueKind == JsonValueKind.Object ? Obj(Obj(sys, "Oem"), "Hpe") : Obj(Obj(sys, "Oem"), "Hp");
        var bna = Link(Obj(hpe, "Links"), "NetworkAdapters") ?? system.TrimEnd('/') + "/BaseNetworkAdapters";
        try
        {
            foreach (var a in await Members(rf, bna, 12))
            {
                var adapter = S(a, "Name");
                var k = 0;
                foreach (var port in Arr(a, "PhysicalPorts"))
                {
                    k++;
                    var structured = S(Obj(Obj(port, "Oem"), "Hpe"), "StructuredName") is { Length: > 0 } sn ? sn : S(Obj(Obj(port, "Oem"), "Hp"), "StructuredName");
                    nics.Add(Nic($"{adapter} · port {k}", S(port, "MacAddress"), N(port, "SpeedMbps"), S(port, "LinkStatus"), Ips(port),
                        Health(Obj(port, "Status")), structured));
                }
                if (k == 0) nics.Add(Nic(adapter, "", null, "", "", Health(Obj(a, "Status")), S(a, "PartNumber")));
            }
        }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
        if (nics.Count > 0 || chassis == null) return;

        // 3. Chassis/x/NetworkAdapters → NetworkPorts (newer firmware, adapters without OS data)
        if (Link(chassisDoc, "NetworkAdapters") is not { } na) return;
        try
        {
            foreach (var a in await Members(rf, na, 12))
            {
                var name = S(a, "Name") is { Length: > 0 } n ? n : S(a, "Model");
                var ports = Arr(a, "Controllers").Select(c => Link(Obj(c, "Links"), "NetworkPorts")).FirstOrDefault(x => x != null)
                            ?? Link(a, "NetworkPorts");
                var added = false;
                if (ports != null)
                    foreach (var port in await Members(rf, ports, 8))
                    {
                        added = true;
                        var macs = Arr(port, "AssociatedNetworkAddresses").Select(x => x.GetString() ?? "").FirstOrDefault(x => x.Length > 0) ?? "";
                        var link = S(port, "LinkStatus");
                        nics.Add(Nic($"{name} · port {S(port, "PhysicalPortNumber")}", macs, N(port, "CurrentLinkSpeedMbps"),
                            link == "Up" ? "LinkUp" : link == "Down" ? "LinkDown" : link, "", Health(Obj(port, "Status")), ""));
                    }
                if (!added) nics.Add(Nic(name, "", null, "", "", Health(Obj(a, "Status")), S(a, "Model")));
            }
        }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
    }

    private static async Task ReadManagerNics(Redfish rf, string manager, List<HwComponent> nics)
    {
        try
        {
            var m = await rf.GetJsonAsync(manager);
            if (Link(m, "EthernetInterfaces") is not { } eth) return;
            foreach (var e in await Members(rf, eth, 4))
            {
                if (Obj(e, "InterfaceEnabled") is { ValueKind: JsonValueKind.False }) continue;
                var name = S(e, "Name") is { Length: > 0 } n ? n : L.T("port kontrolera");
                if (name.Contains("Manager", StringComparison.OrdinalIgnoreCase) || name.Contains("iLO", StringComparison.OrdinalIgnoreCase) || name.Contains("iDRAC", StringComparison.OrdinalIgnoreCase))
                    name = name.Replace("Manager Dedicated Network Interface", L.T("dedykowany")).Replace("Manager Shared Network Interface", L.T("współdzielony"));
                nics.Add(Nic(L.T($"Kontroler (iLO/iDRAC) · {name}"), S(e, "MACAddress"), N(e, "SpeedMbps"), S(e, "LinkStatus"), Ips(e), Health(Obj(e, "Status")), S(e, "HostName")));
            }
        }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
    }

    private static HwComponent Nic(string name, string mac, double? speedMbps, string link, string ips, string? health, string extra)
    {
        var up = link.Equals("LinkUp", StringComparison.OrdinalIgnoreCase) || link.Equals("Up", StringComparison.OrdinalIgnoreCase);
        var down = link.Equals("LinkDown", StringComparison.OrdinalIgnoreCase) || link.Equals("NoLink", StringComparison.OrdinalIgnoreCase) || link.Equals("Down", StringComparison.OrdinalIgnoreCase);
        var speed = speedMbps is > 0 ? (speedMbps >= 1000 ? $"{speedMbps / 1000:0.#} Gb/s" : $"{speedMbps:0} Mb/s") : "";
        return new HwComponent
        {
            Kind = "nic", Name = name,
            Value = mac.Length > 0 ? mac.ToUpperInvariant() : "—",
            Detail = string.Join(" · ", new[] { up ? "link" : down ? L.T("brak linku") : "", speed, ips, extra }.Where(x => x.Length > 0)),
            Number = up ? 1 : down ? 0 : null, Number2 = speedMbps is > 0 ? speedMbps : null,
            // A port without link is normal (unused port) — shown as "unknown"/grey, not as a problem.
            Status = health is "warn" or "critical" ? health : up ? "ok" : "unknown",
        };
    }

    private static string Ips(JsonElement e) => string.Join(", ", Arr(e, "IPv4Addresses")
        .Select(a => a.ValueKind == JsonValueKind.Object ? S(a, "Address") : a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "")
        .Where(a => a.Length > 0 && a != "0.0.0.0").Distinct());

    // ── Logs ───────────────────────────────────────────────────

    private static async Task ReadLogs(Redfish rf, JsonElement owner, List<HwLogEntry> entries)
    {
        if (Link(owner, "LogServices") is not { } services) return;
        JsonElement list;
        try { list = await rf.GetJsonAsync(services); }
        catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { return; }
        foreach (var m in Arr(list, "Members"))
        {
            var path = S(m, "@odata.id");
            if (path.Length == 0) continue;
            var id = path.TrimEnd('/').Split('/').Last();
            // iDRAC Lifecycle log and fault list are huge / duplicated in SEL; skip.
            if (id.Equals("Lclog", StringComparison.OrdinalIgnoreCase) || id.Equals("FaultList", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var svc = await rf.GetJsonAsync(path);
                var entriesPath = Link(svc, "Entries") ?? path.TrimEnd('/') + "/Entries";
                var source = id.ToUpperInvariant() switch { "IML" => "IML", "IEL" => "IEL", "SEL" => "SEL", _ => id };
                foreach (var e in await Members(rf, entriesPath, 200, expand: true, newestLast: true))
                {
                    var msg = S(e, "Message");
                    if (msg.Length == 0) continue;
                    entries.Add(new HwLogEntry
                    {
                        Source = source, Message = msg.Trim(),
                        Time = DateTimeOffset.TryParse(S(e, "Created"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) && t.Year > 1990 ? t.LocalDateTime : null,
                        Severity = S(e, "Severity") switch { "Critical" => "critical", "Warning" => "warn", "OK" => "ok", _ => "unknown" },
                    });
                }
            }
            catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
        }
    }

    // ── Helpers ────────────────────────────────────────────────

    private static async Task<string?> FirstMember(Redfish rf, string? collection)
    {
        if (collection == null) return null;
        var c = await rf.GetJsonAsync(collection);
        return Arr(c, "Members").Select(m => S(m, "@odata.id")).FirstOrDefault(x => x.Length > 0);
    }

    /// <summary>
    /// Members of a collection as full documents: expanded in the response ($expand=. on iLO, or inline on iDRAC), else
    /// fetched one by one (at most <paramref name="max"/>). Follows paging; with newestLast keeps the last entries.
    /// </summary>
    private static async Task<List<JsonElement>> Members(Redfish rf, string collection, int max, bool expand = false, bool newestLast = false)
    {
        var result = new List<JsonElement>();
        var links = new List<string>();
        string? next = collection + (expand ? (collection.Contains('?') ? "&" : "?") + "$expand=." : "");
        JsonElement page;
        try { page = await rf.GetJsonAsync(next); }
        catch (RestException ex) when (expand && !ex.Unreachable && !ex.AuthFailed) { page = await rf.GetJsonAsync(collection); }   // $expand not supported
        for (var pages = 0; pages < 20; pages++)
        {
            foreach (var m in Arr(page, "Members"))
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                var onlyLink = m.EnumerateObject().All(p => p.Name.StartsWith("@odata", StringComparison.Ordinal));
                if (onlyLink) { if (S(m, "@odata.id") is { Length: > 0 } l) links.Add(l); }
                else result.Add(m);
            }
            next = S(page, "Members@odata.nextLink");
            if (next.Length == 0 || result.Count + links.Count >= (newestLast ? 2000 : max)) break;
            page = await rf.GetJsonAsync(next);
        }
        if (newestLast && result.Count > max) result = result.Skip(result.Count - max).ToList();
        if (links.Count > 0)
        {
            var take = newestLast ? links.Skip(Math.Max(0, links.Count - Math.Min(max, 40))) : links.Take(max);
            foreach (var l in take)
                try { result.Add(await rf.GetJsonAsync(l)); }
                catch (RestException ex) when (!ex.Unreachable && !ex.AuthFailed) { }
        }
        return result;
    }

    private static JsonElement Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static IEnumerable<JsonElement> Arr(JsonElement e, string name) =>
        Obj(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static string S(JsonElement e, string name) => Obj(e, name) switch
    {
        { ValueKind: JsonValueKind.String } v => v.GetString() ?? "",
        { ValueKind: JsonValueKind.Number } v => v.GetRawText(),
        _ => "",
    };

    private static double? N(JsonElement e, string name) => Obj(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) ? d : null;

    /// <summary>"@odata.id" of a linked resource (property holding {"@odata.id": …}).</summary>
    private static string? Link(JsonElement e, string name) => Obj(e, name) is { ValueKind: JsonValueKind.Object } o && S(o, "@odata.id") is { Length: > 0 } l ? l : null;

    /// <summary>Redfish Status.Health → ok | warn | critical (null when not reported).</summary>
    private static string? Health(JsonElement status) => S(status, "Health") switch
    {
        "OK" => "ok", "Warning" => "warn", "Critical" => "critical", _ => null,
    };
}
