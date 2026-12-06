using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rackline.Infrastructure;

namespace Rackline.Services.Firmware;

/// <summary>How the controller accepts a package: DMTF multipart push, Dell's HttpPushUri + SimpleUpdate (iDRAC8, iDRAC9 &lt; 4.00), or not through Redfish.</summary>
public enum FwMethod { None, Multipart, DellPush }

public sealed record FwController(string Vendor, string Manufacturer, string Model, string? SystemId, string ControllerName, string ControllerVersion,
    FwMethod Method, string? UploadUri, string SimpleUpdateUri, IReadOnlyList<FwInstalled> Items);

public enum FwTaskState { Running, Scheduled, Done, Failed, Unknown }

public sealed record FwTaskStatus(FwTaskState State, int? Percent, string Message);

public interface IFirmwareService
{
    Task<FwController> ReadAsync(CancellationToken ct);
    /// <summary>Uploads the package and starts the update; returns the path of the task / job to follow.</summary>
    Task<string> StartAsync(FwController c, string file, bool applyNow, IProgress<long>? progress, CancellationToken ct);
    Task<FwTaskStatus> TaskAsync(string path, CancellationToken ct);
    /// <summary>Graceful restart of the server (installs updates scheduled for the next boot).</summary>
    Task RestartServerAsync(CancellationToken ct);
}

/// <summary>Firmware inventory and package install through the server's Redfish service (Dell iDRAC, HPE iLO, Lenovo XCC, Supermicro).</summary>
public sealed class FirmwareService : IFirmwareService
{
    private readonly Func<Redfish> _open;
    public FirmwareService(Func<Redfish> open) => _open = open;

    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(5);

