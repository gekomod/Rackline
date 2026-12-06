using System.IO;
using System.IO.Compression;
using System.Text;
using Rackline.Services.Firmware;

namespace Rackline.Tests;

public class DellCatalogTests
{
    // Trimmed copy of the real downloads.dell.com/catalog/Catalog.xml.gz structure (UTF-16, as Dell ships it).
    internal const string Xml = """
<?xml version="1.0" encoding="utf-16"?>
<Manifest baseLocation="downloads.dell.com" dateTime="2026-11-27T15:27:27+05:30" version="26.11.27" baseLocationAccessProtocols="HTTPS">
  <SoftwareComponent releaseDate="October 20, 2026" vendorVersion="2.29.3" dellVersion="2.29.3" path="FOLDER15148387M/1/BIOS_R3PGY_WN64_2.29.3.EXE" dateTime="2026-10-20T03:17:05-05:00" hashMD5="4f72389a86cfb2d91a735d86a01f3557" size="50905912" rebootRequired="true" hash="64cb9c3efb6ce65eee11d066f1c821b7907a03a9955fab739e58c3d0d16e2db7" hashAlgorithm="SHA256">
    <Name><Display lang="en"><![CDATA[Dell Server PowerEdge BIOS R740/R740xd/R640/R940/7920R Version 2.29.3]]></Display></Name>
    <ComponentType value="BIOS"><Display lang="en"><![CDATA[BIOS]]></Display></ComponentType>
    <Category value="BI"><Display lang="en"><![CDATA[BIOS]]></Display></Category>
    <SupportedDevices><Device componentID="159" embedded="1"><Display lang="en"><![CDATA[PowerEdge BIOS]]></Display></Device></SupportedDevices>
    <SupportedSystems><Brand key="3" prefix="PE"><Display lang="en"><![CDATA[PowerEdge]]></Display>
      <Model systemID="0716" systemIDType="BIOS"><Display lang="en"><![CDATA[R640]]></Display></Model>
      <Model systemID="0715" systemIDType="BIOS"><Display lang="en"><![CDATA[R740]]></Display></Model>
    </Brand></SupportedSystems>
    <ImportantInfo URL="https://www.dell.com/support/home/drivers/DriversDetails?driverId=R3PGY" />
    <Criticality value="2"><Display lang="en"><![CDATA[Urgent]]></Display></Criticality>
  </SoftwareComponent>
  <SoftwareComponent releaseDate="August 27, 2026" vendorVersion="7.00.00.185" dellVersion="A00" path="FOLDER14949970M/1/iDRAC_7.00.00.185_A00.EXE" hashMD5="124896c594464c3a6360e7e5961c4f07" size="228652424" rebootRequired="false" hash="c44bf35dce976fe5cd4118b7c1a6cf3581049a13ce0b2350cf21dc8fbba12285" hashAlgorithm="SHA256">
    <Name><Display lang="en"><![CDATA[iDRAC 7.00.00.185]]></Display></Name>
    <SupportedDevices><Device componentID="25227" embedded="1"><Display lang="en"><![CDATA[iDRAC with Lifecycle Controller]]></Display></Device></SupportedDevices>
    <SupportedSystems><Brand key="3" prefix="PE"><Model systemID="0A6B" systemIDType="BIOS"><Display lang="en"><![CDATA[R660]]></Display></Model></Brand></SupportedSystems>
    <Criticality value="1"><Display lang="en"><![CDATA[Recommended]]></Display></Criticality>
  </SoftwareComponent>
  <SoftwareComponent releaseDate="March 1, 2026" vendorVersion="7.00.00.181" dellVersion="A00" path="FOLDER1/1/iDRAC_7.00.00.181_A00.EXE" size="10" rebootRequired="false" hash="00" hashAlgorithm="SHA256">
    <Name><Display lang="en"><![CDATA[iDRAC 7.00.00.181 (14G)]]></Display></Name>
    <SupportedDevices><Device componentID="25227" embedded="1"/></SupportedDevices>
    <SupportedSystems><Brand key="3" prefix="PE"><Model systemID="0716" systemIDType="BIOS"><Display lang="en"><![CDATA[R640]]></Display></Model></Brand></SupportedSystems>
    <Criticality value="1"/>
  </SoftwareComponent>
  <SoftwareComponent releaseDate="September 22, 2023" vendorVersion="22.5.7" dellVersion="A00" path="FOLDER10646142M/1/Network_Firmware_1R0W0_WN64_22.5.7_A00.EXE" hashMD5="e978ece2ba27ec6891af0658b67deb82" size="36581360" rebootRequired="true">
    <Name><Display lang="en"><![CDATA[Intel NIC Family Version 22.5.0 Firmware for X710, XXV710, and XL710 adapters]]></Display></Name>
    <SupportedDevices>
      <Device componentID="102300" embedded="0"><PCIInfo deviceID="1581" vendorID="8086" subDeviceID="1F98" subVendorID="1028"/></Device>
      <Device componentID="102301" embedded="0"><PCIInfo deviceID="1572" vendorID="8086" subDeviceID="0006" subVendorID="8086"/></Device>
    </SupportedDevices>
    <SupportedSystems><Brand key="3" prefix="PE"><Model systemID="0716" systemIDType="BIOS"><Display lang="en"><![CDATA[R640]]></Display></Model></Brand></SupportedSystems>
    <Criticality value="3"><Display lang="en"><![CDATA[Optional]]></Display></Criticality>
  </SoftwareComponent>
</Manifest>
""";

