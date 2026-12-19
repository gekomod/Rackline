using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class DeviceFilterTests
{
    private static WebDevice D(string host, string ip, string client, string model = "") =>
        new(host, ip, client, "Switch", model, "", "Ok", "", null, null, null, null, null, 0, [], null);

    private static readonly WebDevice[] All =
    [
        D("sw-łódź-01", "10.0.1.15", "Acme", "CRS326"),
        D("gw", "192.168.1.1", "Beta", "RB5009"),
        D("ap-2", "10.0.2.7", "Acme"),
        D("nas", "10.0.3.3", ""),
    ];

    [Fact]
    public void Search_ignores_case_including_polish_letters() =>
        Assert.Equal(["sw-łódź-01"], DeviceFilter.Apply(All, null, "SW-ŁÓDŹ").Select(d => d.Host));

    [Fact]
    public void Search_matches_ip_fragment() =>
        Assert.Equal(["sw-łódź-01"], DeviceFilter.Apply(All, null, "10.0.1").Select(d => d.Host));

    [Fact]
    public void Search_matches_model_and_client() =>
        Assert.Equal(["gw"], DeviceFilter.Apply(All, null, "rb50").Select(d => d.Host));

    [Fact]
    public void Client_filter_keeps_server_order() =>
        Assert.Equal(["sw-łódź-01", "ap-2"], DeviceFilter.Apply(All, "Acme", null).Select(d => d.Host));

    [Fact]
    public void Empty_filters_return_everything() =>
        Assert.Equal(4, DeviceFilter.Apply(All, "", "  ").Count);

    [Fact]
    public void Clients_are_unique_sorted_and_skip_empty() =>
        Assert.Equal(["Acme", "Beta"], DeviceFilter.Clients(All));
}
