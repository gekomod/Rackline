using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Data;

/// <summary>How the app reaches the server: HTTP handlers for the API and the notice channel (tests pass in-process ones).</summary>
public sealed record RemoteTransport(Func<HttpMessageHandler> Http, Func<HttpMessageHandler> Hub, bool LongPolling = false);

/// <summary>
/// The app working on Rackline Server (3.18). The database lives on the server; the app holds a copy, sends the rows it
/// changed (with the version it last saw, so a newer row on the server is not overwritten) and applies the rows other apps
/// changed when the server says "changed". Live state (status, uptime, readings) arrives separately and is never sent back.
/// A save made while the server cannot be reached stays in the copy and is sent when the connection returns.
/// Everything that touches <see cref="Db"/> runs on the UI context.
/// </summary>
public sealed class RemoteBackend : IStoreBackend, IHistorySource, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly IUiContext _ui;
    private readonly RemoteTransport _transport;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly IUiTimer _retry;
    private HubConnection? _hub;

    // What the server holds, as far as the app knows: rows (as sent, WriteJson) and their versions.
    private Dictionary<string, List<Row>> _base = new();
    private readonly Dictionary<(string Table, string Key), long> _versions = new();
    private long _version;

    private bool _sending, _dirty;
    private Task _send = Task.CompletedTask;
    private bool _connected;
    /// <summary>Closed (logout, another server): timers and SignalR events that still arrive do nothing.</summary>
    private volatile bool _disposed;

    public RemoteBackend(Uri server, IUiContext ui, RemoteTransport? transport = null)
    {
        Server = server;
        _ui = ui;
        _transport = transport ?? new RemoteTransport(PinnedHandler, PinnedHandler);
        _http = new HttpClient(_transport.Http(), disposeHandler: false) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
        _retry = ui.CreateTimer(RetryInterval, () => { NextRetryAt = DateTime.UtcNow + RetryInterval; return RetryAsync(); });
    }

    /// <summary>The HTTP client while the connection is open; afterwards a request fails like a lost connection
    /// (callers already handle <see cref="HttpRequestException"/>) instead of "object disposed".</summary>
    private HttpClient Http => _disposed ? throw new HttpRequestException(L.T("Połączenie z serwerem Rackline zostało zamknięte.")) : _http;

    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(15);

    /// <summary>When the retry timer tries next (UTC); null while connected, or when only signing in again helps.</summary>
    public DateTime? NextRetryAt { get; private set; }

    /// <summary>A retry the user asked for is running (the button shows it instead of doing nothing for up to 30 s).</summary>
    public bool Retrying { get; private set; }

    /// <summary>
    /// The server no longer knows this app's token (12 h unused, or a server older than 3.22 restarted): retrying cannot
    /// help, only <see cref="ReloginAsync"/>. Edits wait meanwhile, as when offline.
    /// </summary>
    public bool SessionExpired { get; private set; }

    private static bool Unauthorized(Exception ex) => ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };

    /// <summary>Starts the retry timer after a lost connection — never after the connection was closed, nor for an expired session.</summary>
    private void ScheduleRetry()
    {
        if (_disposed || SessionExpired || _retry.IsEnabled) return;
        NextRetryAt = DateTime.UtcNow + RetryInterval;
        _retry.Start();
        StateChanged?.Invoke();
    }

    /// <summary>On the UI thread: the token was refused — stop retrying and ask for the password.</summary>
    private void Expired()
    {
        _retry.Stop();
        NextRetryAt = null;
        _connected = false;
        SessionExpired = true;
        StateChanged?.Invoke();
    }

    /// <summary>"Połącz teraz": one attempt now; when it fails, the next automatic one is a full interval away.</summary>
    public async Task RetryNowAsync()
    {
        if (Retrying || SessionExpired) return;
        await _ui.InvokeAsync(() => { Retrying = true; _retry.Stop(); StateChanged?.Invoke(); }).ConfigureAwait(false);
        try { await RetryAsync().ConfigureAwait(false); }
        finally
        {
            await _ui.InvokeAsync(() =>
            {
                Retrying = false;
                if (!_connected) ScheduleRetry();
                StateChanged?.Invoke();
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Signs in again after <see cref="SessionExpired"/>, then catches up and sends what waited. Null on success, else the server's message.</summary>
    public async Task<string?> ReloginAsync(string password)
    {
        if (Email is not { Length: > 0 } email) return L.T("Brak adresu e-mail sesji — zaloguj się od nowa.");
        string? error;
        try { error = await LoginAsync(email, password).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return L.T($"Brak połączenia z serwerem Rackline: {ex.Message}"); }
        if (error != null) return error;
        await _ui.InvokeAsync(() => { SessionExpired = false; StateChanged?.Invoke(); }).ConfigureAwait(false);
        await RetryAsync().ConfigureAwait(false);
        return null;
    }

    public Uri Server { get; }
    /// <summary>SHA-256 of the server certificate the user confirmed (hex); a different certificate is refused.</summary>
    public string? PinnedFingerprint { get; set; }
    /// <summary>Rackline Cloud (3.19): a certificate valid for the system (public CA) is accepted too; a server keeps the pin only.</summary>
    public bool TrustSystemChain { get; init; }
    public string? Token { get; private set; }
    public string? Email { get; private set; }
    public AppDatabase Db { get; private set; } = new();
    public long Version => _version;

    /// <summary>The server answers (false: changes wait in the app).</summary>
    public bool IsConnected => _connected;
    /// <summary>Rows changed in the app and not yet accepted by the server.</summary>
    public int PendingCount { get; private set; }
    /// <summary>Text for the question before exit or logout while changes still wait (they live only in this app's memory); null when nothing waits.</summary>
    public string? UnsentChangesWarning => PendingCount == 0 ? null
        : L.T($"{PendingCount} {Rackline.ViewModels.Fmt.Pl(PendingCount, "zmiana nie dotarła", "zmiany nie dotarły", "zmian nie dotarło")} do serwera Rackline. Po zamknięciu programu albo wylogowaniu przepadną.");

    /// <summary>Connection or pending count changed (UI context).</summary>
    public event Action? StateChanged;
    /// <summary>Rows from the server were applied to <see cref="Db"/> (UI context).</summary>
    public event Action? DataChanged;
    /// <summary>Live state of devices arrived (after each polling round on the server; UI context).</summary>
    public event Action? LiveChanged;
    /// <summary>Rows the server refused because another app changed them first; the server's version is now in the app.</summary>
    public event Action<IReadOnlyList<RowChange>>? Conflicts;
    /// <summary>A notice from the server's engine (title, text, error).</summary>
    public Action<string, string, bool>? Toast { get; set; }
    /// <summary>Local preferences changed by a save (theme, tray…): the app keeps them in its own file.</summary>
    public event Action<AppSettings>? ClientSettingsChanged;
    /// <summary>The local preferences put into the settings of every snapshot.</summary>
    public string? ClientOnlySettings { get; set; }

    // ── Certificate ────────────────────────────────────────────

    public static bool CertificateMatches(X509Certificate? cert, string? pinned)
    {
        if (cert == null || string.IsNullOrWhiteSpace(pinned)) return false;
        var expected = pinned.Replace(":", "").Replace(" ", "").Trim();
        var actual = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
        return CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(actual), System.Text.Encoding.ASCII.GetBytes(expected.ToUpperInvariant()));
    }

    /// <summary>The certificate check: the confirmed fingerprint, or (cloud) a chain the system trusts for this name.</summary>
    public static bool AcceptCertificate(X509Certificate? cert, SslPolicyErrors errors, string? pinned, bool trustSystemChain) =>
        (trustSystemChain && errors == SslPolicyErrors.None) || CertificateMatches(cert, pinned);

    private bool Accept(X509Certificate? cert, SslPolicyErrors errors) => AcceptCertificate(cert, errors, PinnedFingerprint, TrustSystemChain);

    private HttpMessageHandler PinnedHandler() => new SocketsHttpHandler
    {
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, cert, _, errors) => Accept(cert, errors) },
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    };

    /// <summary>The certificate the server presents (first connection: the user compares it with <c>rackline-server id</c>).</summary>
    public static async Task<string> FetchFingerprintAsync(Uri server, CancellationToken ct = default)
    {
        string? seen = null;
        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) => { if (cert != null) seen = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())); return true; },
            },
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var r = await http.GetAsync(new Uri(server, "/api/health"), ct);
        return seen ?? throw new HttpRequestException(L.T("Serwer nie przedstawił certyfikatu."));
    }

    /// <summary>"https://host:8743/" from what the user typed (host, host:port or a URL).</summary>
    public static Uri ParseServer(string text)
    {
        var t = text.Trim();
        if (!t.Contains("://")) t = "https://" + t;
        var b = new UriBuilder(t);
        if (b.Uri.IsDefaultPort && !text.Contains(":443")) b.Port = 8743;
        b.Path = "/";
        return b.Uri;
    }

    /// <summary>"https://cloud.rackline.pl/" from what the user typed: like <see cref="ParseServer"/>, but the HTTPS port stays 443.</summary>
    public static Uri ParseCloud(string text)
    {
        var t = text.Trim();
        if (!t.Contains("://")) t = "https://" + t;
        var b = new UriBuilder(t) { Path = "/", Query = "", Fragment = "" };
        return b.Uri;
    }

    // ── Session ────────────────────────────────────────────────

    /// <summary>The last <see cref="LoginAsync"/> found a cloud company still waiting for its e-mailed code (right password).</summary>
    public bool LoginNeedsCode { get; private set; }

    /// <summary>Signs in; null on success, otherwise the server's message.</summary>
    public async Task<string?> LoginAsync(string email, string password)
    {
        using var r = await Http.PostAsJsonAsync("/api/login", new { email, password }).ConfigureAwait(false);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        LoginNeedsCode = !r.IsSuccessStatusCode && body.ValueKind == JsonValueKind.Object && body.TryGetProperty("reason", out var why) && why.GetString() == "unverified";
        if (!r.IsSuccessStatusCode) return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString() : $"HTTP {(int)r.StatusCode}";
        SignedIn(body.GetProperty("token").GetString(), email);
        return null;
    }

    // ── Rackline Cloud (3.19) ──────────────────────────────────

    /// <summary>
    /// Signs a company up. Null when accepted, otherwise the server's message. The server e-mails a code — or, in a cloud
    /// without SMTP, confirms the company at once: then this client is signed in (<see cref="Token"/> set) as after a code.
    /// </summary>
    public async Task<string?> SignupAsync(string company, string name, string email, string password, string language)
    {
        using var r = await Http.PostAsJsonAsync("/api/cloud/signup", new { company, name, email, password, language }).ConfigureAwait(false);
        var (body, error) = await ReadAsync(r).ConfigureAwait(false);
        if (error != null) return error;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("token", out var token) && token.GetString() is { Length: > 0 } t) SignedIn(t, email);
        return null;
    }

    /// <summary>A new code for a sign-up still waiting for one.</summary>
    public Task<string?> ResendCodeAsync(string email) => PostAsync("/api/cloud/resend", new { email });

    /// <summary>Confirms the sign-up with the e-mailed code and the sign-up's password; signs in like <see cref="LoginAsync"/>.</summary>
    public async Task<string?> VerifySignupAsync(string email, string code, string password)
    {
        using var r = await Http.PostAsJsonAsync("/api/cloud/verify", new { email, code, password }).ConfigureAwait(false);
        var (body, error) = await ReadAsync(r).ConfigureAwait(false);
        if (error != null) return error;
        SignedIn(body.GetProperty("token").GetString(), email);
        return null;
    }

    /// <summary>Deletes the company's cloud account (Administrator, with the password); the server keeps it 30 days.</summary>
    public async Task<string?> DeleteCloudAccountAsync(string password)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, "/api/cloud/account") { Content = JsonContent.Create(new { password }) };
        using var r = await Http.SendAsync(req).ConfigureAwait(false);
        return (await ReadAsync(r).ConfigureAwait(false)).Error;
    }

    /// <summary>The company's data as a migration body (same shape as <see cref="MigrationBody"/>), for another server.</summary>
    public async Task<string> ExportAsync()
    {
        using var r = await Http.GetAsync("/api/export").ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) throw new HttpRequestException((await ReadAsync(r).ConfigureAwait(false)).Error);
        return await r.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static async Task<(JsonElement Body, string? Error)> ReadAsync(HttpResponseMessage r)
    {
        JsonElement body = default;
        try { body = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false); }
        catch (JsonException) { }
        if (r.IsSuccessStatusCode) return (body, null);
        return (body, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } text ? text : $"HTTP {(int)r.StatusCode}");
    }

    private void SignedIn(string? token, string email)
    {
        Token = token;
        Email = email;
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    /// <summary>Loads the database from the server and opens the notice channel.</summary>
    public async Task ConnectAsync()
    {
        var snap = await Http.GetFromJsonAsync<JsonElement>("/api/db").ConfigureAwait(false);
        var live = await Http.GetFromJsonAsync<JsonElement>("/api/live").ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            Db = BuildDatabase(snap);
            ApplyLive(live);
            SetConnected(true);
        }).ConfigureAwait(false);

        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(Server, "/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => _transport.Hub();
                o.AccessTokenProvider = () => Task.FromResult(Token);
                if (_transport.LongPolling) o.Transports = HttpTransportType.LongPolling;
                // WebSockets do not go through the HTTP handler: the pinned certificate is checked here too.
                else o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = (_, cert, _, errors) => Accept(cert, errors);
            })
            .WithAutomaticReconnect(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30) })
            .Build();
        _hub.On<long>("changed", v => { if (v > _version) _ = QuietSyncAsync(); });
        _hub.On<JsonElement>("live", states => _ui.Post(() => ApplyLive(states)));
        _hub.On<string, string, bool>("toast", (title, text, error) => _ui.Post(() => Toast?.Invoke(title, text, error)));
        _hub.Reconnected += _ => RetryAsync();
        _hub.Closed += _ => { _ui.Post(() => { SetConnected(false); ScheduleRetry(); }); return Task.CompletedTask; };
        // The data is loaded; without the notice channel the app still works and the retry timer opens it later.
        try { await _hub.StartAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            _ui.Post(() => { ScheduleRetry(); });
        }
    }

    private async Task StartHubIfClosedAsync()
    {
        if (_hub is not { State: HubConnectionState.Disconnected } hub) return;
        try { await hub.StartAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Net.WebSockets.WebSocketException) { }
    }

    private AppDatabase BuildDatabase(JsonElement snap)
    {
        var db = new AppDatabase();
        _versions.Clear();
        var tables = snap.GetProperty("tables");
        foreach (var t in LocalStore.Tables)
        {
            if (!tables.TryGetProperty(t.Name, out var rows)) continue;
            var list = t.Get(db);
            foreach (var r in rows.EnumerateArray())
            {
                list.Add(r.GetProperty("data").Deserialize(t.Item, RecordSync.WriteJson));
                _versions[(t.Name, r.GetProperty("key").GetString()!)] = r.GetProperty("v").GetInt64();
            }
        }
        if (tables.TryGetProperty(RecordSync.SettingsTable, out var s) && s.GetArrayLength() > 0)
        {
            db.Settings = s[0].GetProperty("data").Deserialize<AppSettings>(RecordSync.WriteJson)!;
            _versions[(RecordSync.SettingsTable, RecordSync.SettingsTable)] = s[0].GetProperty("v").GetInt64();
        }
        if (ClientOnlySettings != null) RecordSync.ApplyClientOnly(db.Settings, ClientOnlySettings);
        _version = snap.GetProperty("version").GetInt64();
        _base = RecordSync.Rows(db, RecordSync.WriteJson);
        _clientOnly = RecordSync.ClientOnly(db.Settings);
        PendingCount = 0;
        return db;
    }

    private string? _clientOnly;

    // ── IStoreBackend ──────────────────────────────────────────

    public AppDatabase Load() => Db;

    /// <summary>Sends the rows changed since the last exchange (UI context; returns at once).</summary>
    public void Save(AppDatabase db)
    {
        var co = RecordSync.ClientOnly(db.Settings);
        if (co != _clientOnly) { _clientOnly = co; ClientOnlySettings = co; ClientSettingsChanged?.Invoke(db.Settings); }
        _dirty = true;
        if (_sending) return;
        _sending = true;
        _send = SendLoopAsync();
    }

    /// <summary>Completes when everything saved so far has been sent (or the attempt failed and waits).</summary>
    public async Task FlushAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            var t = await _ui.InvokeAsync(() => _send).ConfigureAwait(false);
            await t.ConfigureAwait(false);
            if (!await _ui.InvokeAsync(() => _sending).ConfigureAwait(false)) return;
        }
    }

    private List<RowChange> Pending()
    {
        var now = RecordSync.Rows(Db, RecordSync.WriteJson);
        return RecordSync.Diff(_base, now).Select(c => c with { BaseVersion = _versions.GetValueOrDefault((c.Table, c.Key)) }).ToList();
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (true)
            {
                var batch = await _ui.InvokeAsync(() => { _dirty = false; var p = Pending(); SetPending(p.Count); return p; }).ConfigureAwait(false);
                if (batch.Count == 0) return;
                HttpResponseMessage r;
                try { r = await Http.PutAsJsonAsync("/api/records", new { changes = batch }).ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    await _ui.InvokeAsync(() => { SetConnected(false); ScheduleRetry(); }).ConfigureAwait(false);
                    return;
                }
                using (r)
                {
                    if (r.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        // The session is gone, not the edit: it waits for the user to sign in again.
                        await _ui.InvokeAsync(Expired).ConfigureAwait(false);
                        return;
                    }
                    if (!r.IsSuccessStatusCode)
                    {
                        // Refused (permissions, bad data): the server's state wins, the app's edit is dropped and reported.
                        await QuietSyncAsync(full: true, force: batch.Select(c => (c.Table, c.Key)).ToHashSet()).ConfigureAwait(false);
                        await _ui.InvokeAsync(() => Conflicts?.Invoke(batch)).ConfigureAwait(false);
                        return;
                    }
                    var body = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false);
                    var refused = body.GetProperty("conflicts").EnumerateArray().Select(c => (c.GetProperty("table").GetString()!, c.GetProperty("key").GetString()!)).ToHashSet();
                    await _ui.InvokeAsync(() =>
                    {
                        SetConnected(true);
                        foreach (var c in batch.Where(c => !refused.Contains((c.Table, c.Key)))) SetBase(c.Table, c.Key, c.Json);
                    }).ConfigureAwait(false);
                    await QuietSyncAsync().ConfigureAwait(false);   // versions of the rows just sent, and the server's rows for the refused ones
                    if (refused.Count > 0)
                    {
                        var (lost, retry) = await _ui.InvokeAsync(() =>
                        {
                            var still = Pending().Select(c => (c.Table, c.Key)).ToHashSet();
                            var refusedRows = batch.Where(c => refused.Contains((c.Table, c.Key))).ToList();
                            return (refusedRows.Where(c => !still.Contains((c.Table, c.Key))).ToList(), refusedRows.Any(c => still.Contains((c.Table, c.Key))));
                        }).ConfigureAwait(false);
                        if (lost.Count > 0) await _ui.InvokeAsync(() => Conflicts?.Invoke(lost)).ConfigureAwait(false);
                        if (retry) { await _ui.InvokeAsync(() => _dirty = true).ConfigureAwait(false); }
                    }
                }
                if (!await _ui.InvokeAsync(() => _dirty).ConfigureAwait(false)) return;
            }
        }
        finally
        {
            await _ui.InvokeAsync(() => { _sending = false; SetPending(Pending().Count); }).ConfigureAwait(false);
        }
    }

    /// <summary>After the connection returns: catch up with the server, then send what waited.</summary>
    public async Task RetryAsync()
    {
        if (_disposed) { _ui.Post(() => _retry.Stop()); return; }
        if (SessionExpired) return;
        try
        {
            await SyncAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return; }
        await StartHubIfClosedAsync().ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (_connected && _hub?.State != HubConnectionState.Disconnected) { _retry.Stop(); NextRetryAt = null; StateChanged?.Invoke(); }
            if (!_sending && Pending().Count > 0) { _sending = true; _send = SendLoopAsync(); }
        }).ConfigureAwait(false);
        await FlushAsync().ConfigureAwait(false);
    }

    // ── Rows from the server ───────────────────────────────────

    /// <summary>Applies the rows changed on the server since the last known version (a full reload when the log is too short).</summary>
    public Task SyncAsync(bool full = false) => SyncAsync(full, null);

    private async Task SyncAsync(bool full, ISet<(string, string)>? force)
    {
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!full)
            {
                using var r = await Http.GetAsync($"/api/records?since={_version}").ConfigureAwait(false);
                if (r.StatusCode == HttpStatusCode.Gone) full = true;
                else
                {
                    r.EnsureSuccessStatusCode();
                    var body = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false);
                    await _ui.InvokeAsync(() => { SetConnected(true); ApplyChanges(body); }).ConfigureAwait(false);
                }
            }
            if (full)
            {
                var snap = await Http.GetFromJsonAsync<JsonElement>("/api/db").ConfigureAwait(false);
                await _ui.InvokeAsync(() => { SetConnected(true); ApplySnapshot(snap, force); }).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            await _ui.InvokeAsync(() => { if (Unauthorized(ex)) Expired(); else { SetConnected(false); ScheduleRetry(); } }).ConfigureAwait(false);
            throw;
        }
        finally { _syncGate.Release(); }
    }

    private async Task QuietSyncAsync(bool full = false, ISet<(string, string)>? force = null)
    {
        try { await SyncAsync(full, force).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { /* offline: the retry timer catches up */ }
    }

    private void ApplyChanges(JsonElement body)
    {
        var any = false;
        foreach (var c in body.GetProperty("changes").EnumerateArray())
        {
            var table = c.GetProperty("table").GetString()!;
            var key = c.GetProperty("key").GetString()!;
            var data = c.GetProperty("data");
            ApplyRow(table, key, data.ValueKind == JsonValueKind.Null ? null : data.GetRawText(), c.GetProperty("v").GetInt64());
            any = true;
        }
        _version = Math.Max(_version, body.GetProperty("version").GetInt64());
        if (any) { SetPending(Pending().Count); DataChanged?.Invoke(); }
    }

    /// <summary>
    /// Full reload into the same objects, merged three ways with the app's unsent edits: an edit whose server row still equals
    /// the app's base is kept and sent again with the server's current version (after a server restart every version is new,
    /// so versions alone cannot tell); an edit whose row changed on the server meanwhile loses to the server and is reported.
    /// Rows in <paramref name="force"/> (refused by the server) always take the server's copy.
    /// </summary>
    private void ApplySnapshot(JsonElement snap, ISet<(string, string)>? force = null)
    {
        var pending = Pending().ToDictionary(c => (c.Table, c.Key), c => c.Json);
        var bases = _base.SelectMany(t => t.Value.Select(r => (Id: (t.Key, r.Key), r.Json))).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Last().Json);
        var lost = new List<RowChange>();
        var tables = snap.GetProperty("tables");
        var seen = new HashSet<(string, string)>();
        foreach (var t in tables.EnumerateObject())
            foreach (var r in t.Value.EnumerateArray())
            {
                var key = r.GetProperty("key").GetString()!;
                var id = (t.Name, key);
                seen.Add(id);
                var data = r.GetProperty("data").GetRawText();
                var version = r.GetProperty("v").GetInt64();
                if (force?.Contains(id) != true && pending.TryGetValue(id, out var mine))
                {
                    if (bases.TryGetValue(id, out var was) && ClientForm(t.Name, key, data) == was) { _versions[id] = version; continue; }
                    lost.Add(new RowChange(t.Name, key, mine));
                }
                ApplyRow(t.Name, key, data, version);
            }
        foreach (var t in LocalStore.Tables)
            foreach (var key in t.Get(Db).Cast<object>().Select(t.Key).Where(k => !seen.Contains((t.Name, k))).ToList())
            {
                var id = (t.Name, key);
                var addedHere = !bases.ContainsKey(id) && pending.ContainsKey(id);
                if (addedHere && force?.Contains(id) != true) continue;   // created in the app, not sent yet
                if (pending.TryGetValue(id, out var mine) && !addedHere) lost.Add(new RowChange(t.Name, key, mine));
                ApplyRow(t.Name, key, null, 0);
            }
        // Rows deleted in the app that the server no longer has either: nothing left to send.
        foreach (var id in bases.Keys.Where(id => !seen.Contains(id)).ToList()) { _versions.Remove(id); SetBase(id.Item1, id.Item2, null); }
        _version = snap.GetProperty("version").GetInt64();
        SetPending(Pending().Count);
        DataChanged?.Invoke();
        if (lost.Count > 0) Conflicts?.Invoke(lost);
    }

    /// <summary>A server row in the form the app keeps as its base (what <see cref="ApplyRow"/> would leave in the app).</summary>
    private static string? ClientForm(string table, string key, string json)
    {
        var scratch = new AppDatabase();
        RecordSync.Apply(scratch, new RowChange(table, key, json));
        return RecordSync.RowJson(scratch, table, key);
    }

    private void ApplyRow(string table, string key, string? json, long version)
    {
        RecordSync.Apply(Db, new RowChange(table, key, json));
        if (json == null) { _versions.Remove((table, key)); SetBase(table, key, null); return; }
        _versions[(table, key)] = version;
        // The base is the row as the app now holds it, so the applied row does not look like a local edit.
        SetBase(table, key, RecordSync.RowJson(Db, table, key));
    }

    private void SetBase(string table, string key, string? json)
    {
        if (!_base.TryGetValue(table, out var rows)) _base[table] = rows = new();
        var i = rows.FindIndex(r => r.Key == key);
        if (json == null) { if (i >= 0) rows.RemoveAt(i); }
        else if (i >= 0) rows[i] = new Row(key, json);
        else rows.Add(new Row(key, json));
    }

    private void ApplyLive(JsonElement states)
    {
        if (states.ValueKind != JsonValueKind.Array) return;
        var devices = Db.Devices.GroupBy(d => d.Host).ToDictionary(g => g.Key, g => g.First());
        foreach (var s in states.EnumerateArray())
            if (devices.TryGetValue(s.GetProperty("host").GetString() ?? "", out var d))
                RecordSync.ApplyLive(d, s.GetProperty("live").GetString()!);
        LiveChanged?.Invoke();
    }

    private void SetConnected(bool value)
    {
        if (_connected == value) return;
        _connected = value;
        StateChanged?.Invoke();
    }

    private void SetPending(int count)
    {
        if (PendingCount == count) return;
        PendingCount = count;
        StateChanged?.Invoke();
    }

    // ── Calls used by the app ──────────────────────────────────

    /// <summary>These reads are made by screens on the UI thread: without a connection they answer empty at once, and a server
    /// that does not answer holds the window for <see cref="ScreenReadTimeout"/> at most, never the client's 30 s.</summary>
    private static readonly TimeSpan ScreenReadTimeout = TimeSpan.FromSeconds(5);

    private T Blocking<T>(Func<CancellationToken, Task<T>> call, T empty)
    {
        if (!_connected || _disposed) return empty;
        try
        {
            return Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(ScreenReadTimeout);
                return await call(cts.Token).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or ObjectDisposedException) { return empty; }
    }

    private T Get<T>(string url, T empty) => Blocking(async ct => (await Http.GetFromJsonAsync<T>(url, Web, ct).ConfigureAwait(false)) ?? empty, empty);

    private static string Q(DateTime t) => Uri.EscapeDataString(t.ToString("O"));
    private static string Q(string? s) => Uri.EscapeDataString(s ?? "");
    /// <summary>"&name=value" for a filter that is set; nothing for an empty one (the server treats "" as a filter).</summary>
    private static string Opt(string name, string? value) => string.IsNullOrEmpty(value) ? "" : $"&{name}={Uri.EscapeDataString(value)}";

    /// <summary>A secret kept on the server, for a connection the app opens itself (logged on the server).</summary>
    public string UnprotectRemote(string cipher) => Blocking(async ct =>
    {
        using var r = await Http.PostAsJsonAsync("/api/secrets/unprotect", new { cipher }, ct).ConfigureAwait(false);
        if (!r.IsSuccessStatusCode) return "";
        return (await r.Content.ReadFromJsonAsync<JsonElement>(Web, ct).ConfigureAwait(false)).GetProperty("plain").GetString() ?? "";
    }, "");

    public List<MetricSample> Range(string host, DateTime from, DateTime to) => Get($"/api/history/range?host={Q(host)}&from={Q(from)}&to={Q(to)}", new List<MetricSample>());
    public List<MetricSample> Query(string host, TimeSpan window, int maxPoints) => Get($"/api/history/query?host={Q(host)}&minutes={(int)Math.Ceiling(window.TotalMinutes)}&maxPoints={maxPoints}", new List<MetricSample>());
    public Availability AvailabilityOf(string host, DateTime from, DateTime to) => Get($"/api/history/availability?host={Q(host)}&from={Q(from)}&to={Q(to)}", new Availability(0, 0));
    public List<EventEntry> Events(DateTime from, DateTime to, string? host, string? kind, string? client, string? search, int limit) =>
        Get($"/api/history/events?from={Q(from)}&to={Q(to)}{Opt("host", host)}{Opt("kind", kind)}{Opt("client", client)}{Opt("search", search)}&limit={limit}", new List<EventEntry>());
    public List<HistoryStore.Sighting> FindSightings(string? mac, string? ip, string? name, int limit) =>
        Get($"/api/history/sightings?limit={limit}{Opt("mac", mac)}{Opt("ip", ip)}{Opt("name", name)}", new List<HistoryStore.Sighting>());
    public List<UsageRow> Usage(string host, DateTime from, DateTime to) =>
        Get($"/api/history/usage?host={Q(host)}&from={Q(from)}&to={Q(to)}", new List<UsageRow>());
    public FlowReport Flows(string host, DateTime from, DateTime to) =>
        Get($"/api/history/flows?host={Q(host)}&from={Q(from)}&to={Q(to)}", FlowReport.Empty);
    public List<SpeedResult> SpeedTests(TimeSpan window) =>
        Get($"/api/history/speedtests?minutes={(int)Math.Ceiling(window.TotalMinutes)}", new List<SpeedResult>());
    public List<QualitySample> Quality(string target, TimeSpan window, int maxPoints) =>
        Get($"/api/history/quality?target={Q(target)}&minutes={(int)Math.Ceiling(window.TotalMinutes)}&maxPoints={maxPoints}", new List<QualitySample>());

    /// <summary>Configuration backups of a device on the server (name, size, time).</summary>
    public List<RemoteConfigFile> ConfigFiles(string host) => Get($"/api/configs/{Uri.EscapeDataString(host)}", new List<RemoteConfigFile>());
    public string ConfigText(string host, string name) => Blocking(ct => Http.GetStringAsync($"/api/configs/{Uri.EscapeDataString(host)}/{Uri.EscapeDataString(name)}", ct), "");

    /// <summary>Any GET of the server API (license, security page).</summary>
    public Task<JsonElement> GetJsonAsync(string url) => Http.GetFromJsonAsync<JsonElement>(url, Web);
    public async Task<string?> PostAsync(string url, object? body = null)
    {
        using var r = body == null ? await Http.PostAsync(url, null).ConfigureAwait(false) : await Http.PostAsJsonAsync(url, body).ConfigureAwait(false);
        if (r.IsSuccessStatusCode) return null;
        try { return (await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false)).GetProperty("error").GetString(); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return $"HTTP {(int)r.StatusCode}"; }
    }

    /// <summary>POST that returns the status and the JSON answer (empty object when there is none).</summary>
    public async Task<(int Status, JsonElement Json)> PostWithStatusAsync(string url, object? body = null)
    {
        using var r = body == null ? await Http.PostAsync(url, null).ConfigureAwait(false) : await Http.PostAsJsonAsync(url, body).ConfigureAwait(false);
        JsonElement json;
        try { json = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { json = JsonDocument.Parse("{}").RootElement; }
        return ((int)r.StatusCode, json);
    }

    /// <summary>POST with a JSON answer; a refusal throws with the server's message.</summary>
    public async Task<JsonElement> PostForJsonAsync(string url, object body)
    {
        using var r = await Http.PostAsJsonAsync(url, body).ConfigureAwait(false);
        var json = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false);
        if (r.IsSuccessStatusCode) return json;
        throw new HttpRequestException(json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e.GetString() : $"HTTP {(int)r.StatusCode}");
    }

    public async Task<string?> DeleteAsync(string url)
    {
        using var r = await Http.DeleteAsync(url).ConfigureAwait(false);
        return r.IsSuccessStatusCode ? null : $"HTTP {(int)r.StatusCode}";
    }

    /// <summary>"Pobierz teraz": the server backs the device up; the backup rows arrive as changes.</summary>
    public async Task<ConfigBackup.Outcome> BackupAsync(string host)
    {
        try
        {
            using var r = await Http.PostAsync($"/api/devices/{Uri.EscapeDataString(host)}/backup", null).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) return new(false, 0, null, r.StatusCode == HttpStatusCode.Forbidden ? L.T("Brak uprawnień do tej operacji.") : $"HTTP {(int)r.StatusCode}");
            var o = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false);
            await QuietSyncAsync().ConfigureAwait(false);
            return new(o.GetProperty("changed").GetBoolean(), o.GetProperty("versions").GetInt32(), null,
                o.GetProperty("error").ValueKind == JsonValueKind.String ? o.GetProperty("error").GetString() : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(false, 0, null, L.T($"Brak połączenia z serwerem Rackline: {ex.Message}"));
        }
    }

    /// <summary>The server's license (Ustawienia → Licencja shows it; limits in the app follow it).</summary>
    public string? LicenseMachineId { get; private set; }
    public bool LicenseHasKey { get; private set; }
    public bool LicenseCanStartTrial { get; private set; }

    public async Task RefreshLicenseAsync()
    {
        var lic = await GetJsonAsync("/api/license").ConfigureAwait(false);
        LicenseMachineId = lic.GetProperty("machineId").GetString();
        LicenseHasKey = lic.GetProperty("hasKey").GetBoolean();
        LicenseCanStartTrial = lic.GetProperty("canStartTrial").GetBoolean();
        var state = Licensing.FromServer(lic.GetProperty("tierId").GetString() ?? "", lic.GetProperty("trial").GetBoolean(), lic.GetProperty("status").GetString() ?? "",
            lic.GetProperty("problem").ValueKind == JsonValueKind.String ? lic.GetProperty("problem").GetString() : null,
            lic.GetProperty("maxDevices").GetInt32(), lic.GetProperty("maxUsers").GetInt32());
        await _ui.InvokeAsync(() => Licensing.Remote = state).ConfigureAwait(false);
    }

    /// <summary>Moves a database to the server: with the one-time setup code (empty server) or an administrator's session.
    /// Returns the server's report, or the error text.</summary>
    public async Task<(JsonElement? Report, string? Error)> MigrateAsync(string payloadJson, string? setupCode)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/migrate") { Content = new StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json") };
        if (setupCode is { Length: > 0 }) req.Headers.Add("X-Rackline-Setup", setupCode.Trim());
        using var r = await Http.SendAsync(req).ConfigureAwait(false);
        if (r.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            return (null, L.T($"Baza z kopiami konfiguracji jest za duża dla serwera ({payloadJson.Length / (1024 * 1024)} MB). Usuń stare kopie konfiguracji i spróbuj ponownie."));
        JsonElement body;
        try { body = await r.Content.ReadFromJsonAsync<JsonElement>(Web).ConfigureAwait(false); }
        catch (JsonException) { body = default; }
        if (r.IsSuccessStatusCode && body.ValueKind == JsonValueKind.Object) return (body, null);
        return (null, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString() : $"HTTP {(int)r.StatusCode}");
    }

    /// <summary>The JSON body of a migration: the database (secrets readable by the server) and the configuration backups.</summary>
    public static string MigrationBody(AppDatabase db, IEnumerable<(string Host, string Name, string Text)> configs) =>
        "{\"db\":" + MigrationPayload.Serialize(db) + ",\"configs\":" + JsonSerializer.Serialize(configs.Select(c => new { host = c.Host, name = c.Name, text = c.Text })) + "}";

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        // First: SignalR's Closed event below and requests still in flight must not restart the retry timer.
        _disposed = true;
        _ui.Post(() => _retry.Stop());
        if (_hub != null) { try { await _hub.DisposeAsync().ConfigureAwait(false); } catch (Exception) { /* closing */ } }
        if (Token != null)
        {
            try { using var _ = await _http.PostAsync("/api/logout", null).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException) { }
        }
        _http.CancelPendingRequests();
        _http.Dispose();
    }
}

public sealed record RemoteConfigFile(string Name, long Size, DateTime Time);

/// <summary>Secrets in the app connected to the server: new ones go to the server as "new1:" (it encrypts them), stored
/// ones ("srv1:") are read from the server when the app opens a connection itself.</summary>
public sealed class RemoteProtector : ISecretProtector
{
    private readonly RemoteBackend _backend;
    public RemoteProtector(RemoteBackend backend) => _backend = backend;

    public string? Protect(string? plain) => string.IsNullOrEmpty(plain) ? null : RecordSync.NewSecret(plain);

    public string Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return "";
        if (RecordSync.IsNewSecret(cipher)) return RecordSync.ReadNewSecret(cipher);
        if (!cipher.StartsWith(AesGcmProtector.Prefix, StringComparison.Ordinal)) return "";
        try { return _backend.UnprotectRemote(cipher); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return ""; }
    }
}
