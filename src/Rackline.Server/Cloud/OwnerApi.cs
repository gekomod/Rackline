using Rackline.Infrastructure;

namespace Rackline.Server.Cloud;

/// <summary>
/// The cloud owner (/api/owner, own sessions): the list of companies with counts only — never their devices, secrets or
/// backups — and block, unblock, delete (purged after 30 days) and restore.
/// </summary>
public static class OwnerApi
{
    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    public static long FolderBytes(string dir) => Directory.Exists(dir)
        ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch (IOException) { return 0L; } })
        : 0;

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/owner/login", (LoginRequest req, ServerHost host) =>
        {
            var email = req.Email?.Trim() ?? "";
            var password = req.Password ?? "";
            if (email.Length == 0 || password.Length == 0) return Error(400, L.T("Podaj adres e-mail i hasło."));
            if (host.OwnerSessions.IsLocked(email)) return Error(429, L.T("Zbyt wiele nieudanych prób logowania — spróbuj ponownie za kilka minut."));
            if (!host.Registry!.VerifyOwner(email, password))
            {
                host.OwnerSessions.Failed(email);
                return Error(401, L.T("Nieprawidłowy e-mail lub hasło."));
            }
            var (token, expires) = host.OwnerSessions.Open("owner", email);
            return Results.Ok(new { token, expires });
        });

        var owner = app.MapGroup("/api/owner").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var host = http.RequestServices.GetRequiredService<ServerHost>();
            if (Auth.BearerToken(http) is not { } token || host.OwnerSessions.Touch(token) == null)
                return Error(401, L.T("Sesja wygasła — zaloguj się ponownie."));
            return await next(ctx);
        });

        owner.MapPost("/logout", (HttpContext http, ServerHost host) => { host.OwnerSessions.Close(Auth.BearerToken(http)!); return Results.NoContent(); });

        owner.MapGet("/tenants", (ServerHost host) => Results.Ok(host.Registry!.All().Select(t =>
        {
            var stats = host.Registry.StatsOf(t.Id);
            var used = host.Engines!.LastUsedOf(t.Id);
            return new
            {
                id = t.Id, company = t.Company, adminEmail = t.AdminEmail, created = t.Created, verified = t.Verified, blocked = t.Blocked,
                deleteAfter = t.DeleteAfter, lastActive = used > t.LastActive ? used.Value : t.LastActive,
                devices = stats?.Devices ?? 0, users = stats?.Users ?? 0, collectors = 0, plan = stats?.Plan ?? "",
                dataBytes = FolderBytes(host.Engines.DataDirOf(t.Id)),
            };
        }).ToList()));

        owner.MapPost("/tenants/{id}/block", (string id, ServerHost host) => Change(host, id, t => t with { Blocked = DateTime.UtcNow }, disconnect: true));
        owner.MapPost("/tenants/{id}/unblock", (string id, ServerHost host) => Change(host, id, t => t with { Blocked = null }, disconnect: false));
        owner.MapPost("/tenants/{id}/restore", (string id, ServerHost host) => Change(host, id, t => t with { DeleteAfter = null }, disconnect: false));
        owner.MapDelete("/tenants/{id}", (string id, ServerHost host) =>
        {
            if (host.Registry!.Find(id) == null) return Results.NotFound();
            Change(host, id, t => t with { DeleteAfter = DateTime.UtcNow + CloudSignups.DeleteAfter }, disconnect: true);
            return Results.Accepted();
        });
    }

    private static IResult Change(ServerHost host, string id, Func<Tenant, Tenant> change, bool disconnect)
    {
        if (host.Registry!.Find(id) is not { } t) return Results.NotFound();
        host.Registry.Update(change(t));
        if (disconnect) host.Disconnect(id);
        return Results.NoContent();
    }
}