    internal static MemoryStream Gz(string xml)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();
            gz.Write(bytes);
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public void Packages_for_one_system_by_system_id()
    {
        var c = DellCatalog.Parse(Gz(Xml), systemId: "0716", model: "PowerEdge R640");
        Assert.True(c.ModelCovered);
        Assert.Equal(new DateTime(2026, 11, 27), c.Published?.Date);
        Assert.Equal(new[] { "2.29.3", "7.00.00.181", "22.5.7" }, c.Packages.Select(p => p.Version));
        var bios = c.Packages[0];
        Assert.Equal("https://downloads.dell.com/FOLDER15148387M/1/BIOS_R3PGY_WN64_2.29.3.EXE", bios.Url);
        Assert.Equal("BIOS_R3PGY_WN64_2.29.3.EXE", bios.FileName);
        Assert.Equal(FwCriticality.Urgent, bios.Criticality);
        Assert.True(bios.RebootRequired);
        Assert.Equal(50905912, bios.Size);
        Assert.Equal("64cb9c3efb6ce65eee11d066f1c821b7907a03a9955fab739e58c3d0d16e2db7", bios.Sha256);
        Assert.Equal(new DateTime(2026, 10, 20), bios.Released);
        Assert.Equal(new[] { "159" }, bios.ComponentIds);
        Assert.StartsWith("https://www.dell.com/support", bios.InfoUrl);
        Assert.Equal(new[] { "102300", "102301" }, c.Packages[2].ComponentIds);
        Assert.Equal(FwCriticality.Optional, c.Packages[2].Criticality);
    }

    [Fact]
    public void Base_location_with_scheme_is_kept()
    {
        var xml = Xml.Replace("baseLocation=\"downloads.dell.com\"", "baseLocation=\"http://localhost:8080\"");
        Assert.StartsWith("http://localhost:8080/FOLDER15148387M/", DellCatalog.Parse(Gz(xml), "0716", null).Packages[0].Url);
    }

    [Fact]
    public void Model_name_is_used_when_system_id_is_unknown()
        => Assert.Equal(3, DellCatalog.Parse(Gz(Xml), systemId: null, model: "PowerEdge R640").Packages.Count);

    [Fact]
    public void Model_without_bios_in_catalog_is_not_covered()
    {
        // R730 (13G): Dell keeps only a couple of stale entries, no BIOS — the comparison would mislead.
        var c = DellCatalog.Parse(Gz(Xml), systemId: "0A6B", model: "PowerEdge R660");
        Assert.False(c.ModelCovered);
        Assert.False(DellCatalog.Parse(Gz(Xml), systemId: "0600", model: "PowerEdge R730").ModelCovered);
    }

    [Theory, InlineData(1814, "0716"), InlineData(1536, "0600"), InlineData(2667, "0A6B")]
    public void System_id_from_redfish_number_is_four_hex_digits(int id, string hex) => Assert.Equal(hex, DellCatalog.SystemIdHex(id));
}

