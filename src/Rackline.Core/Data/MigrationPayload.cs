using System.Text.Json;
using System.Text.Json.Nodes;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Data;

/// <summary>
/// The app's database prepared for Rackline Server (3.18): every secret ("…Enc" fields, encrypted for this Windows user)
/// is decrypted here and sent as a "new1:" value over the encrypted connection; the server encrypts it with its own key.
/// </summary>
public static class MigrationPayload
{
    public static string Serialize(AppDatabase db)
    {
        var node = JsonSerializer.SerializeToNode(db)!;
        Walk(node);
        return node.ToJsonString();
    }

    private static void Walk(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (key.EndsWith("Enc", StringComparison.Ordinal) && o[key] is JsonValue v && v.TryGetValue<string>(out var cipher))
                    {
                        if (RecordSync.IsNewSecret(cipher)) continue;
                        var plain = Secrets.Unprotect(cipher);
                        o[key] = plain.Length > 0 ? RecordSync.NewSecret(plain) : null;
                    }
                    else Walk(o[key]);
                }
                break;
            case JsonArray a:
                foreach (var item in a) Walk(item);
                break;
        }
    }
}