    private static string S(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static JsonElement O(JsonElement e, params string[] path)
    {
        foreach (var p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return default;
        return e;
    }
    private static string? Link(JsonElement e, string n) => S(O(e, n), "@odata.id") is { Length: > 0 } l ? l : null;

    /// <summary>Reads get 30 s even though the client allows an hour for package uploads.</summary>
    public static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private static async Task<Redfish.Response> Read(Redfish rf, string path, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ReadTimeout);
        try { return await rf.SendAsync(HttpMethod.Get, path, null, cts.Token); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        { throw new RestException(L.T($"Kontroler nie odpowiedział w {ReadTimeout.TotalSeconds:0} s (Redfish)."), ex) { Unreachable = true }; }
    }

    private static async Task<JsonElement> Get(Redfish rf, string path, CancellationToken ct)
    {
        var r = await Read(rf, path, ct);
        if (!r.Ok) throw new RestException(L.T($"Redfish: {Redfish.ErrorText(r)} dla {path}."));
        return r.Json;
    }

    private static async Task<(string? Path, JsonElement Item)> First(Redfish rf, string? collection, CancellationToken ct)
    {
        if (collection == null) return (null, default);
        var c = await Get(rf, collection, ct);
        return O(c, "Members") is { ValueKind: JsonValueKind.Array } m && m.GetArrayLength() > 0 && S(m[0], "@odata.id") is { Length: > 0 } p ? (p, await Get(rf, p, ct)) : (null, default);
    }

    private static bool IsHpe(string manufacturer) =>
        manufacturer.Contains("HPE", StringComparison.OrdinalIgnoreCase) || manufacturer.Contains("Hewlett", StringComparison.OrdinalIgnoreCase)
        || manufacturer.Trim().Equals("HP", StringComparison.OrdinalIgnoreCase) || manufacturer.StartsWith("HP ", StringComparison.OrdinalIgnoreCase);

    public async Task<FwController> ReadAsync(CancellationToken ct)
    {
        using var rf = _open();
        var root = await Get(rf, "/redfish/v1", ct);
        var (sysPath, sys) = await First(rf, Link(root, "Systems"), ct);
        var (_, mgr) = await First(rf, Link(root, "Managers"), ct);
        var manufacturer = S(sys, "Manufacturer");
        var vendor = manufacturer.Contains("Dell", StringComparison.OrdinalIgnoreCase) ? "dell" : IsHpe(manufacturer) ? "hpe" : "other";
        string? systemId = O(sys, "Oem", "Dell", "DellSystem", "SystemID") is { ValueKind: JsonValueKind.Number } sid && sid.TryGetInt32(out var n) ? DellCatalog.SystemIdHex(n) : null;
        var controller = vendor == "dell" ? "iDRAC" : S(mgr, "Model") is { Length: > 0 } mm ? mm : vendor == "hpe" ? "iLO" : "kontroler BMC";

        // iLO 4 (Gen9) has no UpdateService: versions only, from its OEM inventory below.
        var usPath = Link(root, "UpdateService");
        var us = usPath != null ? await Get(rf, usPath, ct) : default;
        var multipart = S(us, "MultipartHttpPushUri");
        var push = S(us, "HttpPushUri");
        var simple = S(O(us, "Actions", "#UpdateService.SimpleUpdate"), "target") is { Length: > 0 } t ? t : (usPath ?? "/redfish/v1/UpdateService") + "/Actions/UpdateService.SimpleUpdate";
        var (method, upload) = multipart.Length > 0 ? (FwMethod.Multipart, multipart)
            // Dell's push target is the inventory collection; iLO 5's /cgi-bin/uploadFile is a different, session-based protocol.
            : push.StartsWith("/redfish/v1/UpdateService/FirmwareInventory", StringComparison.OrdinalIgnoreCase) && vendor == "dell" ? (FwMethod.DellPush, push)
            : (FwMethod.None, (string?)null);

        var items = new List<FwInstalled>();
        if (Link(us, "FirmwareInventory") is { } inv)
        {
            // iDRAC8 and some iLO firmware answer $expand with 4xx/5xx: fall back to the plain collection.
            var expanded = await Read(rf, inv + "?$expand=.($levels=1)", ct);
            var list = expanded.Ok && expanded.Body.TrimStart().StartsWith('{') ? expanded.Json : await Get(rf, inv, ct);
            foreach (var m in O(list, "Members") is { ValueKind: JsonValueKind.Array } arr ? arr.EnumerateArray().Take(150).ToList() : new List<JsonElement>())
            {
                var f = S(m, "Version").Length == 0 && S(m, "Name").Length == 0 && S(m, "@odata.id") is { Length: > 0 } p ? await Get(rf, p, ct) : m;
                var id = S(f, "Id");
                var version = S(f, "Version");
                // Previous-*: rollback copies; Available-*: uploaded but not installed packages (Dell).
                if (version.Length == 0 || id.StartsWith("Previous", StringComparison.OrdinalIgnoreCase) || id.StartsWith("Available", StringComparison.OrdinalIgnoreCase)) continue;
                var name = S(f, "Name") is { Length: > 0 } nm ? nm : id;
                if (items.Any(i => i.Name == name && i.Version == version)) continue;
                var targets = O(f, "Oem", "Hpe", "Targets") is { ValueKind: JsonValueKind.Array } ta
                    ? ta.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()!.ToLowerInvariant() : "").Where(x => x.Length > 0).ToList() : new List<string>();
                items.Add(new FwInstalled(id, name, version, O(f, "Updateable").ValueKind != JsonValueKind.False,
                    vendor == "dell" ? FirmwareMatch.DellComponentId(id, S(f, "SoftwareId")) : "", targets));
            }
        }
        if (items.Count == 0 && vendor == "hpe" && sysPath != null) items.AddRange(await Ilo4Inventory(rf, sys, sysPath, ct));
        return new FwController(vendor, manufacturer, S(sys, "Model"), systemId, controller, S(mgr, "FirmwareVersion"), method, upload, simple, items);
    }

    /// <summary>iLO 4: {system}/FirmwareInventory with Current.{group}[] of Name / VersionString; not installable through Redfish.</summary>
    private static async Task<List<FwInstalled>> Ilo4Inventory(Redfish rf, JsonElement sys, string sysPath, CancellationToken ct)
    {
        var items = new List<FwInstalled>();
        var path = Link(O(sys, "Oem", "Hp", "Links"), "FirmwareInventory") ?? Link(O(sys, "Oem", "Hpe", "Links"), "FirmwareInventory") ?? sysPath.TrimEnd('/') + "/FirmwareInventory";
        var r = await Read(rf, path, ct);
        if (!r.Ok || !r.Body.TrimStart().StartsWith('{') || O(r.Json, "Current") is not { ValueKind: JsonValueKind.Object } current) return items;
        foreach (var group in current.EnumerateObject())
        {
            if (group.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var f in group.Value.EnumerateArray())
            {
                var name = S(f, "Name") is { Length: > 0 } n ? n : group.Name;
                var version = S(f, "VersionString");
                if (version.Length == 0 || items.Any(i => i.Name == name && i.Version == version)) continue;
                items.Add(new FwInstalled(group.Name, name, version, false, "", Array.Empty<string>()));
            }
        }
        return items;
    }

    /// <summary>
    /// multipart/form-data the way BMC parsers expect it: quoted name / filename, no RFC 5987 filename*, unquoted boundary
    /// (.NET's MultipartFormDataContent writes name unquoted, adds filename* and quotes the boundary — iDRAC and iLO reject some of that).
    /// </summary>
    private static MultipartContent Form()
    {
        var boundary = "RacklineBoundary" + Guid.NewGuid().ToString("N");
        var form = new MultipartContent("form-data", boundary);
        form.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        form.Headers.ContentType.Parameters.Add(new NameValueHeaderValue("boundary", boundary));
        return form;
    }

    private static void Part(MultipartContent form, HttpContent content, string name, string? file = null)
    {
        var safe = file == null ? null : new string(file.Select(ch => ch is < ' ' or > '~' or '"' or '\\' ? '_' : ch).ToArray());
        content.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"{name}\"" + (safe != null ? $"; filename=\"{safe}\"" : ""));
        form.Add(content);
    }

