using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Rackline.Data;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>
/// Receives events pushed by devices: Syslog (UDP 514, RFC 3164 / 5424 / RouterOS) and SNMP traps v1/v2c and informs
/// (UDP 162). Each message is matched to a device by its source address, stored on the event timeline and — when
/// important — raised as an alert (critical syslog, linkDown/linkUp, authentication failures, BMC hardware traps).
/// </summary>
public sealed class EventReceiver : IDisposable
{
    private readonly LocalStore _store;
    private readonly HistoryStore _history;
    private readonly IUiContext _ui;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _syslog, _traps;
    private readonly Dictionary<string, (long Second, int Count)> _rate = new();

    public string SyslogStatus { get; private set; } = L.T("wyłączony");
    public string TrapStatus { get; private set; } = L.T("wyłączony");
    public long SyslogCount { get; private set; }
    public long TrapCount { get; private set; }
    public long Dropped { get; private set; }
    public event Action? StatusChanged;
    /// <summary>A trap or syslog message raised or resolved an alert (on the owner thread).</summary>
    public event Action? AlertsChanged;
    /// <summary>3.21: after <see cref="Restart"/> — the flow collector follows the same lifecycle.</summary>
    public event Action? Restarted;

    public EventReceiver(LocalStore store, HistoryStore history, IUiContext ui)
    {
        _store = store;
        _history = history;
        _ui = ui;
    }

    private AppSettings S => _store.Db.Settings;

    /// <summary>(Re)starts the listeners according to the settings.</summary>
    public void Restart()
    {
        _syslog?.Dispose(); _traps?.Dispose();
        _syslog = _traps = null;
        if (S.SyslogEnabled) _syslog = Listen(S.SyslogPort, "Syslog", ReceiveSyslog, s => SyslogStatus = s);
        else SyslogStatus = L.T("wyłączony");
        if (S.TrapsEnabled) _traps = Listen(S.TrapPort, "Trapy", ReceiveTraps, s => TrapStatus = s);
        else TrapStatus = L.T("wyłączony");
        Restarted?.Invoke();
        StatusChanged?.Invoke();
    }

