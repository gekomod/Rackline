using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>One flavour of CAPsMAN menus: RouterOS 7.13+ "wifi", early RouterOS 7 "wifiwave2", or the legacy wireless package.</summary>
public sealed record CapsVariant(string Key, string Label, string RemoteCap, string Registration, string Interfaces, string Manager);

/// <summary>A managed access point (remote CAP).</summary>
public sealed record CapAp(string Id, string Identity, string Address, string Board, string Version, string State, string Radios)
{
    public bool Up => State.ToLowerInvariant() is "run" or "ok" or "running" or "connected" or "provisioned";
}

/// <summary>A radio / SSID interface; <see cref="Ssid"/> falls back to the configuration name when the SSID is not listed.</summary>
public sealed record CapRadio(string Id, string Name, string Ssid, string Channel, string Master, bool Running, bool Disabled, bool Dynamic);

/// <summary>A connected Wi-Fi client; <see cref="Signal"/> in dBm.</summary>
public sealed record CapClient(string Id, string Mac, string Interface, string Ssid, int? Signal, string TxRate, string RxRate, string Uptime, string Comment);

/// <summary>Wi-Fi access points managed by CAPsMAN: status, provisioning, radios on/off, disconnecting clients.</summary>
public static class Capsman
{
    public static readonly CapsVariant[] Variants =
    {
        new("wifi", "Wi-Fi (RouterOS 7.13+)", "interface/wifi/capsman/remote-cap", "interface/wifi/registration-table", "interface/wifi", "interface/wifi/capsman"),
        new("wifiwave2", "wifiwave2", "interface/wifiwave2/capsman/remote-cap", "interface/wifiwave2/registration-table", "interface/wifiwave2", "interface/wifiwave2/capsman"),
        new("caps-man", "CAPsMAN (pakiet wireless)", "caps-man/remote-cap", "caps-man/registration-table", "caps-man/interface", "caps-man/manager"),
    };

    private static readonly Regex Dbm = new(@"-?\d+");

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static string First(Dictionary<string, string> d, params string[] keys) => keys.Select(k => G(d, k)).FirstOrDefault(v => v.Length > 0) ?? "";
    private static bool B(Dictionary<string, string> d, string k, char flag) => G(d, k) is "true" or "yes" || G(d, "flags").Contains(flag);

    public static CapAp ParseAp(Dictionary<string, string> d) =>
        new(G(d, ".id"), First(d, "identity", "name"), G(d, "address"), First(d, "board", "board-name", "model"), G(d, "version"), G(d, "state"), G(d, "radios"));

    public static CapRadio ParseRadio(Dictionary<string, string> d) =>
        new(G(d, ".id"), G(d, "name"), First(d, "configuration.ssid", "ssid", "configuration"), First(d, "current-channel", "channel.frequency", "channel", "frequency"),
            First(d, "master-interface", "master"), B(d, "running", 'R'), B(d, "disabled", 'X'), B(d, "dynamic", 'D'));

    public static CapClient ParseClient(Dictionary<string, string> d)
    {
        var sig = First(d, "signal", "rx-signal", "signal-strength");
        return new CapClient(G(d, ".id"), G(d, "mac-address"), G(d, "interface"), G(d, "ssid"),
            Dbm.Match(sig) is { Success: true } m && int.TryParse(m.Value, out var dbm) ? dbm : null, G(d, "tx-rate"), G(d, "rx-rate"), G(d, "uptime"), G(d, "comment"));
    }

    public static string SignalText(int? dbm) => dbm is not int s ? "—"
        : $"{s} dBm · {(s >= -60 ? L.T("bardzo dobry") : s >= -70 ? L.T("dobry") : s >= -80 ? L.T("słaby") : L.T("bardzo słaby"))}";

    public static RosOp Provision(CapsVariant v, string id) => new($"{v.RemoteCap}/provision", new Dictionary<string, string> { [".id"] = id });
    public static RosOp SetRadioDisabled(CapsVariant v, string id, bool disabled) => Firewall.SetDisabled(v.Interfaces, id, disabled);
    /// <summary>Removes the client from the registration table — it is disconnected (and usually connects again).</summary>
    public static RosOp Disconnect(CapsVariant v, string id) => Firewall.Remove(v.Registration, id);
}
