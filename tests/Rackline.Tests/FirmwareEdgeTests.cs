using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Rackline.Services.Firmware;

namespace Rackline.Tests;

/// <summary>Cases from the 3.14 review: real controllers and catalogs that differ from the happy path.</summary>
public class FirmwareEdgeMatchTests
{
    private static FwPackage Rom(string family, string version) =>
        new($"ROM ({family})", version, null, FwCriticality.Recommended, true, $"https://x/{family}_{version}.fwpkg", null, null, 0, "", Array.Empty<string>(),
            new[] { "00000000-0000-0000-0000-000000000205" }, family);

    [Fact]
    public void Rom_without_family_in_installed_version_is_not_matched_to_another_servers_rom()
    {
        var rows = FirmwareMatch.Match(new[] { new FwInstalled("1", "System ROM", "2.40 (01/23/2021)", true, "", new[] { "00000000-0000-0000-0000-000000000205" }) },
            new[] { Rom("U32", "2.60_01-01-2024") });
        Assert.Equal(FwStatus.NotInCatalog, rows[0].Status);
    }

    [Fact]
    public void Rom_package_for_several_families_matches_each_of_them()
    {
        var list = HpeRepo.Parse("""{"U46_1.50.fwpkg":{"date":"20240101","description":"ROM Flash Firmware Package - HPE ProLiant DL360/DL380 Gen11 (U54/U46) Servers","target":["00000000-0000-0000-0000-000000000205"],"version":"1.50_01-01-2024"}}""", "gen11");
        var rows = FirmwareMatch.Match(new[] { new FwInstalled("1", "System ROM", "U46 v1.40 (06/01/2023)", true, "", new[] { "00000000-0000-0000-0000-000000000205" }) }, list);
        Assert.Equal(FwStatus.Update, rows[0].Status);
    }

    [Fact]
    public void Versions_that_cannot_be_compared_are_not_called_current()
    {
        var p = new FwPackage("iDRAC", "7.00.00.181", null, FwCriticality.Recommended, false, "https://x/i.EXE", "a", null, 1, "", new[] { "25227" }, Array.Empty<string>(), "");
        var rows = FirmwareMatch.Match(new[] { new FwInstalled("Installed-25227-A00", "iDRAC", "A00", true, "25227", Array.Empty<string>()) }, new[] { p });
        Assert.Equal(FwStatus.Incomparable, rows[0].Status);
    }

    [Fact]
    public void Dell_catalog_skips_components_without_systems_applications_and_non_exe_files()
    {
        var extra = """
  <SoftwareComponent vendorVersion="9.9.9" path="F/1/Any_9.9.9.EXE" size="1" hash="0000000000000000000000000000000000000000000000000000000000000000">
    <ComponentType value="FRMW"/><SupportedDevices><Device componentID="159"/></SupportedDevices>
  </SoftwareComponent>
  <SoftwareComponent vendorVersion="8.8.8" path="F/1/OpenManage_8.8.8.EXE" size="1">
    <ComponentType value="APAC"/><SupportedDevices><Device componentID="777"/></SupportedDevices>
    <SupportedSystems><Brand><Model systemID="0716"><Display>R640</Display></Model></Brand></SupportedSystems>
  </SoftwareComponent>
  <SoftwareComponent vendorVersion="7.7.7" path="F/1/Firmware_7.7.7.BIN" size="1">
    <ComponentType value="FRMW"/><SupportedDevices><Device componentID="778"/></SupportedDevices>
    <SupportedSystems><Brand><Model systemID="0716"><Display>R640</Display></Model></Brand></SupportedSystems>
  </SoftwareComponent>
</Manifest>
""";
        var c = DellCatalog.Parse(DellCatalogTests.Gz(DellCatalogTests.Xml.Replace("</Manifest>", extra)), "0716", "PowerEdge R640");
        Assert.Equal(new[] { "2.29.3", "7.00.00.181", "22.5.7" }, c.Packages.Select(p => p.Version));
    }

    [Theory, InlineData(FwTaskState.Done, false, "U30 v2.40", "U30 v2.40", FwTaskState.Scheduled), InlineData(FwTaskState.Done, false, "U30 v2.40", "U30 v2.42", FwTaskState.Done),
     InlineData(FwTaskState.Done, true, "U30 v2.40", "U30 v2.40", FwTaskState.Done), InlineData(FwTaskState.Done, false, "", null, FwTaskState.Done),
     InlineData(FwTaskState.Failed, false, "1", "1", FwTaskState.Failed)]
    public void Completed_on_reset_with_unchanged_version_is_scheduled(FwTaskState state, bool applyNow, string before, string? after, FwTaskState expected)
        => Assert.Equal(expected, Rackline.ViewModels.ServerFirmwareViewModel.Outcome(state, applyNow, before, after));
}

