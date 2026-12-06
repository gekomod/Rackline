using System.Net;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>Minimal SNMP v2c / v3 reader built on GETBULK walks (used for both tables and scalars).</summary>
public sealed class SnmpSession
{
    private readonly IPEndPoint _endpoint;
    private readonly int _timeout;
    private readonly bool _v3;
    private readonly OctetString _community = new("public");
    private readonly OctetString _user = OctetString.Empty;
    private readonly IPrivacyProvider? _privacy;
    private ISnmpMessage? _report;

    /// <param name="write">true = session for SET: v2c uses the write community (<see cref="CredentialProfile.WriteCommunityEnc"/>), v3 the same user.</param>
    public SnmpSession(string host, int port, CredentialProfile? cred, int timeoutMs, bool write = false)
    {
        _endpoint = new IPEndPoint(Resolve(host), port);
        _timeout = timeoutMs;
        if (cred?.SnmpVersion == "v3")
        {
            _v3 = true;
            _user = new OctetString(cred.V3User ?? "");
            IAuthenticationProvider auth = cred.V3Auth switch
            {
                "MD5" => new MD5AuthenticationProvider(new OctetString(Secrets.Unprotect(cred.V3AuthEnc))),
                "SHA256" => new SHA256AuthenticationProvider(new OctetString(Secrets.Unprotect(cred.V3AuthEnc))),
                "none" => DefaultAuthenticationProvider.Instance,
                _ => new SHA1AuthenticationProvider(new OctetString(Secrets.Unprotect(cred.V3AuthEnc))),
            };
            _privacy = cred.V3Priv switch
            {
                "AES" when cred.V3Auth != "none" => new AESPrivacyProvider(new OctetString(Secrets.Unprotect(cred.V3PrivEnc)), auth),
                "DES" when cred.V3Auth != "none" => new DESPrivacyProvider(new OctetString(Secrets.Unprotect(cred.V3PrivEnc)), auth),
                _ => new DefaultPrivacyProvider(auth),
            };
        }
        else if (write)
        {
            var community = Secrets.Unprotect(cred?.WriteCommunityEnc);
            if (community.Length == 0) throw new InvalidOperationException(L.T("Brak community z zapisem — ustaw je w danych logowania."));
            _community = new OctetString(community);
        }
        else
        {
            var community = Secrets.Unprotect(cred?.CommunityEnc);
            _community = new OctetString(community.Length > 0 ? community : "public");
        }
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        return Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
    }

    /// <summary>Walks a subtree. Returns (OID, value) pairs; empty when the device does not implement it.</summary>
    private List<Variable> WalkRaw(string oid)
    {
        var list = new List<Variable>();
        var root = new ObjectIdentifier(oid);
        if (_v3)
        {
            _report ??= Messenger.GetNextDiscovery(SnmpType.GetBulkRequestPdu).GetResponse(_timeout, _endpoint);
            Messenger.BulkWalk(VersionCode.V3, _endpoint, _user, OctetString.Empty, root, list, _timeout, 20, WalkMode.WithinSubtree, _privacy, _report);
        }
        else
        {
            Messenger.BulkWalk(VersionCode.V2, _endpoint, _community, OctetString.Empty, root, list, _timeout, 20, WalkMode.WithinSubtree, null, null);
        }
        return list;
    }

    // Optional subtrees an agent silently ignores (iDRAC, iLO and others drop requests for unknown
    // vendor MIBs instead of answering "noSuchObject"). Remembered per agent so later polls skip them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> Silent = new();
    private static readonly TimeSpan SilentFor = TimeSpan.FromHours(6);
    private bool _answered;

    /// <summary>Optional subtrees skipped in this session because the agent did not answer them.</summary>
    public List<string> Skipped { get; } = new();

    /// <summary>Walk of a required subtree; a timeout means the agent does not respond at all.
    /// An empty SNMPv3 result is checked explicitly — BulkWalk hides REPORT replies (wrong user/password).</summary>
    public List<Variable> Walk(string oid)
    {
        var list = WalkCore(oid);
        if (list.Count == 0 && _v3) CheckV3(oid);
        return list;
    }

