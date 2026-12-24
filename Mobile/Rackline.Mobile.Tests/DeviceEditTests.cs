using System.Net;
using System.Text.Json;
using Rackline.Mobile.Client;

namespace Rackline.Mobile.Tests;

/// <summary>Editing a device over the records API (the same rows the desktop app syncs).</summary>
public class DeviceEditTests
{
    private const string Db = """
        {"version":900,"tables":{
          "clients":[{"key":"Beta","v":1,"data":{"Name":"Beta"}},{"key":"Acme","v":1,"data":{"Name":"Acme"}}],
          "devices":[{"key":"gw","v":777,"data":{"Host":"gw","Ip":"10.0.0.1","Type":"Router","Model":"RB5009","Client":"Acme","Location":"Szafa",
                      "Access":"rest","HostKey":"SHA256:abc","CertThumbprint":"FF","OwnCredential":{"Username":"admin","PasswordEnc":"x"},"SshPort":2222}}]}}
        """;

    private static (RacklineApi Api, FakeHandler Handler) Make()
    {
        var h = new FakeHandler();
        return (new RacklineApi(new HttpClient(h)) { BaseAddress = new Uri("https://cloud.rackline.pl"), Token = "t" }, h);
    }

    private static async Task<(DeviceRecord Record, RacklineApi Api, FakeHandler Handler)> Loaded()
    {
        var (api, h) = Make();
        h.Reply(HttpStatusCode.OK, Db);
        return (await api.DeviceAsync("gw"), api, h);
    }

    private static JsonElement SentChange(FakeHandler h) =>
        JsonDocument.Parse(h.Requests[^1].Body!).RootElement.GetProperty("changes")[0].Clone();

    [Fact]
    public async Task Loads_the_editable_fields_and_the_clients()
    {
        var (r, _, h) = await Loaded();
        Assert.Equal("https://cloud.rackline.pl/api/db", h.Requests[0].Request.RequestUri!.ToString());
        Assert.Equal(("10.0.0.1", "Acme", "Router", "RB5009", "Szafa"), (r.Fields.Ip, r.Fields.Client, r.Fields.Type, r.Fields.Model, r.Fields.Location));
        Assert.Equal(["Acme", "Beta"], r.Clients);
        Assert.False(r.IsServiceCheck);
    }

    [Fact]
    public async Task Unknown_device_is_an_error()
    {
        var (api, h) = Make();
        h.Reply(HttpStatusCode.OK, Db);
        await Assert.ThrowsAsync<ApiException>(() => api.DeviceAsync("nope"));
    }

    [Fact]
    public async Task Save_sends_the_whole_row_with_its_version()
    {
        var (r, api, h) = await Loaded();
        h.Reply(HttpStatusCode.OK, """{"version":901,"conflicts":[]}""");
        await api.SaveDeviceAsync(r, r.Fields with { Location = " Serwerownia " });

        Assert.Equal(HttpMethod.Put, h.Requests[^1].Request.Method);
        var c = SentChange(h);
        Assert.Equal("devices", c.GetProperty("table").GetString());
        Assert.Equal("gw", c.GetProperty("key").GetString());
        Assert.Equal(777, c.GetProperty("baseVersion").GetInt64());
        var d = JsonDocument.Parse(c.GetProperty("json").GetString()!).RootElement;
        Assert.Equal("Serwerownia", d.GetProperty("Location").GetString());
        Assert.Equal(2222, d.GetProperty("SshPort").GetInt32());                        // untouched fields stay
        Assert.Equal("x", d.GetProperty("OwnCredential").GetProperty("PasswordEnc").GetString());
        Assert.Equal("SHA256:abc", d.GetProperty("HostKey").GetString());               // same address: keys stay
    }

    [Fact]
    public async Task A_new_address_forgets_the_trusted_keys_as_the_desktop_app_does()
    {
        var (r, api, h) = await Loaded();
        h.Reply(HttpStatusCode.OK, """{"version":901,"conflicts":[]}""");
        await api.SaveDeviceAsync(r, r.Fields with { Ip = "10.0.0.9" });
        var d = JsonDocument.Parse(SentChange(h).GetProperty("json").GetString()!).RootElement;
        Assert.Equal("10.0.0.9", d.GetProperty("Ip").GetString());
        Assert.Equal(JsonValueKind.Null, d.GetProperty("HostKey").ValueKind);
        Assert.Equal(JsonValueKind.Null, d.GetProperty("CertThumbprint").ValueKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("10.0.0 .1")]
    public async Task A_bad_address_is_not_sent(string ip)
    {
        var (r, api, h) = await Loaded();
        await Assert.ThrowsAsync<ApiException>(() => api.SaveDeviceAsync(r, r.Fields with { Ip = ip }));
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task A_conflict_is_reported()
    {
        var (r, api, h) = await Loaded();
        h.Reply(HttpStatusCode.OK, """{"version":901,"conflicts":[{"table":"devices","key":"gw"}]}""");
        var ex = await Assert.ThrowsAsync<ApiException>(() => api.SaveDeviceAsync(r, r.Fields with { Model = "x" }));
        Assert.Equal(409, ex.Status);
    }

    [Theory]
    [InlineData("Administrator", "Acme", "Acme,Beta")]
    [InlineData("Technik L1", "Wszyscy klienci", "Acme,Beta")]
    [InlineData("Technik L1", "acme", "Acme")]
    public void A_limited_user_can_choose_only_own_clients(string role, string scope, string expected) =>
        Assert.Equal(expected, string.Join(",", DeviceRecord.Allowed(["Acme", "Beta"], new UserInfo("a@b.pl", "A", role, scope, "A"))));
}
