using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;

namespace Rackline.Tests.Fakes;

/// <summary>In-process SNMP v2c agent with a mutable MIB: GET / GETNEXT / GETBULK with the read or write community, SET only with the write one.</summary>
public sealed class FakeSnmpAgent : IDisposable
{
    public const string ReadCommunity = "public-ro";
    public const string WriteCommunity = "private-rw";
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _cts = new();
    public SortedList<ObjectIdentifier, ISnmpData> Mib { get; } = new();
    public List<string> SetLog { get; } = new();
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public FakeSnmpAgent() => _ = Task.Run(Loop);

    public void Add(string oid, ISnmpData data) { lock (Mib) Mib[new ObjectIdentifier(oid)] = data; }
    public ISnmpData Value(string oid) { lock (Mib) return Mib[new ObjectIdentifier(oid)]; }

    private async Task Loop()
    {
        var registry = new UserRegistry();
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await _udp.ReceiveAsync(_cts.Token); } catch { return; }
            try
            {
                var msg = MessageFactory.ParseMessages(rx.Buffer, 0, rx.Buffer.Length, registry)[0];
                var community = msg.Parameters.UserName.ToString();
                if (community is not (ReadCommunity or WriteCommunity)) continue;
                var output = new List<Variable>();
                var status = ErrorCode.NoError;
                var index = 0;
                lock (Mib)
                {
                    var keys = Mib.Keys.ToList();
                    int Next(ObjectIdentifier id) { var i = keys.BinarySearch(id); return i >= 0 ? i + 1 : ~i; }
                    switch (msg)
                    {
                        case GetRequestMessage get:
                            foreach (var v in get.Variables()) output.Add(Mib.TryGetValue(v.Id, out var d) ? new Variable(v.Id, d) : new Variable(v.Id, new NoSuchInstance()));
                            break;
                        case GetNextRequestMessage next:
                            foreach (var v in next.Variables()) { var i = Next(v.Id); output.Add(i < keys.Count ? new Variable(keys[i], Mib[keys[i]]) : new Variable(v.Id, new EndOfMibView())); }
                            break;
                        case GetBulkRequestMessage bulk:
                            var pdu = (GetBulkRequestPdu)bulk.Pdu();
                            foreach (var v in bulk.Variables())
                            {
                                var i = Next(v.Id);
                                for (var r = 0; r < Math.Max(1, pdu.ErrorIndex.ToInt32()); r++, i++)
                                    output.Add(i < keys.Count ? new Variable(keys[i], Mib[keys[i]]) : new Variable(v.Id, new EndOfMibView()));
                            }
                            break;
                        case SetRequestMessage set:
                            output.AddRange(set.Variables());
                            if (community != WriteCommunity) { status = ErrorCode.NoAccess; index = 1; break; }
                            foreach (var v in set.Variables()) { Mib[v.Id] = v.Data; SetLog.Add($"{v.Id}={v.Data}"); }
                            break;
                        default: continue;
                    }
                }
                var bytes = new ResponseMessage(msg.RequestId(), msg.Version, new OctetString(community), status, index, output).ToBytes();
                await _udp.SendAsync(bytes, bytes.Length, rx.RemoteEndPoint);
            }
            catch (Exception) { }
        }
    }

    public void Dispose() { _cts.Cancel(); _udp.Dispose(); }
}
