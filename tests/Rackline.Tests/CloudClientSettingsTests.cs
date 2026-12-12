using Rackline.Infrastructure;

namespace Rackline.Tests;

/// <summary>3.19: which cloud certificate the app trusts — the confirmed fingerprint belongs to one address, never the default cloud.</summary>
public class CloudClientSettingsTests
{
    private static readonly Uri Custom = new("https://test.cloud.local/");
    private static readonly Uri Other = new("https://inna.cloud.local/");

    [Fact]
    public void Confirmed_fingerprint_belongs_to_its_address()
    {
        var c = new ClientSettings();
        Assert.Null(c.CloudPinFor(Custom));
        c.PinCloud(Custom, "AB12");
        Assert.Equal("AB12", c.CloudPinFor(Custom));
        Assert.Null(c.CloudPinFor(Other));
        Assert.Null(c.CloudPinFor(ClientSettings.DefaultCloud));
    }

    [Fact]
    public void The_default_cloud_is_never_trusted_by_fingerprint()
    {
        Assert.False(ClientSettings.CanPinCloud(ClientSettings.DefaultCloud));
        Assert.False(ClientSettings.CanPinCloud(new Uri("https://CLOUD.rackline.pl/")));
        Assert.True(ClientSettings.CanPinCloud(Custom));
        var c = new ClientSettings();
        c.PinCloud(ClientSettings.DefaultCloud, "AB12");
        Assert.Null(c.CloudPinFor(ClientSettings.DefaultCloud));
    }
}
