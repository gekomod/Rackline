using Lextm.SharpSnmpLib;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>SNMP SET operations for one Allied Telesis port change, in the order they must be sent.</summary>
public static class AlliedPlan
{
    public const string IfAdminStatus = "1.3.6.1.2.1.2.2.1.7";
    public const string IfAlias = "1.3.6.1.2.1.31.1.1.1.18";
    public const string Dot1qPvid = "1.3.6.1.2.1.17.7.1.4.5.1.1";
    public const string VlanStaticName = "1.3.6.1.2.1.17.7.1.4.3.1.1";
    public const string VlanStaticEgress = "1.3.6.1.2.1.17.7.1.4.3.1.2";
    public const string VlanStaticUntagged = "1.3.6.1.2.1.17.7.1.4.3.1.4";
    public const string BasePortIfIndex = "1.3.6.1.2.1.17.1.4.1.2";

    /// <param name="vlanPorts">Current egress / untagged port lists of the old and new PVID VLANs.</param>
    public static IReadOnlyList<(string Oid, ISnmpData Value)> Build(int ifIndex, int bridgePort, PortConfig before, PortConfig after,
        IReadOnlyDictionary<int, (byte[] Egress, byte[] Untagged)> vlanPorts)
    {
        var ops = new List<(string, ISnmpData)>();
        if (before.Description != after.Description) ops.Add(($"{IfAlias}.{ifIndex}", new OctetString(after.Description)));
        if (before.Pvid != after.Pvid && after.Pvid is int nv)
        {
            // The port joins the new VLAN before its PVID points there, and leaves the old one last.
            var (ne, nu) = vlanPorts.TryGetValue(nv, out var n) ? n : (Array.Empty<byte>(), Array.Empty<byte>());
            ops.Add(($"{VlanStaticEgress}.{nv}", new OctetString(QBridge.SetBit(ne, bridgePort, true))));
            ops.Add(($"{VlanStaticUntagged}.{nv}", new OctetString(QBridge.SetBit(nu, bridgePort, true))));
            ops.Add(($"{Dot1qPvid}.{bridgePort}", new Gauge32((uint)nv)));
            if (before.Pvid is int ov && vlanPorts.TryGetValue(ov, out var o))
            {
                ops.Add(($"{VlanStaticUntagged}.{ov}", new OctetString(QBridge.SetBit(o.Untagged, bridgePort, false))));
                ops.Add(($"{VlanStaticEgress}.{ov}", new OctetString(QBridge.SetBit(o.Egress, bridgePort, false))));
            }
        }
        if (before.Enabled != after.Enabled) ops.Add(($"{IfAdminStatus}.{ifIndex}", new Integer32(after.Enabled ? 1 : 2)));
        return ops;
    }
}

/// <summary>Allied Telesis (GS900MX and other AlliedWare Plus switches): changes over SNMP SET, saved with "write" over SSH.</summary>
public sealed class AlliedPortDriver : IPortDriver
{
    private const int Timeout = 4000;

    private static SnmpSession Session(PortContext ctx, bool write) => new(ctx.Device.Ip, ctx.Device.SnmpPort, ctx.Cred, Timeout, write);

    private static int BridgePort(SnmpSession snmp, int ifIndex) =>
        snmp.Walk(AlliedPlan.BasePortIfIndex).FirstOrDefault(v => v.IsValue() && (int)v.ToLong() == ifIndex)?.Index()
        ?? throw new InvalidOperationException(L.T("Switch nie podaje numeru portu mostka dla tego portu (BRIDGE-MIB) — zmiana VLAN niemożliwa."));

    public Task<(PortConfig Config, PortCapabilities Caps)> ReadAsync(PortContext ctx, string ifName, CancellationToken ct) => Task.Run(() =>
    {
        var snmp = Session(ctx, false);
        var i = ctx.Port.Index;
        var cur = snmp.Get($"{AlliedPlan.IfAdminStatus}.{i}", $"{AlliedPlan.IfAlias}.{i}");
        int? pvid = null;
        string? note = null;
        var vlans = snmp.TryWalk(AlliedPlan.VlanStaticName).Select(v => v.Index()).OrderBy(v => v).ToList();
        try
        {
            var bp = BridgePort(snmp, i);
            var p = snmp.Get($"{AlliedPlan.Dot1qPvid}.{bp}")[0];
            if (p.IsValue()) pvid = (int)p.ToLong();
        }
        catch (InvalidOperationException ex) { note = ex.Message; }
        var cfg = new PortConfig(cur[0].ToLong() == 1, cur[1].IsValue() ? cur[1].Text() : "", pvid, Array.Empty<int>(), PortMode.Access, null, null, null);
        var caps = new PortCapabilities(true, true, pvid != null && vlans.Count > 0, false, false, false, false, vlans, note);
        return (cfg, caps);
    }, ct);

