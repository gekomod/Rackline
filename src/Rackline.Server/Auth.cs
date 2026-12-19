using System.Text.Json;
using System.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Server;

/// <summary>
/// Sessions of the app's users on the server: Rackline accounts (PBKDF2 passwords, as in the app), a random bearer token
/// valid 12 hours from the last use, 5 failed passwords lock the e-mail for 5 minutes.
/// </summary>
public sealed class SessionStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan LockFor = TimeSpan.FromMinutes(5);
    public const int MaxFailures = 5;
    /// <summary>How stale the saved expiry of a used session may get: Touch runs on every request, the disk need not.</summary>
    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);

    // Keyed by the SHA-256 of the token: the file (and a memory dump) never holds a token that opens the API.
    private readonly ConcurrentDictionary<string, (string Tenant, string Email, DateTime Expires)> _sessions = new();
    private readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _file;
    private readonly object _saveLock = new();
    private DateTime _saved = DateTime.MinValue;
    private int _dirty;

    /// <summary>Clock (UTC); replaceable in tests.</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <param name="file">Where sessions outlive a restart (an update, a reboot); null keeps them in memory only.</param>
    public SessionStore(string? file = null)
    {
        _file = file;
        if (file == null || !File.Exists(file)) return;
        try
        {
            foreach (var s in JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(file)) ?? [])
                if (s.Hash is { Length: > 0 } && s.Tenant != null && s.Email != null) _sessions[s.Hash] = (s.Tenant, s.Email, s.Expires);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* a damaged file: everyone signs in again */ }
    }

    private sealed record Saved(string Hash, string Tenant, string Email, DateTime Expires);

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public bool IsLocked(string email) =>
        _failures.TryGetValue(email, out var f) && f.Count >= MaxFailures && Now() - f.Since < LockFor;

    public void Failed(string email) => _failures.AddOrUpdate(email, _ => (1, Now()),
        (_, f) => Now() - f.Since >= LockFor ? (1, Now()) : (f.Count + 1, f.Since));

    public (string Token, DateTime Expires) Open(string tenantId, string email)
    {
        _failures.TryRemove(email, out _);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expires = Now() + Lifetime;
        _sessions[Hash(token)] = (tenantId, email, expires);
        Save();
        return (token, expires);
    }

    /// <summary>The company and e-mail of a live session (and extends it), or null.</summary>
    public (string TenantId, string Email)? Touch(string token)
    {
        var key = Hash(token);
        if (!_sessions.TryGetValue(key, out var s)) return null;
        if (Now() >= s.Expires) { _sessions.TryRemove(key, out _); Save(); return null; }
        _sessions[key] = (s.Tenant, s.Email, Now() + Lifetime);
        Interlocked.Exchange(ref _dirty, 1);
        if (Now() - _saved >= SaveEvery) Flush();
        return (s.Tenant, s.Email);
    }

    public void Close(string token)
    {
        if (_sessions.TryRemove(Hash(token), out _)) Save();
    }

    /// <summary>Ends every session of a company (blocked, deleted).</summary>
    public void CloseTenant(string tenantId)
    {
        foreach (var (key, s) in _sessions)
            if (s.Tenant == tenantId) _sessions.TryRemove(key, out _);
        Save();
    }

    /// <summary>Writes extended expiries that are not on disk yet (the host calls it when stopping).</summary>
    public void Flush()
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 1) Save();
    }

    private void Save()
    {
        if (_file == null) return;
        lock (_saveLock)
        {
            var now = Now();
            var list = _sessions.Where(kv => kv.Value.Expires > now).Select(kv => new Saved(kv.Key, kv.Value.Tenant, kv.Value.Email, kv.Value.Expires)).ToList();
            try
            {
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(list));
                File.Move(tmp, _file, overwrite: true);
                _saved = now;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Interlocked.Exchange(ref _dirty, 1); /* next change retries */ }
        }
    }
}

