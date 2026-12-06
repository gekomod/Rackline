using System.Globalization;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>UPS (UPS-MIB / APC PowerNet), NAS (Synology, QNAP) and file-system usage (HOST-RESOURCES) over SNMP.</summary>
public static partial class DeviceProbe
{
    private const string UpsMib = "1.3.6.1.2.1.33.1";
    private const string Apc = "1.3.6.1.4.1.318.1.1.1";
    private const string HrFixedDisk = "1.3.6.1.2.1.25.2.1.4";
    private const string HrNetworkDisk = "1.3.6.1.2.1.25.2.1.10";
    private const string UcdCpuIdle = "1.3.6.1.4.1.2021.11.11.0";
    private const string Synology = "1.3.6.1.4.1.6574";
    private const string Qnap = "1.3.6.1.4.1.24681.1.2";

    /// <summary>Enterprise numbers of UPS makers whose agents implement UPS-MIB (Eaton, Riello, Socomec, Delta, PowerWalker / Ever, CyberPower…).</summary>
    private static readonly HashSet<int> UpsVendors = new() { 318, 534, 705, 2254, 4555, 935, 3808, 2947, 6302, 21111, 11030 };

    private static bool IsUps(Device device, int ent) => device.Type == DeviceType.Ups || UpsVendors.Contains(ent);

    private static Dictionary<string, Variable> Scalars(SnmpSession snmp, params string[] subtrees)
    {
        var map = new Dictionary<string, Variable>();
        foreach (var t in subtrees)
            foreach (var v in snmp.TryWalk(t).Where(v => v.IsValue()))
                map[v.Id.ToString()] = v;
        return map;
    }

    private static double? Val(Dictionary<string, Variable> m, string oid, double scale = 1)
        => m.TryGetValue(oid, out var v) && v.Data is not OctetString ? v.ToLong() * scale : null;

    // ── UPS ─────────────────────────────────────────────────────

