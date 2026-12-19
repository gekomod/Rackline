using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class OverviewTests
{
    private static WebDevice D(string host, string client, string type, string status) =>
        new(host, "10.0.0.1", client, type, "", "", status, "", null, null, null, null, null, 0, [], null);

    private static WebAlert A(string client, string severity) => new("10:00", severity, "h", client, "m", "Otwarty");

    private static readonly WebDevice[] Devices =
    [
        D("a", "Acme", "Server", "Ok"),
        D("b", "Acme", "Switch", "Down"),
        D("c", "Beta", "Server", "Warn"),
        D("d", "Beta", "Router", "Ok"),
        D("e", "Beta", "Server", "Ok"),
    ];

    private static readonly WebAlert[] Alerts = [A("Acme", "Down"), A("Beta", "Warn"), A("Beta", "Warn"), A("Beta", "Info")];

    [Fact]
    public void Counts_all_clients()
    {
        var o = Overview.Of(Devices, Alerts, null);
        Assert.Equal(5, o.Devices);
        Assert.Equal(4, o.Online);          // everything not down
        Assert.Equal(1, o.Down);
        Assert.Equal(1, o.Warn);
        Assert.Equal(4, o.Alerts);
        Assert.Equal(1, o.CriticalAlerts);
        Assert.Equal(2, o.WarningAlerts);
        Assert.Equal(2, o.Attention);       // devices down or warning
    }

    [Fact]
    public void Counts_follow_selected_client()
    {
        var o = Overview.Of(Devices, Alerts, "Acme");
        Assert.Equal(2, o.Devices);
        Assert.Equal(1, o.Online);
        Assert.Equal(1, o.Alerts);
        Assert.Equal(1, o.Clients);
    }

    [Fact]
    public void Types_are_counted_most_first() =>
        Assert.Equal([("Server", 3), ("Router", 1), ("Switch", 1)], Overview.Of(Devices, Alerts, null).Types);

    [Fact]
    public void Clients_are_counted() => Assert.Equal(2, Overview.Of(Devices, Alerts, null).Clients);

    [Fact]
    public void Type_filter_combines_with_client_and_search()
    {
        Assert.Equal(["c", "e"], DeviceFilter.Apply(Devices, "Beta", null, "Server").Select(d => d.Host));
        Assert.Equal(["a", "c", "e"], DeviceFilter.Apply(Devices, null, "", "Server").Select(d => d.Host));
        Assert.Equal(5, DeviceFilter.Apply(Devices, null, null, null).Count);
    }

    [Theory]
    [InlineData(1, "serwer")]
    [InlineData(2, "serwery")]
    [InlineData(4, "serwery")]
    [InlineData(5, "serwerów")]
    [InlineData(12, "serwerów")]
    [InlineData(22, "serwery")]
    [InlineData(0, "serwerów")]
    public void Polish_plural(int n, string expected) => Assert.Equal(expected, Format.PluralPl(n, "serwer", "serwery", "serwerów"));
}
