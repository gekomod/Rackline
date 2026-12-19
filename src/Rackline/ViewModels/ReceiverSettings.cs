using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Rackline.Infrastructure;

namespace Rackline.ViewModels;

/// <summary>Ustawienia → Sondy: Syslog / SNMP traps receiver.</summary>
public sealed partial class SettingsViewModel
{
    private static readonly string[] Levels = { "0 emerg", "1 alert", "2 crit", "3 err", "4 warning", "5 notice", "6 info", "7 debug" };

    public string ReceiverStatus =>
        L.T($"Syslog: {Hub.Receiver.SyslogStatus} · odebrano {Hub.Receiver.SyslogCount}   ·   Trapy SNMP: {Hub.Receiver.TrapStatus} · odebrano {Hub.Receiver.TrapCount}") +
        (Hub.Receiver.Dropped > 0 ? L.T($"   ·   odrzucone (zalew): {Hub.Receiver.Dropped}") : "") +
        "\n" + L.T($"NetFlow / sFlow: {Hub.Flows.Status} · pakiety {Hub.Flows.Datagrams} · przepływy {Hub.Flows.Records}") +
        (Hub.Flows.UnknownExporters.Count > 0 ? L.T($"   ·   spoza inwentarza: {string.Join(", ", Hub.Flows.UnknownExporters.Take(5))}") : "");

    /// <summary>The IPv4 address to enter on the devices: this computer, Rackline Server, or the collector (cloud).</summary>
    public string ThisAddress =>
        !Shell.IsRemote ? LocalAddress()
        : App.Client.IsServer && Uri.TryCreate(App.Client.ServerUrl, UriKind.Absolute, out var u) ? u.Host
        : CollectorLanIps.FirstOrDefault() ?? L.T("<adres komputera z kolektorem>");

    public static string LocalAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254"))?.ToString() ?? L.T("<IP tego komputera>");

    public string ReceiverHowTo =>
        // 3.23: one level per rule — RouterOS needs ALL topics of a rule, "critical,error,warning,info" matched nothing.
        $"MikroTik: /system logging action add name=rackline target=remote remote={ThisAddress} remote-port={Db.Settings.SyslogPort} bsd-syslog=yes; " +
        "/system logging add topics=critical action=rackline; /system logging add topics=error,!critical action=rackline; " +
        "/system logging add topics=warning,!critical,!error action=rackline; /system logging add topics=info,!critical,!error,!warning action=rackline\n" +
        $"MikroTik trapy: /snmp set trap-target={ThisAddress} trap-generators=interfaces,start-trap trap-version=2\n" +
        $"Allied Telesis / Cisco: log host {ThisAddress}   ·   snmp-server host {ThisAddress} version 2c <community>\n" +
        L.T($"iDRAC / iLO: ustawienia alertów → SNMP trap destination {ThisAddress}, Remote Syslog {ThisAddress}\n") +
        $"Linux (rsyslog): *.warning @{ThisAddress}:{Db.Settings.SyslogPort}\n" +
        $"NetFlow (MikroTik): /ip traffic-flow set enabled=yes; /ip traffic-flow target add dst-address={ThisAddress} port={Db.Settings.FlowPort} version=9   ·   sFlow: {ThisAddress}:{Db.Settings.SflowPort}";

    private RelayCommand? _receiver, _flowExport, _logExport;
    /// <summary>3.23: remote Syslog on every MikroTik at once.</summary>
    public RelayCommand LogExportCommand => _logExport ??= new RelayCommand(() =>
        _ = LogExportUi.ConfigureAsync(Shell, Db.Devices.Where(d => Services.LogExport.Kind(d) != null && Shell.InScopeAll(d.Client)).ToList()), () => Shell.CanChange);
    /// <summary>3.21.1: NetFlow export on every MikroTik / Cisco / FortiGate router and switch at once.</summary>
    public RelayCommand FlowExportCommand => _flowExport ??= new RelayCommand(() =>
        _ = FlowExportUi.ConfigureAsync(Shell, Db.Devices.Where(d => Services.FlowExport.Kind(d) != null && Shell.InScopeAll(d.Client)).ToList()), () => Shell.CanChange);
    public RelayCommand ReceiverSettingsCommand => _receiver ??= new RelayCommand(EditReceiver, () => Shell.IsAdmin);

    private void EditReceiver()
    {
        var s = Db.Settings;
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Syslog, trapy i przepływy"), L.T("Rackline odbiera zdarzenia wysyłane przez urządzenia i zapisuje je na osi czasu (Zdarzenia), a przepływy NetFlow / sFlow pokazuje na karcie urządzenia (Przepływy)."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "sys", Label = L.T("Odbiornik Syslog"), Options = s.SyslogEnabled ? new[] { "Włączony", "Wyłączony" } : new[] { "Wyłączony", "Włączony" } },
                new FormField { Key = "sysport", Label = L.T("Port Syslog (UDP)"), Value = s.SyslogPort.ToString() },
                new FormField { Key = "trap", Label = L.T("Odbiornik trapów SNMP"), Options = s.TrapsEnabled ? new[] { "Włączony", "Wyłączony" } : new[] { "Wyłączony", "Włączony" } },
                new FormField { Key = "trapport", Label = L.T("Port trapów (UDP)"), Value = s.TrapPort.ToString() },
                new FormField { Key = "store", Label = L.T("Zapisuj komunikaty Syslog do poziomu"), Options = Levels.OrderBy(l => l[0] - '0' != s.SyslogStoreLevel).ToList() },
                new FormField { Key = "alert", Label = L.T("Twórz alert od poziomu (i ważniejsze)"), Options = Levels.Take(5).OrderBy(l => l[0] - '0' != s.SyslogAlertLevel).ToList() },
                new FormField { Key = "flow", Label = L.T("Odbiornik NetFlow / IPFIX / sFlow"), Options = s.FlowEnabled ? new[] { "Włączony", "Wyłączony" } : new[] { "Wyłączony", "Włączony" } },
                new FormField { Key = "flowport", Label = L.T("Port NetFlow / IPFIX (UDP)"), Value = s.FlowPort.ToString() },
                new FormField { Key = "sflowport", Label = L.T("Port sFlow (UDP)"), Value = s.SflowPort.ToString() },
            },
            v =>
            {
                if (!int.TryParse(v["sysport"], out var sp) || sp is < 1 or > 65535 || !int.TryParse(v["trapport"], out var tp) || tp is < 1 or > 65535) return L.T("Nieprawidłowy port.");
                if (sp == tp) return L.T("Porty Syslog i trapów muszą być różne.");
                if (!int.TryParse(v["flowport"], out var fp) || fp is < 1 or > 65535 || !int.TryParse(v["sflowport"], out var sfp) || sfp is < 1 or > 65535) return L.T("Nieprawidłowy port.");
                if (new[] { sp, tp }.Contains(fp) || new[] { sp, tp }.Contains(sfp)) return L.T("Porty przepływów muszą być inne niż porty Syslog i trapów.");
                s.FlowEnabled = v["flow"] == "Włączony"; s.FlowPort = fp; s.SflowPort = sfp;
                s.SyslogEnabled = v["sys"] == "Włączony"; s.SyslogPort = sp;
                s.TrapsEnabled = v["trap"] == "Włączony"; s.TrapPort = tp;
                s.SyslogStoreLevel = v["store"][0] - '0';
                s.SyslogAlertLevel = v["alert"][0] - '0';
                Store.Save();
                Hub.Receiver.Restart();
                OnPropertyChanged(nameof(ReceiverStatus)); OnPropertyChanged(nameof(ReceiverHowTo));
                return null;
            }));
    }
}
