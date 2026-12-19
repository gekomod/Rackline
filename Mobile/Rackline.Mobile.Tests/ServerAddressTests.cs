using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class ServerAddressTests
{
    [Theory]
    [InlineData("cloud.rackline.pl/ ", "https://cloud.rackline.pl")]
    [InlineData("http://10.0.0.5:5080/", "http://10.0.0.5:5080")]
    [InlineData(" HTTPS://cloud.rackline.pl", "https://cloud.rackline.pl")]
    [InlineData("rackline.local:5080", "https://rackline.local:5080")]
    [InlineData("192.168.1.10", "https://192.168.1.10:8743")]
    [InlineData("https://srv.firma.pl/", "https://srv.firma.pl:8743")]
    [InlineData("srv.firma.pl:443", "https://srv.firma.pl")]
    [InlineData("cloud.rackline.pl", "https://cloud.rackline.pl")]
    public void Normalize_adds_scheme_and_trims(string input, string expected) =>
        Assert.Equal(expected, ServerAddress.Normalize(input));

    [Theory]
    [InlineData("  ")]
    [InlineData("")]
    [InlineData("ftp://host")]
    [InlineData("http://")]
    public void Normalize_rejects_invalid(string input) =>
        Assert.Throws<ArgumentException>(() => ServerAddress.Normalize(input));
}
