using System.Security.Cryptography;
using System.Text;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server.Cloud;

public sealed record SignupRequest(string? Company, string? Name, string? Email, string? Password, string? Language);
/// <param name="Password">The password of the sign-up the code was sent for: a code alone (an inbox) never sets someone else's password.</param>
public sealed record VerifyRequest(string? Email, string? Code, string? Password);
public sealed record EmailRequest(string? Email);
public sealed record DeleteAccountRequest(string? Password);

/// <summary>
/// Self sign-up in the Rackline cloud: a company waits unconfirmed until the 6-digit code from the e-mail (30 minutes,
/// 5 tries, a new one after 60 s); 3 sign-ups per address an hour, 10 a day. Answers never tell whether an e-mail has an account.
/// </summary>
public sealed class CloudSignups
{
    public static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DeleteAfter = TimeSpan.FromDays(30);
    public const int MaxAttempts = 5;
    /// <summary>Codes one sign-up may get (with 5 tries each); then it waits for the 7-day clean-up.</summary>
    public const int MaxCodes = 5;
    public const int MinPassword = 10;

    private readonly ServerHost _host;
    private readonly ICloudMailer _mail;
    private readonly ILogger _log;
    private readonly bool _trustProxy;
    /// <summary>Rackline:Cloud:Mailer=none — a cloud without SMTP: a sign-up is confirmed at once, no code.</summary>
    private readonly bool _instant;
    private readonly RateLimit _limit = new((TimeSpan.FromHours(1), 3), (TimeSpan.FromDays(1), 10));
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Clock (UTC); replaceable in tests.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    public CloudSignups(ServerHost host, ICloudMailer mail, IConfiguration config, ILogger<CloudSignups> log)
    {
        _host = host;
        _mail = mail;
        _log = log;
        _trustProxy = config.GetValue("Rackline:Cloud:TrustProxy", false);
        _instant = config["Rackline:Cloud:Mailer"] == "none";
    }

    private CloudRegistry Registry => _host.Registry!;
    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    /// <summary>The caller's address (behind a reverse proxy, with Rackline:Cloud:TrustProxy, the first X-Forwarded-For entry).</summary>
    public string ClientAddress(HttpContext http) =>
        _trustProxy && http.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim() is { Length: > 0 } forwarded ? forwarded
        : http.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static (string Salt, string Hash) HashCode(string code, string? salt = null)
    {
        var s = salt != null ? Convert.FromBase64String(salt) : RandomNumberGenerator.GetBytes(16);
        return (Convert.ToBase64String(s), Convert.ToBase64String(SHA256.HashData(s.Concat(Encoding.ASCII.GetBytes(code)).ToArray())));
    }

