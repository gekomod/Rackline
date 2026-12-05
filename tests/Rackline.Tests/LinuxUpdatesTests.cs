using System.Text.RegularExpressions;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>Scripted shell: first rule whose regex matches the command answers; every call is recorded.</summary>
internal sealed class FakeRunner : IShellRunner
{
    private readonly List<(Regex When, int Exit, string Output)> _rules = new();
    public List<(string Command, string? Stdin)> Calls { get; } = new();
    private readonly List<(Regex When, Queue<string> Outputs)> _seq = new();
    public FakeRunner On(string regex, string output, int exit = 0) { _rules.Add((new Regex(regex), exit, output)); return this; }
    /// <summary>Successive outputs for repeated calls (the last one repeats).</summary>
    public FakeRunner OnSeq(string regex, params string[] outputs) { _seq.Add((new Regex(regex), new Queue<string>(outputs))); return this; }
    public (int Exit, string Output) Run(string command, string? stdin, int timeoutSeconds)
    {
        Calls.Add((command, stdin));
        foreach (var q in _seq) if (q.When.IsMatch(command)) return (0, q.Outputs.Count > 1 ? q.Outputs.Dequeue() : q.Outputs.Peek());
        foreach (var r in _rules) if (r.When.IsMatch(command)) return (r.Exit, r.Output);
        return (127, "command not found");
    }
}

public class LinuxUpdatesParseTests
{
    private const string AptList = """
        Listing...
        openssl/jammy-updates,jammy-security 3.0.2-0ubuntu1.15 amd64 [upgradable from: 3.0.2-0ubuntu1.14]
        libssl3/jammy-updates 3.0.2-0ubuntu1.15 amd64 [upgradable from: 3.0.2-0ubuntu1.14]
        tzdata/bookworm-updates 2024a-0+deb12u1 all [upgradable from: 2023c-8]
        """;

    [Fact]
    public void Apt_list_is_parsed_with_security_flag()
    {
        var p = LinuxUpdates.ParseApt(AptList);
        Assert.Equal(3, p.Count);
        Assert.Equal(new PackageUpdate("openssl", "3.0.2-0ubuntu1.14", "3.0.2-0ubuntu1.15", true), p[0]);
        Assert.False(p[1].Security);
        Assert.Equal("2023c-8", p[2].Current);
    }

    private const string DnfCheck = """
        Last metadata expiration check: 0:10:12 ago on Mon 01 Jan 2024 10:00:00 AM CET.

        kernel.x86_64                     5.14.0-362.13.1.el9_3     baseos
        openssl-libs.x86_64               1:3.0.7-25.el9_3          baseos
        a-very-long-package-name-that-wraps.noarch
                                          2.0-1.el9                 appstream
        Obsoleting Packages
        grub2-tools.x86_64                1:2.06-70.el9_3.1         baseos
            grub2-tools.x86_64            1:2.06-61.el9             @baseos
        """;

    private const string RpmQa = """
        kernel.x86_64 (none):5.14.0-362.8.1.el9_3
        openssl-libs.x86_64 1:3.0.7-24.el9
        a-very-long-package-name-that-wraps.noarch (none):1.0-1.el9
        """;

    private const string Security = """
        RHSA-2024:0001 Important/Sec.  openssl-libs-1:3.0.7-25.el9_3.x86_64
        """;

    [Fact]
    public void Dnf_check_update_is_parsed_with_installed_versions_and_security()
    {
        var p = LinuxUpdates.ParseDnf(DnfCheck, RpmQa, Security);
        Assert.Equal(new[] { "kernel.x86_64", "openssl-libs.x86_64", "a-very-long-package-name-that-wraps.noarch" }, p.Select(x => x.Name));
        Assert.Equal(new PackageUpdate("openssl-libs.x86_64", "1:3.0.7-24.el9", "1:3.0.7-25.el9_3", true), p[1]);
        Assert.Equal("5.14.0-362.8.1.el9_3", p[0].Current);
        Assert.False(p[0].Security);
        Assert.Equal("2.0-1.el9", p[2].Available);
    }

    [Theory, InlineData("/usr/bin/apt-get\n", PackageManager.Apt), InlineData("/usr/bin/dnf\n/usr/bin/yum\n", PackageManager.Dnf), InlineData("/usr/bin/yum\n", PackageManager.Yum)]
    public void Package_manager_detected(string commandV, PackageManager expected) => Assert.Equal(expected, LinuxUpdates.Detect(commandV));

    [Fact] public void No_package_manager_is_null() => Assert.Null(LinuxUpdates.Detect("/usr/bin/zypper\n"));

