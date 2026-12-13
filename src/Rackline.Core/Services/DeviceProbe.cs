using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Collects a <see cref="DeviceLive"/> snapshot over SNMP (standard MIBs + MikroTik / Cisco / Juniper extensions).</summary>
public static partial class DeviceProbe
{
    private const string SysGroup = "1.3.6.1.2.1.1";
    private const string IfTable = "1.3.6.1.2.1.2.2.1";
    private const string IfXTable = "1.3.6.1.2.1.31.1.1.1";
    private const string BasePortIfIndex = "1.3.6.1.2.1.17.1.4.1.2";
    private const string Dot1qPvid = "1.3.6.1.2.1.17.7.1.4.5.1.1";
    private const string HrProcessorLoad = "1.3.6.1.2.1.25.3.3.1.2";
    private const string HrStorage = "1.3.6.1.2.1.25.2.3.1";
    private const string HrStorageRam = "1.3.6.1.2.1.25.2.1.2";
    private const string CiscoCpu1Min = "1.3.6.1.4.1.9.9.109.1.1.1.1.7";
    private const string CiscoMemPool = "1.3.6.1.4.1.9.9.48.1.1.1";
    private const string CiscoTemp = "1.3.6.1.4.1.9.9.13.1.3.1.3";
    private const string JuniperOperating = "1.3.6.1.4.1.2636.3.1.13.1";
    private const string MikrotikHealth = "1.3.6.1.4.1.14988.1.1.3";
    private const string EntitySensor = "1.3.6.1.2.1.99.1.1.1";
    private const string PethMainPse = "1.3.6.1.2.1.105.1.3.1.1";

    private static readonly Regex WanName = new(@"^(wan|internet|pppoe|dialer|ether1$|sfp-?sfpplus1$|ge-0/0/0|gi(gabitethernet)?0/0/0$)", RegexOptions.IgnoreCase);

    public sealed record Result(DeviceLive Live, string SysDescr);

    public static Result Collect(Device device, CredentialProfile? cred, DeviceLive? previous, int timeoutMs)
    {
        var snmp = new SnmpSession(device.Ip, device.SnmpPort, cred, timeoutMs);
        var now = DateTime.Now;

        // System group — also the reachability check (throws on timeout / auth failure).
        // One retry: management controllers (iDRAC, iLO) sometimes answer the first request of a burst late.
        List<Lextm.SharpSnmpLib.Variable> sysVars;
        try { sysVars = snmp.Walk(SysGroup); }
        catch (Lextm.SharpSnmpLib.Messaging.TimeoutException) { sysVars = snmp.Walk(SysGroup); }
        var sys = sysVars.Where(v => v.IsValue()).GroupBy(v => v.Id.ToString()).ToDictionary(g => g.Key, g => g.First());
        if (sys.Count == 0) throw new SnmpAccessException(L.T("SNMP odpowiada, ale nie udostępnia danych systemu — sprawdź widok MIB (view) przypisany do community / grupy użytkownika."));
        var live = new DeviceLive
        {
            Time = now,
            SysName = sys.TryGetValue(SysGroup + ".5.0", out var n) ? n.Text() : "",
            UptimeSeconds = sys.TryGetValue(SysGroup + ".3.0", out var up) ? (long)(up.ToULong() / 100) : 0,
        };
        var descr = sys.TryGetValue(SysGroup + ".1.0", out var d) ? d.Text().Trim() : "";
        // Enterprise number from sysObjectID (1.3.6.1.4.1.<ent>…): vendor MIBs are only queried on that vendor's
        // gear — some agents (iDRAC, iLO…) take seconds or never answer for foreign subtrees.
        var ent = sys.TryGetValue(SysGroup + ".2.0", out var oidVar) && oidVar.Data.ToString() is { } so && so.StartsWith("1.3.6.1.4.1.")
            && int.TryParse(so.Split('.')[6], out var e) ? e : 0;
        var bmc = ent is Ent.Dell or Ent.Hp or Ent.Supermicro or Ent.Lenovo or Ent.Ibm;

        ReadInterfaces(snmp, live, previous);
        ReadCpu(snmp, live, ent);
        ReadMemory(snmp, live, ent);
        ReadTemperature(snmp, live, ent, bmc);
        if (ent == Fortinet) ReadFortiGate(snmp, live, ref descr);
        if (ent == Begemot || IsPfFirewall(descr)) ReadPfStates(snmp, live);
        if (ent == Ent.Dell) ReadIdrac(snmp, live, previous);
        if (ent == Ent.Hp) ReadIlo(snmp, live, previous);
        if (descr.Length == 0 && live.HardwareModel != null) descr = (ent == Ent.Dell ? "Dell iDRAC · " : ent == Ent.Hp ? "HPE iLO · " : "") + live.HardwareModel;
        if (ent == Ent.Synology) { ReadUcdCpu(snmp, live); ReadSynology(snmp, live, ref descr); }
        if (ent == Ent.Qnap) ReadQnap(snmp, live, ref descr);
        if (!bmc && device.Type is DeviceType.Server or DeviceType.Storage or DeviceType.Hypervisor) ReadVolumes(snmp, live);
        if (!bmc && IsUps(device, ent)) ReadUps(snmp, live, ent);
        if (!bmc && device.Type is DeviceType.Switch or DeviceType.Router or DeviceType.AccessPoint) ReadPoe(snmp, live);
        PickWan(device, live);
        try { ReadNeighbors(snmp, live, ent, bmc); }
        catch (SnmpException) { /* discovery is optional — keep the rest of the snapshot */ }
        try { if (!bmc) ReadArpAndFdb(snmp, live); }
        catch (SnmpException) { }
        return new Result(live, descr);
    }

    private static class Ent
    {
        public const int Cisco = 9, Hp = 232, Dell = 674, Juniper = 2636, Ibm = 2, Supermicro = 10876, Lenovo = 19046, MikroTik = 14988, Synology = 6574, Qnap = 24681;
    }

    // ── Server management controllers (iDRAC / iLO) ─────────────

