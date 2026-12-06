using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>
/// Full backup of Rackline (main database, history, configuration backups) to a .zip in any folder or NAS share,
/// and restore. Secrets inside (fields *Enc: passwords, communities, tokens) are DPAPI-bound to this Windows account;
/// with a backup password they are re-encrypted with AES-256-GCM (PBKDF2-SHA256, 200 000 iterations) so the backup
/// can be restored on another computer. Restore is staged and applied on the next start (before databases open).
/// </summary>
public static class RacklineBackup
{
    private const string Prefix = "rbk1:";
    private const int Iterations = 200_000;
    public const string PendingFolder = "przywracanie-oczekuje";

    public sealed record Manifest(string App, string Version, DateTime Created, string Machine, string User, bool Encrypted, string? Salt, int Devices, int Users);
    public sealed record BackupFile(string Path, string Name, DateTime Created, long Size, bool Encrypted, string Version, int Devices);

    // ── Create ─────────────────────────────────────────────────

    public static string Create(LocalStore store, HistoryStore history, string folder, string? password)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"Rackline-kopia-{Environment.MachineName}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var tmp = path + ".tmp";
        byte[]? salt = password is { Length: > 0 } ? RandomNumberGenerator.GetBytes(16) : null;
        var key = salt != null ? Rfc2898DeriveBytes.Pbkdf2(password!, salt, Iterations, HashAlgorithmName.SHA256, 32) : null;

        var json = JsonSerializer.SerializeToNode(store.Db)!;
        if (key != null) Transform(json, v => Seal(key, Secrets.Unprotect(v)));