    [Fact] public void Root_runs_without_sudo_in_c_locale_without_stdin()
        => Assert.Equal("export LC_ALL=C LANG=C; { apt-get update; } </dev/null", LinuxUpdates.Elevate("apt-get update", root: true));

    [Fact]
    public void Non_root_uses_sudo_reading_password_from_stdin_and_command_gets_no_stdin()
        => Assert.Equal("LC_ALL=C sudo -S -p '' sh -c 'export LC_ALL=C LANG=C; { echo '\\''x'\\''; } </dev/null'", LinuxUpdates.Elevate("echo 'x'", root: false));

    [Fact]
    public void Apt_waits_for_dpkg_lock()
    {
        Assert.Contains("DPkg::Lock::Timeout=300", LinuxUpdates.UpgradeCommand(PackageManager.Apt, null));
        Assert.Contains("DPkg::Lock::Timeout=300", LinuxUpdates.UpgradeCommand(PackageManager.Apt, new[] { "vim" }));
    }

    [Fact]
    public void Apt_upgrade_all_is_non_interactive_and_never_removes()
    {
        var c = LinuxUpdates.UpgradeCommand(PackageManager.Apt, null);
        Assert.Contains("DEBIAN_FRONTEND=noninteractive", c);
        Assert.Contains("--force-confold", c);
        Assert.Contains("upgrade --with-new-pkgs", c);
        Assert.DoesNotContain("dist-upgrade", c);
    }

    [Fact] public void Apt_selected_packages_only_upgrade() => Assert.EndsWith("install --only-upgrade openssl libssl3", LinuxUpdates.UpgradeCommand(PackageManager.Apt, new[] { "openssl", "libssl3" }));

    [Fact] public void Dnf_selected_packages() => Assert.Equal("dnf -y upgrade kernel.x86_64", LinuxUpdates.UpgradeCommand(PackageManager.Dnf, new[] { "kernel.x86_64" }));

    [Theory, InlineData("openssl; rm -rf /"), InlineData("$(id)"), InlineData("-o=evil"), InlineData("")]
    public void Unsafe_package_names_are_rejected(string name) => Assert.Throws<ArgumentException>(() => LinuxUpdates.UpgradeCommand(PackageManager.Apt, new[] { name }));

    [Theory, InlineData("Sorry, try again.\nsudo: 3 incorrect password attempts"), InlineData("jan is not in the sudoers file.  This incident will be reported."), InlineData("sudo: a password is required")]
    public void Sudo_errors_are_recognised(string output) => Assert.NotNull(LinuxUpdates.SudoError(output));

    [Fact] public void Normal_output_is_not_a_sudo_error() => Assert.Null(LinuxUpdates.SudoError("Reading package lists... Done"));

    [Theory, InlineData("Ubuntu 22.04.4 LTS · Linux 5.15.0", "ssh", true), InlineData("Debian GNU/Linux 12 · Linux 6.1", "snmp", true),
     InlineData("Microsoft Windows Server 2022", "ssh", false), InlineData("Rocky Linux 9.3 · Linux 5.14", "ssh", true), InlineData("DSM 7.2 Synology", "snmp", false),
     InlineData("RouterOS 7.16", "rest", false)]
    public void Supported_devices(string descr, string access, bool expected)
        => Assert.Equal(expected, LinuxUpdates.Supported(new Device { SysDescr = descr, Access = access, Type = DeviceType.Server }));

    [Theory, InlineData("hv", false), InlineData("check", false), InlineData("ssh", true)]
    public void Proxmox_over_api_is_not_supported(string access, bool expected)
        => Assert.Equal(expected, LinuxUpdates.Supported(new Device { Model = "Proxmox VE", SysDescr = "Linux 6.8", Access = access, Type = DeviceType.Server }));

    [Fact] public void Demo_device_not_supported() => Assert.False(LinuxUpdates.Supported(new Device { SysDescr = "Ubuntu 22.04", Access = "ssh", IsDemo = true }));
}

public class LinuxUpdatesFlowTests
{
    private static string Probe(string uid, string pm) => $"__RL__uid\n{uid}\n__RL__pm\n{pm}\n__RL__os\nUbuntu 22.04.4 LTS\n";

