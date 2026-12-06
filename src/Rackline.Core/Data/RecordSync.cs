using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Models
{
    /// <summary>Written by the engine (polling, backups, license) — on Rackline Server it travels in the live channel, never in records (3.18).</summary>
    [AttributeUsage(AttributeTargets.Property)] public sealed class ServerOwnedAttribute : Attribute { }

    /// <summary>A preference of one app installation (theme, tray, remembered e-mail) — never sent to Rackline Server (3.18).</summary>
    [AttributeUsage(AttributeTargets.Property)] public sealed class ClientOnlyAttribute : Attribute { }

    /// <summary>Never sent from Rackline Server to the app; a missing value from the app keeps the server's (3.18).</summary>
    [AttributeUsage(AttributeTargets.Property)] public sealed class ServerSecretAttribute : Attribute { }
}

namespace Rackline.Data
{
    /// <summary>One changed row: Json null = deleted. BaseVersion: the row version the app last saw (conflict check).</summary>
    public sealed record RowChange(string Table, string Key, string? Json, long BaseVersion = 0);

    public sealed record Row(string Key, string Json);

    /// <summary>
    /// Rows exchanged between Rackline Server and the app (3.18): the database tables as (key, JSON) without live state
    /// (<see cref="ServerOwnedAttribute"/>), local preferences (<see cref="ClientOnlyAttribute"/>) and, towards the app,
    /// password hashes (<see cref="ServerSecretAttribute"/>). Settings are one row of the table "settings".
    /// Applying a row updates the existing object in place, so services holding it see the change.
    /// </summary>
    public static class RecordSync
    {
        public const string SettingsTable = "settings";
        private const string NewSecretPrefix = "new1:";

