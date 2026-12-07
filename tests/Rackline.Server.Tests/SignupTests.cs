using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rackline.Server.Cloud;

namespace Rackline.Server.Tests;

/// <summary>3.19 cloud: self sign-up confirmed by an e-mailed code, limits against abuse, deleting the company account.</summary>
public sealed class SignupTests : IDisposable
{
    private const string Password = "dlugie-haslo-1";
    private readonly TestServer _s = new(cloud: true);
    private readonly HttpClient _c;

    public SignupTests() => _c = _s.CreateClient();

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private CloudSignups Signups => _s.Services.GetRequiredService<CloudSignups>();
    private CloudRegistry Registry => _s.Host.Registry!;

    private Task<HttpResponseMessage> Signup(string email, string password = Password) =>
        _c.PostAsJsonAsync("/api/cloud/signup", new { company = "Firma A", name = "Jan Kowalski", email, password, language = "pl" });

    private Task<HttpResponseMessage> Verify(string email, string code, string password = Password) => _c.PostAsJsonAsync("/api/cloud/verify", new { email, code, password });

    private async Task<HttpClient> SignedUp(string email)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await Signup(email)).StatusCode);
        var r = await Verify(email, _s.Mail.LastCode(email));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());
        return c;
    }

    private static string WrongCode(string code) => ((int.Parse(code) + 1) % 1_000_000).ToString("D6");

    [Fact]
    public async Task Signup_then_verify_gives_a_working_company()
    {
        var admin = await SignedUp("jan@firma-a.pl");

        var me = await admin.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.Equal("Administrator", me.GetProperty("role").GetString());
        Assert.Equal("Jan Kowalski", me.GetProperty("name").GetString());
        Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/license")).GetProperty("trial").GetBoolean());
        var t = Registry.Find(Registry.TenantOfEmail("jan@firma-a.pl")!)!;
        Assert.Equal("Firma A", t.Company);
        Assert.NotNull(t.Verified);
        Assert.Equal(HttpStatusCode.OK, (await _c.PostAsJsonAsync("/api/login", new { email = "jan@firma-a.pl", password = Password })).StatusCode);
    }

    [Fact]
    public async Task Signup_on_a_taken_email_looks_the_same()
    {
        await SignedUp("jan@firma-a.pl");
        var before = Registry.All().Count;

        var r = await Signup("JAN@firma-a.pl", "inne-haslo-123");

        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        Assert.Equal("registered", _s.Mail.Sent.Last().Kind);
        Assert.Equal(before, Registry.All().Count);
    }

    [Fact]
    public async Task Code_works_only_with_the_password_of_its_signup()
    {
        // Someone signs up first on another person's e-mail; the owner of the inbox signs up later.
        await Signup("jan@firma-a.pl", "haslo-napastnika");
        var attackerCode = _s.Mail.LastCode("jan@firma-a.pl");
        Signups.Now = () => DateTime.UtcNow.AddMinutes(2);
        Assert.Equal(HttpStatusCode.Accepted, (await Signup("jan@firma-a.pl")).StatusCode);
        var code = _s.Mail.LastCode("jan@firma-a.pl");

        Assert.Equal(HttpStatusCode.BadRequest, (await Verify("jan@firma-a.pl", code, "haslo-napastnika")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _c.PostAsJsonAsync("/api/cloud/verify", new { email = "jan@firma-a.pl", code })).StatusCode);
        if (attackerCode != code) Assert.Equal(HttpStatusCode.BadRequest, (await Verify("jan@firma-a.pl", attackerCode)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Verify("jan@firma-a.pl", code)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _c.PostAsJsonAsync("/api/login", new { email = "jan@firma-a.pl", password = "haslo-napastnika" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _c.PostAsJsonAsync("/api/login", new { email = "jan@firma-a.pl", password = Password })).StatusCode);
        Assert.Single(Registry.All());
    }

    [Fact]
    public async Task A_signup_gets_at_most_five_codes()
    {
        await Signup("jan@firma-a.pl");
        for (var i = 1; i <= 4; i++)
        {
            Signups.Now = () => DateTime.UtcNow.AddMinutes(2 * i);
            Assert.Equal(HttpStatusCode.Accepted, (await _c.PostAsJsonAsync("/api/cloud/resend", new { email = "jan@firma-a.pl" })).StatusCode);
        }
        Assert.Equal(5, _s.Mail.Sent.Count(m => m.Kind == "code"));
        Signups.Now = () => DateTime.UtcNow.AddMinutes(20);
        Assert.Equal((HttpStatusCode)429, (await _c.PostAsJsonAsync("/api/cloud/resend", new { email = "jan@firma-a.pl" })).StatusCode);
        Assert.Equal(5, _s.Mail.Sent.Count(m => m.Kind == "code"));
    }

    [Fact]
    public async Task Wrong_code_five_times_kills_the_code()
    {
        await Signup("jan@firma-a.pl");
        var code = _s.Mail.LastCode("jan@firma-a.pl");
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Verify("jan@firma-a.pl", WrongCode(code))).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await Verify("jan@firma-a.pl", code)).StatusCode);
    }

    [Fact]
    public async Task Expired_code_is_refused()
    {
        await Signup("jan@firma-a.pl");
        Signups.Now = () => DateTime.UtcNow.AddMinutes(31);
        Assert.Equal(HttpStatusCode.Gone, (await Verify("jan@firma-a.pl", _s.Mail.LastCode("jan@firma-a.pl"))).StatusCode);
    }

    [Fact]
    public async Task Resend_waits_a_minute_and_gives_a_new_code()
    {
        await Signup("jan@firma-a.pl");
        var first = _s.Mail.LastCode("jan@firma-a.pl");
        Assert.Equal((HttpStatusCode)429, (await _c.PostAsJsonAsync("/api/cloud/resend", new { email = "jan@firma-a.pl" })).StatusCode);
        Signups.Now = () => DateTime.UtcNow.AddSeconds(61);
        Assert.Equal(HttpStatusCode.Accepted, (await _c.PostAsJsonAsync("/api/cloud/resend", new { email = "jan@firma-a.pl" })).StatusCode);
        Assert.Equal(2, _s.Mail.Sent.Count(m => m.Kind == "code"));
        var second = _s.Mail.LastCode("jan@firma-a.pl");
        if (second != first) Assert.Equal(HttpStatusCode.BadRequest, (await Verify("jan@firma-a.pl", first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Verify("jan@firma-a.pl", second)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await _c.PostAsJsonAsync("/api/cloud/resend", new { email = "nikt@x.pl" })).StatusCode);
    }

    [Fact]
    public async Task Fourth_signup_from_one_address_in_an_hour_is_refused()
    {
        for (var i = 1; i <= 3; i++) Assert.Equal(HttpStatusCode.Accepted, (await Signup($"jan{i}@firma-a.pl")).StatusCode);
        Assert.Equal((HttpStatusCode)429, (await Signup("jan4@firma-a.pl")).StatusCode);
        Assert.Null(Registry.TenantOfEmail("jan4@firma-a.pl"));
    }

    [Fact]
    public async Task Short_password_is_refused()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Signup("jan@firma-a.pl", "123456789")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _c.PostAsJsonAsync("/api/cloud/signup", new { company = "", name = "Jan", email = "jan@firma-a.pl", password = Password, language = "pl" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Signup("bez-malpy", Password)).StatusCode);
        Assert.Empty(_s.Mail.Sent);
    }

    [Fact]
    public async Task Unverified_company_is_removed_after_7_days()
    {
        await Signup("jan@firma-a.pl");
        var id = Registry.TenantOfEmail("jan@firma-a.pl")!;
        _s.Host.Janitor!.Run(DateTime.UtcNow.AddDays(7).AddMinutes(-1));
        Assert.NotNull(Registry.Find(id));

        _s.Host.Janitor.Run(DateTime.UtcNow.AddDays(7).AddMinutes(1));

        Assert.Null(Registry.Find(id));
        Assert.Null(Registry.TenantOfEmail("jan@firma-a.pl"));
        Assert.False(Directory.Exists(Path.Combine(_s.DataDir, "tenants", id)));
        Assert.Equal(HttpStatusCode.Accepted, (await Signup("jan@firma-a.pl")).StatusCode);
        Assert.Equal("code", _s.Mail.Sent.Last().Kind);
    }

    [Fact]
    public async Task Deleted_account_is_purged_after_30_days()
    {
        var admin = await SignedUp("jan@firma-a.pl");
        var id = Registry.TenantOfEmail("jan@firma-a.pl")!;
        Assert.True(Directory.Exists(Path.Combine(_s.DataDir, "tenants", id)));

        var wrong = new HttpRequestMessage(HttpMethod.Delete, "/api/cloud/account") { Content = JsonContent.Create(new { password = "zle-haslo-123" }) };
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(wrong)).StatusCode);
        var delete = new HttpRequestMessage(HttpMethod.Delete, "/api/cloud/account") { Content = JsonContent.Create(new { password = Password }) };
        Assert.Equal(HttpStatusCode.Accepted, (await admin.SendAsync(delete)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/me")).StatusCode);
        var login = await _c.PostAsJsonAsync("/api/login", new { email = "jan@firma-a.pl", password = Password });
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("Konto firmy zostało usunięte.", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());

        _s.Host.Janitor!.Run(DateTime.UtcNow.AddDays(29));
        Assert.True(Directory.Exists(Path.Combine(_s.DataDir, "tenants", id)));
        _s.Host.Janitor.Run(DateTime.UtcNow.AddDays(30).AddMinutes(1));

        Assert.False(Directory.Exists(Path.Combine(_s.DataDir, "tenants", id)));
        Assert.False(File.Exists(TenantKeys.FileOf(_s.KeyDir, id)));
        Assert.Null(Registry.Find(id));
        Assert.Null(Registry.TenantOfEmail("jan@firma-a.pl"));
    }

    [Fact]
    public async Task Only_the_administrator_deletes_the_company()
    {
        var admin = await SignedUp("jan@firma-a.pl");
        var e = await _s.Host.Engines!.GetAsync(Registry.TenantOfEmail("jan@firma-a.pl")!);
        await e.Thread.InvokeAsync(() =>
        {
            var (salt, hash) = Rackline.Data.PasswordHasher.Hash(Password);
            e.Store.Db.Users.Add(new Rackline.Models.User { Email = "ola@firma-a.pl", Name = "Ola", Role = "Inżynier sieci", State = "Aktywne", PasswordSalt = salt, PasswordHash = hash });
            e.Store.Save();
        });
        var r = await _c.PostAsJsonAsync("/api/login", new { email = "ola@firma-a.pl", password = Password });
        var ola = _s.CreateClient();
        ola.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());

        var delete = new HttpRequestMessage(HttpMethod.Delete, "/api/cloud/account") { Content = JsonContent.Create(new { password = Password }) };
        Assert.Equal(HttpStatusCode.Forbidden, (await ola.SendAsync(delete)).StatusCode);
        Assert.Null(Registry.Find(Registry.TenantOfEmail("jan@firma-a.pl")!)!.DeleteAfter);
    }
}
