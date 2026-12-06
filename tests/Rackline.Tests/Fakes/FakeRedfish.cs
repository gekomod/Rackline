using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rackline.Tests.Fakes;

/// <summary>
/// Minimal Redfish service for firmware updates over HTTP: service root, system, manager, UpdateService with
/// MultipartHttpPushUri and/or Dell's HttpPushUri, FirmwareInventory (ETag, optional $expand) and a task/job whose
/// states are served one per GET. Records uploads and SimpleUpdate bodies.
/// </summary>
public sealed class FakeRedfish : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public string BaseUrl => $"http://localhost:{Port}";

    public string Manufacturer { get; set; } = "Dell Inc.";
    public string Model { get; set; } = "PowerEdge R640";
    public int? DellSystemId { get; set; } = 1814;
    public string ManagerModel { get; set; } = "14G Monolithic";
    public string ManagerFirmware { get; set; } = "6.10.30.00";
    public string? MultipartUri { get; set; } = "/redfish/v1/UpdateService/MultipartUpload";
    public string? PushUri { get; set; } = "/redfish/v1/UpdateService/FirmwareInventory";
    public bool Expand { get; set; } = true;
    public string ETag { get; set; } = "W/\"1234\"";
    public List<string> Inventory { get; } = new();
    /// <summary>JSON bodies of the task, one per GET; the last one repeats. "404" answers Not Found, "down" drops the connection.</summary>
    public List<string> TaskStates { get; } = new();
    public string TaskPath { get; set; } = "/redfish/v1/TaskService/Tasks/JID_100";
    public string UploadError { get; set; } = "";

    public sealed record Part(string Name, string? FileName, string ContentType, byte[] Data) { public string Text => Encoding.UTF8.GetString(Data); }
    public sealed record Upload(string Path, Dictionary<string, string> Headers, List<Part> Parts);
    public List<Upload> Uploads { get; } = new();
    public List<string> SimpleUpdates { get; } = new();
    public List<string> Resets { get; } = new();
    private int _taskReads;

    public FakeRedfish()
    {
        for (var attempt = 0; ; attempt++)
        {
            Port = Random.Shared.Next(20000, 40000);
            try { _listener.Prefixes.Clear(); _listener.Prefixes.Add($"http://localhost:{Port}/"); _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { }
        }
        _ = Task.Run(Loop);
    }

    public void DellInventory(params (string Id, string Name, string Version)[] items)
    {
        foreach (var (id, name, version) in items)
            Inventory.Add(JsonSerializer.Serialize(new Dictionary<string, object> { ["@odata.id"] = "/redfish/v1/UpdateService/FirmwareInventory/" + id, ["Id"] = id, ["Name"] = name, ["Version"] = version, ["Updateable"] = true }));
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext c;
            try { c = await _listener.GetContextAsync(); } catch { return; }
            try
            {
                if (!Handle(c)) { c.Response.Abort(); continue; }
            }
            catch { c.Response.StatusCode = 500; }
            try { c.Response.Close(); } catch { }
        }
    }

    private static void Json(HttpListenerContext c, string body, int status = 200)
    {
        c.Response.StatusCode = status;
        c.Response.ContentType = "application/json";
        var b = Encoding.UTF8.GetBytes(body);
        c.Response.OutputStream.Write(b);
    }

    private static string Ref(string path) => $"{{\"@odata.id\":\"{path}\"}}";

    private bool Handle(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath.TrimEnd('/');
        var query = c.Request.Url.Query;
        var method = c.Request.HttpMethod;
        if (method == "GET")
        {
            switch (path)
            {
                case "/redfish/v1": Json(c, $"{{\"Systems\":{Ref("/redfish/v1/Systems")},\"Managers\":{Ref("/redfish/v1/Managers")},\"UpdateService\":{Ref("/redfish/v1/UpdateService")}}}"); return true;
                case "/redfish/v1/Systems": Json(c, $"{{\"Members\":[{Ref("/redfish/v1/Systems/System.Embedded.1")}]}}"); return true;
                case "/redfish/v1/Systems/System.Embedded.1":
                    var oem = DellSystemId is int id ? $",\"Oem\":{{\"Dell\":{{\"DellSystem\":{{\"SystemID\":{id}}}}}}}" : "";
                    Json(c, $"{{\"Manufacturer\":\"{Manufacturer}\",\"Model\":\"{Model}\",\"PowerState\":\"On\",\"Actions\":{{\"#ComputerSystem.Reset\":{{\"target\":\"/redfish/v1/Systems/System.Embedded.1/Actions/ComputerSystem.Reset\",\"ResetType@Redfish.AllowableValues\":[\"On\",\"GracefulRestart\",\"ForceRestart\"]}}}}{oem}}}");
                    return true;
                case "/redfish/v1/Managers": Json(c, $"{{\"Members\":[{Ref("/redfish/v1/Managers/1")}]}}"); return true;
                case "/redfish/v1/Managers/1": Json(c, $"{{\"Model\":\"{ManagerModel}\",\"FirmwareVersion\":\"{ManagerFirmware}\"}}"); return true;
                case "/redfish/v1/UpdateService":
                    var props = new List<string> { $"\"FirmwareInventory\":{Ref("/redfish/v1/UpdateService/FirmwareInventory")}",
                        "\"Actions\":{\"#UpdateService.SimpleUpdate\":{\"target\":\"/redfish/v1/UpdateService/Actions/UpdateService.SimpleUpdate\"}}" };
                    if (MultipartUri != null) props.Add($"\"MultipartHttpPushUri\":\"{MultipartUri}\"");
                    if (PushUri != null) props.Add($"\"HttpPushUri\":\"{PushUri}\"");
                    Json(c, "{" + string.Join(",", props) + "}");
                    return true;
                case "/redfish/v1/UpdateService/FirmwareInventory":
                    c.Response.Headers["ETag"] = ETag;
                    var expanded = Expand && query.Contains("expand");
                    var members = Inventory.Select(i => expanded ? i : Ref(JsonDocument.Parse(i).RootElement.GetProperty("@odata.id").GetString()!));
                    Json(c, $"{{\"Members\":[{string.Join(",", members)}],\"Members@odata.count\":{Inventory.Count}}}");
                    return true;
            }
            if (path.StartsWith("/redfish/v1/UpdateService/FirmwareInventory/"))
            {
                var item = Inventory.FirstOrDefault(i => JsonDocument.Parse(i).RootElement.GetProperty("@odata.id").GetString() == path);
                if (item == null) { Json(c, "{}", 404); return true; }
                Json(c, item);
                return true;
            }
            if (path == TaskPath)
            {
                var state = TaskStates.Count == 0 ? "{\"TaskState\":\"Completed\"}" : TaskStates[Math.Min(_taskReads, TaskStates.Count - 1)];
                _taskReads++;
                if (state == "down") return false;
                if (state == "404") { Json(c, "{}", 404); return true; }
                Json(c, state);
                return true;
            }
            Json(c, "{}", 404);
            return true;
        }
        if (method == "POST")
        {
            if (path == "/redfish/v1/UpdateService/Actions/UpdateService.SimpleUpdate")
            {
                SimpleUpdates.Add(new StreamReader(c.Request.InputStream).ReadToEnd());
                c.Response.Headers["Location"] = TaskPath;
                Json(c, "{}", 202);
                return true;
            }
            if (path.EndsWith("/Actions/ComputerSystem.Reset"))
            {
                Resets.Add(new StreamReader(c.Request.InputStream).ReadToEnd());
                Json(c, "{}", 204);
                return true;
            }
            if (path == MultipartUri || path == PushUri)
            {
                var headers = c.Request.Headers.AllKeys.Where(k => k != null).ToDictionary(k => k!, k => c.Request.Headers[k]!);
                using var ms = new MemoryStream();
                c.Request.InputStream.CopyTo(ms);
                Uploads.Add(new Upload(path, headers, ParseMultipart(c.Request.ContentType ?? "", ms.ToArray())));
                if (UploadError.Length > 0) { Json(c, UploadError, 400); return true; }
                if (path == PushUri && path != MultipartUri)
                {
                    if (!headers.TryGetValue("If-Match", out var m) || m != ETag) { Json(c, "{\"error\":{\"message\":\"ETag mismatch\"}}", 412); return true; }
                    c.Response.Headers["Location"] = "/redfish/v1/UpdateService/FirmwareInventory/Available-159-2.29.3";
                    Json(c, "{\"Id\":\"Available-159-2.29.3\"}", 201);
                    return true;
                }
                c.Response.Headers["Location"] = TaskPath;
                Json(c, "{}", 202);
                return true;
            }
        }
        Json(c, "{}", 405);
        return true;
    }

    private static List<Part> ParseMultipart(string contentType, byte[] body)
    {
        var parts = new List<Part>();
        var b = Regex.Match(contentType, "boundary=\"?([^\";]+)\"?").Groups[1].Value;
        if (b.Length == 0) return parts;
        var text = Encoding.Latin1.GetString(body);
        foreach (var chunk in text.Split("--" + b))
        {
            var sep = chunk.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (sep < 0) continue;
            var head = chunk[..sep];
            var data = chunk[(sep + 4)..];
            if (data.EndsWith("\r\n")) data = data[..^2];
            var name = Regex.Match(head, "name=\"?([^\";\r\n]+)\"?").Groups[1].Value;
            var file = Regex.Match(head, "filename=\"?([^\";\r\n]+)\"?") is { Success: true } f ? f.Groups[1].Value : null;
            var type = Regex.Match(head, "Content-Type:\\s*([^\r\n]+)", RegexOptions.IgnoreCase).Groups[1].Value;
            parts.Add(new Part(name, file, type, Encoding.Latin1.GetBytes(data)));
        }
        return parts;
    }

    public void Dispose() { _cts.Cancel(); try { _listener.Stop(); _listener.Close(); } catch { } }
}
