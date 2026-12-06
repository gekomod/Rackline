using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Authentication;
using System.IO;
using System.Text;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

public sealed class ServiceCheckException : Exception
{
    public ServiceCheckException(string message) : base(message) { }
}

/// <summary>Service checks (Access "check"): HTTP / HTTPS with status, text and certificate, TCP port (TLS certificate on TLS ports), DNS answer, ping.</summary>
public static class ServiceProbe
{
    /// <summary>Ports that speak TLS right after connecting: the certificate is read for the expiry date.</summary>
    private static readonly HashSet<int> TlsPorts = new() { 443, 465, 563, 636, 853, 989, 990, 992, 993, 995, 5061, 8443, 9443, 10443 };

    public static string Describe(Device d)
    {
        var c = d.Check ?? new ServiceCheck();
        return c.Kind switch
        {
            "http" => c.Target,
            "tcp" => $"{d.Ip}:{c.Port}",
            "dns" => $"{c.Target} @ {(c.DnsServer.Length > 0 ? c.DnsServer : d.Ip.Length > 0 ? d.Ip : L.T("systemowy DNS"))}",
            _ => d.Ip,
        };
    }

    public static string KindLabel(string kind) => kind switch { "http" => "HTTP(S)", "tcp" => L.T("Port TCP"), "dns" => "DNS", _ => "Ping" };