    private const string IdracGlobalStatus = "1.3.6.1.4.1.674.10892.5.2.1.0";       // 3 ok, 4 non-critical, 5 critical, 6 non-recoverable
    private const string IdracSystem = "1.3.6.1.4.1.674.10892.5.1.3";               // .2 service tag, .12 model
    private const string IdracTemp = "1.3.6.1.4.1.674.10892.5.4.700.20.1";          // .6 reading (0.1 °C)
    private const string IdracPower = "1.3.6.1.4.1.674.10892.5.4.600.30.1";         // .5 type (26 = system watts), .6 reading
    private const string IloCondition = "1.3.6.1.4.1.232.6.1.3.0";                  // 2 ok, 3 degraded, 4 failed
    private const string IloTemp = "1.3.6.1.4.1.232.6.2.6.8.1.4";                   // °C per sensor

    private static readonly TimeSpan InventoryEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(5);

    /// <summary>Rows of a table restricted to the given columns: index → (column → value).</summary>
    private static List<(string Index, Dictionary<int, Variable> Cols)> Table(SnmpSession snmp, string table, params int[] columns)
    {
        var rows = new Dictionary<string, Dictionary<int, Variable>>();
        var baseLen = table.Split('.').Length;
        foreach (var col in columns)
            foreach (var v in snmp.TryWalk(table + "." + col).Where(v => v.IsValue()))
            {
                var idx = string.Join(".", v.Id.ToNumerical().Skip(baseLen + 1));
                if (!rows.TryGetValue(idx, out var r)) rows[idx] = r = new();
                r[col] = v;
            }
        return rows.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private static string Txt(Dictionary<int, Variable> r, int c) => r.TryGetValue(c, out var v) ? v.Text().Trim() : "";
    private static long Num(Dictionary<int, Variable> r, int c) => r.TryGetValue(c, out var v) ? v.ToLong() : 0;
    private static bool Has(Dictionary<int, Variable> r, int c) => r.ContainsKey(c);

    /// <summary>Dell ObjectStatusEnum / probe status → ok | warn | critical | unknown.</summary>
    private static string DellStatus(long v) => v switch { 3 => "ok", 4 or 7 => "warn", 5 or 6 or 8 or 9 or 10 => "critical", _ => "unknown" };

    private static void KeepFromPrevious(DeviceLive live, DeviceLive? previous, bool inventory, bool log)
    {
        if (previous == null) return;
        if (!inventory)
        {
            live.Hardware.AddRange(previous.Hardware.Where(h => h.Kind is "cpu" or "mem" or "disk" or "nic"));
            live.NicTime = previous.NicTime;
            live.HardwareModel ??= previous.HardwareModel;
            live.ServiceTag ??= previous.ServiceTag;
            live.InventoryTime = previous.InventoryTime;
        }
        if (!log) { live.HardwareLog = previous.HardwareLog; live.LogTime = previous.LogTime; }
    }

    private static void ReadIdrac(SnmpSession snmp, DeviceLive live, DeviceLive? previous)
    {
        const string P = "1.3.6.1.4.1.674.10892.5.4.";
        var status = snmp.TryWalk("1.3.6.1.4.1.674.10892.5.2.1").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == IdracGlobalStatus);
        if (status != null) live.HardwareStatus = status.ToLong() switch { 3 => "ok", 4 => "warn", 5 or 6 => "critical", _ => null };

        // Sensors — every poll
        foreach (var (_, r) in Table(snmp, P + "700.20.1", 5, 6, 8))
        {
            var c = Num(r, 6) / 10.0;
            live.Hardware.Add(new HwComponent { Kind = "temp", Name = Txt(r, 8), Value = Has(r, 6) ? $"{c:0.#} °C" : "—", Number = Has(r, 6) ? c : null, Status = DellStatus(Num(r, 5)) });
        }
        foreach (var (_, r) in Table(snmp, P + "700.12.1", 5, 6, 8))
            live.Hardware.Add(new HwComponent { Kind = "fan", Name = Txt(r, 8), Value = Has(r, 6) ? $"{Num(r, 6):N0} RPM" : "—", Number = Has(r, 6) ? Num(r, 6) : null, Status = DellStatus(Num(r, 5)) });
        foreach (var (_, r) in Table(snmp, P + "600.12.1", 5, 6, 8, 9))
            live.Hardware.Add(new HwComponent
            {
                Kind = "psu", Name = Txt(r, 8).Replace(" Status", ""), Value = Num(r, 6) > 0 ? $"{Num(r, 6) / 10:0} W" : "—",
                Detail = Num(r, 9) > 0 ? L.T($"wejście {Num(r, 9)} V") : "", Status = DellStatus(Num(r, 5)),
            });
        foreach (var (_, r) in Table(snmp, IdracPower, 6, 7))
            if (Num(r, 7) == 26) { live.PowerW = Num(r, 6); break; }   // type 26 = system board power consumption (W)

        var temps = live.Hardware.Where(h => h.Kind == "temp" && h.Number is > 0 and < 150).ToList();
        var cpuTemps = temps.Where(h => h.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase)).ToList();
        if ((cpuTemps.Count > 0 ? cpuTemps : temps).Select(h => h.Number!.Value).DefaultIfEmpty().Max() is var t and > 0) live.Temperature = t;

