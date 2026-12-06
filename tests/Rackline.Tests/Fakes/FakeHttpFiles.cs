using System.Net;

namespace Rackline.Tests.Fakes;

/// <summary>Serves byte arrays over HTTP (vendor catalogs and packages in tests); counts requests per path.</summary>
public sealed class FakeHttpFiles : IDisposable
{
    private readonly HttpListener _listener = new();
    public int Port { get; }
    public string BaseUrl => $"http://localhost:{Port}";
    public Dictionary<string, byte[]> Files { get; } = new();
    public Dictionary<string, int> Hits { get; } = new();

    public FakeHttpFiles()
    {
        for (var attempt = 0; ; attempt++)
        {
            Port = Random.Shared.Next(20000, 40000);
            try { _listener.Prefixes.Clear(); _listener.Prefixes.Add($"http://localhost:{Port}/"); _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { }
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync(); } catch { return; }
                var path = c.Request.Url!.AbsolutePath;
                lock (Hits) Hits[path] = Hits.GetValueOrDefault(path) + 1;
                if (Files.TryGetValue(path, out var data)) { c.Response.ContentLength64 = data.Length; c.Response.OutputStream.Write(data); }
                else c.Response.StatusCode = 404;
                try { c.Response.Close(); } catch { }
            }
        });
    }

    public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
}
