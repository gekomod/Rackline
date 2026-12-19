using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class CertificateTests
{
    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Rackline Server (TEST)", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
    }

    [Fact]
    public void Fingerprint_is_sha256_hex_of_raw_cert_like_the_server()
    {
        using var cert = SelfSigned();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(cert.RawData)), CertificateCheck.Fingerprint(cert));
    }

    [Fact]
    public void Trusted_chain_is_accepted_without_pin()
    {
        using var cert = SelfSigned();
        Assert.True(CertificateCheck.Accept(cert, SslPolicyErrors.None, null));
    }

    [Fact]
    public void Untrusted_cert_without_pin_is_rejected()
    {
        using var cert = SelfSigned();
        Assert.False(CertificateCheck.Accept(cert, SslPolicyErrors.RemoteCertificateChainErrors, null));
    }

    [Fact]
    public void Untrusted_cert_matching_pin_is_accepted_case_and_colons_ignored()
    {
        using var cert = SelfSigned();
        var pin = string.Join(":", CertificateCheck.Fingerprint(cert).Chunk(2).Select(c => new string(c))).ToLowerInvariant();
        Assert.True(CertificateCheck.Accept(cert, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, pin));
    }

    [Fact]
    public void Untrusted_cert_with_other_pin_is_rejected()
    {
        using var cert = SelfSigned();
        using var other = SelfSigned();
        Assert.False(CertificateCheck.Accept(cert, SslPolicyErrors.RemoteCertificateChainErrors, CertificateCheck.Fingerprint(other)));
    }

    [Fact]
    public void Missing_cert_is_rejected() =>
        Assert.False(CertificateCheck.Accept(null, SslPolicyErrors.RemoteCertificateNotAvailable, "AB"));

    [Fact]
    public void Display_groups_pairs_with_colons() =>
        Assert.Equal("AB:CD:EF", CertificateCheck.Display("abcdef"));

    [Fact]
    public async Task Rejected_certificate_turns_into_UntrustedCertificateException()
    {
        var h = new FakeHandler().Throw(new HttpRequestException("The SSL connection could not be established"));
        var api = new RacklineApi(new HttpClient(h)) { BaseAddress = new Uri("https://10.0.0.5:8743") };
        h.BeforeSend = () => api.RejectedFingerprint = "ABCD";

        var ex = await Assert.ThrowsAsync<UntrustedCertificateException>(() => api.LoginAsync("a@b.pl", "x"));

        Assert.Equal("ABCD", ex.Fingerprint);
    }

    [Fact]
    public async Task Rejected_fingerprint_of_an_earlier_request_does_not_leak()
    {
        var h = new FakeHandler().Throw(new HttpRequestException("No route to host"));
        var api = new RacklineApi(new HttpClient(h)) { BaseAddress = new Uri("https://10.0.0.5:8743"), RejectedFingerprint = "OLD" };

        var ex = await Assert.ThrowsAsync<ApiException>(() => api.LoginAsync("a@b.pl", "x"));

        Assert.IsNotType<UntrustedCertificateException>(ex);
    }
}