        // Inventory — every 15 minutes
        var inventory = previous?.InventoryTime is not { } it || DateTime.Now - it > InventoryEvery;
        if (inventory)
        {
            live.InventoryTime = DateTime.Now;
            var sys = snmp.TryWalk(IdracSystem).Where(v => v.IsValue()).GroupBy(v => v.Id.ToString()).ToDictionary(g => g.Key, g => g.First().Text().Trim());
            if (sys.TryGetValue(IdracSystem + ".12.0", out var model) && model.Length > 0) live.HardwareModel = model.StartsWith("PowerEdge") ? "Dell " + model : model;
            if (sys.TryGetValue(IdracSystem + ".2.0", out var tag) && tag.Length > 0) live.ServiceTag = tag;

            foreach (var (_, r) in Table(snmp, P + "1100.30.1", 5, 12, 17, 19, 23, 26))
                live.Hardware.Add(new HwComponent
                {
                    Kind = "cpu", Name = Txt(r, 26).Replace("CPU.Socket.", "CPU "), Value = Txt(r, 23).Replace("(R)", "").Replace("  ", " "),
                    Detail = L.T($"{Num(r, 17)} rdzeni / {Num(r, 19)} wątków · {Num(r, 12)} MHz"), Number = Num(r, 17), Status = DellStatus(Num(r, 5)),
                });
            foreach (var (_, r) in Table(snmp, P + "1100.50.1", 5, 8, 14, 15, 21, 22))
            {
                var gb = Num(r, 14) / 1024.0 / 1024.0;
                live.Hardware.Add(new HwComponent
                {
                    Kind = "mem", Name = Txt(r, 8).Replace("DIMM.Socket.", "DIMM "), Value = $"{gb:0.#} GB",
                    Detail = string.Join(" · ", new[] { Num(r, 15) > 0 ? $"{Num(r, 15)} MHz" : "", Txt(r, 21), Txt(r, 22) }.Where(x => x.Length > 0)),
                    Number = gb, Status = DellStatus(Num(r, 5)),
                });
            }
            foreach (var (_, r) in Table(snmp, "1.3.6.1.4.1.674.10892.5.5.1.20.130.4.1", 2, 3, 4, 6, 11, 24, 55))
            {
                var gb = Num(r, 11) / 1024.0;
                var state = Num(r, 4) switch { 2 => L.T("gotowy"), 3 => "online", 4 => L.T("obcy"), 5 => "offline", 6 => L.T("zablokowany"), 7 => L.T("awaria"), 8 => "non-RAID", 9 => L.T("usunięty"), 10 => L.T("tylko odczyt"), _ => L.T("nieznany") };
                live.Hardware.Add(new HwComponent
                {
                    Kind = "disk", Name = Txt(r, 55) is { Length: > 0 } dn ? dn : Txt(r, 2),
                    Value = gb >= 1000 ? $"{gb / 1024:0.##} TB" : $"{gb:0} GB",
                    Detail = $"{Txt(r, 3)} {Txt(r, 6)} · {state}".Trim(), Number = gb,
                    Status = Num(r, 4) == 7 ? "critical" : DellStatus(Num(r, 24)),
                });
            }
        }