    private static bool Matches(Signup s, string code) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(HashCode(code, s.CodeSalt).Hash), Convert.FromBase64String(s.CodeHash));

    private static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private Signup WithNewCode(Signup s, string code)
    {
        var (salt, hash) = HashCode(code);
        return s with { CodeSalt = salt, CodeHash = hash, CodeExpires = Now() + CodeLife, Attempts = 0, LastSent = Now(), Codes = s.Codes + 1 };
    }

    private static bool IsEmail(string e) => e.Length <= 254 && e.IndexOf('@') is > 0 and var at && at < e.Length - 1 && !e.Any(char.IsWhiteSpace);

    private async Task SendAsync(Func<Task> send, string what)
    {
        try { await send(); }
        catch (Exception ex) { _log.LogError(ex, "Cloud e-mail not sent: {What}", what); }
    }

    public async Task<IResult> SignupAsync(SignupRequest req, string address)
    {
        var company = req.Company?.Trim() ?? "";
        var name = req.Name?.Trim() ?? "";
        var email = req.Email?.Trim() ?? "";
        var password = req.Password ?? "";
        var language = req.Language == "en" ? "en" : "pl";
        if (company.Length == 0 || name.Length == 0 || email.Length == 0 || password.Length == 0)
            return Error(400, L.T("Podaj nazwę firmy, imię i nazwisko, adres e-mail i hasło."));
        if (!IsEmail(email)) return Error(400, L.T("Podaj poprawny adres e-mail."));
        if (password.Length < MinPassword) return Error(400, L.T($"Hasło musi mieć co najmniej {MinPassword} znaków."));
        if (company.Length > 200 || name.Length > 200) return Error(400, L.T("Nazwa firmy lub imię i nazwisko są za długie."));
        if (!_limit.TryTake(address, Now())) return Error(429, L.T("Zbyt wiele rejestracji z tego adresu — spróbuj ponownie później."));
        if (_instant) return await SignupInstantAsync(company, name, email, password, language);

        Func<Task>? send = null;
        await _gate.WaitAsync();
        try
        {
            if (Registry.TenantOfEmail(email) is { } id)
            {
                // A sign-up waiting for its code is replaced by the newest one (company, name, password) with a new code; the
                // code works only together with that password, so whoever signed up first on someone's e-mail gains nothing.
                if (Registry.Find(id) is { Verified: null } tenant && Registry.SignupOf(id) is { } pending)
                {
                    if (Now() - pending.LastSent < ResendAfter || pending.Codes >= MaxCodes) return TooSoon(pending);
                    var (salt, hash) = PasswordHasher.Hash(password);
                    var code = NewCode();
                    Registry.Update(tenant with { Company = company });
                    Registry.SaveSignup(WithNewCode(pending with { Name = name, PasswordSalt = salt, PasswordHash = hash, Language = language }, code));
                    send = () => _mail.SendCodeAsync(email, code, language);
                }
                else send = () => _mail.SendAlreadyRegisteredAsync(email, language);
            }
            else
            {
                var t = Registry.Create(company, email);
                var (salt, hash) = PasswordHasher.Hash(password);
                var code = NewCode();
                Registry.SaveSignup(WithNewCode(new Signup(t.Id, name, salt, hash, language, "", "", default, 0, default), code));
                send = () => _mail.SendCodeAsync(email, code, language);
                _log.LogInformation("Cloud sign-up: company {Id}", t.Id);
            }
        }
        finally { _gate.Release(); }
        if (send != null) await SendAsync(send, "sign-up");
        return Results.Json(new { }, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>Without SMTP: the company is created and confirmed at once (a taken e-mail is refused openly — nothing can be mailed).</summary>
    private async Task<IResult> SignupInstantAsync(string company, string name, string email, string password, string language)
    {
        await _gate.WaitAsync();
        try
        {
            var (salt, hash) = PasswordHasher.Hash(password);
            Tenant tenant;
            if (Registry.TenantOfEmail(email) is { } id)
            {
                if (Registry.Find(id) is not { Verified: null } waiting) return Error(409, L.T("Ten adres e-mail ma już konto w chmurze — zaloguj się."));
                tenant = waiting with { Company = company };
                Registry.Update(tenant);
            }
            else tenant = Registry.Create(company, email);
            _log.LogInformation("Cloud sign-up without e-mail check: company {Id}", tenant.Id);
            return await ConfirmAsync(tenant, email, new Signup(tenant.Id, name, salt, hash, language, "", "", default, 0, default));
        }
        finally { _gate.Release(); }
    }

    private static IResult TooSoon(Signup pending) => pending.Codes >= MaxCodes
        ? Error(429, L.T("Wysłano już zbyt wiele kodów dla tego adresu — spróbuj ponownie za kilka dni."))
        : Error(429, L.T("Poczekaj minutę przed ponownym wysłaniem kodu."));

    public async Task<IResult> VerifyAsync(VerifyRequest req)
    {
        var email = req.Email?.Trim() ?? "";
        var code = req.Code?.Trim() ?? "";
        var password = req.Password ?? "";
        await _gate.WaitAsync();
        try
        {
            if (Registry.TenantOfEmail(email) is not { } id || Registry.Find(id) is not { Verified: null } tenant || Registry.SignupOf(id) is not { } pending)
                return Error(400, L.T("Nieprawidłowy kod."));
            if (Now() > pending.CodeExpires || pending.Attempts >= MaxAttempts) return Error(410, L.T("Kod wygasł — wyślij nowy."));
            if (!Matches(pending, code) || !PasswordHasher.Verify(password, pending.PasswordSalt, pending.PasswordHash))
            {
                Registry.SaveSignup(pending with { Attempts = pending.Attempts + 1 });
                return Error(400, L.T("Nieprawidłowy kod."));
            }

            return await ConfirmAsync(tenant, email, pending);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Makes the sign-up's company real: its administrator, language and Pro trial; signs them in. Called under the gate.</summary>
    private async Task<IResult> ConfirmAsync(Tenant tenant, string email, Signup pending)
    {
        var id = tenant.Id;
        var e = await _host.Engines!.GetAsync(id);
        var user = await e.Thread.InvokeAsync(() =>
        {
            var db = e.Store.Db;
            var u = db.Users.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase));
            if (u == null)
            {
                u = new User { Email = email, Name = pending.Name, Role = "Administrator", Scope = "Wszyscy klienci", State = "Aktywne" };
                db.Users.Add(u);
            }
            (u.PasswordSalt, u.PasswordHash) = (pending.PasswordSalt, pending.PasswordHash);
            db.Settings.Language = pending.Language;
            if (!Licensing.TrialUsed(db.Settings)) Licensing.StartTrial(db.Settings);
            e.Store.Save();
            return u;
        });
        Registry.Update(tenant with { Verified = Now(), LastActive = Now() });
        Registry.DeleteSignup(id);
        var (token, expires) = _host.Sessions.Open(id, user.Email);
        _log.LogInformation("Cloud sign-up confirmed: company {Id}", id);
        return Results.Ok(new { token, expires, user = Auth.Info(user) });
    }

    public async Task<IResult> ResendAsync(EmailRequest req)
    {
        var email = req.Email?.Trim() ?? "";
        Func<Task>? send = null;
        await _gate.WaitAsync();
        try
        {
            if (Registry.TenantOfEmail(email) is { } id && Registry.Find(id) is { Verified: null } && Registry.SignupOf(id) is { } pending)
            {
                if (Now() - pending.LastSent < ResendAfter || pending.Codes >= MaxCodes) return TooSoon(pending);
                var code = NewCode();
                Registry.SaveSignup(WithNewCode(pending, code));
                send = () => _mail.SendCodeAsync(email, code, pending.Language);
            }
        }
        finally { _gate.Release(); }
        if (send != null) await SendAsync(send, "code again");
        return Results.Json(new { }, statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>The company's administrator deletes the company: no sign-in from now, the data is purged after 30 days.</summary>
    public async Task<IResult> DeleteAccountAsync(DeleteAccountRequest req, HttpContext http, Engine e)
    {
        var user = http.CurrentUser();
        if (user.Role != "Administrator") return Error(403, L.T("Brak uprawnień do tej operacji."));
        var email = user.Email;
        var current = await e.Thread.InvokeAsync(() => e.Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));
        if (current == null || !PasswordHasher.Verify(req.Password ?? "", current.PasswordSalt, current.PasswordHash))
            return Error(403, L.T("Nieprawidłowe hasło."));
        if (Registry.Find(e.Id) is not { } tenant) return Error(404, "");
        Registry.Update(tenant with { DeleteAfter = Now() + DeleteAfter });
        _host.Sessions.CloseTenant(e.Id);
        _host.Connections.Abort(e.Id);
        _log.LogInformation("Cloud company {Id} deleted by its administrator; data purged after {Days} days", e.Id, DeleteAfter.TotalDays);
        return Results.Json(new { }, statusCode: StatusCodes.Status202Accepted);
    }
}

public static class SignupApi
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/cloud/signup", (SignupRequest req, HttpContext http, CloudSignups s) => s.SignupAsync(req, s.ClientAddress(http)));
        app.MapPost("/api/cloud/verify", (VerifyRequest req, CloudSignups s) => s.VerifyAsync(req));
        app.MapPost("/api/cloud/resend", (EmailRequest req, CloudSignups s) => s.ResendAsync(req));
        app.MapGroup("/api/cloud").RequireUser()
            .MapDelete("/account", ([Microsoft.AspNetCore.Mvc.FromBody] DeleteAccountRequest req, HttpContext http, Engine e, CloudSignups s) => s.DeleteAccountAsync(req, http, e));
    }
}

