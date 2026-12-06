using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;

namespace Rackline.Server.Tests;

public class AuthTests : IDisposable
{
    private readonly TestServer _s = new();
    private readonly HttpClient _http;

    public AuthTests()
    {
        _http = _s.CreateClient();
        AddUser("admin@firma.pl", "Administrator", "haslo-admina");
        AddUser("audyt@firma.pl", "Audytor", "haslo-audytu");
        AddUser("zawieszony@firma.pl", "Technik L1", "haslo-technika", state: "Zawieszone");
        _s.Engine.Thread.Invoke(() => Services.Licensing.StartTrial(_s.Engine.Store.Db.Settings));   // Pro: 25 users
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private void AddUser(string email, string role, string password, string state = "Aktywne") => _s.Engine.Thread.Invoke(() =>
    {
        var (salt, hash) = PasswordHasher.Hash(password);
        _s.Engine.Store.Db.Users.Add(new User { Email = email, Name = email, Role = role, State = state, PasswordSalt = salt, PasswordHash = hash });
        _s.Engine.Store.Save();
    });

    private Task<HttpResponseMessage> Login(string email, string password) => _http.PostAsJsonAsync("/api/login", new { email, password });

    private async Task<string> Token(string email, string password)
    {
        var r = await Login(email, password);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private HttpRequestMessage With(HttpMethod m, string url, string token)
    {
        var req = new HttpRequestMessage(m, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [Fact]
    public async Task Login_ok_returns_token_and_user()
    {
        var r = await Login("ADMIN@firma.pl", "haslo-admina");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var json = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("token").GetString()!.Length >= 40);
        Assert.Equal("Administrator", json.GetProperty("user").GetProperty("role").GetString());
        var me = await _http.SendAsync(With(HttpMethod.Get, "/api/me", json.GetProperty("token").GetString()!));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal("admin@firma.pl", (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("email").GetString());
    }

    [Fact]
    public async Task Own_password_change_without_settings_permission()
    {
        var token = await Token("audyt@firma.pl", "haslo-audytu");
        var shortReq = With(HttpMethod.Post, "/api/me/password", token);
        shortReq.Content = JsonContent.Create(new { password = "krotkie" });
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(shortReq)).StatusCode);
        var req = With(HttpMethod.Post, "/api/me/password", token);
        req.Content = JsonContent.Create(new { password = "nowe-haslo-audytu" });
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(req)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login("audyt@firma.pl", "haslo-audytu")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Login("audyt@firma.pl", "nowe-haslo-audytu")).StatusCode);
    }

    [Fact]
    public async Task Wrong_password_401_with_message()
    {
        var r = await Login("admin@firma.pl", "zle");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("Nieprawidłowy e-mail lub hasło.", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login("nikt@firma.pl", "x")).StatusCode);
    }

    [Fact]
    public async Task Suspended_account_403()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Login("zawieszony@firma.pl", "haslo-technika")).StatusCode);
    }

    [Fact]
    public async Task Lockout_after_five_failures()
    {
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await Login("admin@firma.pl", "zle")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login("admin@firma.pl", "haslo-admina")).StatusCode);
        _s.Engine.Sessions.Now = () => DateTime.UtcNow.AddMinutes(6);
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@firma.pl", "haslo-admina")).StatusCode);
    }

    [Fact]
    public async Task No_or_bad_token_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(With(HttpMethod.Get, "/api/me", "nieprawdziwy"))).StatusCode);
    }

    [Fact]
    public async Task Expired_token_401_and_logout_ends_session()
    {
        var token = await Token("admin@firma.pl", "haslo-admina");
        _s.Engine.Sessions.Now = () => DateTime.UtcNow.AddHours(13);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(With(HttpMethod.Get, "/api/me", token))).StatusCode);
        _s.Engine.Sessions.Now = () => DateTime.UtcNow;

        var t2 = await Token("admin@firma.pl", "haslo-admina");
        Assert.Equal(HttpStatusCode.NoContent, (await _http.SendAsync(With(HttpMethod.Post, "/api/logout", t2))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(With(HttpMethod.Get, "/api/me", t2))).StatusCode);
    }

    [Fact]
    public async Task Suspending_a_logged_in_user_ends_access()
    {
        var token = await Token("audyt@firma.pl", "haslo-audytu");
        _s.Engine.Thread.Invoke(() => _s.Engine.Store.Db.Users.Single(u => u.Email == "audyt@firma.pl").State = "Zawieszone");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(With(HttpMethod.Get, "/api/me", token))).StatusCode);
    }

    [Fact]
    public async Task Over_user_limit_only_admin_logs_in()
    {
        _s.Engine.Thread.Invoke(() => { _s.Engine.Store.Db.Settings.LicenseTrialStarted = DateTime.Today.AddDays(-60); Services.Licensing.Invalidate(); });   // trial over: Customer, 1 user
        var r = await Login("audyt@firma.pl", "haslo-audytu");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("limit", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Login("admin@firma.pl", "haslo-admina")).StatusCode);
    }

    [Fact]
    public async Task Permission_checked_per_endpoint()
    {
        var auditor = await Token("audyt@firma.pl", "haslo-audytu");
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(With(HttpMethod.Post, "/api/poll", auditor))).StatusCode);
        var admin = await Token("admin@firma.pl", "haslo-admina");
        Assert.Equal(HttpStatusCode.Accepted, (await _http.SendAsync(With(HttpMethod.Post, "/api/poll", admin))).StatusCode);
    }
}
