using System.Globalization;
using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

public class FormatTests
{
    private static T In<T>(string culture, Func<T> f)
    {
        var before = CultureInfo.CurrentCulture;
        try { CultureInfo.CurrentCulture = new CultureInfo(culture); return f(); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact] public void Percent_null_is_dash() => Assert.Equal("—", Format.Percent(null));
    [Fact] public void Percent_rounds() => Assert.Equal("42%", Format.Percent(41.6));
    [Fact] public void Temp_null_is_dash() => Assert.Equal("—", Format.Temp(null));
    [Fact] public void Temp_rounds() => Assert.Equal("48 °C", Format.Temp(47.8));
    [Fact] public void Bps_null_is_dash() => Assert.Equal("—", Format.Bps(null));
    [Fact] public void Bps_small() => Assert.Equal("950 b/s", Format.Bps(950));
    [Fact] public void Bps_mega_polish() => Assert.Equal("12,3 Mb/s", In("pl-PL", () => Format.Bps(12_300_000)));
    [Fact] public void Bps_mega_english() => Assert.Equal("12.3 Mb/s", In("en-US", () => Format.Bps(12_300_000)));
    [Fact] public void Bps_giga() => Assert.Equal("1.2 Gb/s", In("en-US", () => Format.Bps(1_200_000_000)));
    [Fact] public void Bps_kilo() => Assert.Equal("4.5 kb/s", In("en-US", () => Format.Bps(4_500)));

    [Theory]
    [InlineData("Ok", "ok")]
    [InlineData("Warn", "warn")]
    [InlineData("Down", "down")]
    [InlineData("Muted", "other")]
    [InlineData("", "other")]
    public void Status_maps_to_color_key(string status, string key) => Assert.Equal(key, Format.Status(status));
}
