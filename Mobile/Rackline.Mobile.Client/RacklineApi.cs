using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Rackline.Mobile.Client;

/// <summary>The part of the Rackline Server API the mobile app uses (the same endpoints as the web panel).</summary>
public sealed class RacklineApi(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Uri BaseAddress { get; set; } = new(ServerAddress.Default);
    public string? Token { get; set; }
    /// <summary>Set by the TLS check (<see cref="CertificateCheck.CreateHandler"/>) when it refused the server's certificate.</summary>
    public string? RejectedFingerprint { get; set; }

    public async Task<LoginResult> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var r = await SendAsync<LoginResult>(HttpMethod.Post, "/api/login", new { email, password }, ct, authorized: false);
        Token = r.Token;
        return r;
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        try { await SendAsync<object>(HttpMethod.Post, "/api/logout", null, ct); }
        catch (ApiException) { /* signing out locally is enough when the server cannot be reached */ }
        finally { Token = null; }
    }

    public Task<WebSummary> SummaryAsync(CancellationToken ct = default) =>
        SendAsync<WebSummary>(HttpMethod.Get, "/api/web/summary", null, ct);

    public Task<List<MetricSample>> HistoryAsync(string host, int minutes, CancellationToken ct = default) =>
        SendAsync<List<MetricSample>>(HttpMethod.Get, $"/api/history/query?host={Uri.EscapeDataString(host)}&minutes={minutes}&maxPoints=120", null, ct);

    public Task<List<EventEntry>> EventsAsync(DateTime from, DateTime to, int limit, CancellationToken ct = default) =>
        SendAsync<List<EventEntry>>(HttpMethod.Get, $"/api/history/events?from={Stamp(from)}&to={Stamp(to)}&limit={limit}", null, ct);

    public Task PollAsync(CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, "/api/poll", null, ct);

    /// <summary>Who is signed in, with the role and the client scope.</summary>
    public Task<UserInfo> MeAsync(CancellationToken ct = default) =>
        SendAsync<UserInfo>(HttpMethod.Get, "/api/me", null, ct);

    /// <summary>One device row and the client names, from the same snapshot the desktop app syncs.</summary>
    public async Task<DeviceRecord> DeviceAsync(string host, CancellationToken ct = default)
    {
        var db = await SendAsync<JsonElement>(HttpMethod.Get, "/api/db", null, ct);
        if (db.ValueKind != JsonValueKind.Object || !db.TryGetProperty("tables", out var tables)
            || !tables.TryGetProperty("devices", out var devices)) throw new ApiException(ApiException.Text("format"));
        var clients = !tables.TryGetProperty("clients", out var c) ? []
            : c.EnumerateArray().Select(r => r.GetProperty("key").GetString() ?? "").Where(n => n.Length > 0).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var row in devices.EnumerateArray())
            if (row.GetProperty("key").GetString() == host)
                return new DeviceRecord(host, row.GetProperty("v").GetInt64(), row.GetProperty("data").GetRawText(), clients);
        throw new ApiException(ApiException.Text("gone"), 404);
    }

    /// <summary>Writes the edited fields; needs the permission to edit devices.</summary>
    public async Task SaveDeviceAsync(DeviceRecord device, DeviceFields fields, CancellationToken ct = default)
    {
        var body = new { changes = new[] { new { table = "devices", key = device.Host, json = device.Changed(fields), baseVersion = device.Version } } };
        var r = await SendAsync<JsonElement>(HttpMethod.Put, "/api/records", body, ct);
        if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("conflicts", out var conflicts) && conflicts.GetArrayLength() > 0)
            throw new ApiException(ApiException.Text("conflict"), 409);
    }

    // "O" carries the offset (or Z), so a server in another time zone (the cloud in UTC) reads the same instant.
    private static string Stamp(DateTime t) => Uri.EscapeDataString(t.ToString("O", CultureInfo.InvariantCulture));

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, bool authorized = true)
    {
        using var req = new HttpRequestMessage(method, new Uri(BaseAddress.AbsoluteUri.TrimEnd('/') + path));   // keeps a path prefix (server behind a proxy)
        if (authorized && Token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        // A buffered body with Content-Length: some reverse proxies refuse chunked requests.
        if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body, Json), System.Text.Encoding.UTF8, "application/json");

        HttpResponseMessage res;
        RejectedFingerprint = null;
        try { res = await http.SendAsync(req, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new ApiException(ApiException.Text("timeout")); }
        catch (HttpRequestException) when (RejectedFingerprint is { } fp) { throw new UntrustedCertificateException(ApiException.Text("certificate"), fp); }
        catch (HttpRequestException) { throw new ApiException(ApiException.Text("connection")); }

        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                var status = (int)res.StatusCode;
                var (error, reason) = ReadError(text);
                if (status == 401 && authorized && Token != null) throw new SessionExpiredException(ApiException.Text("expired"));
                throw new ApiException(error ?? ApiException.Text("server", status), status, reason);
            }
            if (typeof(T) == typeof(object)) return default!;
            try { return JsonSerializer.Deserialize<T>(text, Json) ?? throw new ApiException(ApiException.Text("format")); }
            catch (JsonException) { throw new ApiException(ApiException.Text("format")); }
        }
    }

    /// <summary>The server answers errors as {"error": "...", "reason": "..."}; anything else (an HTML page of a proxy) has no message.</summary>
    private static (string? Error, string? Reason) ReadError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            string? Get(string name) => doc.RootElement.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            return (Get("error"), Get("reason"));
        }
        catch (JsonException) { return (null, null); }
    }
}
