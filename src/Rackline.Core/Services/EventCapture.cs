using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>One Syslog message or SNMP trap as the collector received it: the sender, the time and the raw datagram (base64).</summary>
public sealed record CapturedEvent(string Kind, string Source, long T, string Data);

/// <summary>
/// 3.23: Syslog and SNMP traps for the collector of "rackline-server collector". The company's devices send them to the
/// collector in their own network; it keeps the raw datagrams (informs are answered here) and sends them with the next
/// report — the cloud or Rackline Server then reads them exactly like its own receiver (<see cref="EventReceiver.Ingest"/>).
/// </summary>
public sealed class EventCapture : IDisposable
{
    public const int MaxPending = 5000;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly LinkedList<CapturedEvent> _pending = new();
    private readonly Dictionary<string, (long Second, int Count)> _rate = new();
    private UdpClient? _syslog, _traps;
    private (bool, int, bool, int)? _listening;

    public string Status { get; private set; } = L.T("wyłączony");
    public long Received { get; private set; }
    public long Dropped { get; private set; }
    public int Pending { get { lock (_gate) return _pending.Count; } }

    /// <summary>(Re)opens the UDP ports; nothing happens when they are already open on the same ports.</summary>
    public void Listen(bool syslog, int syslogPort, bool traps, int trapPort)
    {
        var want = (syslog, syslogPort, traps, trapPort);
        if (_listening == want) return;
        _syslog?.Dispose(); _traps?.Dispose();
        _syslog = _traps = null;
        var parts = new List<string>();
        if (syslog) _syslog = Open(syslogPort, "Syslog", parts, Syslog);
        if (traps) _traps = Open(trapPort, L.T("trapy"), parts, Traps);
        // A port that could not be opened (busy at start) is tried again with the next round.
        _listening = (!syslog || _syslog != null) && (!traps || _traps != null) ? want : null;
        Status = parts.Count > 0 ? string.Join(" · ", parts) : L.T("wyłączony");
    }

    private UdpClient? Open(int port, string name, List<string> parts, Func<UdpClient, Task> loop)
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            parts.Add(L.T($"{name}: nasłuch UDP {port}"));
            _ = Task.Run(() => loop(udp));
            return udp;
        }
        catch (SocketException ex)
        {
            parts.Add(ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? L.T($"{name}: port UDP {port} zajęty przez inny program — ustaw inny port w Ustawieniach → Sondy i ten sam na urządzeniach")
                : L.T($"{name}: nie można otworzyć portu UDP {port}: {ex.Message}"));
            return null;
        }
    }

    /// <summary>Max 30 messages per second per source, like the receiver of the app and the server.</summary>
    private bool Allow(string source)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_rate)
        {
            var (sec, count) = _rate.GetValueOrDefault(source);
            if (sec != now) { if (_rate.Count > 10000) _rate.Clear(); _rate[source] = (now, 1); return true; }
            if (count >= 30) { Dropped++; return false; }
            _rate[source] = (sec, count + 1);
            return true;
        }
    }

    private void Add(string kind, IPAddress source, byte[] data)
    {
        var ip = source.IsIPv4MappedToIPv6 ? source.MapToIPv4().ToString() : source.ToString();
        if (!Allow(kind[0] + ip)) return;
        lock (_gate)
        {
            _pending.AddLast(new CapturedEvent(kind, ip, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Convert.ToBase64String(data)));
            Received++;
            while (_pending.Count > MaxPending) { _pending.RemoveFirst(); Dropped++; }
        }
    }

    private async Task Syslog(UdpClient udp)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(_cts.Token); }
            catch (Exception) { return; }   // socket closed / reopened
            if (rx.Buffer.Length is > 0 and <= 8192) Add("syslog", rx.RemoteEndPoint.Address, rx.Buffer);
        }
    }

    private async Task Traps(UdpClient udp)
    {
        var registry = new UserRegistry();
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(_cts.Token); }
            catch (Exception) { return; }
            if (rx.Buffer.Length is 0 or > 65000) continue;
            Add("trap", rx.RemoteEndPoint.Address, rx.Buffer);
            // An inform waits for an answer — the collector gives it, the server only reads the content.
            try
            {
                foreach (var m in MessageFactory.ParseMessages(rx.Buffer, 0, rx.Buffer.Length, registry))
                    if (m is InformRequestMessage inform)
                    {
                        var bytes = new ResponseMessage(inform.RequestId(), inform.Version, inform.Parameters.UserName, ErrorCode.NoError, 0, inform.Variables()).ToBytes();
                        await udp.SendAsync(bytes, bytes.Length, rx.RemoteEndPoint);
                    }
            }
            catch (Exception ex) when (ex is SnmpException or ArgumentException or InvalidCastException or OverflowException or NullReferenceException or SocketException) { }
        }
    }

    /// <summary>Takes up to <paramref name="max"/> waiting events, the oldest first.</summary>
    /// <param name="maxChars">Size limit of one report (base64 characters) — a report the server cannot accept would block the next ones.</param>
    public List<CapturedEvent> Take(int max = 2000, int maxChars = 4_000_000)
    {
        lock (_gate)
        {
            var list = new List<CapturedEvent>(Math.Min(max, _pending.Count));
            var chars = 0;
            while (list.Count < max && _pending.First is { } first && (list.Count == 0 || chars + first.Value.Data.Length <= maxChars))
            {
                chars += first.Value.Data.Length;
                list.Add(first.Value); _pending.RemoveFirst();
            }
            return list;
        }
    }

    /// <summary>Puts back events whose report did not reach the server (they go with the next one).</summary>
    public void Return(IReadOnlyList<CapturedEvent> events)
    {
        lock (_gate)
        {
            for (var i = events.Count - 1; i >= 0; i--) _pending.AddFirst(events[i]);
            while (_pending.Count > MaxPending) { _pending.RemoveFirst(); Dropped++; }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _syslog?.Dispose();
        _traps?.Dispose();
        _listening = null;
    }
}