public class HpeRepoTests
{
    internal const string Json = """
{
 "U30_2.42_01_23_2021.fwpkg": {"date": "20210221", "description": "ROM Flash Firmware Package - HPE ProLiant DL380 Gen10 (U30) Servers", "deviceclass": "aa148d2e-6e09-453e-bc6f-63baa5f5ccc4", "minimum_active_version": "null", "reboot_required": "yes", "server_power_off": "False", "target": ["00000000-0000-0000-0000-000000000205"], "version": "2.42_01-23-2021"},
 "U32_2.40_01_23_2021.fwpkg": {"date": "20210221", "description": "ROM Flash Firmware Package - HPE ProLiant DL360 Gen10 (U32) Servers", "deviceclass": "aa148d2e-6e09-453e-bc6f-63baa5f5ccc4", "minimum_active_version": "null", "reboot_required": "yes", "server_power_off": "False", "target": ["00000000-0000-0000-0000-000000000205"], "version": "2.40_01-23-2021"},
 "ilo5_242.fwpkg": {"date": "20210415", "description": "Online ROM Flash Firmware Package - HPE Integrated Lights-Out 5", "deviceclass": "x", "minimum_active_version": "null", "reboot_required": "no", "server_power_off": "False", "target": ["c0bcf2b9-1141-49af-aab8-c73791f0349c"], "version": "2.42"},
 "ilo5_300.fwpkg": {"date": "20240101", "description": "Online ROM Flash Firmware Package - HPE Integrated Lights-Out 5", "deviceclass": "x", "minimum_active_version": "null", "reboot_required": "no", "server_power_off": "False", "target": ["c0bcf2b9-1141-49af-aab8-c73791f0349c"], "version": "3.00"},
 "firmware-ilo5-2.42-1.1.x86_64.rpm": {"date": "20210415", "description": "Online ROM Flash Component for Linux - HPE Integrated Lights-Out 5", "deviceclass": "x", "minimum_active_version": "null", "reboot_required": "no", "server_power_off": "False", "target": ["c0bcf2b9-1141-49af-aab8-c73791f0349c"], "version": "2.42"}
}
""";

    [Fact]
    public void Only_fwpkg_packages_with_url_family_and_targets()
    {
        var list = HpeRepo.Parse(Json, "gen10");
        Assert.Equal(4, list.Count);
        var rom = list.Single(p => p.FileName == "U30_2.42_01_23_2021.fwpkg");
        Assert.Equal("https://downloads.linux.hpe.com/SDR/repo/fwpp-gen10/current/U30_2.42_01_23_2021.fwpkg", rom.Url);
        Assert.Equal("U30", rom.Family);
        Assert.True(rom.RebootRequired);
        Assert.Equal(new DateTime(2021, 2, 21), rom.Released);
        Assert.Equal(new[] { "00000000-0000-0000-0000-000000000205" }, rom.Targets);
        Assert.Null(rom.Sha256);
    }

    [Theory, InlineData("ProLiant DL380 Gen10", "gen10"), InlineData("ProLiant DL360 Gen10 Plus", "gen10"), InlineData("ProLiant DL380 Gen11", "gen11"),
     InlineData("ProLiant DL380 Gen12", "gen12"), InlineData("ProLiant DL380 Gen9", null), InlineData("PowerEdge R640", null)]
    public void Generation_from_model(string model, string? gen) => Assert.Equal(gen, HpeRepo.Generation(model));
}

public class FirmwareMatchTests
{
    private static FwInstalled Dell(string id, string name, string version) =>
        new(id, name, version, true, FirmwareMatch.DellComponentId(id, null), Array.Empty<string>());

    [Theory, InlineData("Installed-159-2.10.2", null, "159"), InlineData("Installed-25227-6.10.30.00", null, "25227"),
     InlineData("Installed-102300-22.0.9__NIC.Integrated.1-1-1", null, "102300"), InlineData("Current-0-1.0", "101548", "101548"),
     InlineData("Installed-0-1.0__Disk.Bay.0", "0", ""), InlineData("1", null, "")]
    public void Dell_component_id_from_inventory(string id, string? softwareId, string expected) => Assert.Equal(expected, FirmwareMatch.DellComponentId(id, softwareId));

    [Theory, InlineData("2.29.3", "2.10.2", 1), InlineData("22.5.7", "22.31.6", -1), InlineData("7.00.00.185", "7.00.00.185", 0),
     InlineData("2.42_01-23-2021", "U30 v2.40 (01/23/2021)", 1), InlineData("3.00", "2.78 Jan 10 2023", 1), InlineData("A00", "1.0", null)]
    public void Versions_compare_by_numbers(string a, string b, int? expected) => Assert.Equal(expected, FirmwareMatch.Compare(a, b));

