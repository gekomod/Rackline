using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;

namespace Rackline.Server.Tests;

/// <summary>3.21: a client's public status page answers without signing in, only for its own company and slug.</summary>
public sealed class StatusPageServerTests : IDisposable
{
    private const string Password = "haslo-12345";
    private readonly TestServer _s = new(cloud: true);

    public StatusPageServerTests() { _s.CreateClient(); StatusPageApi.Forget(); }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private async Task<Engine> Company(string name, string admin, string slug, bool enabled = true)
    {
        var t = _s.Host.Registry!.Create(name, admin);
        _s.Host.Registry.Update(t = t with { Verified = DateTime.UtcNow });
        var e = await _s.Host.Engines!.GetAsync(t.Id);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new User { Email = admin, Name = "Admin", Role = "Administrator", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Db.Clients.Add(new Client { Name = "Klient " + name, StatusPage = new StatusPage { Enabled = enabled, Slug = slug, Title = "Status " + name } });
            e.Store.Db.Devices.Add(new Device { Host = "www-" + name.Replace(' ', '-'), Ip = "198.51.100.7", Client = "Klient " + name, Access = "check", Status = StatusKind.Ok });
            e.Store.Save();
        });
        return e;
    }

    [Fact]
    public async Task Page_is_public_and_limited_to_its_company()
    {
        var a = await Company("A", "admin@a.pl", "aaaaaaaaaaaaaaaa");
        var b = await Company("B", "admin@b.pl", "bbbbbbbbbbbbbbbb");
        var anon = _s.CreateClient();

        var resp = await anon.GetAsync($"/status/{a.Id}/aaaaaaaaaaaaaaaa");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType!.MediaType);
        var html = await resp.Content.ReadAsStringAsync();
        Assert.Contains("Status A", html);
        Assert.Contains("www-A", html);
        Assert.DoesNotContain("198.51.100.7", html);
        Assert.DoesNotContain("www-B", html);
        Assert.Contains("default-src 'none'", resp.Headers.GetValues("Content-Security-Policy").Single());

        // Another company's slug under this company, unknown companies and slugs: 404.
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/status/{a.Id}/bbbbbbbbbbbbbbbb")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/status/NOSUCHCOMPANY/aaaaaaaaaaaaaaaa")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/status/{b.Id}/aaaaaaaaaaaaaaaa")).StatusCode);
    }

    [Fact]
    public async Task Disabled_page_is_not_found_and_the_app_gets_the_prefix()
    {
        var a = await Company("A", "admin@a.pl", "cccccccccccccccc", enabled: false);
        Assert.Equal(HttpStatusCode.NotFound, (await _s.CreateClient().GetAsync($"/status/{a.Id}/cccccccccccccccc")).StatusCode);

        var app = _s.CreateClient();
        var login = await (await app.PostAsJsonAsync("/api/login", new { email = "admin@a.pl", password = Password })).Content.ReadFromJsonAsync<JsonElement>();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        var prefix = (await app.GetFromJsonAsync<JsonElement>("/api/status-pages/prefix")).GetProperty("prefix").GetString();
        Assert.Equal($"/status/{a.Id}/", prefix);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _s.CreateClient().GetAsync("/api/status-pages/prefix")).StatusCode);
    }

    [Fact]
    public async Task One_address_is_rate_limited()
    {
        var a = await Company("A", "admin@a.pl", "dddddddddddddddd");
        var anon = _s.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 70; i++) codes.Add((await anon.GetAsync($"/status/{a.Id}/dddddddddddddddd")).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        Assert.True(codes.Count(c => c == HttpStatusCode.OK) <= 60);
    }
}
