using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Rackline.Server.Tests;

/// <summary>Real Kestrel (the in-memory test server has no body limit): the migration takes more than Kestrel's 30 MB default.</summary>
public class MigrationSizeTests
{
    private static async Task<HttpStatusCode> Post(string path, int bytes)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        Migration.AllowLargeBody(app);
        app.MapPost("/api/migrate", async (HttpRequest r) => { using var m = new MemoryStream(); await r.Body.CopyToAsync(m); return Results.Ok(m.Length); });
        app.MapPost("/api/other", async (HttpRequest r) => { using var m = new MemoryStream(); await r.Body.CopyToAsync(m); return Results.Ok(m.Length); });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) };
        try
        {
            using var response = await http.PostAsync(path, new ByteArrayContent(new byte[bytes]));
            return response.StatusCode;
        }
        // Kestrel answers 413 and closes the connection while the client is still sending: the client may see only the reset.
        catch (HttpRequestException) { return HttpStatusCode.RequestEntityTooLarge; }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task Migration_takes_a_body_over_30_MB()
        => Assert.Equal(HttpStatusCode.OK, await Post("/api/migrate", 40 * 1024 * 1024));

    [Fact]
    public async Task Other_endpoints_keep_the_30_MB_limit()
        => Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post("/api/other", 40 * 1024 * 1024));
}
