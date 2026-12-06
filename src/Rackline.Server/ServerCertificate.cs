using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rackline.Server;

/// <summary>
/// The server's HTTPS certificate: the administrator's own (Rackline:Certificate:Path / Password) or one generated on the
/// first start (RSA 3072, 5 years, names of this machine), kept as a PFX protected with a password derived from the data key.
/// The app shows its SHA-256 fingerprint on the first connection and pins it.
/// </summary>
public static class ServerCertificate
{
    // Windows Schannel cannot use an ephemeral (memory-only) private key for TLS: there the key goes to the account's key
    // store for the life of the process (not persisted); Linux (OpenSSL) keeps it in memory.
    private static X509KeyStorageFlags LoadFlags =>
        OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;

    public static X509Certificate2 LoadOrCreate(string path, string password)
    {
        if (File.Exists(path)) return new X509Certificate2(path, password, LoadFlags);
        using var rsa = RSA.Create(3072);
        var req = new CertificateRequest($"CN=Rackline Server ({Environment.MachineName})", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName);
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in LocalAddresses()) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, password));
        return new X509Certificate2(path, password, LoadFlags);
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
                .Where(a => a.AddressFamily is System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal)
                .Distinct().ToList();
        }
        catch (NetworkInformationException) { return Array.Empty<IPAddress>(); }
    }
}
