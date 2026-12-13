using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// 3.21: the HTTPS certificate of each device's management interface (iLO / iDRAC, RouterOS www-ssl, switch panels,
/// hypervisors), read once a day during polling. It lands in <see cref="DeviceLive"/> like a service check's certificate,
/// so Inwentarz → Terminy lists it and the usual "Termin · Certyfikat" alerts warn before it expires. Only reads the
/// certificate: nothing is trusted or pinned here.
/// </summary>
public static class DeviceCertificates
{
    /// <summary>How often a device's certificate is read again.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>Ports tried, in order: the one that answered last time, the device's own HTTPS API, then 443 and 8443.</summary>
    public static IReadOnlyList<int> Ports(Device d)
    {
        var ports = new List<int>();
        if (d.Live?.CertPort is > 0 and var last) ports.Add(last);
        if (d.Access == "rest" && d.RestHttps) ports.Add(d.RestPort);
        if (d.Access == "hv" && d.HvKind == "proxmox") ports.Add(8006);
        ports.Add(443);
        ports.Add(8443);
        return ports.Distinct().ToList();
    }

    /// <summary>True when the device has its own certificate entry to keep up to date (service checks read theirs on every check).</summary>
    public static bool Applies(Device d) => !d.IsDemo && d.Access != "check" && d.Ip.Length > 0;

    /// <summary>Fills the certificate fields of a fresh reading: carried over from the previous reading while it is recent,
    /// otherwise read from the device now. Never throws for network errors.</summary>
    public static async Task FillAsync(Device d, DeviceLive live, CancellationToken ct, Func<string, int, CancellationToken, Task<X509Certificate2?>>? fetch = null, DateTime? now = null)
    {
        if (!Applies(d)) return;
        var t = now ?? DateTime.Now;
        var previous = d.Live;
        if (previous?.CertTime is { } at && t - at < Interval && t >= at)
        {
            CopyFrom(previous, live);
            return;
        }
        fetch ??= FetchAsync;
        live.CertTime = t;
        live.CertExpires = null; live.CertSubject = null; live.CertIssuer = null; live.CertPort = null;
        foreach (var port in Ports(d))
        {
            X509Certificate2? cert;
            try { cert = await fetch(d.Ip, port, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { cert = null; }
            if (cert == null) continue;
            using (cert)
            {
                // Factory certificates of some controllers carry a broken date (before 2000, a 2038 overflow): nothing to track.
                if (cert.NotAfter.Year < 2000) return;
                live.CertPort = port;
                live.CertExpires = cert.NotAfter;
                live.CertSubject = cert.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } dns ? dns : cert.Subject;
                live.CertIssuer = cert.GetNameInfo(X509NameType.SimpleName, true);
            }
            return;
        }
    }

    private static void CopyFrom(DeviceLive from, DeviceLive to)
    {
        to.CertTime = from.CertTime;
        to.CertPort = from.CertPort;
        to.CertExpires = from.CertExpires;
        to.CertSubject = from.CertSubject;
        to.CertIssuer = from.CertIssuer;
    }

    /// <summary>TLS handshake to read the server certificate (any certificate is accepted: only its dates are read).</summary>
    public static async Task<X509Certificate2?> FetchAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(3000);
            await tcp.ConnectAsync(host, port, cts.Token);
            X509Certificate2? cert = null;
            using var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, c, _, _) => { if (c != null) cert = new X509Certificate2(c); return true; },
            }, cts.Token);
            return cert;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
        {
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return null;
        }
    }
}