    [Fact]
    public void Dell_items_get_newest_package_for_their_component()
    {
        var c = DellCatalog.Parse(DellCatalogTests.Gz(DellCatalogTests.Xml), "0716", "PowerEdge R640");
        var rows = FirmwareMatch.Match(new[]
        {
            Dell("Installed-159-2.10.2", "BIOS", "2.10.2"),
            Dell("Installed-25227-7.00.00.181", "Integrated Dell Remote Access Controller", "7.00.00.181"),
            Dell("Installed-102300-22.31.6__NIC.Integrated.1-1-1", "Intel(R) Ethernet 10G X710", "22.31.6"),
            Dell("Installed-0-1.0__Disk.Bay.0", "Disk 0", "1.0"),
        }, c.Packages);
        Assert.Equal(FwStatus.Update, rows[0].Status);
        Assert.Equal("2.29.3", rows[0].Package!.Version);
        Assert.Equal(FwStatus.Current, rows[1].Status);
        Assert.Equal(FwStatus.Current, rows[2].Status);   // installed is newer than the catalog — never offer a downgrade
        Assert.Equal(FwStatus.NotInCatalog, rows[3].Status);
        Assert.Null(rows[3].Package);
    }

    [Fact]
    public void Hpe_rom_matches_its_family_and_ilo_the_newest_package()
    {
        var packages = HpeRepo.Parse(HpeRepoTests.Json, "gen10");
        var rows = FirmwareMatch.Match(new[]
        {
            new FwInstalled("1", "System ROM", "U32 v2.30 (06/01/2020)", true, "", new[] { "00000000-0000-0000-0000-000000000205" }),
            new FwInstalled("2", "iLO 5", "2.72 Jun 30 2022", true, "", new[] { "c0bcf2b9-1141-49af-aab8-c73791f0349c" }),
            new FwInstalled("3", "Power Supply", "1.00", false, "", Array.Empty<string>()),
        }, packages);
        Assert.Equal("U32_2.40_01_23_2021.fwpkg", rows[0].Package!.FileName);
        Assert.Equal(FwStatus.Update, rows[0].Status);
        Assert.Equal("3.00", rows[1].Package!.Version);
        Assert.Equal(FwStatus.Update, rows[1].Status);
        Assert.Equal(FwStatus.NotInCatalog, rows[2].Status);
    }
}

public class FirmwareServiceTests : IDisposable
{
    private readonly Rackline.Tests.Fakes.FakeRedfish _f = new();
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rackline-fw-{Guid.NewGuid():N}.EXE");
    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    public FirmwareServiceTests() => File.WriteAllBytes(_file, Encoding.ASCII.GetBytes("MZ-dell-update-package"));
    public void Dispose() { _f.Dispose(); File.Delete(_file); }

    private FirmwareService Svc() => new(() => new Rackline.Services.Redfish(_f.BaseUrl, "root", "calvin"));

    [Fact]
    public async Task Reads_dell_controller_inventory_and_method()
    {
        _f.DellInventory(("Installed-159-2.10.2", "BIOS", "2.10.2"), ("Previous-159-2.9.0", "BIOS", "2.9.0"), ("Installed-25227-6.10.30.00", "Integrated Dell Remote Access Controller", "6.10.30.00"));
        var c = await Svc().ReadAsync(default);
        Assert.Equal("dell", c.Vendor);
        Assert.Equal("PowerEdge R640", c.Model);
        Assert.Equal("0716", c.SystemId);
        Assert.Equal(FwMethod.Multipart, c.Method);
        Assert.Equal("iDRAC", c.ControllerName);
        Assert.Equal(new[] { "159", "25227" }, c.Items.Select(i => i.ComponentId));
    }

    [Fact]
    public async Task Inventory_without_expand_reads_each_member()
    {
        _f.Expand = false;
        _f.DellInventory(("Installed-159-2.10.2", "BIOS", "2.10.2"));
        Assert.Equal("2.10.2", Assert.Single((await Svc().ReadAsync(default)).Items).Version);
    }