    [Fact]
    public void Apt_check_as_user_refreshes_with_sudo_and_reads_list()
    {
        var r = new FakeRunner()
            .On("__RL__uid", Probe("1000", "/usr/bin/apt-get"))
            .On("apt-get update", "")
            .On("apt list --upgradable", "Listing...\nopenssl/jammy-security 3.0.2-15 amd64 [upgradable from: 3.0.2-14]\n")
            .On("reboot-required", "yes\n");
        var info = LinuxUpdates.Check(r, "tajne");
        Assert.Equal(PackageManager.Apt, info.Manager);
        Assert.Equal("Ubuntu 22.04.4 LTS", info.Os);
        Assert.Single(info.Packages);
        Assert.True(info.RebootRequired);
        var refresh = r.Calls.Single(c => c.Command.Contains("apt-get update"));
        Assert.StartsWith("LC_ALL=C sudo -S", refresh.Command);
        Assert.Equal("tajne\n", refresh.Stdin);
        Assert.Null(r.Calls.Single(c => c.Command.Contains("apt list")).Stdin); // the password goes only to sudo
    }

    [Fact]
    public void Every_check_command_runs_in_c_locale()
    {
        var r = new FakeRunner()
            .On("__RL__uid", Probe("1000", "/usr/bin/apt-get")).On("apt-get update", "")
            .On("apt list", "Listing...\n").On("reboot-required", "no\n");
        LinuxUpdates.Check(r, "tajne");
        Assert.All(r.Calls, c => Assert.Contains("LC_ALL=C", c.Command));
        Assert.Contains("DPkg::Lock::Timeout=300", r.Calls.Single(c => c.Command.Contains("apt-get update")).Command);
    }

