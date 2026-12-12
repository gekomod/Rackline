using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Rackline.Server.Tests;

/// <summary>3.19 cloud without SMTP (Rackline:Cloud:Mailer=none): a sign-up signs in at once; the cloud's recovery key goes to a file.</summary>
public sealed class InstantSignupTests : IDisposable
{
    private const string Password = "dlugie-haslo-1";
    private readonly TestServer _s = new(cloud: true);
    private readonly HttpClient _c;

    public InstantSignupTests()
    {
        _s.Settings["Rackline:Cloud:Mailer"] = "none";
        _c = _s.CreateClient();
    }

    public void Dispose() { _s.Dispose(); _s.DeleteFiles(); }

    private Task<HttpResponseMessage> Signup(string email, string company = "Firma A") =>
        _c.PostAsJsonAsync("/api/cloud/signup", new { company, name = "Jan Kowalski", email, password = Password, language = "pl" });

    [Fact]
    public async Task Signup_without_mail_check_signs_in_at_once()
    {
        var r = await Signup("jan@firma-a.pl");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        var c = _s.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        var me = await c.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.Equal("Administrator", me.GetProperty("role").GetString());
        Assert.True((await c.GetFromJsonAsync<JsonElement>("/api/license")).GetProperty("trial").GetBoolean());
        Assert.NotNull(_s.Host.Registry!.Find(_s.Host.Registry.TenantOfEmail("jan@firma-a.pl")!)!.Verified);
        Assert.Empty(_s.Mail.Sent);
        Assert.Equal(HttpStatusCode.OK, (await _c.PostAsJsonAsync("/api/login", new { email = "jan@firma-a.pl", password = Password })).StatusCode);
    }

    [Fact]
    public async Task Signup_without_mail_check_on_a_taken_email_is_refused()
    {
        Assert.Equal(HttpStatusCode.OK, (await Signup("jan@firma-a.pl")).StatusCode);

        var again = await Signup("jan@firma-a.pl", "Firma B");

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("Firma A", _s.Host.Registry!.Find(_s.Host.Registry.TenantOfEmail("jan@firma-a.pl")!)!.Company);
    }

    [Fact]
    public void New_cloud_writes_its_recovery_key_to_a_file_in_the_key_folder()
    {
        _ = _s.Host;
        var file = Path.Combine(_s.KeyDir, "recovery-key.txt");

        Assert.True(File.Exists(file));
        Assert.Matches("([A-Z2-7]{4}-){7}[A-Z2-7]{4}", File.ReadAllText(file));
    }
}