    private static StreamContent FileContent(string file, IProgress<long>? progress)
    {
        var stream = new ProgressStream(File.OpenRead(file), progress);
        var content = new StreamContent(stream, 1 << 16);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    public async Task<string> StartAsync(FwController c, string file, bool applyNow, IProgress<long>? progress, CancellationToken ct)
    {
        if (c.Method == FwMethod.None || c.UploadUri == null)
            throw new InvalidOperationException(L.T($"{c.ControllerName} nie przyjmuje pakietów przez Redfish — wgraj pakiet w panelu WWW kontrolera."));
        using var rf = _open();
        var name = Path.GetFileName(file);
        if (c.Method == FwMethod.Multipart)
        {
            using var form = Form();
            var json = JsonSerializer.Serialize(new Dictionary<string, object> { ["Targets"] = Array.Empty<string>(), ["@Redfish.OperationApplyTime"] = applyNow ? "Immediate" : "OnReset" });
            Part(form, new StringContent(json, Encoding.UTF8, "application/json"), "UpdateParameters");
            Part(form, FileContent(file, progress), "UpdateFile", name);
            var r = await rf.SendAsync(HttpMethod.Post, c.UploadUri, form, ct);
            if (!r.Ok) throw new RestException(L.T($"Kontroler odrzucił pakiet: {Redfish.ErrorText(r)}"));
            return TaskOf(r) ?? throw new RestException(L.T("Kontroler przyjął pakiet, ale nie podał zadania do śledzenia — sprawdź kolejkę zadań w panelu."));
        }
        // Dell: upload into the inventory ("Available-…"), then install it with SimpleUpdate.
        var inv = await Read(rf, c.UploadUri, ct);
        if (!inv.Ok || inv.ETag is not { Length: > 0 } etag) throw new RestException(L.T($"iDRAC nie podał znacznika ETag do wgrania pakietu ({Redfish.ErrorText(inv)})."));
        using (var form = Form())
        {
            Part(form, FileContent(file, progress), "file", name);
            var up = await rf.SendAsync(HttpMethod.Post, c.UploadUri, form, ct, ("If-Match", etag));
            if (!up.Ok) throw new RestException(L.T($"iDRAC odrzucił pakiet: {Redfish.ErrorText(up)}"));
            var available = up.Location is { Length: > 0 } loc ? Redfish.PathOf(loc)
                : S(up.Json, "@odata.id") is { Length: > 0 } oid ? oid
                : S(up.Json, "Id") is { Length: > 0 } id ? $"{c.UploadUri.TrimEnd('/')}/{id}"
                : throw new RestException(L.T("iDRAC przyjął pakiet, ale nie podał jego adresu."));
            var body = new StringContent(JsonSerializer.Serialize(new { ImageURI = available }), Encoding.UTF8, "application/json");
            var r = await rf.SendAsync(HttpMethod.Post, c.SimpleUpdateUri, body, ct);
            if (!r.Ok)
            {
                // Leave no orphaned package in the iDRAC inventory.
                try { await rf.SendAsync(HttpMethod.Delete, available, null, ct); } catch (RestException) { }
                throw new RestException(L.T($"iDRAC nie rozpoczął instalacji: {Redfish.ErrorText(r)}"));
            }
            return TaskOf(r) ?? throw new RestException(L.T("iDRAC rozpoczął instalację, ale nie podał zadania — sprawdź kolejkę zadań (Job Queue) w panelu."));
        }
    }

    /// <summary>The Task resource from the body wins over a Location that points at a TaskMonitor; else Location; else any task-like id.</summary>
    private static string? TaskOf(Redfish.Response r)
    {
        var id = "";
        try { if (r.Body.TrimStart().StartsWith('{')) id = S(r.Json, "@odata.id"); } catch (JsonException) { }
        if (id.Contains("/Tasks/", StringComparison.OrdinalIgnoreCase) || id.Contains("/Jobs/", StringComparison.OrdinalIgnoreCase)) return id;
        if (r.Location is { Length: > 0 } l) return Redfish.PathOf(l);
        return id.Contains("Task", StringComparison.OrdinalIgnoreCase) ? id : null;
    }

    private static bool HasState(JsonElement t) => S(t, "TaskState").Length > 0 || S(t, "JobState").Length > 0 || S(O(t, "Oem", "Dell"), "JobState").Length > 0;

    public async Task<FwTaskStatus> TaskAsync(string path, CancellationToken ct)
    {
        using var rf = _open();
        var r = await Read(rf, path, ct);
        if (r.Status == HttpStatusCode.NotFound) throw new FileNotFoundException(L.T("Zadanie zniknęło z kontrolera."), path);
        if (!r.Ok) throw new RestException(L.T($"Redfish: {Redfish.ErrorText(r)} dla {path}."));
        var t = r.Json;
        var status = Parse(t);
        // A TaskMonitor answers 202 while the task runs and the operation's own response (no task state) once it has finished.
        return HasState(t) || status.State != FwTaskState.Running ? status
            : r.Status == HttpStatusCode.Accepted ? status : status with { State = FwTaskState.Done };
    }

    /// <summary>DMTF Task (TaskState, TaskStatus, Messages) or Dell Job (JobState, Message), including Dell's Oem.Dell.JobState inside a Task.</summary>
    public static FwTaskStatus Parse(JsonElement t)
    {
        int? pct = O(t, "PercentComplete") is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out var v) ? v : null;
        var messages = O(t, "Messages") is { ValueKind: JsonValueKind.Array } ms ? ms.EnumerateArray().Select(m => S(m, "Message")).Where(m => m.Length > 0).ToList() : new List<string>();
        var message = messages.LastOrDefault() ?? (S(t, "Message") is { Length: > 0 } m1 ? m1 : S(O(t, "Oem", "Dell"), "Message"));
        var job = S(t, "JobState") is { Length: > 0 } j ? j : S(O(t, "Oem", "Dell"), "JobState");
        if (job.Length > 0)
        {
            var state = job switch
            {
                "Completed" => FwTaskState.Done,
                "Failed" or "CompletedWithErrors" or "Cancelled" => FwTaskState.Failed,
                "Scheduled" => FwTaskState.Scheduled,
                _ => FwTaskState.Running,
            };
            return new FwTaskStatus(state, pct, message);
        }
        var critical = S(t, "TaskStatus") == "Critical";
        return new FwTaskStatus(S(t, "TaskState") switch
        {
            "Completed" => critical ? FwTaskState.Failed : FwTaskState.Done,
            "Exception" or "Killed" or "Cancelled" or "Interrupted" => FwTaskState.Failed,
            "Pending" => FwTaskState.Scheduled,
            // iDRAC's job answer without JobState: "Task successfully scheduled."
            "" when message.Contains("successfully scheduled", StringComparison.OrdinalIgnoreCase) => FwTaskState.Scheduled,
            _ => FwTaskState.Running,
        }, pct, message);
    }