public class FirmwareEdgeServiceTests : IDisposable
{
    private readonly Rackline.Tests.Fakes.FakeRedfish _f = new();
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rackline-fw-{Guid.NewGuid():N}.EXE");
    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    public FirmwareEdgeServiceTests() => File.WriteAllBytes(_file, Encoding.ASCII.GetBytes("MZ-dell-update-package"));
    public void Dispose() { _f.Dispose(); File.Delete(_file); }

    private FirmwareService Svc() => new(() => new Rackline.Services.Redfish(_f.BaseUrl, "root", "calvin"));

    [Fact]
    public async Task Multipart_headers_use_quoted_names_and_plain_boundary()
    {
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        await svc.StartAsync(c, _file, false, null, default);
        Assert.DoesNotContain("boundary=\"", Assert.Single(_f.RequestContentTypes));
        Assert.Equal(new[] { "UpdateParameters", "UpdateFile" }, Assert.Single(_f.Uploads).Parts.Select(p => p.Name));
    }

    [Fact]
    public async Task Poll_errors_while_controller_restarts_are_tolerated()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running"}""", "503", "401", "200|<html>starting</html>", """{"TaskState":"Completed"}""" });
        Assert.Equal(FwTaskState.Done, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default)).State);
    }

    [Fact]
    public void Scheduled_message_without_job_state_is_scheduled()
        => Assert.Equal(FwTaskState.Scheduled, FirmwareService.Parse(JsonDocument.Parse("""{"Message":"Task successfully scheduled."}""").RootElement).State);

    [Fact]
    public async Task Inventory_is_read_when_expand_is_not_supported()
    {
        _f.ExpandUnsupported = true;
        _f.DellInventory(("Installed-159-2.10.2", "BIOS", "2.10.2"));
        Assert.Equal("2.10.2", Assert.Single((await Svc().ReadAsync(default)).Items).Version);
    }

    [Fact]
    public async Task Uploaded_but_not_installed_packages_are_not_listed()
    {
        _f.DellInventory(("Installed-159-2.10.2", "BIOS", "2.10.2"), ("Available-159-2.29.3", "BIOS", "2.29.3"));
        Assert.Equal("2.10.2", Assert.Single((await Svc().ReadAsync(default)).Items).Version);
    }

    [Fact]
    public async Task Failed_simple_update_removes_the_uploaded_package()
    {
        _f.MultipartUri = null;
        _f.SimpleUpdateError = """{"error":{"message":"Job creation failed"}}""";
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        var ex = await Assert.ThrowsAsync<Rackline.Services.RestException>(() => svc.StartAsync(c, _file, false, null, default));
        Assert.Contains("Job creation failed", ex.Message);
        Assert.Equal("/redfish/v1/UpdateService/FirmwareInventory/Available-159-2.29.3", Assert.Single(_f.Deletes));
    }

    [Fact]
    public async Task Ilo4_without_update_service_shows_versions()
    {
        _f.Manufacturer = "HP"; _f.Model = "ProLiant DL380 Gen9"; _f.DellSystemId = null; _f.ManagerModel = "iLO 4"; _f.ManagerFirmware = "2.78";
        _f.Ilo4Inventory = """{"Current":{"SystemRomActive":[{"Location":"System Board","Name":"System ROM","VersionString":"P89 v2.76 (10/21/2019)"}],"SystemBMC":[{"Name":"iLO","VersionString":"2.78 Jan 10 2023"}]},"Type":"FwSwVersionInventory.1.2.0"}""";
        var c = await Svc().ReadAsync(default);
        Assert.Equal("hpe", c.Vendor);
        Assert.Equal(FwMethod.None, c.Method);
        Assert.Equal(new[] { ("System ROM", "P89 v2.76 (10/21/2019)"), ("iLO", "2.78 Jan 10 2023") }, c.Items.Select(i => (i.Name, i.Version)));
        Assert.All(c.Items, i => Assert.False(i.Updateable));
    }

    [Fact]
    public async Task Restart_without_graceful_option_is_refused()
    {
        _f.ResetTypes = new[] { "On", "ForceRestart" };
        await Assert.ThrowsAsync<Rackline.Services.RestException>(() => Svc().RestartServerAsync(default));
        Assert.Empty(_f.Resets);
    }

    [Fact]
    public async Task Task_id_in_body_wins_over_task_monitor_location()
    {
        _f.UploadLocation = "/redfish/v1/TaskService/TaskMonitors/abc";
        _f.UploadBody = """{"@odata.id":"/redfish/v1/TaskService/Tasks/JID_100","TaskState":"New"}""";
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        Assert.Equal(_f.TaskPath, await svc.StartAsync(c, _file, false, null, default));
    }

    [Fact]
    public async Task Task_monitor_answering_without_state_means_done()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running"}""", "200|{}" });
        Assert.Equal(FwTaskState.Done, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(2), default)).State);
    }
}

