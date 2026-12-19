using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Rackline.Mobile.Client;

/// <summary>
/// The same rule as the desktop app (RemoteBackend.AcceptCertificate): a chain the phone trusts, or exactly the certificate
/// whose SHA-256 fingerprint the user confirmed (a Rackline Server with its own generated certificate).
/// </summary>
public static class CertificateCheck
{
    /// <summary>SHA-256 of the certificate, upper-case hex — what `rackline-server id` and the server log show.</summary>
    public static string Fingerprint(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));

    public static bool Accept(X509Certificate? cert, SslPolicyErrors errors, string? pinned)
    {
        if (cert != null && errors == SslPolicyErrors.None) return true;
        if (cert == null || string.IsNullOrWhiteSpace(pinned)) return false;
        var expected = Encoding.ASCII.GetBytes(pinned.Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant());
        var actual = Encoding.ASCII.GetBytes(Fingerprint(cert));
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>
    /// What to offer when <paramref name="server"/> presents a certificate the phone rejects: the cloud has a public certificate,
    /// so never trust another one; a pin that differs means the certificate changed (a reinstall — or an interception).
    /// </summary>
    public static TrustOffer Offer(string server, string? pinned, string fingerprint)
    {
        if (ServerAddress.IsCloud(new Uri(server))) return TrustOffer.Never;
        return string.IsNullOrWhiteSpace(pinned) ? TrustOffer.FirstUse : TrustOffer.Changed;
    }

    /// <summary>"ABCDEF…" → "AB:CD:EF:…" for comparing by eye.</summary>
    public static string Display(string fingerprint) =>
        string.Join(":", fingerprint.ToUpperInvariant().Chunk(2).Select(c => new string(c)));

    /// <summary>A handler that applies <see cref="Accept"/> with the pin of the server being called and tells the API what it refused.</summary>
    public static HttpMessageHandler CreateHandler(Func<RacklineApi?> api, Func<string?> pinned) => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            {
                if (Accept(cert, errors, pinned())) return true;
                if (cert != null && api() is { } a) a.RejectedFingerprint = Fingerprint(cert);
                return false;
            },
        },
    };
}

/// <summary>The server presents a certificate the phone does not trust and the user has not confirmed yet.</summary>
public sealed class UntrustedCertificateException(string message, string fingerprint) : ApiException(message)
{
    public string Fingerprint { get; } = fingerprint;
}

public enum TrustOffer { FirstUse, Changed, Never }