public sealed record LoginRequest(string? Email, string? Password);
public sealed record UserInfo(string Email, string Name, string Role, string Scope, string Initials);

public static class Auth
{
    private const string UserKey = "rackline.user";
    /// <summary>The company engine of the request's session (set by <see cref="UseTenants"/>).</summary>
    public const string EngineKey = "rackline.engine";

    /// <summary>
    /// Finds the company of the request's session before the endpoint binds its parameters: <see cref="Engine.BindAsync"/>
    /// takes it from here. In the cloud the request runs in the company's scope (its keys, license and language).
    /// </summary>
    public static void UseTenants(WebApplication app) => app.Use(async (http, next) =>
    {
        var host = http.RequestServices.GetRequiredService<ServerHost>();
        if (await CollectorApi.TryHandleAsync(http, host, next)) return;
        if (await MetricsApi.TryHandleAsync(http, host, next)) return;
        if (BearerToken(http) is { } token && host.Sessions.Touch(token) is { } session && await host.EngineForAsync(session.TenantId) is { } engine)
        {
            http.Items[EngineKey] = engine;
            engine.Touch();
            using (engine.RequestScope()) await next(http);
            return;
        }
        // No company: an endpoint for signed-in users answers 401 here (its parameters would not bind without an engine).
        if (http.GetEndpoint()?.Metadata.GetMetadata<SignedInOnly>() != null)
        {
            await Error(401, L.T("Sesja wygasła — zaloguj się ponownie.")).ExecuteAsync(http);
            return;
        }
        await next(http);
    });

    /// <summary>Endpoint metadata of <see cref="RequireUser"/>.</summary>
    private sealed class SignedInOnly;

    public static UserInfo Info(User u) => new(u.Email, u.Name, u.Role, u.Scope, u.Initials);