    [Fact]
    public async Task Hpe_targets_are_read_and_ilo5_upload_path_is_not_used()
    {
        _f.Manufacturer = "HPE"; _f.Model = "ProLiant DL380 Gen10"; _f.DellSystemId = null; _f.ManagerModel = "iLO 5";
        _f.MultipartUri = null; _f.PushUri = "/cgi-bin/uploadFile";
        _f.Inventory.Add("""{"@odata.id":"/redfish/v1/UpdateService/FirmwareInventory/1","Id":"1","Name":"System ROM","Version":"U30 v2.40 (01/23/2021)","Updateable":true,"Oem":{"Hpe":{"Targets":["00000000-0000-0000-0000-000000000205"]}}}""");
        var c = await Svc().ReadAsync(default);
        Assert.Equal("hpe", c.Vendor);
        Assert.Equal("iLO 5", c.ControllerName);
        Assert.Equal(FwMethod.None, c.Method);
        Assert.Equal(new[] { "00000000-0000-0000-0000-000000000205" }, c.Items[0].Targets);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Svc().StartAsync(c, _file, applyNow: false, null, default));
    }

    [Fact]
    public async Task Multipart_upload_sends_parameters_and_file_and_returns_task()
    {
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        var task = await svc.StartAsync(c, _file, applyNow: false, null, default);
        Assert.Equal(_f.TaskPath, task);
        var up = Assert.Single(_f.Uploads);
        Assert.Equal("/redfish/v1/UpdateService/MultipartUpload", up.Path);
        var p = up.Parts.Single(x => x.Name == "UpdateParameters");
        Assert.Contains("application/json", p.ContentType);
        Assert.Contains("\"@Redfish.OperationApplyTime\":\"OnReset\"", p.Text);
        var file = up.Parts.Single(x => x.Name == "UpdateFile");
        Assert.Equal(Path.GetFileName(_file), file.FileName);
        Assert.Equal("MZ-dell-update-package", file.Text);
        await svc.StartAsync(c, _file, applyNow: true, null, default);
        Assert.Contains("\"Immediate\"", _f.Uploads[1].Parts.Single(x => x.Name == "UpdateParameters").Text);
    }

    [Fact]
    public async Task Idrac8_push_uses_etag_then_simple_update()
    {
        _f.MultipartUri = null; _f.ManagerModel = "13G Monolithic"; _f.Model = "PowerEdge R730"; _f.DellSystemId = 1536;
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        Assert.Equal(FwMethod.DellPush, c.Method);
        var task = await svc.StartAsync(c, _file, applyNow: false, null, default);
        var up = Assert.Single(_f.Uploads);
        Assert.Equal(_f.ETag, up.Headers["If-Match"]);
        Assert.Equal("file", Assert.Single(up.Parts).Name);
        Assert.Contains("\"ImageURI\":\"/redfish/v1/UpdateService/FirmwareInventory/Available-159-2.29.3\"", Assert.Single(_f.SimpleUpdates));
        Assert.Equal(_f.TaskPath, task);
    }

    [Fact]
    public async Task Upload_rejected_by_controller_shows_its_message()
    {
        _f.UploadError = """{"error":{"@Message.ExtendedInfo":[{"Message":"Unable to verify Update Package signature."}]}}""";
        var svc = Svc();
        var c = await svc.ReadAsync(default);
        var ex = await Assert.ThrowsAsync<Rackline.Services.RestException>(() => svc.StartAsync(c, _file, false, null, default));
        Assert.Contains("Unable to verify Update Package signature.", ex.Message);
    }

    [Fact]
    public async Task Wait_reports_progress_until_completed()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running","PercentComplete":10}""", """{"TaskState":"Running","PercentComplete":50,"Messages":[{"Message":"Installing"}]}""", """{"TaskState":"Completed","PercentComplete":100,"Messages":[{"Message":"Job completed successfully."}]}""" });
        var seen = new List<int?>();
        var r = await FirmwareService.WaitAsync(Svc(), _f.TaskPath, s => seen.Add(s.Percent), NoDelay, TimeSpan.FromMinutes(60), default);
        Assert.Equal(FwTaskState.Done, r.State);
        Assert.Equal("Job completed successfully.", r.Message);
        Assert.Contains(50, seen);
    }

    [Fact]
    public async Task Dell_job_scheduled_for_reboot_ends_as_scheduled()
    {
        _f.TaskStates.Add("""{"JobState":"Scheduled","PercentComplete":0,"Message":"Task successfully scheduled."}""");
        var r = await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default);
        Assert.Equal(FwTaskState.Scheduled, r.State);
    }

    [Fact]
    public async Task Briefly_scheduled_job_that_runs_is_not_reported_as_scheduled()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running","Oem":{"Dell":{"JobState":"Scheduled"}}}""", """{"TaskState":"Running","Oem":{"Dell":{"JobState":"Running"}}}""", """{"TaskState":"Completed","Oem":{"Dell":{"JobState":"Completed"}}}""" });
        Assert.Equal(FwTaskState.Done, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default)).State);
    }

    [Fact]
    public async Task Failed_task_returns_controller_message()
    {
        _f.TaskStates.Add("""{"TaskState":"Exception","TaskStatus":"Critical","Messages":[{"Message":"Package signature invalid"}]}""");
        var r = await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default);
        Assert.Equal(FwTaskState.Failed, r.State);
        Assert.Equal("Package signature invalid", r.Message);
    }

    [Fact]
    public async Task Completed_with_critical_status_is_a_failure()
    {
        _f.TaskStates.Add("""{"TaskState":"Completed","TaskStatus":"Critical","Messages":[{"Message":"Update failed"}]}""");
        Assert.Equal(FwTaskState.Failed, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default)).State);
    }

    [Fact]
    public async Task Controller_restart_during_update_is_tolerated()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running","PercentComplete":90}""", "down", "down", """{"TaskState":"Completed"}""" });
        Assert.Equal(FwTaskState.Done, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default)).State);
    }

    [Fact]
    public async Task Task_gone_after_controller_restart_is_unknown()
    {
        _f.TaskStates.AddRange(new[] { """{"TaskState":"Running","PercentComplete":90}""", "down", "404" });
        Assert.Equal(FwTaskState.Unknown, (await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(60), default)).State);
    }

    [Fact]
    public async Task Task_running_past_the_limit_is_unknown()
    {
        _f.TaskStates.Add("""{"TaskState":"Running","PercentComplete":5}""");
        var r = await FirmwareService.WaitAsync(Svc(), _f.TaskPath, _ => { }, NoDelay, TimeSpan.FromMinutes(2), default);
        Assert.Equal(FwTaskState.Unknown, r.State);
        Assert.Contains("nadal", r.Message);
    }
}

