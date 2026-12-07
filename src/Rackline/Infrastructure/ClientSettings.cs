using System.IO;
using System.Text.Json;

namespace Rackline.Infrastructure;

/// <summary>
/// How this app installation connects (3.18), kept next to the local database in client.json: "local" (the database on this
/// computer) or "server" (Rackline Server at <see cref="ServerUrl"/>, whose certificate SHA-256 the user confirmed).
/// <see cref="ClientOnly"/> keeps the local preferences (theme, tray, language…) while the database is on the server.
/// </summary>
public sealed class ClientSettings
{
    public const string LocalMode = "local";
    public const string ServerMode = "server";
    /// <summary>Rackline Cloud (3.19): a server run by the publisher, reached at <see cref="CloudUri"/>.</summary>
    public const string CloudMode = "cloud";
    public static readonly Uri DefaultCloud = new("https://cloud.rackline.pl/");

    public string Mode { get; set; } = LocalMode;
    public string? ServerUrl { get; set; }
    public string? PinnedFingerprint { get; set; }
    public string? ServerEmail { get; set; }
    public string? ClientOnly { get; set; }
    /// <summary>Another cloud address (owner's test or own instance); null = <see cref="DefaultCloud"/>.</summary>
    public string? CloudUrl { get; set; }
    /// <summary>A cloud address whose certificate is not trusted by the system: the fingerprint the user confirmed.</summary>
    public string? CloudFingerprint { get; set; }

    public bool IsServer => Mode == ServerMode;
    public bool IsCloud => Mode == CloudMode;
    /// <summary>The database lives on Rackline Server or in Rackline Cloud.</summary>
    public bool IsRemote => IsServer || IsCloud;
    public Uri CloudUri() => CloudUrl is { Length: > 0 } u ? Data.RemoteBackend.ParseCloud(u) : DefaultCloud;

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "client.json");

    public static ClientSettings Load(string dataDirectory)
    {
        try
        {
            var path = PathFor(dataDirectory);
            return File.Exists(path) ? JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>"AB:CD:…" groups for reading aloud / comparing with <c>rackline-server id</c>.</summary>
    public static string Pretty(string? fingerprint) =>
        string.IsNullOrEmpty(fingerprint) ? "" : string.Join(":", fingerprint.Replace(":", "").Chunk(2).Select(c => new string(c)));
}