/// <summary>
/// Removes what the cloud no longer keeps: companies never confirmed within 7 days and companies whose deletion time has
/// come — their sessions, engine, data folder, key and e-mails. A folder still in use is retried on the next run.
/// </summary>
public sealed class CloudJanitor
{
    public static readonly TimeSpan UnverifiedFor = TimeSpan.FromDays(7);
    private readonly ServerHost _host;
    private readonly ILogger _log;

    public CloudJanitor(ServerHost host, ILogger log)
    {
        _host = host;
        _log = log;
    }

    public void Run(DateTime now)
    {
        foreach (var t in _host.Registry!.All())
        {
            var due = (t.Verified == null && now - t.Created > UnverifiedFor) || (t.DeleteAfter is { } d && now >= d);
            if (due) Purge(t.Id);
        }
    }

    private void Purge(string id)
    {
        _host.Sessions.CloseTenant(id);
        _host.Engines!.Unload(id);
        try
        {
            var dir = _host.Engines.DataDirOf(id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            var key = TenantKeys.FileOf(_host.Paths.KeyDir, id);
            if (File.Exists(key)) File.Delete(key);   // an unconfirmed company has no key (nor folder) yet
            _host.Registry!.Delete(id);
            _log.LogInformation("Cloud company {Id} purged", id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Cloud company {Id} not purged yet", id);
        }
    }
}