public class FirmwareCatalogStoreTests : IDisposable
{
    private readonly Rackline.Tests.Fakes.FakeHttpFiles _web = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"rackline-cat-{Guid.NewGuid():N}");
    private readonly System.Net.Http.HttpClient _http = new();

    public FirmwareCatalogStoreTests()
    {
        _web.Files["/catalog/Catalog.xml.gz"] = DellCatalogTests.Gz(DellCatalogTests.Xml).ToArray();
        _web.Files["/hpe/gen10/fwrepo.json"] = Encoding.UTF8.GetBytes(HpeRepoTests.Json);
    }
    public void Dispose() { _web.Dispose(); _http.Dispose(); if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private FirmwareCatalogStore Store() => new(_dir, _http, _web.BaseUrl + "/catalog/Catalog.xml.gz", g => $"{_web.BaseUrl}/hpe/{g}/fwrepo.json", g => $"https://downloads.example/{g}/");

    private static FwController Ctl(string vendor, string model, string? systemId = null) =>
        new(vendor, vendor, model, systemId, "x", "1", FwMethod.Multipart, "/u", "/s", Array.Empty<FwInstalled>());

    [Fact]
    public async Task Dell_catalog_is_downloaded_once_and_cached()
    {
        var r = await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), refresh: false, default);
        Assert.Null(r.Warning);
        Assert.Equal(3, r.Catalog!.Packages.Count);
        await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), refresh: false, default);
        Assert.Equal(1, _web.Hits["/catalog/Catalog.xml.gz"]);
        await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), refresh: true, default);
        Assert.Equal(2, _web.Hits["/catalog/Catalog.xml.gz"]);
    }

    [Fact]
    public async Task Offline_uses_last_copy_with_warning()
    {
        await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), false, default);
        _web.Files.Clear();
        var r = await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), refresh: true, default);
        Assert.Equal(3, r.Catalog!.Packages.Count);
        Assert.Contains("ostatni", r.Warning);
    }

    [Fact]
    public async Task Offline_without_copy_is_a_warning_not_a_crash()
    {
        _web.Files.Clear();
        var r = await Store().ForAsync(Ctl("dell", "PowerEdge R640", "0716"), false, default);
        Assert.Null(r.Catalog);
        Assert.Contains("katalog", r.Warning, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Hpe_repository_by_generation_and_gen9_explained()
    {
        var r = await Store().ForAsync(Ctl("hpe", "ProLiant DL380 Gen10"), false, default);
        Assert.Equal(4, r.Catalog!.Packages.Count);
        Assert.StartsWith("https://downloads.example/gen10/", r.Catalog.Packages[0].Url);
        var g9 = await Store().ForAsync(Ctl("hpe", "ProLiant DL380 Gen9"), false, default);
        Assert.Null(g9.Catalog);
        Assert.Contains("Gen9", g9.Warning);
        Assert.Null((await Store().ForAsync(Ctl("other", "X11"), false, default)).Catalog);
    }
}

public class FirmwareDownloadTests : IDisposable
{
    private readonly Rackline.Tests.Fakes.FakeHttpFiles _web = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"rackline-dl-{Guid.NewGuid():N}");
    private readonly System.Net.Http.HttpClient _http = new();
    private static readonly byte[] Exe = Encoding.ASCII.GetBytes("MZ" + new string('x', 5000));

    public void Dispose() { _web.Dispose(); _http.Dispose(); if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private FwPackage Pkg(string? sha, string? md5, long size, string path = "/BIOS_1.EXE") =>
        new("BIOS", "2.0", null, FwCriticality.Recommended, true, _web.BaseUrl + path, sha, md5, size, "", new[] { "159" }, Array.Empty<string>(), "");

    private static string Sha(byte[] b) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public async Task Verified_package_is_saved_and_progress_reported()
    {
        _web.Files["/BIOS_1.EXE"] = Exe;
        long last = 0;
        var file = await FirmwareDownload.DownloadAsync(_http, Pkg(Sha(Exe), null, Exe.Length), _dir, new Progress<long>(n => last = n), default);
        Assert.Equal("BIOS_1.EXE", Path.GetFileName(file));
        Assert.Equal(Exe, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Wrong_checksum_deletes_file_and_throws()
    {
        _web.Files["/BIOS_1.EXE"] = Exe;
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareDownload.DownloadAsync(_http, Pkg(new string('0', 64), null, Exe.Length), _dir, null, default));
        Assert.Empty(Directory.Exists(_dir) ? Directory.GetFiles(_dir) : Array.Empty<string>());
    }

    [Fact]
    public async Task Wrong_size_or_md5_is_rejected()
    {
        _web.Files["/BIOS_1.EXE"] = Exe;
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareDownload.DownloadAsync(_http, Pkg(null, null, Exe.Length + 1), _dir, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareDownload.DownloadAsync(_http, Pkg(null, new string('a', 32), Exe.Length), _dir, null, default));
    }

    [Fact]
    public async Task Html_error_page_instead_of_package_is_rejected()
    {
        _web.Files["/x.fwpkg"] = Encoding.ASCII.GetBytes("<html>Access denied</html>");
        await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareDownload.DownloadAsync(_http, Pkg(null, null, 0, "/x.fwpkg"), _dir, null, default));
    }

    [Theory, InlineData("BIOS_R3PGY_WN64_2.29.3.EXE", true), InlineData("U30_2.42.fwpkg", true), InlineData("ilo5_242.bin", true), InlineData("bios.signed.flash", true),
     InlineData("raid.pldm", true), InlineData("notes.pdf", false), InlineData("setup.msi", false)]
    public void Own_file_extension_is_checked(string name, bool ok) => Assert.Equal(ok, FirmwareDownload.IsPackageFile(name));
}

public class FirmwareTextTests
{
    [Theory, InlineData(1, "1 komponent"), InlineData(3, "3 komponenty"), InlineData(5, "5 komponentów"), InlineData(12, "12 komponentów"), InlineData(22, "22 komponenty"), InlineData(0, "0 komponentów")]
    public void Polish_plural(int n, string expected) => Assert.Equal(expected, Rackline.ViewModels.ServerFirmwareViewModel.Plural(n, "komponent", "komponenty", "komponentów"));
}