    public static async Task<DeviceProbe.Result> RunAsync(Device d, CancellationToken ct = default)
    {
        var c = d.Check ?? new ServiceCheck { Kind = "ping" };
        var live = new DeviceLive { Time = DateTime.Now, SysName = d.Host };
        var timeout = Math.Clamp(c.TimeoutMs, 1000, 60000);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var sw = Stopwatch.StartNew();
        try
        {
            switch (c.Kind)
            {
                case "http": await HttpAsync(c, live, cts.Token); break;
                case "tcp": await TcpAsync(d.Ip, c.Port, live, cts.Token); break;
                case "dns": await DnsAsync(c, d.Ip, live, timeout, cts.Token); break;
                default: await PingAsync(d.Ip, live, timeout); break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceCheckException(L.T($"Brak odpowiedzi w ciągu {timeout / 1000.0:0.#} s"));
        }
        live.ResponseMs ??= Math.Round(sw.Elapsed.TotalMilliseconds);
        var descr = $"{KindLabel(c.Kind)} · {Describe(d)}";
        return new DeviceProbe.Result(live, descr);
    }

    // ── HTTP ────────────────────────────────────────────────────

    private static async Task HttpAsync(ServiceCheck c, DeviceLive live, CancellationToken ct)
    {
        if (!Uri.TryCreate(c.Target.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ServiceCheckException(L.T("Nieprawidłowy adres — podaj pełny URL, np. https://firma.pl"));
        X509Certificate2? cert = null;
        SslPolicyErrors certErrors = SslPolicyErrors.None;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true, MaxAutomaticRedirections = 5, PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, crt, _, errors) =>
                {
                    if (crt != null && cert == null) cert = new X509Certificate2(crt);
                    certErrors = errors;
                    return c.IgnoreCertErrors || errors == SslPolicyErrors.None;
                },
            },
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Rackline-Monitor/" + Infrastructure.AppInfo.Version);
        var sw = Stopwatch.StartNew();
        HttpResponseMessage resp;
        try
        {
            resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            ReadCert(cert, live);
            if (certErrors != SslPolicyErrors.None && !c.IgnoreCertErrors)
                throw new ServiceCheckException(L.T($"Certyfikat HTTPS nieprawidłowy: {CertError(certErrors, cert)}"));
            throw new ServiceCheckException(ex.InnerException is SocketException se ? Socket(se) : ex.Message);
        }
        using (resp)
        {
            live.ResponseMs = Math.Round(sw.Elapsed.TotalMilliseconds);
            live.HttpStatus = (int)resp.StatusCode;
            ReadCert(cert, live);
            string body = "";
            if (c.Expect.Length > 0)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                var buf = new byte[1 << 20];
                int total = 0, n;
                while (total < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(total), ct)) > 0) total += n;
                body = Encoding.UTF8.GetString(buf, 0, total);
            }
            live.ResponseMs = Math.Round(sw.Elapsed.TotalMilliseconds);
            live.CheckResult = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}".Trim();
            if (!StatusMatches((int)resp.StatusCode, c.Status))
                throw new ServiceCheckException(L.T($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} — oczekiwano {c.Status}"));
            if (c.Expect.Length > 0 && !body.Contains(c.Expect, StringComparison.OrdinalIgnoreCase))
                throw new ServiceCheckException(L.T($"Odpowiedź nie zawiera tekstu „{c.Expect}”"));
            if (certErrors != SslPolicyErrors.None) live.CheckResult += L.T($" · certyfikat: {CertError(certErrors, cert)}");
        }
    }

    internal static bool StatusMatches(int code, string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return code is >= 200 and < 400;
        foreach (var part in spec.Split(',', ';', ' ').Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            var range = part.Split('-');
            if (range.Length == 2 && int.TryParse(range[0], out var a) && int.TryParse(range[1], out var b) && code >= a && code <= b) return true;
            if (range.Length == 1 && part.EndsWith("xx", StringComparison.OrdinalIgnoreCase) && int.TryParse(part[..1], out var h) && code / 100 == h) return true;
            if (int.TryParse(part, out var exact) && exact == code) return true;
        }
        return false;
    }

    private static void ReadCert(X509Certificate2? cert, DeviceLive live)
    {
        if (cert == null) return;
        live.CertExpires = cert.NotAfter;
        live.CertSubject = cert.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } dns ? dns : cert.Subject;
        live.CertIssuer = cert.GetNameInfo(X509NameType.SimpleName, true);
    }

    private static string CertError(SslPolicyErrors e, X509Certificate2? cert)
    {
        if (cert != null && cert.NotAfter < DateTime.Now) return L.T($"wygasł {cert.NotAfter:dd.MM.yyyy}");
        if (e.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return L.T("nazwa nie pasuje do adresu");
        if (e.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)) return cert?.Subject == cert?.Issuer ? L.T("samopodpisany") : L.T("niezaufany wystawca");
        return e.ToString();
    }

    private static string Socket(SocketException se) => se.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => L.T("Połączenie odrzucone — usługa nie nasłuchuje na tym porcie"),
        SocketError.HostNotFound or SocketError.NoData => L.T("Nie znaleziono nazwy w DNS"),
        SocketError.TimedOut => L.T("Przekroczono czas połączenia"),
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => L.T("Host nieosiągalny"),
        _ => se.Message,
    };

    // ── TCP ─────────────────────────────────────────────────────

    private static async Task TcpAsync(string host, int port, DeviceLive live, CancellationToken ct)
    {
        if (port is <= 0 or > 65535) throw new ServiceCheckException(L.T("Podaj port TCP (1–65535)"));
        using var tcp = new TcpClient();
        var sw = Stopwatch.StartNew();
        try { await tcp.ConnectAsync(host, port, ct); }
        catch (SocketException se) { throw new ServiceCheckException(Socket(se)); }
        live.ResponseMs = Math.Round(sw.Elapsed.TotalMilliseconds);
        live.CheckResult = L.T($"Port {port} otwarty");
        if (!TlsPorts.Contains(port)) return;
        try
        {
            X509Certificate2? cert = null;
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, crt, _, _) => { if (crt != null) cert = new X509Certificate2(crt); return true; });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
            ReadCert(cert, live);
            if (cert != null) live.CheckResult += $" · TLS {ssl.SslProtocol.ToString().Replace("Tls", "").Replace("13", "1.3").Replace("12", "1.2")}";
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException) { /* port open, no TLS — fine */ }
    }

    // ── DNS ─────────────────────────────────────────────────────

    private static async Task DnsAsync(ServiceCheck c, string deviceIp, DeviceLive live, int timeout, CancellationToken ct)
    {
        var name = c.Target.Trim().TrimEnd('.');
        if (name.Length == 0) throw new ServiceCheckException(L.T("Podaj nazwę do sprawdzenia (np. firma.pl)"));
        var server = c.DnsServer.Trim().Length > 0 ? c.DnsServer.Trim() : deviceIp;
        var sw = Stopwatch.StartNew();
        List<string> addresses;
        if (server.Length == 0)
        {
            try { addresses = (await Dns.GetHostAddressesAsync(name, ct)).Select(a => a.ToString()).ToList(); }
            catch (SocketException se) { throw new ServiceCheckException(Socket(se)); }
        }
        else
        {
            if (!IPAddress.TryParse(server, out var ip))
                ip = (await Dns.GetHostAddressesAsync(server, ct)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? throw new ServiceCheckException(L.T($"Nie można ustalić adresu serwera DNS {server}"));
            addresses = await QueryA(ip, name, timeout, ct);
        }
        live.ResponseMs = Math.Round(sw.Elapsed.TotalMilliseconds);
        if (addresses.Count == 0) throw new ServiceCheckException(L.T($"Serwer DNS nie zwrócił adresu dla {name}"));
        live.CheckResult = $"{name} → {string.Join(", ", addresses.Take(4))}";
        if (c.Expect.Trim().Length > 0 && !addresses.Contains(c.Expect.Trim()))
            throw new ServiceCheckException(L.T($"{name} wskazuje na {string.Join(", ", addresses.Take(4))}, oczekiwano {c.Expect.Trim()}"));
    }

    /// <summary>Minimal DNS client: one A query over UDP, answers parsed (CNAME chains followed by the server).</summary>
    internal static async Task<List<string>> QueryA(IPAddress server, string name, int timeout, CancellationToken ct)
    {
        var id = (ushort)Random.Shared.Next(1, 65535);
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            var b = Encoding.ASCII.GetBytes(label);
            q.Add((byte)b.Length); q.AddRange(b);
        }
        q.AddRange(new byte[] { 0, 0, 1, 0, 1 });
        using var udp = new UdpClient(server.AddressFamily);
        udp.Connect(server, 53);
        await udp.SendAsync(q.ToArray(), ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        UdpReceiveResult res;
        try { res = await udp.ReceiveAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ServiceCheckException(L.T($"Serwer DNS {server} nie odpowiada")); }
        catch (SocketException se) { throw new ServiceCheckException(L.T($"Serwer DNS {server}: {Socket(se)}")); }
        var r = res.Buffer;
        if (r.Length < 12 || r[0] != (byte)(id >> 8) || r[1] != (byte)id) throw new ServiceCheckException(L.T("Nieprawidłowa odpowiedź DNS"));
        var rcode = r[3] & 0x0f;
        if (rcode == 3) throw new ServiceCheckException(L.T($"Nazwa {name} nie istnieje (NXDOMAIN)"));
        if (rcode != 0) throw new ServiceCheckException(L.T($"Serwer DNS zwrócił błąd (RCODE {rcode})"));
        int qd = r[4] << 8 | r[5], an = r[6] << 8 | r[7];
        var pos = 12;
        int Skip(int p)
        {
            while (p < r.Length)
            {
                var len = r[p];
                if (len == 0) return p + 1;
                if ((len & 0xc0) == 0xc0) return p + 2;
                p += len + 1;
            }
            return p;
        }
        for (var i = 0; i < qd; i++) pos = Skip(pos) + 4;
        var list = new List<string>();
        for (var i = 0; i < an && pos + 10 <= r.Length; i++)
        {
            pos = Skip(pos);
            int type = r[pos] << 8 | r[pos + 1], rdlen = r[pos + 8] << 8 | r[pos + 9];
            pos += 10;
            if (type == 1 && rdlen == 4 && pos + 4 <= r.Length) list.Add($"{r[pos]}.{r[pos + 1]}.{r[pos + 2]}.{r[pos + 3]}");
            pos += rdlen;
        }
        return list;
    }

    // ── Ping ────────────────────────────────────────────────────

    private static async Task PingAsync(string host, DeviceLive live, int timeout)
    {
        using var ping = new Ping();
        PingReply reply;
        try { reply = await ping.SendPingAsync(host, Math.Min(timeout, 5000)); }
        catch (PingException ex) { throw new ServiceCheckException(ex.InnerException?.Message ?? ex.Message); }
        if (reply.Status != IPStatus.Success) throw new ServiceCheckException(L.T($"Brak odpowiedzi na ping ({reply.Status})"));
        live.ResponseMs = reply.RoundtripTime;
        live.CheckResult = $"Ping {reply.RoundtripTime} ms";
    }
}
