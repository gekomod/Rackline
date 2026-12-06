using System.Text;
using System.Text.Json;
using Rackline.Models;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>Reads RouterOS menus and runs commands: over the REST API for "rest" devices, otherwise the same commands in the CLI over SSH.</summary>
public interface IRouterOs
{
    /// <summary>Every entry of a menu ("ip/firewall/filter"); an error throws — it never looks like an empty menu.</summary>
    Task<List<Dictionary<string, string>>> ListAsync(string menu, CancellationToken ct);

    /// <summary>Runs commands in order; when one fails after others succeeded, the message says the router was partly changed.</summary>
    Task RunAsync(IReadOnlyList<RosOp> ops, CancellationToken ct);

    /// <summary>Runs a diagnostic command (ping, traceroute, torch): rows over REST, the printed text over SSH.</summary>
    Task<RosToolOutput> ToolAsync(RosTool tool, CancellationToken ct);

    /// <summary>Settings of a single-entry menu ("container/config", "caps-man/manager"): REST object, or "key: value" lines of the CLI print.</summary>
    Task<Dictionary<string, string>> GetAsync(string menu, CancellationToken ct);
}

public sealed class RouterOsClient : IRouterOs
{
    private readonly Device _device;
    private readonly CredentialProfile _cred;
    private readonly Action<string> _onCert, _onHostKey;

    public RouterOsClient(Device device, CredentialProfile cred, Action<string> onCert, Action<string> onHostKey)
    {
        _device = device; _cred = cred; _onCert = onCert; _onHostKey = onHostKey;
    }

    private bool Rest => _device.Access == "rest";

    private MikroTikRest Api() => MikroTikRest.For(_device, _cred, (stored, _) => stored == null, _onCert, 20000);

    public async Task<List<Dictionary<string, string>>> ListAsync(string menu, CancellationToken ct)
    {
        if (Rest)
        {
            using var api = Api();
            return Rows(await api.GetAsync(menu, ct));
        }
        var text = await Task.Run(() => Ssh(new[] { $"/{menu.Replace('/', ' ')} print terse show-ids without-paging" }, apply: false), ct);
        return MikroTikPortDriver.ParseTerse(text);
    }

    public async Task<Dictionary<string, string>> GetAsync(string menu, CancellationToken ct)
    {
        if (Rest)
        {
            using var api = Api();
            return Rows(await api.GetAsync(menu, ct)).FirstOrDefault() ?? new();
        }
        var text = await Task.Run(() => Ssh(new[] { $"/{menu.Replace('/', ' ')} print" }, apply: false), ct);
        return MikroTikPortDriver.ParseSettings(text);
    }

    public async Task RunAsync(IReadOnlyList<RosOp> ops, CancellationToken ct)
    {
        if (ops.Count == 0) return;
        if (Rest)
        {
            using var api = Api();
            for (var i = 0; i < ops.Count; i++)
            {
                try { await api.PostAsync(ops[i].Command, ops[i].Args, ct); }
                catch (Exception ex) when (i > 0 && ex is not OperationCanceledException) { throw Partial(i, ops.Count, ex); }
            }
            return;
        }
        await Task.Run(() => Ssh(ops.Select(MikroTikPortPlan.ToCli), apply: true), ct);
    }

    private static List<Dictionary<string, string>> Rows(JsonElement e)
    {
        var items = e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : e.ValueKind == JsonValueKind.Object ? new List<JsonElement> { e } : new();
        return items.Where(i => i.ValueKind == JsonValueKind.Object)
            .Select(i => i.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString())).ToList();
    }

    public async Task<RosToolOutput> ToolAsync(RosTool tool, CancellationToken ct)
    {
        if (Rest)
        {
            using var api = MikroTikRest.For(_device, _cred, (stored, _) => stored == null, _onCert, (int)tool.Timeout.TotalMilliseconds);
            return new RosToolOutput(Rows(await api.PostAsync(tool.Command, tool.Args, ct)), "");
        }
        if (tool.RestOnly)
            throw new InvalidOperationException(L.T("To narzędzie działa tylko przez REST API (RouterOS 7) — zmień dostęp na „REST” w edycji urządzenia."));
        var text = await Task.Run(() => Ssh(new[] { tool.Cli }, apply: false, tool.Timeout), ct);
        return new RosToolOutput(new(), Diagnostics.CleanCli(text));
    }

    private static InvalidOperationException Partial(int done, int total, Exception ex) =>
        new(L.T($"Wykonano {done} z {total} poleceń, potem błąd — router mógł zostać częściowo zmieniony, odśwież listę. {ex.Message}"), ex);

    private static readonly System.Text.RegularExpressions.Regex Secret =
        new(@"\b(preshared-key|private-key|password|secret)=(""(?:[^""\\]|\\.)*""|\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Hides key and password values in a command echoed in an error (it lands in messages and the event log).</summary>
    public static string Redact(string text) => Secret.Replace(text, "$1=***");

    private string Ssh(IEnumerable<string> commands, bool apply, TimeSpan? timeout = null)
    {
        using var client = SshConnector.Create(_device.Ip, _device.SshPort, _device, _cred, (stored, _) => stored == null, _onHostKey);
        client.Connect();
        try
        {
            var all = new StringBuilder();
            var list = commands.ToList();
            for (var i = 0; i < list.Count; i++)
            {
                try
                {
                    using var cmd = client.CreateCommand(list[i]);
                    cmd.CommandTimeout = timeout ?? TimeSpan.FromSeconds(30);
                    var output = cmd.Execute() + cmd.Error;
                    if (output.Contains("failure:") || output.Contains("bad command") || output.Contains("syntax error") || output.Contains("expected end of command")
                        || output.Contains("input does not match") || output.Contains("no such item"))
                        throw new InvalidOperationException(Redact(L.T($"RouterOS odrzucił „{list[i]}”: {output.Trim()}")));
                    all.Append(output);
                }
                catch (Exception ex) when (apply && i > 0 && ex is not OperationCanceledException) { throw Partial(i, list.Count, ex); }
            }
            return all.ToString();
        }
        finally { try { client.Disconnect(); } catch (Exception) { } }
    }
}