    private void CheckV3(string oid)
    {
        var request = new GetBulkRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, OctetString.Empty,
            0, 1, new List<Variable> { new(new ObjectIdentifier(oid)) }, _privacy!, Messenger.MaxMessageSize, _report!);
        ISnmpMessage reply;
        try { reply = request.GetResponse(_timeout, _endpoint); }
        catch (DecryptionException) { throw new SnmpAccessException(L.T("SNMP v3: błąd odszyfrowania odpowiedzi — sprawdź hasło i protokół szyfrowania (AES/DES).")); }
        if (reply is not ReportMessage) return;
        var oids = string.Join(" ", reply.Variables().Select(v => v.Id.ToString()));
        throw new SnmpAccessException("SNMP v3: " + (
            oids.Contains("1.3.6.1.6.3.15.1.1.3") ? L.T("nieznany użytkownik — sprawdź nazwę użytkownika (np. show snmp user).")
            : oids.Contains("1.3.6.1.6.3.15.1.1.5") ? L.T("błędne hasło uwierzytelniania lub protokół (SHA / SHA256 / MD5).")
            : oids.Contains("1.3.6.1.6.3.15.1.1.6") ? L.T("błąd odszyfrowania — sprawdź hasło i protokół szyfrowania (AES / DES).")
            : oids.Contains("1.3.6.1.6.3.15.1.1.1") ? L.T("nieobsługiwany poziom bezpieczeństwa — sprawdź, czy użytkownik wymaga szyfrowania (priv).")
            : oids.Contains("1.3.6.1.6.3.15.1.1.2") ? L.T("niezgodność czasu silnika SNMP — spróbuj ponownie.")
            : L.T($"urządzenie odrzuciło zapytanie ({oids}).")));
    }

    private List<Variable> WalkCore(string oid)
    {
        var list = WalkRaw(oid);
        _answered = true;
        return list;
    }

    /// <summary>Walk of an optional, vendor-specific branch: "no such object" and — once the agent has
    /// answered something — a timeout both yield an empty list instead of failing the whole read.</summary>
    public List<Variable> TryWalk(string oid)
    {
        var key = _endpoint + "|" + oid;
        if (Silent.TryGetValue(key, out var until) && until > DateTime.UtcNow) { Skipped.Add(oid); return new List<Variable>(); }
        try { return WalkCore(oid); }
        catch (Lextm.SharpSnmpLib.Messaging.TimeoutException) when (_answered)
        {
            Silent[key] = DateTime.UtcNow + SilentFor;
            Skipped.Add(oid);
            return new List<Variable>();
        }
        catch (SnmpException) { return new List<Variable>(); }
    }

    /// <summary>GET of exact instances (missing ones come back as noSuchInstance / noSuchObject).</summary>
    public List<Variable> Get(params string[] oids)
    {
        var vars = oids.Select(o => new Variable(new ObjectIdentifier(o))).ToList();
        if (!_v3) return Messenger.Get(VersionCode.V2, _endpoint, _community, vars, _timeout).ToList();
        _report ??= Messenger.GetNextDiscovery(SnmpType.GetRequestPdu).GetResponse(_timeout, _endpoint);
        var reply = new GetRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, OctetString.Empty,
            vars, _privacy!, Messenger.MaxMessageSize, _report).GetResponse(_timeout, _endpoint);
        if (reply is ReportMessage) CheckV3(oids[0]);
        return reply.Pdu().Variables.ToList();
    }

    /// <summary>SET of the given variables in one PDU; a refusal throws <see cref="SnmpWriteException"/>.</summary>
    public void Set(IReadOnlyList<Variable> vars)
    {
        ErrorCode status;
        if (!_v3)
        {
            try { Messenger.Set(VersionCode.V2, _endpoint, _community, vars.ToList(), _timeout); return; }
            catch (ErrorException ex) { status = ex.Body?.Pdu().ErrorStatus.ToErrorCode() ?? ErrorCode.GenError; }
        }
        else
        {
            _report ??= Messenger.GetNextDiscovery(SnmpType.SetRequestPdu).GetResponse(_timeout, _endpoint);
            var reply = new SetRequestMessage(VersionCode.V3, Messenger.NextMessageId, Messenger.NextRequestId, _user, OctetString.Empty,
                vars.ToList(), _privacy!, Messenger.MaxMessageSize, _report).GetResponse(_timeout, _endpoint);
            if (reply is ReportMessage) CheckV3(vars[0].Id.ToString());
            status = reply.Pdu().ErrorStatus.ToErrorCode();
            if (status == ErrorCode.NoError) return;
        }
        throw new SnmpWriteException(L.T($"Switch odmówił zapisu ({status}) — ustaw community z zapisem / użytkownika SNMPv3 z prawem zapisu."));
    }
}

/// <summary>The agent refused a SET (noAccess, notWritable, authorizationError…); message is ready for the UI.</summary>
public sealed class SnmpWriteException : Exception
{
    public SnmpWriteException(string message) : base(message) { }
}

/// <summary>SNMP reachable but access refused (SNMPv3 REPORT, empty view); message is ready for the UI.</summary>
public sealed class SnmpAccessException : Exception
{
    public SnmpAccessException(string message) : base(message) { }
}

public static class SnmpValue
{
    /// <summary>Last arc of an OID (table index).</summary>
    public static int Index(this Variable v) => (int)v.Id.ToNumerical()[^1];

    public static ulong ToULong(this Variable v) => v.Data switch
    {
        Counter64 c => c.ToUInt64(),
        Counter32 c => c.ToUInt32(),
        Gauge32 g => g.ToUInt32(),
        TimeTicks t => t.ToUInt32(),
        Integer32 i => (ulong)Math.Max(0, i.ToInt32()),
        _ => ulong.TryParse(v.Data.ToString(), out var x) ? x : 0,
    };

    public static long ToLong(this Variable v) => v.Data is Integer32 i ? i.ToInt32() : (long)v.ToULong();

    public static string Text(this Variable v) => v.Data is OctetString s ? s.ToString() : v.Data.ToString() ?? "";

    public static bool IsValue(this Variable v) => v.Data.TypeCode is not (SnmpType.NoSuchObject or SnmpType.NoSuchInstance or SnmpType.EndOfMibView or SnmpType.Null);
}
