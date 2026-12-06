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
        (Hub.Receiver.Dropped > 0 ? L.T($"   ·   odrzucone (zalew): {Hub.Receiver.Dropped}") : "");

    /// <summary>IPv4 address of this computer to enter on the devices.</summary>
    public string ThisAddress => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && !a.ToString().StartsWith("169.254"))?.ToString() ?? L.T("<IP tego komputera>");

    public string ReceiverHowTo =>
        $"MikroTik: /system logging action add name=rackline target=remote remote={ThisAddress} remote-port={Db.Settings.SyslogPort}; /system logging add topics=critical,error,warning,info action=rackline\n" +
        $"MikroTik trapy: /snmp set trap-target={ThisAddress} trap-generators=interfaces,start-trap trap-version=2\n" +
        $"Allied Telesis / Cisco: log host {ThisAddress}   ·   snmp-server host {ThisAddress} version 2c <community>\n" +
        L.T($"iDRAC / iLO: ustawienia alertów → SNMP trap destination {ThisAddress}, Remote Syslog {ThisAddress}\n") +
        $"Linux (rsyslog): *.warning @{ThisAddress}:{Db.Settings.SyslogPort}";

    private RelayCommand? _receiver;
    public RelayCommand ReceiverSettingsCommand => _receiver ??= new RelayCommand(EditReceiver, () => Shell.IsAdmin);

    private void EditReceiver()
    {
        var s = Db.Settings;
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Syslog i trapy SNMP"), L.T("Rackline odbiera zdarzenia wysyłane przez urządzenia i zapisuje je na osi czasu (Zdarzenia)."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "sys", Label = L.T("Odbiornik Syslog"), Options = s.SyslogEnabled ? new[] { "Włączony", "Wyłączony" } : new[] { "Wyłączony", "Włączony" } },
                new FormField { Key = "sysport", Label = L.T("Port Syslog (UDP)"), Value = s.SyslogPort.ToString() },
                new FormField { Key = "trap", Label = L.T("Odbiornik trapów SNMP"), Options = s.TrapsEnabled ? new[] { "Włączony", "Wyłączony" } : new[] { "Wyłączony", "Włączony" } },
                new FormField { Key = "trapport", Label = L.T("Port trapów (UDP)"), Value = s.TrapPort.ToString() },
                new FormField { Key = "store", Label = L.T("Zapisuj komunikaty Syslog do poziomu"), Options = Levels.OrderBy(l => l[0] - '0' != s.SyslogStoreLevel).ToList() },
                new FormField { Key = "alert", Label = L.T("Twórz alert od poziomu (i ważniejsze)"), Options = Levels.Take(5).OrderBy(l => l[0] - '0' != s.SyslogAlertLevel).ToList() },
            },
            v =>
            {
                if (!int.TryParse(v["sysport"], out var sp) || sp is < 1 or > 65535 || !int.TryParse(v["trapport"], out var tp) || tp is < 1 or > 65535) return L.T("Nieprawidłowy port.");
                if (sp == tp) return L.T("Porty Syslog i trapów muszą być różne.");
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
