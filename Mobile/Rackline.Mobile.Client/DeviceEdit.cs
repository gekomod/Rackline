using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rackline.Mobile.Client;

/// <summary>The fields of a device the phone can change. The name (Host) is the row's key and is not editable here.</summary>
public sealed record DeviceFields(string Ip, string Client, string Type, string Model, string Location);

/// <summary>A device row as the server holds it, with its version (the server refuses to overwrite a newer one).</summary>
public sealed class DeviceRecord
{
    public static readonly IReadOnlyList<string> Types = ["Server", "Switch", "Router", "AccessPoint", "Ups", "Storage", "Hypervisor", "Service"];

    private readonly string _json;

    public DeviceRecord(string host, long version, string json, IReadOnlyList<string> clients)
    {
        Host = host;
        Version = version;
        _json = json;
        Clients = clients;
        var o = JsonNode.Parse(json)!.AsObject();
        string Get(string name) => o[name]?.GetValue<string>() ?? "";
        Fields = new DeviceFields(Get("Ip"), Get("Client"), Get("Type"), Get("Model"), Get("Location"));
        IsServiceCheck = Get("Access") == "check";
    }

    public string Host { get; }
    public long Version { get; }
    public IReadOnlyList<string> Clients { get; }
    public DeviceFields Fields { get; }
    /// <summary>A service check (HTTP / TCP / DNS): its address and type belong to the test, set in the desktop app.</summary>
    public bool IsServiceCheck { get; }

    /// <summary>The clients the user may move a device to (Access.Clients on the server).</summary>
    public static IReadOnlyList<string> Allowed(IReadOnlyList<string> clients, UserInfo user)
    {
        if (user.Role == "Administrator" || string.IsNullOrWhiteSpace(user.Scope) || user.Scope.Trim() == "Wszyscy klienci") return clients;
        var scope = user.Scope.Split(',').Select(s => s.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return clients.Where(scope.Contains).ToList();
    }

    /// <summary>The whole row with the edited fields: everything else goes back as it came.</summary>
    public string Changed(DeviceFields f)
    {
        var ip = f.Ip.Trim();
        if (!IsServiceCheck && (ip.Length == 0 || ip.Any(char.IsWhiteSpace))) throw new ApiException(ApiException.Text("deviceAddress"));
        var o = JsonNode.Parse(_json)!.AsObject();
        if (!IsServiceCheck)
        {
            o["Ip"] = ip;
            o["Type"] = f.Type;
            // As the desktop app: a new address is a new machine as far as trusted keys go.
            if (ip != Fields.Ip) { o["HostKey"] = null; o["CertThumbprint"] = null; }
        }
        o["Client"] = f.Client;
        o["Model"] = f.Model.Trim();
        o["Location"] = f.Location.Trim();
        return o.ToJsonString();
    }
}