    /// <summary>The signed-in user of this request (set by <see cref="RequireUser"/>).</summary>
    public static User CurrentUser(this HttpContext http) => (User)http.Items[UserKey]!;

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);
    /// <summary>The company waits for its e-mailed code: the app opens the code field (3.19).</summary>
    private static IResult Unverified() => Results.Json(new { error = L.T("Potwierdź adres e-mail kodem z wiadomości."), reason = "unverified" }, statusCode: 403);

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/login", async (LoginRequest req, ServerHost host) =>
        {
            var email = req.Email?.Trim() ?? "";
            var password = req.Password ?? "";
            if (email.Length == 0 || password.Length == 0) return Error(400, L.T("Podaj adres e-mail i hasło."));
            if (host.Sessions.IsLocked(email)) return Error(429, L.T("Zbyt wiele nieudanych prób logowania — spróbuj ponownie za kilka minut."));
            // The cloud finds the company by the e-mail (unique in the whole cloud).
            var tenant = host.Registry?.TenantOfEmail(email) is { } id ? host.Registry.Find(id) : null;
            // An unconfirmed company has no data yet (no folder, no key): its sign-up holds the password.
            if (tenant is { Verified: null })
            {
                if (host.Registry!.SignupOf(tenant.Id) is { } pending && PasswordHasher.Verify(password, pending.PasswordSalt, pending.PasswordHash))
                    return Unverified();
                host.Sessions.Failed(email);
                return Error(401, L.T("Nieprawidłowy e-mail lub hasło."));
            }
            var e = host.Engines == null ? host.Default : tenant == null ? null : await host.Engines.GetAsync(tenant.Id);
            if (e == null)
            {
                PasswordHasher.Hash(password);   // the same work as a wrong password: no hint which e-mails exist
                host.Sessions.Failed(email);
                return Error(401, L.T("Nieprawidłowy e-mail lub hasło."));
            }
            var (user, overLimit) = await e.Thread.InvokeAsync(() =>
            {
                var u = e.Store.Db.Users.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase));
                var lic = Licensing.Current(e.Store.Db.Settings);
                var over = lic.MaxUsers != TierLimits.Unlimited && Licensing.CountUsers(e.Store.Db) > lic.MaxUsers;
                return (u, over);
            });
            if (user == null || !PasswordHasher.Verify(password, user.PasswordSalt, user.PasswordHash))
            {
                host.Sessions.Failed(email);
                return Error(401, L.T("Nieprawidłowy e-mail lub hasło."));
            }
            if (tenant?.DeleteAfter != null) return Error(403, L.T("Konto firmy zostało usunięte."));
            if (tenant?.Blocked != null) return Error(403, L.T("To konto firmy jest zablokowane."));
            if (tenant != null && tenant.Verified == null) return Unverified();
            if (user.State == "Zawieszone") return Error(403, L.T("To konto jest zawieszone. Skontaktuj się z administratorem."));
            if (overLimit && user.Role != "Administrator")
                return Error(403, L.T("Liczba użytkowników przekracza limit licencji — zaloguje się tylko administrator."));
            var (token, expires) = host.Sessions.Open(e.Id, user.Email);
            return Results.Ok(new { token, expires, user = Info(user) });
        });

        var api = app.MapGroup("/api").RequireUser();
        api.MapPost("/logout", (HttpContext http, ServerHost host) =>
        {
            host.Sessions.Close(BearerToken(http)!);
            return Results.NoContent();
        });
        api.MapGet("/me", (HttpContext http) => Results.Ok(Info(http.CurrentUser())));
        // Every account may change its own password (changing other accounts needs Ustawienia → Użytkownicy i role).
        api.MapPost("/me/password", async (PasswordRequest req, HttpContext http, Engine e) =>
        {
            if (req.Password is not { Length: >= 8 } password) return Results.BadRequest(new { error = L.T("Hasło musi mieć co najmniej 8 znaków.") });
            var email = http.CurrentUser().Email;
            await e.Thread.InvokeAsync(() =>
            {
                if (e.Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)) is not { } u) return;
                (u.PasswordSalt, u.PasswordHash) = PasswordHasher.Hash(password);
                e.Store.Save();
            });
            return Results.NoContent();
        });
        api.MapPost("/poll", (Engine e) => { e.Hub.Poller.PollNow(); return Results.Accepted(); }).RequirePermission(Access.Operate);
    }

    internal static string? BearerToken(HttpContext http) =>
        http.Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim()
        : http.Request.Query["access_token"].ToString() is { Length: > 0 } q ? q : null;   // SignalR WebSockets

    /// <summary>Requests in this group need a live session of an active account.</summary>
    public static RouteGroupBuilder RequireUser(this RouteGroupBuilder group) => group.WithMetadata(new SignedInOnly()).AddEndpointFilter(async (ctx, next) =>
    {
        var http = ctx.HttpContext;
        var host = http.RequestServices.GetRequiredService<ServerHost>();
        if (BearerToken(http) is not { } token || host.Sessions.Touch(token) is not { } session || http.Items[EngineKey] is not Engine e || e.Id != session.TenantId)
            return Error(401, L.T("Sesja wygasła — zaloguj się ponownie."));
        var email = session.Email;
        var user = await e.Thread.InvokeAsync(() => e.Store.Db.Users.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase)));
        if (user == null || user.State == "Zawieszone") { host.Sessions.Close(token); return Error(401, L.T("Sesja wygasła — zaloguj się ponownie.")); }
        http.Items[UserKey] = user;
        return await next(ctx);
    });

    /// <summary>The endpoint needs the role permission (Ustawienia → Użytkownicy i role).</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var e = (Engine)http.Items[EngineKey]!;
            var user = http.CurrentUser();
            if (!await e.Thread.InvokeAsync(() => Access.Has(e.Store.Db, user, permission))) return Error(403, L.T("Brak uprawnień do tej operacji."));
            return await next(ctx);
        });
}

public sealed record PasswordRequest(string? Password);