    private UdpClient? Listen(int port, string name, Func<UdpClient, Task> loop, Action<string> status)
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            status(L.T($"nasłuch UDP {port}"));
            _ = Task.Run(() => loop(udp));
            return udp;
        }
        catch (SocketException ex)
        {
            status(ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? L.T($"port UDP {port} zajęty przez inny program (np. inny serwer {name.ToLowerInvariant()})")
                : L.T($"nie można otworzyć portu UDP {port}: {ex.Message}"));
            return null;
        }
    }

    /// <summary>Max 30 messages per second per source — protects the timeline from floods.</summary>
    private bool Allow(string source)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_rate)
        {
            var (sec, count) = _rate.GetValueOrDefault(source);
            if (sec != now) { _rate[source] = (now, 1); return true; }
            if (count >= 30) { Dropped++; return false; }
            _rate[source] = (sec, count + 1);
            return true;
        }
    }

    private Device? DeviceFor(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        return _store.Db.Devices.FirstOrDefault(d => !d.IsDemo && d.Ip == ip);
    }

    /// <summary>When the event happened: now for the own ports, the collector's time for forwarded ones (<see cref="Ingest"/>).</summary>
    [ThreadStatic] private static DateTime? _when;

    private void Record(IPAddress source, string kind, StatusKind severity, string message, string? detail, Func<Device, (string Key, string Message, StatusKind Severity)?>? alert = null,
        Func<Device, (string Key, string Detail)?>? resolve = null)
    {
        var ip = source.IsIPv4MappedToIPv6 ? source.MapToIPv4().ToString() : source.ToString();
        var when = _when;
        _ui.Post(() =>
        {
            var d = DeviceFor(source);
            try { _history.AddEvent(d?.Host ?? ip, d?.Client ?? "", kind, severity, message, detail, when); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException or InvalidOperationException) { return; }
            if (d == null) return;
            var changed = false;
            if (alert?.Invoke(d) is { } a) changed |= Alerts.Raise(_store.Db, d, a.Severity, a.Key, a.Message, detail ?? message);
            if (resolve?.Invoke(d) is { } r) { Alerts.Resolve(_store.Db, d, r.Key, r.Detail); changed = true; }
            if (changed) { _store.Save(); AlertsChanged?.Invoke(); }
        });
    }

    // ── Syslog ─────────────────────────────────────────────────

    private static readonly Regex Pri = new(@"^<(\d{1,3})>(.*)$", RegexOptions.Singleline);
    private static readonly Regex Rfc5424 = new(@"^1 (\S+) (\S+) (\S+) (\S+) (\S+) (?:-|\[.*?\]) ?(.*)$", RegexOptions.Singleline);
    private static readonly Regex Rfc3164 = new(@"^([A-Z][a-z]{2} [ \d]\d \d\d:\d\d:\d\d) (?:(\S+) )?(.*)$", RegexOptions.Singleline);

    public sealed record SyslogMessage(int Severity, int Facility, string? Host, string? App, string Text);

    public static SyslogMessage Parse(string raw)
    {
        raw = raw.Trim('\0', ' ', '\r', '\n');
        var m = Pri.Match(raw);
        int pri = 13; var rest = raw;
        if (m.Success && int.TryParse(m.Groups[1].Value, out var p) && p <= 191) { pri = p; rest = m.Groups[2].Value; }
        string? host = null, app = null; var text = rest;
        if (Rfc5424.Match(rest) is { Success: true } r5)
        {
            host = r5.Groups[2].Value is "-" ? null : r5.Groups[2].Value;
            app = r5.Groups[3].Value is "-" ? null : r5.Groups[3].Value;
            text = r5.Groups[6].Value;
        }
        else if (Rfc3164.Match(rest) is { Success: true } r3)
        {
            host = r3.Groups[2].Success ? r3.Groups[2].Value : null;
            text = r3.Groups[3].Value;
        }
        // "tag: message" / "tag[pid]: message" / RouterOS "topics,severity message"
        var tag = Regex.Match(text, @"^([\w\-./]+)(?:\[\d+\])?: (.*)$", RegexOptions.Singleline);
        if (app == null && tag.Success && tag.Groups[1].Value.Length < 40) { app = tag.Groups[1].Value; text = tag.Groups[2].Value; }
        return new SyslogMessage(pri % 8, pri / 8, host, app, text.Trim());
    }

    private static StatusKind SeverityOf(int s) => s switch { <= 2 => StatusKind.Down, 3 or 4 => StatusKind.Warn, 5 or 6 => StatusKind.Info, _ => StatusKind.Muted };
    private static readonly string[] SeverityName = { "emerg", "alert", "crit", "err", "warning", "notice", "info", "debug" };

    private async Task ReceiveSyslog(UdpClient udp)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(_cts.Token); }
            catch (Exception) { return; }   // socket closed / restarted
            if (!Allow("s" + rx.RemoteEndPoint.Address)) continue;
            HandleSyslog(rx.RemoteEndPoint.Address, rx.Buffer);
        }
    }

    private void HandleSyslog(IPAddress source, byte[] buffer)
    {
        var msg = Parse(Encoding.UTF8.GetString(buffer));
        if (msg.Severity > S.SyslogStoreLevel) return;   // debug (7) by default not stored
        SyslogCount++;
        var text = msg.Text.Length > 0 ? msg.Text : L.T("(pusty komunikat)");
        var detail = $"{SeverityName[msg.Severity]}{(msg.App != null ? " · " + msg.App : "")}{(msg.Host != null ? " · " + msg.Host : "")}";
        var alertLevel = S.SyslogAlertLevel;
        Record(source, "syslog", SeverityOf(msg.Severity), text, detail,
            alert: msg.Severity <= alertLevel ? _ => ("Syslog:", "Syslog: " + (text.Length > 90 ? text[..90] + "…" : text), msg.Severity <= 2 ? StatusKind.Down : StatusKind.Warn) : null);
        if (SyslogCount % 20 == 1) _ui.Post(() => StatusChanged?.Invoke());
    }

    /// <summary>
    /// 3.23: a Syslog message or trap received by a collector in the company network (cloud, Rackline Server) — read like
    /// one that came to the own port, at the time the collector received it. Any thread.
    /// </summary>
    public void Ingest(CapturedEvent e)
    {
        if (!IPAddress.TryParse(e.Source, out var source)) return;
        byte[] data;
        try { data = Convert.FromBase64String(e.Data); }
        catch (FormatException) { return; }
        var when = DateTimeOffset.FromUnixTimeMilliseconds(e.T).LocalDateTime;
        if (when > DateTime.Now.AddMinutes(5) || when < DateTime.Now.AddDays(-7)) when = DateTime.Now;
        _when = when;
        try
        {
            if (e.Kind == "syslog" && data.Length <= 8192) HandleSyslog(source, data);
            else if (e.Kind == "trap") HandleTrapDatagram(source, data, null);
        }
        finally { _when = null; }
    }

    // ── SNMP traps ─────────────────────────────────────────────

    private const string SnmpTrapOid = "1.3.6.1.6.3.1.1.4.1.0";
    private static readonly Dictionary<string, string> Standard = new()
    {
        ["1.3.6.1.6.3.1.1.5.1"] = "coldStart", ["1.3.6.1.6.3.1.1.5.2"] = "warmStart", ["1.3.6.1.6.3.1.1.5.3"] = "linkDown",
        ["1.3.6.1.6.3.1.1.5.4"] = "linkUp", ["1.3.6.1.6.3.1.1.5.5"] = "authenticationFailure",
    };

    private async Task ReceiveTraps(UdpClient udp)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(_cts.Token); }
            catch (Exception) { return; }
            if (!Allow("t" + rx.RemoteEndPoint.Address)) continue;
            var replies = new List<byte[]>();
            HandleTrapDatagram(rx.RemoteEndPoint.Address, rx.Buffer, replies);
            foreach (var bytes in replies)
                try { await udp.SendAsync(bytes, bytes.Length, rx.RemoteEndPoint); }
                catch (SocketException) { }
        }
    }

    /// <summary>One trap datagram; <paramref name="replies"/> collects the answers to informs (null: the collector answered them).</summary>
    private void HandleTrapDatagram(IPAddress source, byte[] buffer, List<byte[]>? replies)
    {
        IList<ISnmpMessage> messages;
        try { messages = MessageFactory.ParseMessages(buffer, 0, buffer.Length, new UserRegistry()); }
        catch (Exception ex) when (ex is SnmpException or ArgumentException or InvalidCastException or OverflowException or NullReferenceException)
        {
            Record(source, "trap", StatusKind.Muted, L.T("Nieczytelny trap SNMP (np. SNMPv3 z szyfrowaniem)"), null);
            return;
        }
        foreach (var m in messages)
        {
            TrapCount++;
            string oid; IList<Variable> vars;
            switch (m)
            {
                case TrapV1Message v1:
                    oid = v1.Generic == GenericCode.EnterpriseSpecific ? $"{v1.Enterprise}.0.{v1.Specific}" : $"1.3.6.1.6.3.1.1.5.{(int)v1.Generic + 1}";
                    vars = v1.Variables();
                    break;
                case TrapV2Message v2:
                    vars = v2.Variables();
                    oid = vars.FirstOrDefault(v => v.Id.ToString() == SnmpTrapOid)?.Data.ToString() ?? v2.Enterprise.ToString();
                    break;
                case InformRequestMessage inform:
                    vars = inform.Variables();
                    oid = vars.FirstOrDefault(v => v.Id.ToString() == SnmpTrapOid)?.Data.ToString() ?? "inform";
                    try { replies?.Add(new ResponseMessage(inform.RequestId(), inform.Version, inform.Parameters.UserName, ErrorCode.NoError, 0, inform.Variables()).ToBytes()); }
                    catch (SnmpException) { }
                    break;
                default:
                    continue;
            }
            HandleTrap(source, oid, vars);
        }
        if (TrapCount % 10 == 1) _ui.Post(() => StatusChanged?.Invoke());
    }

    private void HandleTrap(IPAddress source, string oid, IList<Variable> vars)
    {
        var payload = vars.Where(v => v.Id.ToString() is not ("1.3.6.1.2.1.1.3.0" or SnmpTrapOid)).ToList();
        string? Value(string prefix) => payload.FirstOrDefault(v => v.Id.ToString().StartsWith(prefix))?.Data.ToString();
        var detail = string.Join(" · ", payload.Take(6).Select(v => $"{Short(v.Id.ToString())}={Trunc(v.Data.ToString() ?? "", 60)}"));

        if (Standard.TryGetValue(oid, out var name))
        {
            var port = Value("1.3.6.1.2.1.31.1.1.1.1") ?? Value("1.3.6.1.2.1.2.2.1.2") ?? (Value("1.3.6.1.2.1.2.2.1.1") is { } idx ? "ifIndex " + idx : "port");
            switch (name)
            {
                case "linkDown":
                    Record(source, "trap", StatusKind.Warn, L.T($"{port}: brak linku (linkDown)"), detail,
                        alert: _ => ($"Port {port} bez linku", L.T($"Port {port} bez linku (trap)"), StatusKind.Warn));
                    break;
                case "linkUp":
                    Record(source, "trap", StatusKind.Ok, L.T($"{port}: link aktywny (linkUp)"), detail, resolve: _ => ($"Port {port} bez linku", "linkUp"));
                    break;
                case "authenticationFailure":
                    Record(source, "trap", StatusKind.Warn, L.T("Nieudane uwierzytelnienie SNMP (zła community / użytkownik)"), detail);
                    break;
                default:
                    Record(source, "trap", StatusKind.Info, name == "coldStart" ? L.T("Urządzenie uruchomione (coldStart)") : L.T("Ponowne uruchomienie agenta SNMP (warmStart)"), detail);
                    break;
            }
            return;
        }

        // Vendor traps (iDRAC, iLO, MikroTik…): the longest text value is usually the human-readable message.
        var text = payload.Where(v => v.Data is OctetString).Select(v => v.Data.ToString() ?? "").Where(t => t.Length > 3 && t.All(c => !char.IsControl(c)))
            .OrderByDescending(t => t.Length).FirstOrDefault();
        var vendor = oid.StartsWith("1.3.6.1.4.1.674.") ? "Dell" : oid.StartsWith("1.3.6.1.4.1.232.") ? "HPE" : oid.StartsWith("1.3.6.1.4.1.14988.") ? "MikroTik" : null;
        var lower = (text ?? "").ToLowerInvariant();
        var severity = Regex.IsMatch(lower, @"critical|failed|failure|fault|error|krytycz|non-recoverable") ? StatusKind.Down
            : Regex.IsMatch(lower, @"warning|degraded|predict|ostrzeż") ? StatusKind.Warn : StatusKind.Info;
        var message = text != null ? $"{(vendor != null ? vendor + ": " : "")}{Trunc(text, 300)}" : $"Trap {oid}";
        Record(source, "trap", severity, message, $"OID {oid}{(detail.Length > 0 ? " · " + detail : "")}",
            alert: severity == StatusKind.Down && vendor is "Dell" or "HPE" ? _ => ("Trap sprzętowy:", L.T($"Trap sprzętowy: {Trunc(text ?? oid, 90)}"), StatusKind.Down) : null);
    }

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] + "…" : s;

    private static string Short(string oid) => oid switch
    {
        var o when o.StartsWith("1.3.6.1.2.1.2.2.1.1.") => "ifIndex",
        var o when o.StartsWith("1.3.6.1.2.1.2.2.1.2.") => "ifDescr",
        var o when o.StartsWith("1.3.6.1.2.1.31.1.1.1.1.") => "ifName",
        var o when o.StartsWith("1.3.6.1.2.1.2.2.1.7.") => "ifAdminStatus",
        var o when o.StartsWith("1.3.6.1.2.1.2.2.1.8.") => "ifOperStatus",
        _ => oid,
    };

    public void Dispose()
    {
        _cts.Cancel();
        _syslog?.Dispose();
        _traps?.Dispose();
    }
}