    /// <summary>Battery, runtime, load, input / output and alarms — APC PowerNet when available, otherwise the standard UPS-MIB.</summary>
    internal static void ReadUps(SnmpSession snmp, DeviceLive live, int ent)
    {
        var hw = live.Hardware;
        string status = "ok";
        void Worse(string s) { if (s == "critical" || (s == "warn" && status == "ok")) status = s; }
        string? model = null, serial = null, lastTest = null, source = null;
        double? charge = null, runtime = null, battV = null, battT = null, inV = null, inHz = null, outV = null, load = null;
        bool? onBattery = null, replace = null, low = null;
        int alarms = 0;

        if (ent == 318)
        {
            var m = Scalars(snmp, Apc + ".1.1", Apc + ".1.2", Apc + ".2.1", Apc + ".2.2", Apc + ".3.2", Apc + ".4.1", Apc + ".4.2", Apc + ".7.2");
            string? S(string o) => m.TryGetValue(Apc + o, out var v) ? v.Text().Trim() : null;
            model = S(".1.1.1.0");
            serial = S(".1.2.3.0");
            charge = Val(m, Apc + ".2.2.1.0");
            battT = Val(m, Apc + ".2.2.2.0");
            if (m.TryGetValue(Apc + ".2.2.3.0", out var rt)) runtime = rt.ToULong() / 100.0 / 60;
            replace = Val(m, Apc + ".2.2.4.0") is { } r ? r == 2 : null;
            battV = Val(m, Apc + ".2.2.8.0");
            low = Val(m, Apc + ".2.1.1.0") is { } bs ? bs is 3 or 4 : null;
            inV = Val(m, Apc + ".3.2.1.0");
            inHz = Val(m, Apc + ".3.2.4.0");
            outV = Val(m, Apc + ".4.2.1.0");
            load = Val(m, Apc + ".4.2.3.0");
            if (Val(m, Apc + ".4.1.1.0") is { } os)
            {
                onBattery = os is 3 or 12;   // onBattery, onBatteryTest… (12 = hot standby on some models)
                source = os switch { 2 => L.T("sieć"), 3 => L.T("bateria"), 4 => L.T("sieć (SmartBoost)"), 6 => L.T("bypass (programowy)"), 7 => L.T("wyłączone"), 9 => L.T("bypass (przełącznik)"), 10 => L.T("bypass (awaria)"), 12 => L.T("bateria (test)"), 13 => L.T("sieć (SmartTrim)"), _ => L.T($"kod {os}") };
            }
            if (Val(m, Apc + ".7.2.3.0") is { } diag)
                lastTest = (diag switch { 1 => "OK", 2 => L.T("nieudany"), 3 => L.T("nieważny"), 4 => L.T("w toku"), _ => "—" }) + (S(".7.2.4.0") is { Length: > 0 } dd ? " · " + dd : "");
        }

        if (charge == null)
        {
            // RFC 1628 UPS-MIB
            var m = Scalars(snmp, UpsMib + ".1", UpsMib + ".2", UpsMib + ".3.3", UpsMib + ".4", UpsMib + ".6.1");
            string? S(string o) => m.TryGetValue(UpsMib + o, out var v) ? v.Text().Trim() : null;
            model ??= string.Join(" ", new[] { S(".1.1.0"), S(".1.2.0") }.Where(x => !string.IsNullOrWhiteSpace(x)));
            charge = Val(m, UpsMib + ".2.4.0");
            runtime ??= Val(m, UpsMib + ".2.3.0");
            battV ??= Val(m, UpsMib + ".2.5.0", 0.1);
            battT ??= Val(m, UpsMib + ".2.7.0");
            low ??= Val(m, UpsMib + ".2.1.0") is { } bs ? bs is 3 or 4 : null;
            inV ??= Val(m, UpsMib + ".3.3.1.3.1");
            inHz ??= Val(m, UpsMib + ".3.3.1.2.1", 0.1);
            outV ??= Val(m, UpsMib + ".4.4.1.2.1");
            load ??= Val(m, UpsMib + ".4.4.1.5.1");
            if (Val(m, UpsMib + ".4.1.0") is { } os && onBattery == null)
            {
                onBattery = os == 5;
                source = os switch { 3 => L.T("sieć"), 4 => "bypass", 5 => L.T("bateria"), 6 => L.T("sieć (podwyższanie)"), 7 => L.T("sieć (obniżanie)"), 2 => L.T("brak"), _ => L.T("inne") };
            }
            alarms = (int)(Val(m, UpsMib + ".6.1.0") ?? 0);
        }
        if (charge == null && load == null && onBattery == null) return; // not a UPS after all

        if (onBattery == true) Worse("critical");
        if (low == true) Worse("critical");
        if (replace == true) Worse("warn");
        if (load >= 90) Worse("warn");
        live.BatteryPercent = charge;
        live.RuntimeMin = runtime;
        live.LoadPercent = load;
        live.OnBattery = onBattery;
        live.BatteryReplace = replace;
        live.InputVoltage = inV;
        live.Temperature ??= battT;
        live.Cpu = load;   // history: load % on the CPU chart / sparkline
        live.HardwareModel ??= string.IsNullOrWhiteSpace(model) ? null : model;
        live.ServiceTag ??= serial;

        string Pct(double? v) => v is { } x ? $"{x:0} %" : "—";
        hw.Add(new HwComponent { Kind = "battery", Name = L.T("Naładowanie"), Value = Pct(charge), Number = charge, Max = 100,
            Status = low == true ? "critical" : charge < 50 ? "warn" : "ok" });
        if (runtime != null)
            hw.Add(new HwComponent { Kind = "battery", Name = L.T("Czas podtrzymania"), Value = Rackline.Infrastructure.Format.Minutes(runtime.Value), Number = runtime,
                Status = runtime < 5 ? "critical" : runtime < 10 ? "warn" : "ok" });
        if (battV != null) hw.Add(new HwComponent { Kind = "battery", Name = L.T("Napięcie baterii"), Value = $"{battV:0.#} V", Number = battV });
        if (battT != null) hw.Add(new HwComponent { Kind = "battery", Name = L.T("Temperatura baterii"), Value = $"{battT:0} °C", Number = battT, Status = battT >= 45 ? "warn" : "ok" });
        if (replace != null) hw.Add(new HwComponent { Kind = "battery", Name = L.T("Stan baterii"), Value = replace == true ? L.T("do wymiany") : L.T("sprawna"), Status = replace == true ? "warn" : "ok" });
        if (lastTest != null) hw.Add(new HwComponent { Kind = "battery", Name = L.T("Ostatni autotest"), Value = lastTest, Status = lastTest.StartsWith(L.T("nieudany")) ? "warn" : "ok" });

        hw.Add(new HwComponent { Kind = "ups", Name = L.T("Zasilanie"), Value = source ?? (onBattery == true ? L.T("bateria") : L.T("sieć")),
            Status = onBattery == true ? "critical" : "ok", Detail = onBattery == true ? L.T("UPS pracuje z baterii — brak zasilania sieciowego") : "" });
        if (inV != null) hw.Add(new HwComponent { Kind = "ups", Name = L.T("Napięcie wejściowe"), Value = $"{inV:0} V" + (inHz is { } hz ? $" · {hz:0.#} Hz" : ""), Number = inV,
            Status = inV < 100 && onBattery == true ? "critical" : "ok" });
        if (outV != null) hw.Add(new HwComponent { Kind = "ups", Name = L.T("Napięcie wyjściowe"), Value = $"{outV:0} V", Number = outV });
        if (load != null) hw.Add(new HwComponent { Kind = "ups", Name = L.T("Obciążenie"), Value = Pct(load), Number = load, Max = 100, Status = load >= 90 ? "warn" : "ok" });
        if (alarms > 0) hw.Add(new HwComponent { Kind = "ups", Name = L.T("Alarmy UPS"), Value = alarms.ToString(), Status = "warn", Detail = L.T("aktywne alarmy w UPS-MIB (upsAlarmsPresent)") });
        live.HardwareStatus = status;
    }

