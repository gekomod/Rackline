using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>Requests with headers and bodies for firmware updates (ETag, If-Match, multipart uploads, Location of tasks).</summary>
public sealed partial class Redfish
{
    /// <summary>Plain base URL (tests: a local HTTP fake). Production code uses the pinned HTTPS constructor.</summary>
    public Redfish(string baseUrl, string user, string password, int timeoutSeconds = 20)
    {
        _base = baseUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public sealed record Response(HttpStatusCode Status, string? Location, string? ETag, string Body)
    {
        public bool Ok => (int)Status is >= 200 and < 300;
        public JsonElement Json => Body.Length > 0 ? JsonDocument.Parse(Body).RootElement.Clone() : default;
    }

    /// <summary>Path of a Location header or an absolute URL ("https://idrac/redfish/v1/…" → "/redfish/v1/…").</summary>
    public static string PathOf(string location) => Uri.TryCreate(location, UriKind.Absolute, out var u) && u.Scheme.StartsWith("http") ? u.PathAndQuery : location;

    /// <summary>Sends a request; network errors become <see cref="RestException"/> with Unreachable set. HTTP errors are returned, not thrown.</summary>
    public async Task<Response> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct, params (string Name, string Value)[] headers)
    {
        using var req = new HttpRequestMessage(method, _base + path) { Content = content };
        foreach (var (n, v) in headers) req.Headers.TryAddWithoutValidation(n, v);
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        { throw new RestException(L.T("Certyfikat kontrolera (iDRAC/iLO) zmienił się — sprawdź urządzenie i zresetuj zapamiętany certyfikat w edycji."), ex) { Unreachable = true }; }
        catch (HttpRequestException ex) { throw new RestException(L.T($"Kontroler nie odpowiada przez HTTPS (Redfish): {ex.Message}"), ex) { Unreachable = true }; }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new RestException(L.T("Kontroler nie odpowiedział w wyznaczonym czasie (Redfish)."), ex) { Unreachable = true }; }
        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new RestException(L.T("Redfish: nieprawidłowy login lub hasło kontrolera (iDRAC/iLO).")) { AuthFailed = true };
            var location = resp.Headers.Location?.OriginalString;
            var etag = resp.Headers.ETag?.ToString() ?? (resp.Headers.TryGetValues("ETag", out var e) ? e.FirstOrDefault() : null);
            return new Response(resp.StatusCode, location, etag, await resp.Content.ReadAsStringAsync(ct));
        }
    }

    /// <summary>Message of a Redfish error body (error.@Message.ExtendedInfo[].Message or error.message), else the HTTP code.</summary>
    public static string ErrorText(Response r)
    {
        var msg = "";
        try
        {
            if (r.Body.TrimStart().StartsWith('{') && r.Json.TryGetProperty("error", out var err))
            {
                if (err.TryGetProperty("@Message.ExtendedInfo", out var info) && info.ValueKind == JsonValueKind.Array)
                    msg = string.Join(" ", info.EnumerateArray().Select(i => i.TryGetProperty("Message", out var m) ? m.GetString() : null).Where(m => !string.IsNullOrEmpty(m)));
                if (msg.Length == 0 && err.TryGetProperty("message", out var mm)) msg = mm.GetString() ?? "";
            }
        }
        catch (JsonException) { }
        if (msg.Length == 0) msg = Regex.Match(r.Body, "\"Message\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
        return $"HTTP {(int)r.Status}{(msg.Length > 0 ? " — " + msg : "")}";
    }
}