    public async Task RestartServerAsync(CancellationToken ct)
    {
        using var rf = _open();
        try
        {
            var sys = await rf.SystemAsync().WaitAsync(ReadTimeout, ct);
            // Never a hard reset behind the user's back: the confirmation promised a restart through the operating system.
            if (!sys.ResetTypes.Contains("GracefulRestart"))
                throw new RestException(L.T("Kontroler nie oferuje łagodnego ponownego uruchomienia (GracefulRestart) — uruchom serwer ponownie z systemu operacyjnego."));
            await rf.ResetAsync(sys, "GracefulRestart").WaitAsync(ReadTimeout, ct);
        }
        catch (TimeoutException ex) { throw new RestException(L.T($"Kontroler nie odpowiedział w {ReadTimeout.TotalSeconds:0} s (Redfish)."), ex) { Unreachable = true }; }
    }

    /// <summary>
    /// Follows the task until it ends. A controller that restarts during its own update drops connections for minutes,
    /// which is tolerated; a state "Scheduled" counts as final only when it stays so for 6 reads (iDRAC jobs pass through it).
    /// </summary>
    public static async Task<FwTaskStatus> WaitAsync(IFirmwareService s, string task, Action<FwTaskStatus> report, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan maxWait, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        var clock = Stopwatch.StartNew();
        var scheduled = 0;
        var seen = false;
        FwTaskStatus last = new(FwTaskState.Running, null, "");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                last = await s.TaskAsync(task, ct);
                seen = true;
                if (last.State is FwTaskState.Done or FwTaskState.Failed) return last;
                scheduled = last.State == FwTaskState.Scheduled ? scheduled + 1 : 0;
                if (scheduled >= 6) return last;
                report(last);
            }
            catch (FileNotFoundException) when (seen)
            {
                return new FwTaskStatus(FwTaskState.Unknown, last.Percent, L.T("Kontroler uruchomił się ponownie i nie ma już zadania — sprawdź wersję na liście."));
            }
            // A restarting controller drops connections, answers 503 / 401 or an HTML page before Redfish is up again.
            catch (Exception ex) when (ex is RestException or JsonException)
            {
                report(last with { Message = L.T("Kontroler nie odpowiada — zwykle uruchamia się ponownie po aktualizacji. Czekam…") });
            }
            if (waited >= maxWait || clock.Elapsed >= maxWait)
                return new FwTaskStatus(FwTaskState.Unknown, last.Percent, L.T($"Aktualizacja nadal trwa po {maxWait.TotalMinutes:0} min — sprawdź kolejkę zadań w panelu kontrolera."));
            await delay(PollEvery, ct);
            waited += PollEvery;
        }
    }
}

/// <summary>Reports bytes read (upload progress).</summary>
internal sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly IProgress<long>? _progress;
    private long _done;
    public ProgressStream(Stream inner, IProgress<long>? progress) { _inner = inner; _progress = progress; }
    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) { var n = _inner.Read(buffer, offset, count); Report(n); return n; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { var n = await _inner.ReadAsync(buffer, ct); Report(n); return n; }
    private long _reported;
    private void Report(int n)
    {
        if (n > 0) _done += n;
        // About every MB and at the end: a progress callback per 64 KB floods the UI thread on a 1 GB package.
        if (_done - _reported >= 1 << 20 || n == 0 && _done != _reported) { _reported = _done; _progress?.Report(_done); }
    }
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
}
