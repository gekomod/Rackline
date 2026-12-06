using Rackline.Services.MikroTik;
using Rackline.Services.Ports;

namespace Rackline.Tests;

file static class R
{
    public static Dictionary<string, string> D(params (string K, string V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);
}

public class ScriptTests
{
    [Fact]
    public void Script_is_parsed_from_rest()
    {
        var s = Scripts.ParseScript(R.D((".id", "*1"), ("name", "backup"), ("owner", "admin"), ("last-started", "2026-12-05 03:00:00"),
            ("run-count", "12"), ("invalid", "false"), ("source", "/system backup save name=nightly\n:log info \"ok\""), ("comment", "co noc")));
        Assert.Equal("backup", s.Name);
        Assert.Equal(12, s.RunCount);
        Assert.False(s.Invalid);
        Assert.Equal("co noc", s.Comment);
    }

    [Fact]
    public void Invalid_flag_from_terse()
    {
        var row = MikroTikPortDriver.ParseTerse("*2 I name=broken owner=admin run-count=0 source=:foo").Single();
        Assert.True(Scripts.ParseScript(row).Invalid);
    }

    [Fact]
    public void Add_script_validates_name_and_duplicates()
    {
        var existing = new[] { Scripts.ParseScript(R.D((".id", "*1"), ("name", "backup"))) };
        Assert.Throws<ArgumentException>(() => Scripts.Add("Backup", ":log info x", "", existing, ssh: false));
        Assert.Throws<ArgumentException>(() => Scripts.Add("my script", ":log info x", "", existing, ssh: false));
        Assert.Throws<ArgumentException>(() => Scripts.Add("ok", "  ", "", existing, ssh: false));
        var op = Scripts.Add("cleanup", ":log info \"x\"\r\n:delay 1s", "porządki", existing, ssh: false);
        Assert.Equal("system/script/add", op.Command);
        Assert.Equal(":log info \"x\"\n:delay 1s", op.Args["source"]);
        Assert.Equal("porządki", op.Args["comment"]);
    }

    [Fact]
    public void Long_source_over_ssh_is_refused()
        => Assert.Throws<ArgumentException>(() => Scripts.Add("big", new string('a', Scripts.SshMaxSource + 1), "", Array.Empty<RosScript>(), ssh: true));

    [Fact]
    public void Multiline_source_is_escaped_in_cli()
    {
        var op = Scripts.Add("t", ":log info \"a $x\"\n:delay 1s\t", "", Array.Empty<RosScript>(), ssh: true);
        Assert.Equal("/system script add name=t source=\":log info \\\"a \\$x\\\"\\n:delay 1s\\t\"", MikroTikPortPlan.ToCli(op));
    }

    [Fact]
    public void Run_and_set_source()
    {
        // In the background: a long script (backup, :delay) must not hit the command timeout.
        Assert.Equal("/execute script=\"/system script run *3\"", MikroTikPortPlan.ToCli(Scripts.Run("*3")));
        var op = Scripts.SetSource("*3", "a\r\nb");
        Assert.Equal("system/script/set", op.Command);
        Assert.Equal("a\nb", op.Args["source"]);
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("5m", 300L)]
    [InlineData("1h30m", 5400L)]
    [InlineData("1d", 86400L)]
    [InlineData("00:05:00", 300L)]
    [InlineData("1d00:00:00", 86400L)]
    [InlineData("1w2d 03:00:00", 788400L)]
    [InlineData("30s", 30L)]
    public void Durations(string s, long seconds) => Assert.Equal(seconds, Scripts.Seconds(s));

    [Theory]
    [InlineData("abc")]
    [InlineData("5x")]
    [InlineData("")]
    public void Bad_durations(string s) => Assert.Null(Scripts.Seconds(s));

    [Theory]
    [InlineData("0", "jednorazowo")]
    [InlineData("5m", "co 5 min")]
    [InlineData("1h30m", "co 1 h 30 min")]
    [InlineData("1d", "co 1 dzień")]
    [InlineData("2d", "co 2 dni")]
    [InlineData("1w", "co 1 tydzień")]
    [InlineData("weird", "weird")]
    public void Every(string interval, string text) => Assert.Equal(text, Scripts.Every(interval));

    [Fact]
    public void Add_schedule_for_script()
    {
        var op = Scripts.AddSchedule("nightly", "backup", "3:00", "1d", "", Array.Empty<RosSchedule>());
        Assert.Equal("system/scheduler/add", op.Command);
        Assert.Equal("backup", op.Args["on-event"]);
        Assert.Equal("03:00:00", op.Args["start-time"]);
        Assert.Equal("1d", op.Args["interval"]);
    }

    [Fact]
    public void Schedule_for_script_name_with_space_runs_it_explicitly()
        => Assert.Equal("/system script run \"stary skrypt\"", Scripts.EventFor("stary skrypt"));

    [Fact]
    public void Schedule_validation()
    {
        Assert.Throws<ArgumentException>(() => Scripts.AddSchedule("x", "backup", "25:00", "1d", "", Array.Empty<RosSchedule>()));
        Assert.Throws<ArgumentException>(() => Scripts.AddSchedule("x", "backup", "startup", "co dzień", "", Array.Empty<RosSchedule>()));
        Assert.Throws<ArgumentException>(() => Scripts.AddSchedule("x", "", "startup", "0", "", Array.Empty<RosSchedule>()));
        var existing = new[] { Scripts.ParseSchedule(R.D((".id", "*1"), ("name", "nightly"))) };
        Assert.Throws<ArgumentException>(() => Scripts.AddSchedule("nightly", "backup", "startup", "0", "", existing));
        Assert.Equal("startup", Scripts.AddSchedule("boot", "backup", "Startup", "0", "", existing).Args["start-time"]);
    }

    [Fact]
    public void Schedule_parse_and_start_text()
    {
        var s = Scripts.ParseSchedule(R.D((".id", "*1"), ("name", "boot"), ("on-event", "backup"), ("start-time", "startup"), ("interval", "0s"),
            ("run-count", "3"), ("disabled", "true"), ("next-run", "")));
        Assert.True(s.Disabled);
        Assert.Equal(3, s.RunCount);
        Assert.Equal("przy starcie routera", Scripts.StartText(s));
        Assert.Equal("jednorazowo", Scripts.Every(s.Interval));
    }

    [Fact]
    public void Schedules_using_a_script()
    {
        var list = new[]
        {
            Scripts.ParseSchedule(R.D((".id", "*1"), ("name", "a"), ("on-event", "backup"))),
            Scripts.ParseSchedule(R.D((".id", "*2"), ("name", "b"), ("on-event", "/system script run backup"))),
            Scripts.ParseSchedule(R.D((".id", "*3"), ("name", "c"), ("on-event", "backup2"))),
        };
        Assert.Equal(new[] { "a", "b" }, Scripts.UsedBy("backup", list).Select(x => x.Name));
    }

    [Fact]
    public void Preview_takes_first_lines()
        => Assert.Equal("a\nb\n…", Scripts.Preview("a\nb\nc\nd", 2));
}

public class CapsmanTests
{
    [Fact]
    public void Ap_parsed_for_both_variants()
    {
        var legacy = Capsman.ParseAp(R.D((".id", "*1"), ("identity", "ap-hol"), ("address", "10.0.0.5/50000"), ("board", "cAP ac"), ("version", "7.16"), ("state", "Run"), ("radios", "2")));
        Assert.Equal("cAP ac", legacy.Board);
        Assert.True(legacy.Up);
        var wifi = Capsman.ParseAp(R.D((".id", "*2"), ("identity", "ap-biuro"), ("address", "fe80::1%bridge"), ("board-name", "cAP ax"), ("version", "7.16"), ("state", "Ok")));
        Assert.Equal("cAP ax", wifi.Board);
        Assert.True(wifi.Up);
        Assert.False(Capsman.ParseAp(R.D(("state", "Join"))).Up);
    }

    [Fact]
    public void Client_signal_from_either_field()
    {
        var c = Capsman.ParseClient(R.D((".id", "*5"), ("mac-address", "AA:BB:CC:DD:EE:FF"), ("interface", "cap-wifi1"), ("ssid", "Biuro"), ("rx-signal", "-58"), ("tx-rate", "585Mbps"), ("uptime", "1h2m")));
        Assert.Equal(-58, c.Signal);
        Assert.Equal(-71, Capsman.ParseClient(R.D(("signal", "-71dBm"))).Signal);
        Assert.Null(Capsman.ParseClient(R.D(("ssid", "x"))).Signal);
    }

    [Theory]
    [InlineData(-50, "-50 dBm · bardzo dobry")]
    [InlineData(-65, "-65 dBm · dobry")]
    [InlineData(-75, "-75 dBm · słaby")]
    [InlineData(-88, "-88 dBm · bardzo słaby")]
    public void Signal_text(int dbm, string text) => Assert.Equal(text, Capsman.SignalText(dbm));

    [Fact]
    public void Radio_parsed()
    {
        var r = Capsman.ParseRadio(R.D((".id", "*7"), ("name", "cap-wifi1"), ("configuration.ssid", "Biuro"), ("channel.frequency", "5180"), ("running", "true"), ("disabled", "false")));
        Assert.Equal("Biuro", r.Ssid);
        Assert.Equal("5180", r.Channel);
        Assert.True(r.Running);
        var legacy = MikroTikPortDriver.ParseTerse("*8 X name=cap1 configuration=cfg-biuro current-channel=2412/20/gn").Single();
        var lr = Capsman.ParseRadio(legacy);
        Assert.True(lr.Disabled);
        Assert.Equal("cfg-biuro", lr.Ssid);
        Assert.Equal("2412/20/gn", lr.Channel);
    }

    [Fact]
    public void Actions_use_variant_menus()
    {
        var wifi = Capsman.Variants[0];
        var legacy = Capsman.Variants[^1];
        Assert.Equal("interface/wifi/capsman/remote-cap/provision", Capsman.Provision(wifi, "*1").Command);
        Assert.Equal("/caps-man remote-cap provision *1", MikroTikPortPlan.ToCli(Capsman.Provision(legacy, "*1")));
        Assert.Equal("caps-man/registration-table/remove", Capsman.Disconnect(legacy, "*4").Command);
        Assert.Equal("yes", Capsman.SetRadioDisabled(wifi, "*2", true).Args["disabled"]);
    }
}

public class ContainerTests
{
    [Fact]
    public void Container_status_from_field_or_flags()
    {
        var c = Containers.Parse(R.D((".id", "*1"), ("name", "pihole"), ("tag", "pihole/pihole:latest"), ("interface", "veth1"), ("root-dir", "usb1/pihole"),
            ("status", "running"), ("start-on-boot", "true")));
        Assert.True(c.Running);
        Assert.True(c.StartOnBoot);
        Assert.Equal("pihole/pihole:latest", c.Image);
        var s = Containers.Parse(MikroTikPortDriver.ParseTerse("*2 S name=x tag=alpine:latest interface=veth2 root-dir=disk1/x").Single());
        Assert.True(s.Stopped);
        Assert.Equal("running", Containers.Parse(MikroTikPortDriver.ParseTerse("*3 R tag=alpine:latest").Single()).Status);
        Assert.Equal("działa", Containers.StatusText("running"));
        Assert.Equal("zatrzymany", Containers.StatusText("stopped"));
    }

    [Fact]
    public void Start_stop_boot_remove()
    {
        Assert.Equal("/container start *1", MikroTikPortPlan.ToCli(Containers.Start("*1")));
        Assert.Equal("container/stop", Containers.Stop("*1").Command);
        Assert.Equal("no", Containers.SetStartOnBoot("*1", false).Args["start-on-boot"]);
        Assert.Equal("container/remove", Containers.Remove("*1").Command);
    }

    [Fact]
    public void Add_validates_image_dir_and_interface()
    {
        var veth = new[] { "veth1", "veth2" };
        var existing = new[] { Containers.Parse(R.D((".id", "*1"), ("root-dir", "usb1/pihole"), ("interface", "veth1"))) };
        Assert.Throws<ArgumentException>(() => Containers.Add("pihole/pihole latest", "veth2", "usb1/x", true, "", veth, existing));
        Assert.Throws<ArgumentException>(() => Containers.Add("alpine", "veth9", "usb1/x", true, "", veth, existing));
        Assert.Throws<ArgumentException>(() => Containers.Add("alpine", "veth2", "usb1/../x", true, "", veth, existing));
        Assert.Throws<ArgumentException>(() => Containers.Add("alpine", "veth2", "usb1/pihole", true, "", veth, existing));
        var op = Containers.Add("ghcr.io/home-assistant/home-assistant:stable", "veth2", "usb1/ha", true, "dom", veth, existing);
        Assert.Equal("container/add", op.Command);
        Assert.Equal("ghcr.io/home-assistant/home-assistant:stable", op.Args["remote-image"]);
        Assert.Equal("yes", op.Args["start-on-boot"]);
        Assert.Equal("yes", op.Args["logging"]);
        Assert.False(Containers.Add("alpine", "veth2", "usb1/a", false, "", veth, existing).Args.ContainsKey("start-on-boot"));
    }

    [Fact]
    public void Registry_warning_only_for_hub_images_without_registry()
    {
        Assert.NotNull(Containers.RegistryWarning("pihole/pihole:latest", ""));
        Assert.Null(Containers.RegistryWarning("pihole/pihole:latest", "https://registry-1.docker.io"));
        Assert.Null(Containers.RegistryWarning("ghcr.io/x/y:1", ""));
        Assert.Null(Containers.RegistryWarning("localhost:5000/y", ""));
    }
}

public class Review316Tests
{
    [Fact]
    public void Terse_keys_inside_quoted_values_are_not_keys()
    {
        var row = MikroTikPortDriver.ParseTerse("*1 name=fix-eth owner=admin source=\"/interface set [find name=ether1] disabled=yes\" run-count=2").Single();
        Assert.Equal("fix-eth", row["name"]);
        Assert.Equal("/interface set [find name=ether1] disabled=yes", row["source"]);
        Assert.Equal("2", row["run-count"]);
    }

    [Fact]
    public void Terse_first_occurrence_of_a_key_wins()
    {
        var row = MikroTikPortDriver.ParseTerse("*1 name=a source=:put 1 name=b").Single();
        Assert.Equal("a", row["name"]);
    }

    [Fact]
    public void Terse_escapes_in_quoted_values()
        => Assert.Equal("a \"b\"\nc $x?", MikroTikPortDriver.ParseTerse(@"*1 source=""a \""b\""\nc \$x\?""").Single()["source"]);

    [Fact]
    public void Settings_output_is_parsed()
    {
        var d = MikroTikPortDriver.ParseSettings("  registry-url: https://registry-1.docker.io\r\n        tmpdir: usb1/pull\r\n      ram-high: 0\r\n");
        Assert.Equal("https://registry-1.docker.io", d["registry-url"]);
        Assert.Equal("usb1/pull", d["tmpdir"]);
        Assert.Equal("0", d["ram-high"]);
    }

    [Fact]
    public void Ssh_limit_counts_the_escaped_command()
        => Assert.Throws<ArgumentException>(() => Scripts.Add("q", new string('"', Scripts.SshMaxSource / 2 + 10), "", Array.Empty<RosScript>(), ssh: true));

    [Fact]
    public void Control_characters_in_source_are_refused()
        => Assert.Throws<ArgumentException>(() => Scripts.Add("q", ":put 1\u001b[0m", "", Array.Empty<RosScript>(), ssh: false));

    [Fact]
    public void Question_mark_is_escaped_in_cli()
        => Assert.Contains(@"\?a=1", MikroTikPortPlan.ToCli(Scripts.Add("f", "/tool fetch url=\"http://x/y?a=1\"", "", Array.Empty<RosScript>(), ssh: true)));

    [Fact]
    public void Dynamic_radio_is_parsed()
        => Assert.True(Capsman.ParseRadio(new Dictionary<string, string> { ["name"] = "cap-wifi1", ["dynamic"] = "true" }).Dynamic);
}
