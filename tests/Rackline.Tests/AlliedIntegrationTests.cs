using Lextm.SharpSnmpLib;
using Rackline.Models;
using Rackline.Services;
using Rackline.Services.Ports;
using Rackline.Tests.Fakes;

namespace Rackline.Tests;

public class AlliedIntegrationTests : IDisposable
{
    private readonly FakeSnmpAgent _agent = new();

    public AlliedIntegrationTests()
    {
        _agent.Add("1.3.6.1.2.1.1.1.0", new OctetString("Allied Telesis AT-GS948MX"));
        for (var i = 1; i <= 8; i++)
        {
            _agent.Add($"{AlliedPlan.IfAdminStatus}.{i}", new Integer32(1));
            _agent.Add($"{AlliedPlan.IfAlias}.{i}", new OctetString(""));
            _agent.Add($"{AlliedPlan.BasePortIfIndex}.{i}", new Integer32(i));
            _agent.Add($"{AlliedPlan.Dot1qPvid}.{i}", new Gauge32(i == 5 ? 10u : 1u));
        }
        foreach (var (vlan, members) in new[] { (1, (byte)0xF7), (10, (byte)0x08), (20, (byte)0x00) })
        {
            _agent.Add($"{AlliedPlan.VlanStaticName}.{vlan}", new OctetString($"v{vlan}"));
            _agent.Add($"{AlliedPlan.VlanStaticEgress}.{vlan}", new OctetString(new[] { members }));
            _agent.Add($"{AlliedPlan.VlanStaticUntagged}.{vlan}", new OctetString(new[] { members }));
        }
    }

    private PortContext Ctx(string? writeCommunity = FakeSnmpAgent.WriteCommunity) => new(
        new Device { Ip = "127.0.0.1", SnmpPort = _agent.Port, SysDescr = "Allied Telesis AT-GS948MX" },
        new CredentialProfile { CommunityEnc = Secrets.Protect(FakeSnmpAgent.ReadCommunity), WriteCommunityEnc = Secrets.Protect(writeCommunity) },
        new IfStat { Index = 5, Name = "port1.0.5", IfType = 6 }, _ => { }, _ => { });

    [Fact]
    public async Task Read_returns_pvid_and_vlans()
    {
        var (cfg, caps) = await new AlliedPortDriver().ReadAsync(Ctx(), "port1.0.5", default);
        Assert.Equal(10, cfg.Pvid);
        Assert.True(cfg.Enabled);
        Assert.Equal(new[] { 1, 10, 20 }, caps.Vlans);
        Assert.True(caps.Pvid);
        Assert.False(caps.Tagged);
    }

    [Fact]
    public async Task Apply_moves_port_to_vlan20_and_reports_unsaved_without_ssh()
    {
        var d = new AlliedPortDriver();
        var (before, _) = await d.ReadAsync(Ctx(), "port1.0.5", default);
        var result = await d.ApplyAsync(Ctx(), "port1.0.5", before, before with { Pvid = 20, Description = "drukarka" }, default);
        Assert.False(result.Saved);
        Assert.Equal("20", _agent.Value($"{AlliedPlan.Dot1qPvid}.5").ToString());
        Assert.Equal("drukarka", _agent.Value($"{AlliedPlan.IfAlias}.5").ToString());
        Assert.Equal(0x08, ((OctetString)_agent.Value($"{AlliedPlan.VlanStaticUntagged}.20")).GetRaw()[0]);
        Assert.Equal(0x00, ((OctetString)_agent.Value($"{AlliedPlan.VlanStaticUntagged}.10")).GetRaw()[0]);
        Assert.Equal(0x00, ((OctetString)_agent.Value($"{AlliedPlan.VlanStaticEgress}.10")).GetRaw()[0]);
    }

    [Fact]
    public async Task Missing_write_community_is_clear_error()
    {
        var d = new AlliedPortDriver();
        var (before, _) = await d.ReadAsync(Ctx(), "port1.0.5", default);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => d.ApplyAsync(Ctx(writeCommunity: null), "port1.0.5", before, before with { Enabled = false }, default));
        Assert.Contains("community z zapisem", ex.Message);
    }

    [Fact]
    public async Task Refused_set_is_write_exception()
    {
        var d = new AlliedPortDriver();
        var (before, _) = await d.ReadAsync(Ctx(), "port1.0.5", default);
        await Assert.ThrowsAsync<SnmpWriteException>(() => d.ApplyAsync(Ctx(writeCommunity: FakeSnmpAgent.ReadCommunity), "port1.0.5", before, before with { Enabled = false }, default));
    }

    public void Dispose() => _agent.Dispose();
}
