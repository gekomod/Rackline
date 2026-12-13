using System.IO;
using Lextm.SharpSnmpLib;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;
using Rackline.Tests.Fakes;

namespace Rackline.Tests;

/// <summary>3.21: FortiGate, pfSense and OPNsense — vendor, backup command, SNMP readings and VPN tunnel alerts.</summary>
public class FirewallVendorTests : IDisposable
{
    private readonly FakeSnmpAgent _agent = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-fw-").FullName;

    public void Dispose()
    {
        _agent.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("FortiGate-60F v7.2.5,build1517", "FortiGate", "show")]
    [InlineData("FGT60F · FortiOS v7.4.3", "FortiGate", "show")]
    [InlineData("pfSense fw.firma.local 2.7.2-RELEASE pfSense FreeBSD 14.0-CURRENT amd64", "pfSense", "cat /conf/config.xml")]
    [InlineData("OPNsense fw.local 24.1 FreeBSD 13.2-RELEASE-p9 amd64", "OPNsense", "cat /conf/config.xml")]
    [InlineData("Cisco IOS Software, C2960X", "Cisco", "show running-config")]
    public void Vendor_and_backup_command(string descr, string vendor, string command)
    {
        var d = new Device { SysDescr = descr, Type = DeviceType.Router };
        Assert.Equal(vendor, Vendors.Detect(d));
        Assert.Equal(command, Vendors.BackupCommand(d));
    }

    [Fact]
    public void Profiles_for_existing_firewalls()
    {
        Assert.Equal(DeviceProfiles.FortiGate, DeviceProfiles.For(new Device { SysDescr = "FortiGate-100F", Type = DeviceType.Router, Access = "snmp" }));
        Assert.Equal(DeviceProfiles.PfSense, DeviceProfiles.For(new Device { SysDescr = "pfSense gw 2.7.2", Type = DeviceType.Router, Access = "snmp" }));
        Assert.Equal(DeviceType.Router, Discovery.Classify("FGT40F").Type);
    }

    private void FortiGateMib(int tunnel2Status)
    {
        _agent.Add("1.3.6.1.2.1.1.1.0", new OctetString("FGT60F"));
        _agent.Add("1.3.6.1.2.1.1.2.0", new ObjectIdentifier("1.3.6.1.4.1.12356.101.1.10004"));
        _agent.Add("1.3.6.1.2.1.1.3.0", new TimeTicks(360000));
        _agent.Add("1.3.6.1.2.1.1.5.0", new OctetString("fw-centrala"));
        _agent.Add("1.3.6.1.4.1.12356.100.1.1.1.0", new OctetString("FGT60FTK21000001"));
        _agent.Add("1.3.6.1.4.1.12356.101.4.1.1.0", new OctetString("v7.2.5,build1517,230606 (GA.F)"));
        _agent.Add("1.3.6.1.4.1.12356.101.4.1.3.0", new Gauge32(23));
        _agent.Add("1.3.6.1.4.1.12356.101.4.1.4.0", new Gauge32(61));
        _agent.Add("1.3.6.1.4.1.12356.101.4.1.8.0", new Gauge32(1834));
        _agent.Add("1.3.6.1.4.1.12356.101.13.1.1.0", new Integer32(3));
        const string T = "1.3.6.1.4.1.12356.101.12.2.2.1";
        foreach (var (i, p1, p2, gw, status) in new[] { (1, "oddzial-krakow", "oddzial-krakow", "203.0.113.5", 2), (2, "magazyn", "magazyn-p2", "198.51.100.9", tunnel2Status) })
        {
            _agent.Add($"{T}.2.{i}", new OctetString(p1));
            _agent.Add($"{T}.3.{i}", new OctetString(p2));
            _agent.Add($"{T}.4.{i}", new IP(System.Net.IPAddress.Parse(gw).GetAddressBytes()));
            _agent.Add($"{T}.20.{i}", new Integer32(status));
        }
    }