        private static JsonSerializerOptions Options(Func<PropertyInfo?, bool> keep) => new()
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    ti =>
                    {
                        if (ti.Kind != JsonTypeInfoKind.Object) return;
                        for (var i = ti.Properties.Count - 1; i >= 0; i--)
                            if (!keep(ti.Properties[i].AttributeProvider as PropertyInfo)) ti.Properties.RemoveAt(i);
                    },
                },
            },
        };

        private static bool Has<T>(PropertyInfo? p) where T : Attribute => p?.GetCustomAttribute<T>() != null;

        /// <summary>Server → app: records without live state, local preferences and password hashes.</summary>
        public static readonly JsonSerializerOptions RecordJson = Options(p => !Has<ServerOwnedAttribute>(p) && !Has<ClientOnlyAttribute>(p) && !Has<ServerSecretAttribute>(p));

        /// <summary>App → server: records with a password the app has just set.</summary>
        public static readonly JsonSerializerOptions WriteJson = Options(p => !Has<ServerOwnedAttribute>(p) && !Has<ClientOnlyAttribute>(p));

        /// <summary>The live part of a device (status, uptime, last reading).</summary>
        private static readonly JsonSerializerOptions LiveJson = Options(p => p == null || p.DeclaringType != typeof(Device) || Has<ServerOwnedAttribute>(p));

        /// <summary>A secret typed in the app, to be encrypted by the server with its key ("new1:" + base64).</summary>
        public static string NewSecret(string plain) => NewSecretPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));

        public static bool IsNewSecret(string? value) => value?.StartsWith(NewSecretPrefix, StringComparison.Ordinal) == true;

        public static string ReadNewSecret(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value[NewSecretPrefix.Length..]));

        public static IEnumerable<string> TableNames => LocalStore.Tables.Select(t => t.Name).Append(SettingsTable);

        /// <summary>All rows of the database, in order, per table.</summary>
        public static Dictionary<string, List<Row>> Rows(AppDatabase db, JsonSerializerOptions? json = null)
        {
            json ??= RecordJson;
            var all = new Dictionary<string, List<Row>>();
            foreach (var t in LocalStore.Tables)
                all[t.Name] = t.Get(db).Cast<object>().Select(o => new Row(t.Key(o) ?? "", JsonSerializer.Serialize(o, t.Item, json))).ToList();
            all[SettingsTable] = new() { new Row(SettingsTable, JsonSerializer.Serialize(db.Settings, json)) };
            return all;
        }

        /// <summary>Rows added, changed or deleted between two states.</summary>
        public static List<RowChange> Diff(Dictionary<string, List<Row>> before, Dictionary<string, List<Row>> after)
        {
            var changes = new List<RowChange>();
            foreach (var table in before.Keys.Union(after.Keys))
            {
                var old = (before.GetValueOrDefault(table) ?? new()).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Last().Json);
                var now = (after.GetValueOrDefault(table) ?? new()).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.Last().Json);
                foreach (var (key, json) in now)
                    if (!old.TryGetValue(key, out var was) || was != json) changes.Add(new RowChange(table, key, json));
                foreach (var key in old.Keys)
                    if (!now.ContainsKey(key)) changes.Add(new RowChange(table, key, null));
            }
            return changes;
        }

        /// <summary>Applies one row (on the thread that owns the database). Secrets typed in the app are encrypted here.</summary>
        public static void Apply(AppDatabase db, RowChange change)
        {
            var json = change.Json == null ? null : ProtectNewSecrets(change.Json);
            if (change.Table == SettingsTable)
            {
                if (json != null) CopyInto(db.Settings, JsonSerializer.Deserialize<AppSettings>(json, WriteJson)!, typeof(AppSettings));
                return;
            }
            var t = LocalStore.Tables.FirstOrDefault(x => x.Name == change.Table) ?? throw new ArgumentException($"Unknown table {change.Table}");
            var list = t.Get(db);
            var index = -1;
            for (var i = 0; i < list.Count; i++)
                if (t.Key(list[i]!) == change.Key) { index = i; break; }
            if (json == null)
            {
                if (index >= 0) list.RemoveAt(index);
                return;
            }
            var incoming = JsonSerializer.Deserialize(json, t.Item, WriteJson)!;
            if (index < 0) { list.Add(incoming); return; }
            if (t.Item == typeof(string)) list[index] = incoming;
            else CopyInto(list[index]!, incoming, t.Item);
        }

        /// <summary>Copies the record fields (not live state, local preferences, or a missing password hash) onto the existing object.</summary>
        private static void CopyInto(object existing, object incoming, Type type)
        {
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!p.CanRead || !p.CanWrite || p.GetIndexParameters().Length > 0) continue;
                if (Has<JsonIgnoreAttribute>(p) || Has<ServerOwnedAttribute>(p) || Has<ClientOnlyAttribute>(p)) continue;
                var value = p.GetValue(incoming);
                if (Has<ServerSecretAttribute>(p) && value == null) continue;
                p.SetValue(existing, value);
            }
        }

        /// <summary>Encrypts the secrets typed in the app ("new1:") with the server's protector.</summary>
        public static string ProtectNewSecrets(string json)
        {
            if (!json.Contains(NewSecretPrefix, StringComparison.Ordinal)) return json;
            var node = JsonNode.Parse(json)!;
            Walk(node);
            return node.ToJsonString();

            static void Walk(JsonNode? n)
            {
                switch (n)
                {
                    case JsonObject o:
                        foreach (var key in o.Select(kv => kv.Key).ToList())
                        {
                            if (o[key] is JsonValue v && v.TryGetValue<string>(out var s) && IsNewSecret(s)) o[key] = Secrets.Protect(ReadNewSecret(s));
                            else Walk(o[key]);
                        }
                        break;
                    case JsonArray a:
                        for (var i = 0; i < a.Count; i++)
                        {
                            if (a[i] is JsonValue v && v.TryGetValue<string>(out var s) && IsNewSecret(s)) a[i] = Secrets.Protect(ReadNewSecret(s));
                            else Walk(a[i]);
                        }
                        break;
                }
            }
        }

        /// <summary>One row as the app sends it (WriteJson), or null when the database has no such row.</summary>
        public static string? RowJson(AppDatabase db, string table, string key)
        {
            if (table == SettingsTable) return JsonSerializer.Serialize(db.Settings, WriteJson);
            var t = LocalStore.Tables.FirstOrDefault(x => x.Name == table);
            if (t == null) return null;
            object? found = null;
            foreach (var o in t.Get(db)) if (t.Key(o!) == key) found = o;
            return found == null ? null : JsonSerializer.Serialize(found, t.Item, WriteJson);
        }

        private static readonly JsonSerializerOptions ClientOnlyJson = Options(p => p == null || p.DeclaringType != typeof(AppSettings) || Has<ClientOnlyAttribute>(p));

        /// <summary>The local preferences of the settings (theme, tray, language…) — kept by an app connected to the server.</summary>
        public static string ClientOnly(AppSettings s) => JsonSerializer.Serialize(s, ClientOnlyJson);

        public static void ApplyClientOnly(AppSettings s, string json)
        {
            AppSettings? local;
            try { local = JsonSerializer.Deserialize<AppSettings>(json, ClientOnlyJson); }
            catch (JsonException) { return; }
            if (local == null) return;
            foreach (var p in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (p.CanWrite && Has<ClientOnlyAttribute>(p)) p.SetValue(s, p.GetValue(local));
        }

        /// <summary>The live part of a device as JSON.</summary>
        public static string Live(Device d) => JsonSerializer.Serialize(d, LiveJson);

        /// <summary>Applies the live part received from the server (status, uptime, last reading) to the app's device.</summary>
        public static void ApplyLive(Device d, string json)
        {
            var live = JsonSerializer.Deserialize<Device>(json, LiveJson)!;
            foreach (var p in typeof(Device).GetProperties(BindingFlags.Public | BindingFlags.Instance))
                if (p.CanWrite && Has<ServerOwnedAttribute>(p)) p.SetValue(d, p.GetValue(live));
        }
    }
}