public class FirmwareEdgeStoreTests : IDisposable
{
    private readonly Rackline.Tests.Fakes.FakeHttpFiles _web = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"rackline-edge-{Guid.NewGuid():N}");
    private readonly HttpClient _http = new();
    private static readonly byte[] Exe = Encoding.ASCII.GetBytes("MZ" + new string('x', 5000));

    public void Dispose() { _web.Dispose(); _http.Dispose(); if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private FwPackage Pkg(string? sha, long size, string path = "/BIOS_1.EXE") =>
        new("BIOS", "2.0", null, FwCriticality.Recommended, true, _web.BaseUrl + path, sha, null, size, "", new[] { "159" }, Array.Empty<string>(), "");

    private static string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();

    private sealed class Counter : IProgress<long> { public readonly List<long> Seen = new(); public void Report(long v) => Seen.Add(v); }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new TaskCanceledException("timeout", new TimeoutException());
    }

    [Fact]
    public async Task Corrupt_catalog_is_a_warning()
    {
        _web.Files["/catalog/Catalog.xml.gz"] = Encoding.ASCII.GetBytes("<html>proxy error</html>");
        var store = new FirmwareCatalogStore(_dir, _http, _web.BaseUrl + "/catalog/Catalog.xml.gz");
        var r = await store.ForAsync(new FwController("dell", "Dell", "PowerEdge R640", "0716", "iDRAC", "1", FwMethod.Multipart, "/u", "/s", Array.Empty<FwInstalled>()), false, default);
        Assert.Null(r.Catalog);
        Assert.NotNull(r.Warning);
    }

    [Fact]
    public async Task Exe_without_checksum_in_catalog_is_not_installed()
    {
        _web.Files["/BIOS_1.EXE"] = Exe;
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareDownload.DownloadAsync(_http, Pkg(null, Exe.Length), _dir, null, default));
    }

    [Fact]
    public async Task Download_timeout_is_a_readable_error()
    {
        using var http = new HttpClient(new TimeoutHandler());
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => FirmwareDownload.DownloadAsync(http, Pkg(Sha(Exe), Exe.Length), _dir, null, default));
        Assert.Contains("czas", ex.Message);
    }

    [Fact]
    public async Task Each_download_gets_its_own_folder_and_old_ones_are_removed()
    {
        _web.Files["/BIOS_1.EXE"] = Exe;
        var old = Directory.CreateDirectory(Path.Combine(_dir, "old"));
        File.WriteAllText(Path.Combine(old.FullName, "x.EXE"), "x");
        Directory.SetLastWriteTime(old.FullName, DateTime.Now.AddDays(-2));
        var a = await FirmwareDownload.DownloadAsync(_http, Pkg(Sha(Exe), Exe.Length), _dir, null, default);
        var b = await FirmwareDownload.DownloadAsync(_http, Pkg(Sha(Exe), Exe.Length), _dir, null, default);
        Assert.NotEqual(a, b);
        Assert.True(File.Exists(a) && File.Exists(b));
        Assert.StartsWith(Path.GetFullPath(_dir), Path.GetFullPath(a));
        Assert.False(Directory.Exists(old.FullName));
    }

    [Fact]
    public async Task Download_progress_is_reported_about_every_megabyte()
    {
        var big = new byte[3 * 1024 * 1024 + 7];
        big[0] = (byte)'M'; big[1] = (byte)'Z';
        _web.Files["/BIOS_1.EXE"] = big;
        var c = new Counter();
        await FirmwareDownload.DownloadAsync(_http, Pkg(Sha(big), big.Length), _dir, c, default);
        Assert.InRange(c.Seen.Count, 2, 6);
        Assert.Equal(big.Length, c.Seen[^1]);
    }
}