    private Device Fw() => new() { Host = "fw-centrala", Ip = "127.0.0.1", SnmpPort = _agent.Port, Type = DeviceType.Router, Client = "Firma" };
    private static CredentialProfile Cred() => new() { CommunityEnc = Secrets.Protect(FakeSnmpAgent.ReadCommunity) };

    [Fact]
    public void FortiGate_readings_over_snmp()
    {
        FortiGateMib(tunnel2Status: 1);
        var r = DeviceProbe.Collect(Fw(), Cred(), null, 2000);
        Assert.Equal(23, r.Live.Cpu);
        Assert.Equal(61, r.Live.Memory);
        Assert.Equal(1834, r.Live.Sessions);
        Assert.Equal("FGT60FTK21000001", r.Live.ServiceTag);
        Assert.Contains("FortiOS v7.2.5", r.SysDescr);
        Assert.Equal("FortiGate", Vendors.Detect(new Device { SysDescr = r.SysDescr }));
        var vpn = r.Live.Hardware.Where(h => h.Kind == "vpn").OrderBy(h => h.Name).ToList();
        Assert.Equal(2, vpn.Count);
        Assert.Equal("magazyn / magazyn-p2", vpn[0].Name);
        Assert.Equal("critical", vpn[0].Status);
        Assert.Equal("oddzial-krakow", vpn[1].Name);
        Assert.Equal("ok", vpn[1].Status);
        Assert.Contains("203.0.113.5", vpn[1].Detail);
        Assert.Single(r.Live.Hardware, h => h.Kind == "ha" && h.Value == "active-passive");
        Assert.Equal(new[] { "magazyn / magazyn-p2" }, DeviceProbe.TunnelsDown(r.Live));
    }

    [Fact]
    public void PfSense_states_over_snmp()
    {
        _agent.Add("1.3.6.1.2.1.1.1.0", new OctetString("pfSense fw.local 2.7.2-RELEASE FreeBSD 14.0-CURRENT amd64"));
        _agent.Add("1.3.6.1.2.1.1.2.0", new ObjectIdentifier("1.3.6.1.4.1.12325.1.1.2.1.1"));
        _agent.Add("1.3.6.1.2.1.1.3.0", new TimeTicks(1000));
        _agent.Add("1.3.6.1.4.1.12325.1.200.1.3.1.0", new Gauge32(512));
        var r = DeviceProbe.Collect(Fw(), Cred(), null, 2000);
        Assert.Equal(512, r.Live.Sessions);
        Assert.DoesNotContain(r.Live.Hardware, h => h.Kind == "vpn");
    }

    [Fact]
    public async Task A_tunnel_that_goes_down_raises_an_alert_and_coming_back_resolves_it()
    {
        var store = new LocalStore(_dir);
        store.Load();
        var ui = new ManualUi();
        using var history = new HistoryStore(_dir);
        var poller = new PollingService(store, history, new BackupService(store, ui), ui);
        var d = Fw();
        store.Db.Devices.Add(d);

        FortiGateMib(tunnel2Status: 1);
        await poller.RecordAsync(d, new Reading(DeviceProbe.Collect(d, Cred(), null, 2000), null, true));
        var alert = Assert.Single(store.Db.Alerts, a => !a.IsResolved);
        Assert.Equal("Tunel VPN · magazyn / magazyn-p2", alert.Key);
        Assert.Equal(StatusKind.Down, alert.Severity);

        // The same tunnel still down: no second alert.
        await poller.RecordAsync(d, new Reading(DeviceProbe.Collect(d, Cred(), d.Live, 2000), null, true));
        Assert.Single(store.Db.Alerts);

        FortiGateMib(tunnel2Status: 2);
        await poller.RecordAsync(d, new Reading(DeviceProbe.Collect(d, Cred(), d.Live, 2000), null, true));
        Assert.True(alert.IsResolved);
        Assert.DoesNotContain(store.Db.Alerts, a => !a.IsResolved);
        poller.Dispose();
    }
}