        // Event log (SEL) — every 5 minutes
        var log = previous?.LogTime is not { } lt || DateTime.Now - lt > LogEvery;
        if (log)
        {
            live.LogTime = DateTime.Now;
            live.HardwareLog = Table(snmp, P + "300.40.1", 5, 7, 8)
                .Select(x => new HwLogEntry { Message = Txt(x.Cols, 5), Severity = DellStatus(Num(x.Cols, 7)), Time = DellDate(Txt(x.Cols, 8)) })
                .Where(e => e.Message.Length > 0)
                .OrderByDescending(e => e.Time ?? DateTime.MinValue).Take(200).ToList();
        }
        KeepFromPrevious(live, previous, inventory, log);
    }

    /// <summary>Dell CIM date "20261202100256.000000+060" → local time.</summary>
    private static DateTime? DellDate(string s)
    {
        if (s.Length < 14 || !DateTime.TryParseExact(s[..14], "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)) return null;
        // Offset in minutes after the fraction (e.g. +060); convert to this computer's local time.
        var m = Regex.Match(s, @"([+-])(\d{3})$");
        if (!m.Success) return t;
        var offset = TimeSpan.FromMinutes(int.Parse(m.Groups[2].Value) * (m.Groups[1].Value == "-" ? -1 : 1));
        return new DateTimeOffset(t, offset).LocalDateTime;
    }

    // HPE iLO (CPQ MIBs). Condition: 1 other, 2 ok, 3 degraded, 4 failed.
    private static string HpCondition(long v) => v switch { 2 => "ok", 3 => "warn", 4 => "critical", _ => "unknown" };

    private static readonly string[] HpLocale = { "", "inne", "nieznany", "system", "płyta główna", "płyta I/O", "CPU", "pamięć", "dysk", "nośnik wymienny", "zasilacz", "otoczenie", "obudowa", "karta mostka" };

    private static void ReadIlo(SnmpSession snmp, DeviceLive live, DeviceLive? previous)
    {
        var cond = snmp.TryWalk("1.3.6.1.4.1.232.6.1.3").FirstOrDefault(v => v.IsValue() && v.Id.ToString() == IloCondition);
        if (cond != null) live.HardwareStatus = cond.ToLong() switch { 2 => "ok", 3 => "warn", 4 => "critical", _ => null };

        // cpqHeTemperatureTable: .3 locale, .4 °C, .5 threshold, .6 condition
        foreach (var (idx, r) in Table(snmp, "1.3.6.1.4.1.232.6.2.6.8.1", 3, 4, 5, 6))
        {
            if (Num(r, 4) <= 0) continue;
            var loc = Num(r, 3) is var l && l > 0 && l < HpLocale.Length ? L.T(HpLocale[l]) : L.T("czujnik");
            live.Hardware.Add(new HwComponent
            {
                Kind = "temp", Name = $"{loc} {idx.Split('.').Last()}", Value = $"{Num(r, 4)} °C", Number = Num(r, 4),
                Detail = Num(r, 5) > 0 ? L.T($"próg {Num(r, 5)} °C") : "", Status = HpCondition(Num(r, 6)),
            });
        }
        // cpqHeFltTolFanTable: .3 locale, .4 present (3), .6 speed (2 normal, 3 high), .9 condition, .12 % speed
        foreach (var (idx, r) in Table(snmp, "1.3.6.1.4.1.232.6.2.6.7.1", 3, 4, 6, 9, 12))
        {
            if (Has(r, 4) && Num(r, 4) != 3) continue;
            live.Hardware.Add(new HwComponent
            {
                Kind = "fan", Name = L.T($"Wentylator {idx.Split('.').Last()}"),
                Value = Num(r, 12) > 0 ? $"{Num(r, 12)} %" : Num(r, 6) == 3 ? L.T("wysokie obroty") : L.T("normalne obroty"),
                Number = Num(r, 12) > 0 ? Num(r, 12) : null, Status = HpCondition(Num(r, 9)),
            });
        }
        // cpqHeFltTolPowerSupplyTable: .2 bay, .4 condition, .7 used W, .8 max W
        foreach (var (_, r) in Table(snmp, "1.3.6.1.4.1.232.6.2.9.3.1", 2, 4, 7, 8))
            live.Hardware.Add(new HwComponent
            {
                Kind = "psu", Name = L.T($"Zasilacz {Num(r, 2)}"), Value = Num(r, 7) > 0 ? $"{Num(r, 7)} W" : "—",
                Detail = Num(r, 8) > 0 ? L.T($"maks. {Num(r, 8)} W") : "", Number = Num(r, 7), Status = HpCondition(Num(r, 4)),
            });
        var psuW = live.Hardware.Where(h => h.Kind == "psu").Sum(h => h.Number ?? 0);
        if (psuW > 0) live.PowerW = psuW;

        var temps = live.Hardware.Where(h => h.Kind == "temp" && h.Number is > 0).ToList();
        var cpuTemps = temps.Where(h => h.Name.StartsWith("CPU")).ToList();
        if (temps.Count > 0) live.Temperature = (cpuTemps.Count > 0 ? cpuTemps : temps).Max(h => h.Number!.Value);

        var inventory = previous?.InventoryTime is not { } it || DateTime.Now - it > InventoryEvery;
        if (inventory)
        {
            live.InventoryTime = DateTime.Now;
            var product = snmp.TryWalk("1.3.6.1.4.1.232.2.2.4.2").FirstOrDefault(v => v.IsValue());
            if (product != null && product.Text().Trim().Length > 0) live.HardwareModel = product.Text().Trim();
            var serial = snmp.TryWalk("1.3.6.1.4.1.232.2.2.2.1").FirstOrDefault(v => v.IsValue());
            if (serial != null && serial.Text().Trim().Length > 0) live.ServiceTag = serial.Text().Trim();

            // cpqSeCpuTable: .3 name, .4 speed MHz, .6 status (2 ok, 3 degraded, 4 failed, 5 disabled), .15 cores, .25 threads
            foreach (var (idx, r) in Table(snmp, "1.3.6.1.4.1.232.1.2.2.1.1", 3, 4, 6, 15, 25))
                live.Hardware.Add(new HwComponent
                {
                    Kind = "cpu", Name = $"CPU {idx.Split('.').Last()}", Value = Txt(r, 3),
                    Detail = string.Join(" · ", new[] { Num(r, 15) > 0 ? L.T($"{Num(r, 15)} rdzeni") + (Num(r, 25) > 0 ? L.T($" / {Num(r, 25)} wątków") : "") : "", Num(r, 4) > 0 ? $"{Num(r, 4)} MHz" : "" }.Where(x => x.Length > 0)),
                    Number = Num(r, 15), Status = Num(r, 6) switch { 2 => "ok", 3 => "warn", 4 => "critical", _ => "unknown" },
                });
            // cpqHeResMem2ModuleTable: .6 size KB, .13 location, .19 status (2 notPresent), .20 condition
            foreach (var (_, r) in Table(snmp, "1.3.6.1.4.1.232.6.2.14.13.1", 6, 13, 19, 20))
            {
                if (Num(r, 19) == 2 || Num(r, 6) <= 0) continue;
                var gb = Num(r, 6) / 1024.0 / 1024.0;
                live.Hardware.Add(new HwComponent { Kind = "mem", Name = Txt(r, 13), Value = $"{gb:0.#} GB", Number = gb, Status = HpCondition(Num(r, 20)) });
            }
            // cpqNicIfPhysAdapterTable: .4 MAC, .5 slot (0 = embedded), .10 port, .11 duplex (3 full), .12 condition,
            // .14 status (2 ok, 3 general failure, 4 link failure), .33 speed (bit/s)
            foreach (var (idx, r) in Table(snmp, "1.3.6.1.4.1.232.18.2.3.1.1", 4, 5, 10, 11, 12, 14, 33))
            {
                var mac = r.TryGetValue(4, out var mv) && mv.Data is Lextm.SharpSnmpLib.OctetString mo && mo.GetRaw().Length == 6
                    ? string.Join(":", mo.GetRaw().Select(b => b.ToString("X2"))) : "";
                if (mac.Length == 0 && !Has(r, 14)) continue;
                var speed = Num(r, 33) > 100_000 ? Num(r, 33) / 1_000_000.0 : Num(r, 33);
                var link = Num(r, 14) switch { 2 => true, 4 => false, _ => (bool?)null };
                live.Hardware.Add(new HwComponent
                {
                    Kind = "nic", Name = Num(r, 5) > 0 ? L.T($"Karta w slocie {Num(r, 5)} · port {Num(r, 10)}") : L.T($"Karta wbudowana · port {(Num(r, 10) > 0 ? Num(r, 10).ToString() : idx.Split('.').Last())}"),
                    Value = mac.Length > 0 ? mac : "—",
                    Detail = string.Join(" · ", new[] { link == true ? "link" : link == false ? L.T("brak linku") : "", speed > 0 ? (speed >= 1000 ? $"{speed / 1000:0.#} Gb/s" : $"{speed:0} Mb/s") : "", Num(r, 11) == 3 ? "full duplex" : Num(r, 11) == 2 ? "half duplex" : "" }.Where(x => x.Length > 0)),
                    Number = link switch { true => 1, false => 0, _ => null }, Number2 = speed > 0 ? speed : null,
                    Status = Num(r, 12) switch { 3 => "warn", 4 => "critical", _ => link == true ? "ok" : "unknown" },
                });
            }
            live.NicTime = DateTime.Now;
            // cpqDaPhyDrvTable: .3 model, .6 status (2 ok, 3 failed, 4 predictive failure), .45 size MB, .64 location
            foreach (var (idx, r) in Table(snmp, "1.3.6.1.4.1.232.3.2.5.1.1", 3, 6, 45, 64))
            {
                var gb = Num(r, 45) / 1024.0;
                live.Hardware.Add(new HwComponent
                {
                    Kind = "disk", Name = Txt(r, 64) is { Length: > 0 } loc ? loc : L.T($"Dysk {idx}"), Value = gb >= 1000 ? $"{gb / 1024:0.##} TB" : gb > 0 ? $"{gb:0} GB" : "—",
                    Detail = Txt(r, 3), Number = gb, Status = Num(r, 6) switch { 2 => "ok", 3 => "critical", 4 => "warn", _ => "unknown" },
                });
            }
        }

        // Integrated Management Log (cpqHeEventLogTable): severity .3 (2 info, 3 infoWithAlert, 6 repaired, 9 caution, 15 critical),
        // timestamps are 7-byte octet dates; the description is the longest text column.
        var log = previous?.LogTime is not { } lt || DateTime.Now - lt > LogEvery;
        if (log)
        {
            live.LogTime = DateTime.Now;
            var entries = new List<HwLogEntry>();
            foreach (var (_, r) in Table(snmp, "1.3.6.1.4.1.232.6.2.11.3.1", 3, 7, 8, 9, 10, 11))
            {
                var text = r.Where(kv => kv.Key >= 9 && kv.Value.Data is Lextm.SharpSnmpLib.OctetString).Select(kv => kv.Value.Text().Trim())
                    .Where(t => t.Length > 3 && t.All(ch => !char.IsControl(ch))).OrderByDescending(t => t.Length).FirstOrDefault();
                if (text == null) continue;
                entries.Add(new HwLogEntry
                {
                    Message = text, Time = HpDate(r, 8) ?? HpDate(r, 7),
                    Severity = Num(r, 3) switch { 15 => "critical", 9 => "warn", 2 or 3 or 6 => "ok", _ => "unknown" },
                });
            }
            live.HardwareLog = entries.OrderByDescending(e => e.Time ?? DateTime.MinValue).Take(200).ToList();
        }
        KeepFromPrevious(live, previous, inventory, log);
    }

    /// <summary>HP octet date: year (2 bytes), month, day, hour, minute.</summary>
    private static DateTime? HpDate(Dictionary<int, Variable> r, int c)
    {
        if (!r.TryGetValue(c, out var v) || v.Data is not Lextm.SharpSnmpLib.OctetString os) return null;
        var b = os.GetRaw();
        if (b.Length < 6) return null;
        try { return new DateTime(b[0] * 256 + b[1], b[2], b[3], b[4], b[5], 0); } catch (ArgumentOutOfRangeException) { return null; }
    }

    // ── ARP / MAC tables (topology inference without LLDP) ─────

    private const string IpNetToMediaPhys = "1.3.6.1.2.1.4.22.1.2";
    private const string Dot1qFdbPort = "1.3.6.1.2.1.17.7.1.2.2.1.2";
    private const string Dot1dFdbPort = "1.3.6.1.2.1.17.4.3.1.2";

    private static void ReadArpAndFdb(SnmpSession snmp, DeviceLive live)
    {
        // ARP: index ifIndex.a.b.c.d → MAC
        var baseArp = IpNetToMediaPhys.Split('.').Length;
        foreach (var v in snmp.TryWalk(IpNetToMediaPhys).Where(v => v.IsValue()))
        {
            var n = v.Id.ToNumerical();
            if (n.Length != baseArp + 5 || v.Data is not OctetString m || m.GetRaw().Length != 6) continue;
            live.Arp.Add(new ArpEntry { IfIndex = (int)n[baseArp], Ip = string.Join('.', n.Skip(baseArp + 1)), Mac = Mac(m.GetRaw()) });
        }

        // FDB: Q-BRIDGE (index fdbId.m1..m6) or BRIDGE-MIB (index m1..m6) → bridge port → ifIndex
        var bridgeToIf = snmp.TryWalk(BasePortIfIndex).Where(v => v.IsValue()).ToDictionary(v => v.Index(), v => (int)v.ToLong());
        if (bridgeToIf.Count == 0) return;
        var rows = snmp.TryWalk(Dot1qFdbPort).Where(v => v.IsValue()).ToList();
        var baseLen = Dot1qFdbPort.Split('.').Length + 1;   // skip fdbId
        if (rows.Count == 0) { rows = snmp.TryWalk(Dot1dFdbPort).Where(v => v.IsValue()).ToList(); baseLen = Dot1dFdbPort.Split('.').Length; }
        var seen = new HashSet<(string, int)>();
        foreach (var v in rows)
        {
            var n = v.Id.ToNumerical();
            if (n.Length != baseLen + 6) continue;
            var mac = string.Join(':', n.Skip(baseLen).Select(x => ((byte)x).ToString("x2")));
            if (!bridgeToIf.TryGetValue((int)v.ToLong(), out var ifIndex) || live.OwnMacs.Contains(mac)) continue;
            if (seen.Add((mac, ifIndex))) live.Fdb.Add(new FdbEntry { Mac = mac, IfIndex = ifIndex });
        }
    }

    // ── Neighbours (LLDP / CDP / MikroTik) ──────────────────────

    private const string LldpLocPort = "1.0.8802.1.1.2.1.3.7.1";
    private const string LldpRem = "1.0.8802.1.1.2.1.4.1.1";
    private const string LldpRemManAddr = "1.0.8802.1.1.2.1.4.2.1.3";
    private const string CdpCache = "1.3.6.1.4.1.9.9.23.1.2.1.1";
    private const string MikrotikNeighbor = "1.3.6.1.4.1.14988.1.1.11.1.1";

    private static void ReadNeighbors(SnmpSession snmp, DeviceLive live, int ent, bool bmc)
    {
        if (bmc) return; // management controllers have no switching neighbours
        var found = new List<Neighbor>();
        IfStat? IfByIndex(int i) => live.Interfaces.FirstOrDefault(x => x.Index == i);

        // LLDP: local port number → our interface (by port id / description, else same number).
        var locPorts = snmp.TryWalk(LldpLocPort).Where(v => v.IsValue()).GroupBy(v => v.Index())
            .ToDictionary(g => g.Key, g => g.ToDictionary(v => Column(v, LldpLocPort), v => Printable(v)));
        IfStat? LocalIf(int portNum)
        {
            if (locPorts.TryGetValue(portNum, out var cols))
            {
                var id = cols.GetValueOrDefault(3) ?? "";
                var desc = cols.GetValueOrDefault(4) ?? "";
                var match = live.Interfaces.FirstOrDefault(i => i.Name.Equals(id, StringComparison.OrdinalIgnoreCase) || (desc.Length > 0 && (i.Name.Equals(desc, StringComparison.OrdinalIgnoreCase) || i.Alias == desc)));
                if (match != null) return match;
            }
            return IfByIndex(portNum);
        }

        var rem = snmp.TryWalk(LldpRem).Where(v => v.IsValue()).ToList();
        if (rem.Count > 0)
        {
            var baseLen = LldpRem.Split('.').Length;
            // Management IPs: index … timeMark.localPort.remIndex.subtype(1=IPv4).len(4).a.b.c.d
            var ips = new Dictionary<(uint, uint), string>();
            foreach (var v in snmp.TryWalk(LldpRemManAddr).Where(v => v.IsValue()))
            {
                var n = v.Id.ToNumerical();
                var b = LldpRemManAddr.Split('.').Length;
                if (n.Length >= b + 9 && n[b + 3] == 1 && n[b + 4] == 4)
                    ips[(n[b + 1], n[b + 2])] = string.Join('.', n.Skip(b + 5).Take(4));
            }
            // OID: base.column.timeMark.localPortNum.remIndex
            foreach (var row in rem.GroupBy(v => { var n = v.Id.ToNumerical(); return (Port: n[baseLen + 2], Idx: n[baseLen + 3]); }))
            {
                var cols = row.ToDictionary(v => (int)v.Id.ToNumerical()[baseLen], v => v);
                var local = LocalIf((int)row.Key.Port);
                found.Add(new Neighbor
                {
                    Protocol = "LLDP",
                    LocalIfIndex = local?.Index,
                    LocalPort = local?.Name ?? (locPorts.TryGetValue((int)row.Key.Port, out var lp) ? lp.GetValueOrDefault(3) ?? "" : row.Key.Port.ToString()),
                    Name = cols.TryGetValue(9, out var sn) ? Printable(sn) : cols.TryGetValue(5, out var ch) ? Printable(ch) : "?",
                    Port = cols.TryGetValue(8, out var pd) && Printable(pd).Length > 0 ? Printable(pd) : cols.TryGetValue(7, out var pid) ? Printable(pid) : "",
                    Platform = cols.TryGetValue(10, out var sd) ? FirstLine(Printable(sd)) : "",
                    Mac = cols.TryGetValue(5, out var mac) && mac.Data is OctetString { } os && os.GetRaw().Length == 6 ? Mac(os.GetRaw()) : null,
                    Ip = ips.GetValueOrDefault((row.Key.Port, row.Key.Idx)),
                });
            }
        }

        // CDP: index ifIndex.deviceIndex
        foreach (var row in (ent is Ent.Cisco or 0 or 11 ? snmp.TryWalk(CdpCache) : new()).Where(v => v.IsValue()).GroupBy(v => { var n = v.Id.ToNumerical(); var b = CdpCache.Split('.').Length; return (If: (int)n[b + 1], Dev: n[b + 2]); }))
        {
            var cols = row.ToDictionary(v => Column(v, CdpCache), v => v);
            var addr = cols.TryGetValue(4, out var a) && a.Data is OctetString ao && ao.GetRaw().Length == 4 ? string.Join('.', ao.GetRaw()) : null;
            found.Add(new Neighbor
            {
                Protocol = "CDP",
                LocalIfIndex = row.Key.If,
                LocalPort = IfByIndex(row.Key.If)?.Name ?? row.Key.If.ToString(),
                Name = cols.TryGetValue(6, out var id) ? Printable(id) : "?",
                Port = cols.TryGetValue(7, out var p) ? Printable(p) : "",
                Platform = cols.TryGetValue(8, out var pl) ? Printable(pl) : "",
                Ip = addr,
            });
        }

        // MikroTik neighbour table (MNDP / CDP / LLDP as seen by RouterOS): index → ip, mac, platform, identity, ifIndex
        foreach (var row in (ent is Ent.MikroTik or 0 ? snmp.TryWalk(MikrotikNeighbor) : new()).Where(v => v.IsValue()).GroupBy(v => v.Index()))
        {
            var cols = row.ToDictionary(v => Column(v, MikrotikNeighbor), v => v);
            var ifIndex = cols.TryGetValue(8, out var ii) ? (int?)ii.ToLong() : null;
            found.Add(new Neighbor
            {
                Protocol = "MNDP",
                LocalIfIndex = ifIndex,
                LocalPort = ifIndex is { } x ? IfByIndex(x)?.Name ?? x.ToString() : "",
                Name = cols.TryGetValue(6, out var idn) ? Printable(idn) : "?",
                Ip = cols.TryGetValue(2, out var ip) ? ip.Data.ToString() : null,
                Mac = cols.TryGetValue(3, out var m) && m.Data is OctetString mo && mo.GetRaw().Length == 6 ? Mac(mo.GetRaw()) : null,
                Platform = string.Join(" ", new[] { cols.TryGetValue(5, out var pf) ? Printable(pf) : "", cols.TryGetValue(4, out var ver) ? Printable(ver) : "" }.Where(s => s.Length > 0)),
            });
        }

        // One entry per (local port, neighbour name); LLDP/CDP carry the remote port, so they win over MNDP.
        live.Neighbors = found
            .Where(n => n.Name.Length > 0 && n.Name != "?")
            .GroupBy(n => (n.LocalIfIndex, Name: n.Name.ToLowerInvariant()))
            .Select(g =>
            {
                var best = g.OrderBy(n => n.Protocol == "MNDP").First();
                best.Ip ??= g.Select(n => n.Ip).FirstOrDefault(ip => ip != null);
                best.Mac ??= g.Select(n => n.Mac).FirstOrDefault(m => m != null);
                if (best.Platform.Length == 0) best.Platform = g.Select(n => n.Platform).FirstOrDefault(p => p.Length > 0) ?? "";
                return best;
            })
            .ToList();
    }

    /// <summary>OctetString as text, or as hex/MAC when it holds binary data.</summary>
    private static string Printable(Variable v)
    {
        if (v.Data is not OctetString s) return v.Data.ToString() ?? "";
        var raw = s.GetRaw();
        if (raw.All(b => b is >= 0x20 and < 0x7f or (byte)'\t' or (byte)'\r' or (byte)'\n') || raw.Length == 0)
            return System.Text.Encoding.UTF8.GetString(raw).Trim('\0', ' ');
        try
        {
            var text = new System.Text.UTF8Encoding(false, true).GetString(raw).Trim('\0', ' ');
            if (text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t')) return text;
        }
        catch (System.Text.DecoderFallbackException) { }
        return raw.Length == 6 ? Mac(raw) : Convert.ToHexString(raw);
    }

    private static string Mac(byte[] b) => string.Join(':', b.Select(x => x.ToString("x2")));
    private static string FirstLine(string s) => s.Split('\n', '\r').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";

    // ── Interfaces ──────────────────────────────────────────────

    private static void ReadInterfaces(SnmpSession snmp, DeviceLive live, DeviceLive? previous)
    {
        var map = new SortedDictionary<int, IfStat>();
        IfStat At(int i) => map.TryGetValue(i, out var s) ? s : map[i] = new IfStat { Index = i };
        ulong in32 = 0, out32 = 0;
        var hc = new HashSet<int>();
        var counters32 = new Dictionary<int, (ulong In, ulong Out)>();

        foreach (var v in snmp.Walk(IfTable).Where(v => v.IsValue()))
        {
            var col = Column(v, IfTable);
            var s = At(v.Index());
            switch (col)
            {
                case 2: if (s.Name.Length == 0) s.Name = v.Text(); break;
                case 3: s.IfType = (int)v.ToLong(); break;
                case 5: if (s.SpeedMbps == 0) s.SpeedMbps = (long)(v.ToULong() / 1_000_000); break;
                case 6:
                    if (v.Data is OctetString phys && phys.GetRaw().Length == 6 && phys.GetRaw().Any(b => b != 0))
                    {
                        var mac = Mac(phys.GetRaw());
                        if (!live.OwnMacs.Contains(mac)) live.OwnMacs.Add(mac);
                    }
                    break;
                case 7: s.AdminUp = v.ToLong() == 1; break;
                case 8: s.OperUp = v.ToLong() == 1; break;
                case 10: in32 = v.ToULong(); counters32[s.Index] = (in32, counters32.GetValueOrDefault(s.Index).Out); break;
                case 14: s.InErrors = v.ToULong(); break;
                case 16: out32 = v.ToULong(); counters32[s.Index] = (counters32.GetValueOrDefault(s.Index).In, out32); break;
            }
        }

        foreach (var v in snmp.TryWalk(IfXTable).Where(v => v.IsValue()))
        {
            var col = Column(v, IfXTable);
            if (!map.TryGetValue(v.Index(), out var s)) continue;
            switch (col)
            {
                case 1: if (v.Text().Length > 0) s.Name = v.Text(); break;
                case 6: s.InOctets = v.ToULong(); hc.Add(s.Index); break;
                case 10: s.OutOctets = v.ToULong(); break;
                case 15: if (v.ToULong() > 0) s.SpeedMbps = (long)v.ToULong(); break;
                case 18: s.Alias = v.Text(); break;
            }
        }

        foreach (var (i, c) in counters32)
            if (!hc.Contains(i) && map.TryGetValue(i, out var s)) { s.InOctets = c.In; s.OutOctets = c.Out; }

        // Access VLAN (PVID) via Q-BRIDGE-MIB: bridge port → ifIndex → PVID.
        var bridgeToIf = snmp.TryWalk(BasePortIfIndex).Where(v => v.IsValue()).ToDictionary(v => v.Index(), v => (int)v.ToLong());
        foreach (var v in snmp.TryWalk(Dot1qPvid).Where(v => v.IsValue()))
            if (bridgeToIf.TryGetValue(v.Index(), out var ifIndex) && map.TryGetValue(ifIndex, out var s)) s.Pvid = (int)v.ToLong();

        // Rates from the previous snapshot.
        if (previous != null)
        {
            var dt = (live.Time - previous.Time).TotalSeconds;
            var prev = previous.Interfaces.ToDictionary(x => x.Index);
            if (dt > 1)
                foreach (var s in map.Values)
                {
                    if (!prev.TryGetValue(s.Index, out var p)) continue;
                    var wide = hc.Contains(s.Index);
                    s.InBps = Delta(s.InOctets, p.InOctets, wide) * 8 / dt;
                    s.OutBps = Delta(s.OutOctets, p.OutOctets, wide) * 8 / dt;
                    s.ErrorsDelta = s.InErrors >= p.InErrors ? s.InErrors - p.InErrors : 0;
                }
        }

        live.Interfaces = map.Values.Where(s => s.IfType != 24).ToList(); // drop loopback
    }

    private static double Delta(ulong now, ulong before, bool wide)
    {
        if (now >= before) return now - before;
        return wide ? 0 : now + (1UL << 32) - before; // 32-bit counter wrap; 64-bit reset → ignore
    }

    private static int Column(Variable v, string table)
    {
        var parts = v.Id.ToNumerical();
        return (int)parts[table.Split('.').Length];
    }

    // ── CPU / memory / temperature / PoE ────────────────────────

    private static void ReadCpu(SnmpSession snmp, DeviceLive live, int ent)
    {
        var hr = snmp.TryWalk(HrProcessorLoad).Where(v => v.IsValue()).Select(v => (double)v.ToLong()).ToList();
        if (hr.Count > 0) { live.Cpu = Math.Round(hr.Average()); return; }

        if (ent is not (Ent.Cisco or Ent.Juniper or 0)) return;
        var cisco = snmp.TryWalk(CiscoCpu1Min).Where(v => v.IsValue()).Select(v => (double)v.ToLong()).ToList();
        if (cisco.Count > 0) { live.Cpu = cisco.Max(); return; }

        var jnx = snmp.TryWalk(JuniperOperating + ".8").Where(v => v.IsValue()).Select(v => (double)v.ToLong()).Where(x => x > 0).ToList();
        if (jnx.Count > 0) live.Cpu = jnx.Max();
    }

    private static void ReadMemory(SnmpSession snmp, DeviceLive live, int ent)
    {
        var rows = snmp.TryWalk(HrStorage).Where(v => v.IsValue()).GroupBy(v => v.Index());
        foreach (var row in rows)
        {
            var cols = row.ToDictionary(v => Column(v, HrStorage), v => v);
            if (!cols.TryGetValue(2, out var type) || type.Data.ToString() != HrStorageRam) continue;
            double unit = cols.TryGetValue(4, out var u) ? u.ToULong() : 1;
            double size = cols.TryGetValue(5, out var s) ? s.ToULong() * unit : 0;
            double used = cols.TryGetValue(6, out var us) ? us.ToULong() * unit : 0;
            if (size <= 0) continue;
            live.Memory = Math.Round(used / size * 100);
            live.MemoryText = $"{Gb(used)} / {Gb(size)} GB";
            return;
        }

        if (ent is not (Ent.Cisco or Ent.Juniper or 0)) return;
        var pool = snmp.TryWalk(CiscoMemPool).Where(v => v.IsValue()).ToList();
        var usedC = pool.FirstOrDefault(v => Column(v, CiscoMemPool) == 5);
        var freeC = pool.FirstOrDefault(v => Column(v, CiscoMemPool) == 6);
        if (usedC != null && freeC != null)
        {
            double used = usedC.ToULong(), total = used + freeC.ToULong();
            if (total > 0) { live.Memory = Math.Round(used / total * 100); live.MemoryText = $"{Gb(used)} / {Gb(total)} GB"; return; }
        }

        var jnx = snmp.TryWalk(JuniperOperating + ".11").Where(v => v.IsValue()).Select(v => (double)v.ToLong()).Where(x => x > 0).ToList();
        if (jnx.Count > 0) live.Memory = jnx.Max();
    }

    private static string Gb(double bytes) => (bytes / 1024 / 1024 / 1024).ToString(bytes < 10L * 1024 * 1024 * 1024 ? "0.0" : "0", System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));

    private static void ReadTemperature(SnmpSession snmp, DeviceLive live, int ent, bool bmc)
    {
        // MikroTik: RouterOS 7 gauge table (name, value, unit 1 = °C), then legacy scalars (tenths of °C).
        if (bmc) return; // iDRAC / iLO temperatures come from their own MIBs
        var mt = ent is Ent.MikroTik or 0 ? snmp.TryWalk(MikrotikHealth).Where(v => v.IsValue()).ToList() : new();
        if (mt.Count > 0)
        {
            var gauges = mt.Where(v => v.Id.ToString().StartsWith(MikrotikHealth + ".100.1.")).GroupBy(v => v.Index())
                .Select(g => g.ToDictionary(v => Column(v, MikrotikHealth + ".100.1"), v => v)).ToList();
            var celsius = gauges.FirstOrDefault(g => g.TryGetValue(4, out var unit) && unit.ToLong() == 1 && g.ContainsKey(3));
            if (celsius != null) { live.Temperature = celsius[3].ToLong(); return; }
            var legacy = mt.FirstOrDefault(v => v.Id.ToString() is MikrotikHealth + ".10.0" or MikrotikHealth + ".11.0");
            if (legacy != null && legacy.ToLong() > 0) { live.Temperature = legacy.ToLong() / 10.0; return; }
        }

        var cisco = ent is not (Ent.Cisco or 0) ? new List<double>() : snmp.TryWalk(CiscoTemp).Where(v => v.IsValue()).Select(v => (double)v.ToLong()).Where(x => x > 0).ToList();
        if (cisco.Count > 0) { live.Temperature = cisco.Max(); return; }

        var jnx = ent is not (Ent.Juniper or 0) ? new List<double>() : snmp.TryWalk(JuniperOperating + ".7").Where(v => v.IsValue()).Select(v => (double)v.ToLong()).Where(x => x > 0).ToList();
        if (jnx.Count > 0) { live.Temperature = jnx.Max(); return; }

        // ENTITY-SENSOR-MIB: type 8 = celsius; value scaled by 10^-precision.
        var rows = snmp.TryWalk(EntitySensor).Where(v => v.IsValue()).GroupBy(v => v.Index())
            .Select(g => g.ToDictionary(v => Column(v, EntitySensor), v => v));
        foreach (var r in rows)
            if (r.TryGetValue(1, out var type) && type.ToLong() == 8 && r.TryGetValue(4, out var value))
            {
                var precision = r.TryGetValue(3, out var p) ? p.ToLong() : 0;
                live.Temperature = Math.Round(value.ToLong() / Math.Pow(10, precision), 1);
                return;
            }
    }

    private static void ReadPoe(SnmpSession snmp, DeviceLive live)
    {
        var rows = snmp.TryWalk(PethMainPse).Where(v => v.IsValue()).ToList();
        if (rows.Count == 0) return;
        var total = rows.Where(v => Column(v, PethMainPse) == 2).Sum(v => (double)v.ToLong());
        var used = rows.Where(v => Column(v, PethMainPse) == 4).Sum(v => (double)v.ToLong());
        if (total > 0) { live.PoeTotalW = total; live.PoeUsedW = used; }
    }

    // ── WAN ─────────────────────────────────────────────────────

    internal static void PickWan(Device device, DeviceLive live)
    {
        IfStat? wan = null;
        if (device.WanInterface is { Length: > 0 } name)
            wan = live.Interfaces.FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        else if (device.Type == DeviceType.Router)
            wan = live.Interfaces.FirstOrDefault(i => i.OperUp && WanName.IsMatch(i.Name))
                  ?? live.Interfaces.Where(i => i.OperUp && i.IsPhysical).OrderByDescending(i => i.InOctets).FirstOrDefault();
        if (wan == null) return;
        live.WanName = wan.Name;
        live.WanInBps = wan.InBps;
        live.WanOutBps = wan.OutBps;
    }
}