    // ── File systems (HOST-RESOURCES-MIB) ───────────────────────

    /// <summary>Fixed and network disks from hrStorageTable as volumes with usage (servers, NAS, hypervisors).</summary>
    internal static void ReadVolumes(SnmpSession snmp, DeviceLive live)
    {
        foreach (var (_, r) in Table(snmp, HrStorage, 2, 3, 4, 5, 6))
        {
            if (!r.TryGetValue(2, out var type) || type.Data.ToString() is not (HrFixedDisk or HrNetworkDisk)) continue;
            var name = Txt(r, 3);
            double unit = Math.Max(1, Num(r, 4)), size = Num(r, 5) * unit, used = Num(r, 6) * unit;
            if (size < 512L * 1024 * 1024) continue;   // tiny boot / tmpfs-like partitions
            if (Regex.IsMatch(name, @"^/(boot|dev|run|sys|proc|snap)|^/tmp$|/docker/|@docker|/var/lib/", RegexOptions.IgnoreCase)) continue;
            if (live.Hardware.Any(h => h.Kind == "vol" && h.Name == name)) continue;
            var pct = used / size * 100;
            live.Hardware.Add(new HwComponent
            {
                Kind = "vol", Name = name.Length > 40 ? name[..40] + "…" : name, Value = $"{Gb(used)} / {Gb(size)} GB",
                Detail = L.T($"zajęte {pct:0}%"), Number = size / 1024 / 1024 / 1024, UsedPercent = Math.Round(pct, 1),
                Status = pct >= 95 ? "critical" : pct >= 90 ? "warn" : "ok",
            });
        }
    }

