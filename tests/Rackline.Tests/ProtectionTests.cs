using System.IO;
using System.Security.Cryptography;
using System.Text;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.18: secrets are protected with DPAPI in the app (as before) or with the server key (AES-GCM, "srv1:").</summary>
[Collection("Secrets")]
public class ProtectionTests : IDisposable
{
    private static byte[] Key(byte b) => Enumerable.Repeat(b, 32).ToArray();

    public void Dispose() { Secrets.Protector = new DpapiUserProtector(); Licensing.Host = new RegistryLicenseHost(); Licensing.Invalidate(); }

    [Fact]
    public void Dpapi_protector_reads_existing_cipher()
    {
        var old = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes("hasło-1"), Encoding.UTF8.GetBytes("Rackline.Vault.v1"), DataProtectionScope.CurrentUser));
        Assert.Equal("hasło-1", new DpapiUserProtector().Unprotect(old));
        Assert.Equal("hasło-1", Secrets.Unprotect(old));
    }

    [Fact]
    public void AesGcm_roundtrip_and_prefix()
    {
        var p = new AesGcmProtector(Key(7));
        var c = p.Protect("tajne")!;
        Assert.StartsWith("srv1:", c);
        Assert.NotEqual(c, p.Protect("tajne"));   // random nonce
        Assert.Equal("tajne", p.Unprotect(c));
        Assert.Null(p.Protect(""));
        Assert.Equal("", p.Unprotect(null));
    }

    [Fact]
    public void AesGcm_tampered_returns_empty()
    {
        var p = new AesGcmProtector(Key(7));
        var bytes = Convert.FromBase64String(p.Protect("tajne")![5..]);
        bytes[^1] ^= 1;
        Assert.Equal("", p.Unprotect("srv1:" + Convert.ToBase64String(bytes)));
        Assert.Equal("", p.Unprotect("srv1:%%%"));
    }

    [Fact]
    public void AesGcm_other_key_returns_empty() =>
        Assert.Equal("", new AesGcmProtector(Key(8)).Unprotect(new AesGcmProtector(Key(7)).Protect("tajne")));

    [Fact]
    public void Unprotect_dispatches_by_prefix()
    {
        var dpapi = new DpapiUserProtector().Protect("z-aplikacji");
        Secrets.Protector = new AesGcmProtector(Key(3));
        var srv = Secrets.Protect("z-serwera")!;
        Assert.StartsWith("srv1:", srv);
        Assert.Equal("z-serwera", Secrets.Unprotect(srv));
        Assert.Equal("z-aplikacji", Secrets.Unprotect(dpapi));   // a migrated database still holds DPAPI secrets
    }

    [Fact]
    public void FileLicenseHost_keeps_id_and_trial()
    {
        var dir = Directory.CreateTempSubdirectory("rl-lic-").FullName;
        try
        {
            var trial = Path.Combine(dir, "trial");
            var h = new FileLicenseHost("0123456789abcdef0123456789abcdef", trial);
            Assert.Equal(LicenseFormat.MachineId("0123456789abcdef0123456789abcdef"), h.MachineId);
            Assert.False(h.TrialUsed());
            h.MarkTrial(new DateTime(2026, 12, 6));
            Assert.True(new FileLicenseHost("0123456789abcdef0123456789abcdef", trial).TrialUsed());

            Licensing.Host = h;
            Assert.Equal(h.MachineId, Licensing.MachineId);
            Assert.True(Licensing.TrialUsed(new AppSettings()));
        }
        finally { Directory.Delete(dir, true); }
    }
}

[CollectionDefinition("Secrets", DisableParallelization = true)]
public sealed class SecretsCollection { }