        try
        {
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            var manifest = new Manifest("Rackline", Infrastructure.AppInfo.Version, DateTime.Now, Environment.MachineName, Environment.UserName,
                key != null, salt != null ? Convert.ToBase64String(salt) : null, store.Db.Devices.Count(d => !d.IsDemo), store.Db.Users.Count);
            Write(zip, "manifest.json", JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            Write(zip, "database.json", json.ToJsonString());

            // Consistent copy of the history database (SQLite online backup).
            var histTmp = Path.Combine(Path.GetTempPath(), $"rackline-history-{Guid.NewGuid():N}.db");
            try
            {
                using (var src = new SqliteConnection($"Data Source={history.FilePath};Mode=ReadOnly;Pooling=False"))
                using (var dst = new SqliteConnection($"Data Source={histTmp};Pooling=False"))
                { src.Open(); dst.Open(); src.BackupDatabase(dst); }
                zip.CreateEntryFromFile(histTmp, "history.db", CompressionLevel.Optimal);
            }
            finally { try { File.Delete(histTmp); } catch (IOException) { } }

            if (Directory.Exists(store.ConfigsDirectory))
                foreach (var f in Directory.GetFiles(store.ConfigsDirectory, "*", SearchOption.AllDirectories))
                    zip.CreateEntryFromFile(f, "configs/" + Path.GetRelativePath(store.ConfigsDirectory, f).Replace('\\', '/'), CompressionLevel.Optimal);
        }
        }
        catch
        {
            // A failed backup leaves nothing behind (Prune only removes finished .zip files).
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    /// <summary>Deletes the oldest backups of this computer in the folder, keeping <paramref name="keep"/>.</summary>
    public static void Prune(string folder, int keep)
    {
        foreach (var old in Directory.GetFiles(folder, $"Rackline-kopia-{Environment.MachineName}-*.zip").OrderByDescending(f => f).Skip(Math.Max(1, keep)))
            try { File.Delete(old); } catch (IOException) { }
    }

    public static List<BackupFile> List(string folder)
    {
        if (!Directory.Exists(folder)) return new();
        var list = new List<BackupFile>();
        foreach (var f in Directory.GetFiles(folder, "Rackline-kopia-*.zip").OrderByDescending(f => File.GetLastWriteTime(f)))
            try
            {
                var m = ReadManifest(f);
                list.Add(new BackupFile(f, Path.GetFileName(f), m.Created, new FileInfo(f).Length, m.Encrypted, m.Version, m.Devices));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { }
        return list;
    }

    public static Manifest ReadManifest(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var e = zip.GetEntry("manifest.json") ?? throw new InvalidDataException(L.T("To nie jest kopia Rackline (brak manifest.json)."));
        using var r = new StreamReader(e.Open());
        return JsonSerializer.Deserialize<Manifest>(r.ReadToEnd()) ?? throw new InvalidDataException(L.T("Uszkodzony manifest kopii."));
    }

    // ── Restore ────────────────────────────────────────────────

    /// <summary>Checks the password, re-protects secrets for this Windows account and stages the files; applied on next start.</summary>
    public static string Stage(string zipPath, string? password, string dataDirectory)
    {
        var m = ReadManifest(zipPath);
        using var zip = ZipFile.OpenRead(zipPath);
        var dbEntry = zip.GetEntry("database.json") ?? throw new InvalidDataException(L.T("Kopia nie zawiera bazy danych."));
        JsonNode json;
        using (var r = new StreamReader(dbEntry.Open())) json = JsonNode.Parse(r.ReadToEnd())!;

        var lost = 0;
        if (m.Encrypted)
        {
            if (string.IsNullOrEmpty(password)) throw new UnauthorizedAccessException(L.T("Kopia jest zaszyfrowana — podaj hasło kopii."));
            var key = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(m.Salt!), Iterations, HashAlgorithmName.SHA256, 32);
            Transform(json, v => v.StartsWith(Prefix) ? Secrets.Protect(Open(key, v)) : v);   // throws on a wrong password
        }
        else
        {
            // DPAPI secrets from another account / computer cannot be read — drop them instead of keeping garbage.
            Transform(json, v => { if (Secrets.Unprotect(v).Length > 0) return v; lost++; return null; });
        }
        var db = json.Deserialize<AppDatabase>() ?? throw new InvalidDataException(L.T("Nie udało się odczytać bazy z kopii."));

        var pending = Path.Combine(dataDirectory, PendingFolder);
        if (Directory.Exists(pending)) Directory.Delete(pending, true);
        Directory.CreateDirectory(pending);
        File.WriteAllText(Path.Combine(pending, "database.json"), JsonSerializer.Serialize(db));
        zip.GetEntry("history.db")?.ExtractToFile(Path.Combine(pending, "history.db"));
        foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("configs/") && e.Name.Length > 0))
        {
            var target = Path.Combine(pending, e.FullName.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target);
        }
        File.WriteAllText(Path.Combine(pending, "info.txt"), $"{Path.GetFileName(zipPath)}|{m.Created:dd.MM.yyyy HH:mm}|{lost}");
        return lost > 0 ? L.T($"Uwaga: {lost} haseł z kopii bez hasła pochodzi z innego konta Windows — trzeba je wpisać ponownie.") : "";
    }

    /// <summary>Called at start-up before the databases are opened. Current data is kept in a "przed-przywroceniem" folder.</summary>
    public static string? ApplyPending(string dataDirectory)
    {
        var pending = Path.Combine(dataDirectory, PendingFolder);
        if (!File.Exists(Path.Combine(pending, "database.json"))) return null;
        var keep = Path.Combine(dataDirectory, $"przed-przywroceniem-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(keep);
        foreach (var name in new[] { "rackline.db", "rackline.db-wal", "rackline.db-shm", "history.db", "history.db-wal", "history.db-shm" })
            if (File.Exists(Path.Combine(dataDirectory, name))) File.Move(Path.Combine(dataDirectory, name), Path.Combine(keep, name));
        var configs = Path.Combine(dataDirectory, "configs");
        if (Directory.Exists(configs)) Directory.Move(configs, Path.Combine(keep, "configs"));

        if (File.Exists(Path.Combine(pending, "history.db"))) File.Move(Path.Combine(pending, "history.db"), Path.Combine(dataDirectory, "history.db"));
        if (Directory.Exists(Path.Combine(pending, "configs"))) Directory.Move(Path.Combine(pending, "configs"), configs);
        var db = JsonSerializer.Deserialize<AppDatabase>(File.ReadAllText(Path.Combine(pending, "database.json")))!;
        var store = new LocalStore(dataDirectory);
        store.ReplaceWith(db);
        var info = File.Exists(Path.Combine(pending, "info.txt")) ? File.ReadAllText(Path.Combine(pending, "info.txt")).Split('|') : new[] { L.T("kopia"), "", "0" };
        Directory.Delete(pending, true);
        return L.T($"Przywrócono kopię {info[0]} z {info[1]}. Poprzednie dane zachowano w folderze {Path.GetFileName(keep)}.")
               + (info.Length > 2 && info[2] != "0" ? L.T($" {info[2]} haseł trzeba wpisać ponownie (kopia bez hasła z innego konta Windows).") : "");
    }

    // ── helpers ────────────────────────────────────────────────

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        w.Write(text);
    }

    /// <summary>Applies <paramref name="f"/> to every string property whose name ends with "Enc" (encrypted secrets).</summary>
    private static void Transform(JsonNode node, Func<string, string?> f)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (k, v) in o.ToList())
                {
                    if (k.EndsWith("Enc", StringComparison.Ordinal) && v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > 0)
                        o[k] = f(s) is { } r ? JsonValue.Create(r) : null;
                    else if (v != null) Transform(v, f);
                }
                break;
            case JsonArray a:
                foreach (var item in a) if (item != null) Transform(item, f);
                break;
        }
    }

    private static string Seal(byte[] key, string plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length]; var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, data, cipher, tag);
        return Prefix + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    private static string Open(byte[] key, string sealedText)
    {
        var raw = Convert.FromBase64String(sealedText[Prefix.Length..]);
        var nonce = raw[..12]; var tag = raw[12..28]; var cipher = raw[28..];
        var plain = new byte[cipher.Length];
        try { using var aes = new AesGcm(key, 16); aes.Decrypt(nonce, cipher, tag, plain); }
        catch (CryptographicException) { throw new UnauthorizedAccessException(L.T("Nieprawidłowe hasło kopii.")); }
        return Encoding.UTF8.GetString(plain);
    }
}
