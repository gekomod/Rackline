using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class ServerAddressTests
{
    [Theory]
    [InlineData("cloud.rackline.pl/ ", "https://cloud.rackline.pl")]
    [InlineData("http://10.0.0.5:5080/", "http://10.0.0.5:5080")]
    [InlineData(" HTTPS://cloud.rackline.pl", "https://cloud.rackline.pl")]
    [InlineData("rackline.local:5080", "https://rackline.local:5080")]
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
