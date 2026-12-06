using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services.Ports;

/// <summary>Cisco switches over SSH: Catalyst IOS / IOS-XE and Small Business (SG / CBS). Changes are saved to startup-config.</summary>
public sealed class CiscoPortDriver : IPortDriver
{
    private static T WithShell<T>(PortContext ctx, Func<ICliShell, T> work)
    {
        using var client = SshConnector.Create(ctx.Device.Ip, ctx.Device.SshPort, ctx.Device, ctx.Cred, (stored, _) => stored == null, ctx.OnHostKey);
        client.Connect();
        try { return work(SwitchCli.Open(client)); }
        finally { try { client.Disconnect(); } catch (Exception) { } }
    }

    /// <summary>"enable" with the optional password; throws a clear error when the switch asks for one we do not have.</summary>
    public static void Enable(ICliShell shell, string? password)
    {
        shell.Read(1600);
        shell.WriteLine("enable");
        var reply = shell.Read(800);
        if (!reply.Contains("assword", StringComparison.Ordinal)) return;
        if (string.IsNullOrEmpty(password)) throw new InvalidOperationException(L.T("Switch wymaga hasła enable — podaj hasło enable w danych logowania."));
        shell.WriteLine(password);
        reply = shell.Read(800);
        if (reply.Contains("% Bad", StringComparison.OrdinalIgnoreCase) || reply.Contains("denied", StringComparison.OrdinalIgnoreCase) || reply.Contains("assword", StringComparison.Ordinal))
            throw new InvalidOperationException(L.T("Switch odrzucił hasło enable."));
    }

    /// <summary>Runs the configuration lines and, only when all were accepted, saves the configuration.</summary>
    public static PortApplyResult ApplyLines(ICliShell shell, CiscoDialect d, IReadOnlyList<string> lines, string? enablePassword)
    {
        Enable(shell, enablePassword);
        SwitchCli.Run(shell, new[] { d == CiscoDialect.SmallBusiness ? "terminal datadump" : "terminal length 0" }, _ => false, 400);
        try { SwitchCli.Run(shell, lines, SwitchCli.IsError); }
        catch (InvalidOperationException ex)
        {
            try { shell.WriteLine("end"); shell.Read(400); } catch (Exception) { }
            throw new InvalidOperationException(ex.Message + " " + L.T("Wcześniejsze linie tej zmiany mogły zostać zastosowane (niezapisane) — sprawdź port; restart switcha przywróci zapisaną konfigurację."), ex);
        }
        string saved;
        try { saved = SwitchCli.Run(shell, CiscoPortPlan.Save(d), SwitchCli.IsError, 2500); }
        catch (InvalidOperationException ex)
        {
            return new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { L.T("Zmiana działa, ale nie jest zapisana w startup-config — zginie po restarcie switcha."), ex.Message });
        }
        return AlliedPortDriver.SaveConfirmed(saved)
            ? new PortApplyResult(true, L.T("Zmieniono i zapisano"), Array.Empty<string>())
            : new PortApplyResult(false, L.T("Zmieniono (niezapisane na stałe)"), new[] { L.T("Zmiana działa, ale switch nie potwierdził zapisu startup-config — zginie po restarcie.") });
    }

    private static CiscoDialect DialectOf(PortContext ctx, ICliShell shell)
    {
        if (Enum.TryParse<CiscoDialect>(ctx.Device.CiscoDialect, out var known)) return known;
        var d = CiscoPortPlan.Detect(SwitchCli.Run(shell, new[] { "show version" }, _ => false, 1200));
        ctx.Device.CiscoDialect = d.ToString();
        return d;
    }

    public Task<(PortConfig Config, PortCapabilities Caps)> ReadAsync(PortContext ctx, string ifName, CancellationToken ct) => Task.Run(() => WithShell(ctx, shell =>
    {
        Enable(shell, Secrets.Unprotect(ctx.Cred.EnableEnc));
        SwitchCli.Run(shell, new[] { "terminal length 0" }, _ => false, 400);
        var d = DialectOf(ctx, shell);
        if (d == CiscoDialect.SmallBusiness) SwitchCli.Run(shell, new[] { "terminal datadump" }, _ => false, 400);
        var cli = CiscoPortPlan.CliName(ifName);
        var run = SwitchCli.Run(shell, new[] { "show running-config interface " + cli }, _ => false, 1200);
        if (SwitchCli.IsError(run)) throw new InvalidOperationException(L.T($"Switch nie zna interfejsu „{cli}”."));
        var poe = CiscoPortPlan.ParsePoe(SwitchCli.Run(shell, new[] { "show power inline " + cli }, _ => false, 1000));
        var vlans = CiscoPortPlan.ParseVlans(SwitchCli.Run(shell, new[] { "show vlan brief" }, _ => false, 1200));
        var cfg = CiscoPortPlan.ParseInterface(run, d) with { PoeOn = poe };
        return (cfg, new PortCapabilities(true, true, true, true, true, poe != null, false, vlans, null));
    }), ct);

    public Task<PortApplyResult> ApplyAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct) => Task.Run(() => WithShell(ctx, shell =>
    {
        var d = Enum.TryParse<CiscoDialect>(ctx.Device.CiscoDialect, out var known) ? known : CiscoDialect.Catalyst;
        return ApplyLines(shell, d, CiscoPortPlan.Build(d, CiscoPortPlan.CliName(ifName), before, after), Secrets.Unprotect(ctx.Cred.EnableEnc));
    }), ct);
}
