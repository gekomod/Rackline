using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

/// <summary>Findings of the final review: cleartext only in the LAN, no one-tap re-trust, events scoped, times with offset.</summary>
public class ReviewFixTests
{
    [Theory]
    [InlineData("http://localhost:18080", "http://localhost:18080")]
    [InlineData("http://127.0.0.1:5080", "http://127.0.0.1:5080")]
    [InlineData("http://192.168.1.10:8080", "http://192.168.1.10:8080")]
    [InlineData("http://172.20.0.4", "http://172.20.0.4")]
    [InlineData("http://169.254.1.1", "http://169.254.1.1")]
    [InlineData("http://nas:5080", "http://nas:5080")]
    [InlineData("http://rackline.local", "http://rackline.local")]
    [InlineData("http://[fd00::5]:5080", "http://[fd00::5]:5080")]
    public void Http_is_allowed_in_the_lan(string input, string expected) => Assert.Equal(expected, ServerAddress.Normalize(input));

    [Theory]
    [InlineData("http://rackline.example.com:8743")]
    [InlineData("http://cloud.rackline.pl")]
    [InlineData("http://8.8.8.8")]
    [InlineData("http://172.32.0.1")]
    public void Http_to_the_internet_is_refused(string input) => Assert.Throws<ArgumentException>(() => ServerAddress.Normalize(input));

    [Fact]
    public void First_contact_with_an_own_server_offers_trust() =>
        Assert.Equal(TrustOffer.FirstUse, CertificateCheck.Offer("https://192.168.1.10:8743", null, "AB"));

    [Fact]
    public void A_changed_certificate_is_a_warning_not_a_first_use() =>
        Assert.Equal(TrustOffer.Changed, CertificateCheck.Offer("https://192.168.1.10:8743", "AA", "AB"));

    [Fact]
    public void The_cloud_never_offers_trust() =>
        Assert.Equal(TrustOffer.Never, CertificateCheck.Offer("https://cloud.rackline.pl", null, "AB"));

    private static EventEntry E(string host) => new(1, DateTime.Now, host, "", "Alert", "Warn", "x", null);
    private static WebDevice D(string host) => new(host, "", "", "Switch", "", "", "Ok", "", null, null, null, null, null, 0, [], null);

    [Fact]
    public void Events_keep_only_devices_the_user_sees() =>
        Assert.Equal(["gw"], DeviceFilter.Events([E("gw"), E("other-client-sw")], [D("gw")]).Select(e => e.Host));

    [Fact]
    public async Task Events_range_carries_the_utc_offset()
    {
        var h = new FakeHandler();
        var api = new RacklineApi(new HttpClient(h)) { BaseAddress = new Uri("https://cloud.rackline.pl"), Token = "t" };
        h.Reply(System.Net.HttpStatusCode.OK, "[]");
        await api.EventsAsync(new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc), 200);
        var uri = h.Requests[0].Request.RequestUri!.AbsoluteUri;
        Assert.Contains("from=2026-12-18T10%3A00%3A00.0000000Z", uri);
        Assert.Contains("to=2026-12-19T10%3A00%3A00.0000000Z", uri);
    }
}