    [Fact]
    public void Password_with_newline_is_rejected()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("1000", "/usr/bin/apt-get")).On("apt-get update", "");
        Assert.Contains("hasło", Assert.Throws<InvalidOperationException>(() => LinuxUpdates.Check(r, "ab\ncd")).Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(r.Calls, c => c.Stdin != null);
    }

    [Fact]
    public void Root_check_sends_no_password()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("0", "/usr/bin/apt-get")).On("apt-get update", "").On("apt list", "Listing...\n").On("reboot-required", "no\n");
        var info = LinuxUpdates.Check(r, "tajne");
        Assert.All(r.Calls, c => Assert.Null(c.Stdin));
        Assert.False(info.RebootRequired);
    }

    [Fact]
    public void Wrong_sudo_password_is_a_clear_error()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("1000", "/usr/bin/apt-get")).On("apt-get update", "Sorry, try again.\nsudo: 3 incorrect password attempts", 1);
        var ex = Assert.Throws<InvalidOperationException>(() => LinuxUpdates.Check(r, "zle"));
        Assert.Contains("sudo", ex.Message);
    }

    [Fact]
    public void Failed_refresh_still_lists_from_cache_with_warning()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("0", "/usr/bin/apt-get"))
            .On("apt-get update", "E: Could not get lock /var/lib/apt/lists/lock", 100)
            .On("apt list", "Listing...\nvim/jammy-updates 2:8.2-2 amd64 [upgradable from: 2:8.2-1]\n").On("reboot-required", "no\n");
        var info = LinuxUpdates.Check(r, null);
        Assert.Single(info.Packages);
        Assert.Contains("Could not get lock", info.Warning);
    }

    [Fact]
    public void No_package_manager_is_a_clear_error()
        => Assert.Contains("apt", Assert.Throws<InvalidOperationException>(() => LinuxUpdates.Check(new FakeRunner().On("__RL__uid", Probe("0", "")), null)).Message);

    [Fact]
    public void Dnf_check_update_exit_100_means_updates()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("0", "/usr/bin/dnf"))
            .On("check-update", "kernel.x86_64   5.14.0-363.el9   baseos\n", 100)
            .On("rpm -qa", "kernel.x86_64 (none):5.14.0-362.el9\n")
            .On("updateinfo", "")
            .On("needs-restarting", "1\n");
        var info = LinuxUpdates.Check(r, null);
        Assert.Equal(PackageManager.Dnf, info.Manager);
        Assert.Equal("5.14.0-362.el9", info.Packages.Single().Current);
        Assert.True(info.RebootRequired);
    }

    [Fact]
    public void Dnf_check_update_exit_1_is_an_error()
    {
        var r = new FakeRunner().On("__RL__uid", Probe("0", "/usr/bin/dnf")).On("check-update", "Error: Failed to download metadata for repo 'baseos'", 1);
        Assert.Contains("Failed to download metadata", Assert.Throws<InvalidOperationException>(() => LinuxUpdates.Check(r, null)).Message);
    }

    private static readonly Action<TimeSpan> NoSleep = _ => { };
    private static string Poll(string rc, string log) => rc + "__RL__log\n" + log;

    [Fact]
    public void Upgrade_runs_detached_on_the_server_and_is_polled_until_done()
    {
        var log = string.Join("\n", Enumerable.Range(1, 100).Select(i => $"line {i}"));
        var r = new FakeRunner().On("upgrade --with-new-pkgs", "started\n")
            .OnSeq("cat /var/log/rackline-upgrade.rc", Poll("", "line 1\n"), Poll("0\n", log))
            .On("reboot-required", "yes\n");
        var res = LinuxUpdates.Upgrade(r, "tajne", PackageManager.Apt, root: false, packages: null, NoSleep);
        var start = r.Calls[0];
        Assert.Equal("tajne\n", start.Stdin);
        Assert.Contains("trap '' HUP", start.Command.Replace("'\\''", "'"));   // survives the SSH session closing
        Assert.Contains("/var/log/rackline-upgrade.log", start.Command);
        Assert.Contains("&", start.Command);
        Assert.Equal(2, r.Calls.Count(c => c.Command.Contains("cat /var/log/rackline-upgrade.rc")));
        Assert.True(res.Ok);
        Assert.Contains("line 100", res.Log);
        Assert.DoesNotContain("line 1\n", res.Log);
        Assert.True(res.RebootRequired);
    }

    [Fact]
    public void Upgrade_still_running_after_max_wait_is_reported()
    {
        var r = new FakeRunner().On("upgrade --with", "started\n").On("cat /var/log/rackline-upgrade.rc", Poll("", "Unpacking linux-image ...\n")).On("reboot-required", "no\n");
        var res = LinuxUpdates.Upgrade(r, null, PackageManager.Apt, root: true, packages: null, NoSleep, TimeSpan.FromSeconds(20));
        Assert.False(res.Ok);
        Assert.Contains("nadal trwa", res.Log);
        Assert.Contains("Unpacking", res.Log);
    }

    [Fact]
    public void Upgrade_start_refused_by_sudo()
    {
        var r = new FakeRunner().On("upgrade --with", "Sorry, try again.\nsudo: 3 incorrect password attempts", 1);
        var res = LinuxUpdates.Upgrade(r, "zle", PackageManager.Apt, root: false, packages: null, NoSleep);
        Assert.False(res.Ok);
        Assert.Contains("sudo", res.Log);
        Assert.DoesNotContain(r.Calls, c => c.Command.Contains("cat /var/log/rackline-upgrade.rc"));
    }

    [Fact]
    public void Reboot_is_scheduled_in_a_minute_through_sudo()
    {
        var r = new FakeRunner().On("shutdown", "Shutdown scheduled for Sat 2026-12-05 23:30:00 CET");
        Assert.Null(LinuxUpdates.Reboot(r, "tajne", root: false));
        Assert.StartsWith("LC_ALL=C sudo -S", r.Calls[0].Command);
        Assert.Contains("shutdown -r +1", r.Calls[0].Command);
    }

    [Fact]
    public void Reboot_refused_by_sudo_returns_message()
        => Assert.Contains("sudo", LinuxUpdates.Reboot(new FakeRunner().On("shutdown", "Sorry, try again.", 1), "zle", root: false));

    [Theory, InlineData(0, 0, "System jest aktualny"), InlineData(1, 0, "1 pakiet do aktualizacji"), InlineData(3, 1, "3 pakiety do aktualizacji · 1 z poprawkami bezpieczeństwa"),
     InlineData(12, 0, "12 pakietów do aktualizacji"), InlineData(22, 22, "22 pakiety do aktualizacji · 22 z poprawkami bezpieczeństwa")]
    public void Headline_with_polish_plural(int count, int security, string expected)
    {
        var pk = Enumerable.Range(0, count).Select(i => new PackageUpdate($"p{i}", "1", "2", i < security)).ToList();
        Assert.Equal(expected, LinuxUpdates.Headline(new LinuxUpdateInfo { Packages = pk }));
    }

    [Fact]
    public void Upgrade_failure_is_not_ok()
    {
        var r = new FakeRunner().On("upgrade --with", "started\n").On("cat /var/log/rackline-upgrade.rc", Poll("100\n", "E: Could not get lock /var/lib/dpkg/lock-frontend\n")).On("reboot-required", "no\n");
        var res = LinuxUpdates.Upgrade(r, null, PackageManager.Apt, root: true, packages: null, NoSleep);
        Assert.False(res.Ok);
        Assert.Equal(100, res.Exit);
        Assert.Contains("Could not get lock", res.Log);
    }
}