    public Task<PortApplyResult> ApplyAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct) => Task.Run(() =>
    {
        var read = Session(ctx, false);
        var write = Session(ctx, true);
        var i = ctx.Port.Index;
        var bp = before.Pvid != after.Pvid ? BridgePort(read, i) : 0;
        var vlanPorts = new Dictionary<int, (byte[] Egress, byte[] Untagged)>();
        foreach (var v in new[] { before.Pvid, after.Pvid }.OfType<int>().Distinct().Where(_ => bp > 0))
        {
            var r = read.Get($"{AlliedPlan.VlanStaticEgress}.{v}", $"{AlliedPlan.VlanStaticUntagged}.{v}");
            vlanPorts[v] = (Raw(r[0]), Raw(r[1]));
        }
        var ops = AlliedPlan.Build(i, bp, before, after, vlanPorts);
        foreach (var (oid, value) in ops) write.Set(new[] { new Variable(new ObjectIdentifier(oid), value) });

        // Read back what was set; a value the switch silently ignored is an error.
        var check = read.Get(ops.Select(o => o.Oid).Distinct().ToArray());
        foreach (var (oid, value) in ops.GroupBy(o => o.Oid).Select(g => g.Last()))
        {
            var got = check.FirstOrDefault(v => v.Id.ToString() == oid);
            var same = got != null && (value is OctetString os && got.Data is OctetString gs ? Trim(os.GetRaw()).SequenceEqual(Trim(gs.GetRaw())) : got.Data.ToString() == value.ToString());
            if (!same) throw new InvalidOperationException(L.T($"Switch przyjął zapis, ale odczyt kontrolny {oid} pokazuje inną wartość — zmiana mogła się nie udać."));
        }
        ct.ThrowIfCancellationRequested();
        return Save(ctx.Cred, ctx.Device, ctx.OnHostKey);
    }, ct);

    private static byte[] Raw(Variable v) => v.Data is OctetString s ? s.GetRaw() : Array.Empty<byte>();
    private static IEnumerable<byte> Trim(byte[] b) => b.Reverse().SkipWhile(x => x == 0).Reverse();

    private static string Unsaved => L.T("Zmiana działa, ale nie jest zapisana na stałe — zginie po restarcie switcha.");

    /// <summary>True when a save command's output confirms it (AW+ / Cisco "[OK]", SMB "Copy succeeded").</summary>
    public static bool SaveConfirmed(string output) =>
        output.Contains("[OK]", StringComparison.Ordinal) || output.Contains("succeeded", StringComparison.OrdinalIgnoreCase)
        || output.Contains("successful", StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes the running configuration permanent ("write" over SSH). Without an SSH login the change stays unsaved.</summary>
    public static PortApplyResult Save(CredentialProfile cred, Device d, Action<string> onHostKey)
    {
        if (string.IsNullOrEmpty(cred.Username))
            return new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { Unsaved, L.T("Podaj login SSH switcha w danych logowania, aby Rackline zapisywał zmiany.") });
        try
        {
            using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
            client.Connect();
            try { return SaveVia(SwitchCli.Open(client)); }
            finally { client.Disconnect(); }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or TimeoutException or System.IO.IOException)
        {
            var why = ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException ? SshConnector.Describe(ex) : ex.Message;
            return new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { Unsaved, L.T($"Zapis przez SSH nie powiódł się: {why}") });
        }
    }

    /// <summary>"enable", then "write" (or "copy running-config startup-config"); saved only when the switch confirms it.</summary>
    public static PortApplyResult SaveVia(ICliShell shell)
    {
        SwitchCli.Run(shell, new[] { "enable" }, _ => false);
        string output;
        try { output = SwitchCli.Run(shell, new[] { "write" }, SwitchCli.IsError, 1500); }
        catch (InvalidOperationException)
        {
            try { output = SwitchCli.Run(shell, new[] { "copy running-config startup-config" }, SwitchCli.IsError, 2000); }
            catch (InvalidOperationException ex) { return new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { Unsaved, L.T($"Zapis przez SSH nie powiódł się: {ex.Message}") }); }
        }
        return SaveConfirmed(output)
            ? new PortApplyResult(true, L.T("Zmieniono i zapisano"), Array.Empty<string>())
            : new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { Unsaved, L.T("Switch nie potwierdził zapisu konfiguracji.") });
    }
}
