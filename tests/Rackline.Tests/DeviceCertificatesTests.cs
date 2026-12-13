using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rackline.Models;
using Rackline.Services;
using Xunit;

namespace Rackline.Tests;

public class DeviceCertificatesTests
{
    private static X509Certificate2 Cert(string cn, DateTime notAfter)
    {
        using var key = ECDsa.Create();
        var req = new CertificateRequest($"CN={cn}", key, HashAlgorithmName.SHA256);
        return req.CreateSelfSigned(new DateTimeOffset(notAfter.AddYears(-1)), new DateTimeOffset(notAfter));
    }

    [Fact]
    public async Task Reads_the_first_port_that_answers_and_remembers_it()
    {
        var d = new Device { Host = "ilo-01", Ip = "10.0.0.5", Access = "snmp" };
        var live = new DeviceLive();
        var tried = new List<int>();
        var expires = DateTime.Today.AddDays(20);
        await DeviceCertificates.FillAsync(d, live, default, (_, port, _) =>
        {
            tried.Add(port);
            return Task.FromResult(port == 8443 ? Cert("ilo-01.firma.local", expires) : null);
        });
        Assert.Equal(new[] { 443, 8443 }, tried);
        Assert.Equal(8443, live.CertPort);
        Assert.Equal(expires.Date, live.CertExpires!.Value.ToLocalTime().Date);
        Assert.NotNull(live.CertTime);

        // The next reading tries the remembered port first.
        d.Live = live;
        Assert.Equal(8443, DeviceCertificates.Ports(d)[0]);
    }

    [Fact]
    public async Task Carries_the_certificate_over_within_a_day_and_reads_again_after()
    {
        var now = new DateTime(2026, 12, 13, 12, 0, 0);
        var d = new Device { Host = "sw", Ip = "10.0.0.2", Live = new DeviceLive { CertTime = now.AddHours(-3), CertPort = 443, CertExpires = now.AddDays(100), CertSubject = "sw" } };
        var calls = 0;
        var fresh = new DeviceLive();
        await DeviceCertificates.FillAsync(d, fresh, default, (_, _, _) => { calls++; return Task.FromResult<X509Certificate2?>(null); }, now);
        Assert.Equal(0, calls);
        Assert.Equal(d.Live.CertExpires, fresh.CertExpires);
        Assert.Equal("sw", fresh.CertSubject);

        var later = new DeviceLive();
        await DeviceCertificates.FillAsync(d, later, default, (_, _, _) => { calls++; return Task.FromResult<X509Certificate2?>(null); }, now.AddHours(22));
        Assert.True(calls > 0);
        Assert.Null(later.CertExpires);           // no HTTPS any more: the entry disappears from Terminy
        Assert.Equal(now.AddHours(22), later.CertTime);   // and is not tried again on every poll
    }

    [Fact]
    public async Task Service_checks_and_broken_factory_dates_are_left_alone()
    {
        var check = new Device { Host = "www", Ip = "1.2.3.4", Access = "check" };
        var live = new DeviceLive { CertExpires = new DateTime(2027, 1, 1) };
        await DeviceCertificates.FillAsync(check, live, default, (_, _, _) => throw new InvalidOperationException("must not be called"));
        Assert.Equal(new DateTime(2027, 1, 1), live.CertExpires);

        var bmc = new Device { Host = "idrac", Ip = "10.0.0.9" };
        var l2 = new DeviceLive();
        await DeviceCertificates.FillAsync(bmc, l2, default, (_, _, _) => Task.FromResult<X509Certificate2?>(Cert("idrac", new DateTime(1970, 6, 1))));
        Assert.Null(l2.CertExpires);
    }

    [Fact]
    public void Device_certificates_are_deadlines_named_after_the_device()
    {
        var db = new AppDatabase();
        db.Devices.Add(new Device { Host = "fw-a", Ip = "10.0.0.1", Client = "Hotel", Live = new DeviceLive { CertExpires = DateTime.Today.AddDays(5), CertSubject = "*.firma.pl", CertPort = 443 } });
        db.Devices.Add(new Device { Host = "fw-b", Ip = "10.0.0.2", Client = "Hotel", Live = new DeviceLive { CertExpires = DateTime.Today.AddDays(5), CertSubject = "*.firma.pl", CertPort = 4443 } });
        var items = Scheduler.Items(db).Where(i => i.Kind == "Certyfikat").ToList();
        Assert.Equal(new[] { "fw-a", "fw-b :4443" }, items.Select(i => i.Name).OrderBy(x => x));
        Assert.Equal(2, items.Select(i => i.Key).Distinct().Count());
    }
}