    /// <summary>UCD-SNMP CPU (100 − idle) for agents without hrProcessorLoad (Synology, QNAP, net-snmp).</summary>
    internal static void ReadUcdCpu(SnmpSession snmp, DeviceLive live)
    {
        if (live.Cpu != null) return;
        var idle = snmp.TryWalk("1.3.6.1.4.1.2021.11.11").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == UcdCpuIdle);
        if (idle != null) live.Cpu = Math.Max(0, 100 - idle.ToLong());
    }

    // ── Synology DSM ────────────────────────────────────────────

    internal static void ReadSynology(SnmpSession snmp, DeviceLive live, ref string descr)
    {
        var m = Scalars(snmp, Synology + ".1");
        string? S(string o) => m.TryGetValue(Synology + o, out var v) ? v.Text().Trim() : null;
        var status = "ok";
        void Worse(string s) { if (s == "critical" || (s == "warn" && status == "ok")) status = s; }
        if (Val(m, Synology + ".1.1.0") == 2) Worse("critical");
        if (Val(m, Synology + ".1.3.0") == 2) Worse("critical");
        if (Val(m, Synology + ".1.2.0") is { } t && t > 0) live.Temperature = t;
        var model = S(".1.5.1.0");
        if (model is { Length: > 0 }) live.HardwareModel = "Synology " + model;
        live.ServiceTag = S(".1.5.2.0");
        if (S(".1.5.3.0") is { Length: > 0 } dsm)
        {
            var upgrade = Val(m, Synology + ".1.5.4.0");
            live.Hardware.Add(new HwComponent { Kind = "fw", Name = "DSM", Value = dsm, Detail = upgrade == 1 ? L.T("dostępna aktualizacja") : "", Status = upgrade == 1 ? "warn" : "ok" });
            if (descr.Length == 0 || !descr.Contains("DSM")) descr = $"Synology {model} · {dsm}";
        }
        if (Val(m, Synology + ".1.4.1.0") is { } fan && fan == 2) { Worse("critical"); live.Hardware.Add(new HwComponent { Kind = "fan", Name = L.T("Wentylator systemowy"), Value = L.T("awaria"), Status = "critical" }); }

        foreach (var (_, r) in Table(snmp, Synology + ".2.1.1", 2, 3, 5, 6, 13))
        {
            var st = Num(r, 5);
            var health = Has(r, 13) ? Num(r, 13) : 1;
            var s = st is 4 or 5 || health is 3 or 4 ? "critical" : health == 2 || st == 3 ? "warn" : "ok";
            Worse(s);
            live.Hardware.Add(new HwComponent
            {
                Kind = "disk", Name = Txt(r, 2), Value = Txt(r, 3),
                Detail = string.Join(" · ", new[] { Has(r, 6) ? $"{Num(r, 6)} °C" : "", st switch { 1 => "", 2 => L.T("zainicjowany"), 3 => L.T("niezainicjowany"), 4 => L.T("błąd partycji systemowej"), 5 => L.T("uszkodzony"), _ => "" },
                    health switch { 2 => L.T("SMART: ostrzeżenie"), 3 => L.T("SMART: krytyczny"), 4 => L.T("SMART: awaria"), _ => "" } }.Where(x => x.Length > 0)),
                Status = s, Number2 = Has(r, 6) ? Num(r, 6) : null,
            });
        }
        foreach (var (_, r) in Table(snmp, Synology + ".3.1.1", 2, 3, 4, 5))
        {
            var st = Num(r, 3);
            var s = st == 12 ? "critical" : st == 11 ? "warn" : "ok";
            Worse(s);
            double free = Num(r, 4), total = Num(r, 5);
            live.Hardware.Add(new HwComponent
            {
                Kind = "raid", Name = Txt(r, 2), Value = SynoRaid(st), Status = s,
                Detail = total > 0 ? L.T($"wolne {Gb(free)} z {Gb(total)} GB") : "",
                UsedPercent = total > 0 ? Math.Round((total - free) / total * 100, 1) : null,
            });
        }
        live.HardwareStatus = status;
    }

    private static string SynoRaid(long s) => s switch
    {
        1 => "OK", 2 => L.T("naprawa"), 3 => L.T("migracja"), 4 => L.T("rozszerzanie"), 5 => L.T("usuwanie"), 6 => L.T("tworzenie"), 7 => L.T("synchronizacja"), 8 => L.T("sprawdzanie parzystości"),
        9 => L.T("składanie"), 10 => L.T("anulowanie"), 11 => L.T("zdegradowany"), 12 => L.T("uszkodzony"), 13 => "scrubbing", _ => L.T($"stan {s}"),
    };

    // ── QNAP QTS ────────────────────────────────────────────────

    private static readonly Regex Number = new(@"[-+]?\d+(?:[.,]\d+)?");

    private static double? Lead(string s) => Number.Match(s) is { Success: true } mm && double.TryParse(mm.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : null;

    private static double? Bytes(string s)
    {
        if (Lead(s) is not { } x) return null;
        var u = s.ToUpperInvariant();
        return x * (u.Contains("TB") ? 1L << 40 : u.Contains("GB") ? 1L << 30 : u.Contains("MB") ? 1L << 20 : u.Contains("KB") ? 1L << 10 : 1);
    }

    internal static void ReadQnap(SnmpSession snmp, DeviceLive live, ref string descr)
    {
        var m = Scalars(snmp, Qnap + ".1", Qnap + ".2", Qnap + ".3", Qnap + ".5", Qnap + ".6", Qnap + ".12", Qnap + ".13");
        string S(string o) => m.TryGetValue(Qnap + o, out var v) ? v.Text().Trim() : "";
        var status = "ok";
        void Worse(string s) { if (s == "critical" || (s == "warn" && status == "ok")) status = s; }
        if (Lead(S(".1.0")) is { } cpu) live.Cpu = cpu;
        if (Bytes(S(".2.0")) is { } memTotal and > 0 && Bytes(S(".3.0")) is { } memFree)
        {
            live.Memory = Math.Round((memTotal - memFree) / memTotal * 100);
            live.MemoryText = $"{Gb(memTotal - memFree)} / {Gb(memTotal)} GB";
        }
        if (Lead(S(".6.0")) is { } sysT and > 0) live.Temperature = sysT;
        else if (Lead(S(".5.0")) is { } ct and > 0) live.Temperature = ct;
        if (S(".12.0") is { Length: > 0 } model) { live.HardwareModel = "QNAP " + model; if (descr.Length == 0) descr = "QNAP " + model; }

        foreach (var (_, r) in Table(snmp, Qnap + ".11.1", 2, 3, 4, 5, 6, 7))
        {
            var st = Num(r, 4);
            if (st == -5) continue;   // empty bay
            var smart = Txt(r, 7);
            var s = st is -9 or -6 ? "critical" : smart.Contains("Abnormal", StringComparison.OrdinalIgnoreCase) ? "critical"
                : smart.Contains("Warning", StringComparison.OrdinalIgnoreCase) ? "warn" : "ok";
            Worse(s);
            live.Hardware.Add(new HwComponent
            {
                Kind = "disk", Name = Txt(r, 2), Value = Txt(r, 5),
                Detail = string.Join(" · ", new[] { Lead(Txt(r, 3)) is { } t ? $"{t:0} °C" : "", Txt(r, 6), smart.Length > 0 && smart != "--" ? "SMART: " + smart : "" }.Where(x => x.Length > 0)),
                Status = s, Number = Bytes(Txt(r, 6)) / (1L << 30),
            });
        }
        foreach (var (_, r) in Table(snmp, Qnap + ".17.1", 2, 3, 4, 5, 6))
        {
            var state = Txt(r, 6);
            var s = state.Contains("Ready", StringComparison.OrdinalIgnoreCase) || state.Contains("Normal", StringComparison.OrdinalIgnoreCase) || state.Length == 0 ? "ok"
                : state.Contains("Degrad", StringComparison.OrdinalIgnoreCase) || state.Contains("Rebuild", StringComparison.OrdinalIgnoreCase) || state.Contains("Sync", StringComparison.OrdinalIgnoreCase) ? "warn" : "critical";
            Worse(s);
            double? total = Bytes(Txt(r, 4)), free = Bytes(Txt(r, 5));
            var pct = total is > 0 && free != null ? Math.Round((total.Value - free.Value) / total.Value * 100, 1) : (double?)null;
            live.Hardware.Add(new HwComponent
            {
                Kind = "raid", Name = Txt(r, 2), Value = state.Length > 0 ? state : "—", Status = s,
                Detail = string.Join(" · ", new[] { Txt(r, 3), total != null && free != null ? L.T($"wolne {Txt(r, 5)} z {Txt(r, 4)}") : "" }.Where(x => x.Length > 0)),
                UsedPercent = pct,
            });
        }
        live.HardwareStatus = status;
    }
}
