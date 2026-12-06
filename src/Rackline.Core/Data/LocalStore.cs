using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Data;

/// <summary>
/// Local database: SQLite file %LOCALAPPDATA%\Rackline\rackline.db (WAL journal, every save is one transaction,
/// so a crash or power loss never leaves a half-written database). One table per collection; each row keeps
/// a readable key column and the record as JSON (secrets inside stay DPAPI-encrypted / PBKDF2-hashed).
/// A daily copy goes to backups\ (14 days). An older rackline-db.json is imported once and kept as a backup.
/// </summary>
/// <summary>Where the database lives when it is not the local SQLite file: Rackline Server (3.18).</summary>
public interface IStoreBackend
{
    AppDatabase Load();
    /// <summary>Called on the UI thread after every change; sends what changed.</summary>
    void Save(AppDatabase db);
}

public sealed class LocalStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private const int KeepBackups = 14;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _lastWritten = new();
    private DateTime _backupDay = DateTime.Today;

    private readonly byte[]? _key;

    /// <param name="key">Rackline Server: the data key — the database and its daily copies are SQLCipher-encrypted (3.18).</param>
    public LocalStore(string? directory = null, byte[]? key = null)
    {
        _key = key;
        Directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rackline");
        FilePath = Path.Combine(Directory, "rackline.db");
        LegacyJsonPath = Path.Combine(Directory, "rackline-db.json");
    }

    /// <summary>Contents of a new database (default: sample data and the installer's administrator). Rackline Server starts empty.</summary>
    public Func<AppDatabase>? CreateNew { get; init; }

    /// <summary>Rackline Server (3.18): the database is the server's; nothing is written to the local file.</summary>
    public IStoreBackend? Backend { get; init; }
    public bool IsRemote => Backend != null;

    /// <summary>The data key of an encrypted database (Rackline Server), for the history database next to it.</summary>
    internal byte[]? Key => _key;

    /// <summary>After a save that wrote something (Rackline Server sends the changed rows to the apps).</summary>
    public event Action? Saved;

    public string Directory { get; }
    public string FilePath { get; }
    public string LegacyJsonPath { get; }
    public string BackupsDirectory => Path.Combine(Directory, "backups");
    public string MetricsDirectory => Path.Combine(Directory, "metrics");
    public string ConfigsDirectory => Path.Combine(Directory, "configs");
    public string SessionsDirectory => Path.Combine(Directory, "sessions");
    public AppDatabase Db { get; private set; } = new();
    /// <summary>What happened at start-up (import, restore from backup…), shown once in the UI; null when nothing special.</summary>
    public string? StartupNotice { get; private set; }
    /// <summary>The startup notice reports a damaged database (shown as an error toast).</summary>
    public bool StartupNoticeIsError { get; private set; }
    public void ClearStartupNotice() => StartupNotice = null;


    // ── Tables ─────────────────────────────────────────────────

    internal sealed record Table(string Name, Func<AppDatabase, System.Collections.IList> Get, Type Item, Func<object, string> Key);

    internal static readonly Table[] Tables =
    {
        new("clients", db => db.Clients, typeof(Client), o => ((Client)o).Name),
        new("devices", db => db.Devices, typeof(Device), o => ((Device)o).Host),
        new("alerts", db => db.Alerts, typeof(Alert), o => ((Alert)o).Id),
        new("backups", db => db.Backups, typeof(BackupEntry), o => ((BackupEntry)o).Host),
        new("users", db => db.Users, typeof(User), o => ((User)o).Email),
        new("permissions", db => db.Permissions, typeof(Permission), o => ((Permission)o).Name),
        new("roles", db => db.Roles, typeof(string), o => (string)o),
        new("snippets", db => db.Snippets, typeof(Snippet), o => ((Snippet)o).Name),
        new("topology", db => db.Topology, typeof(TopologyNode), o => ((TopologyNode)o).Name),
        new("credentials", db => db.Credentials, typeof(CredentialProfile), o => ((CredentialProfile)o).Id),
        new("discovered", db => db.Discovered, typeof(DiscoveredDevice), o => ((DiscoveredDevice)o).Ip),
        new("backuplog", db => db.BackupLog, typeof(BackupLogEntry), o => { var b = (BackupLogEntry)o; return b.Host + "|" + b.Time.ToString("O"); }),   // a device has many entries
        new("templates", db => db.Templates, typeof(ScriptTemplate), o => ((ScriptTemplate)o).Name),
        new("deadlines", db => db.Deadlines, typeof(Deadline), o => ((Deadline)o).Id),
        new("reportschedules", db => db.ReportSchedules, typeof(ReportSchedule), o => ((ReportSchedule)o).Id),
    };

    private static void CreateSchema(SqliteConnection c)
    {
        var sql = new StringBuilder("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
        sql.Append("CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);");
        foreach (var t in Tables)
            sql.Append($"CREATE TABLE IF NOT EXISTS {t.Name} (pos INTEGER PRIMARY KEY, key TEXT, data TEXT NOT NULL);");
        Exec(c, sql.ToString());
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ── Load ───────────────────────────────────────────────────

    /// <summary>Loads the database: SQLite, else a one-time import of the old JSON file, else sample data.</summary>
    public void Load()
    {
        if (Backend != null) { Db = Backend.Load(); return; }
        System.IO.Directory.CreateDirectory(Directory);
        if (File.Exists(FilePath))
        {
            try
            {
                Db = ReadSqlite(FilePath);
                Migrate();
                BackupIfDue();
                return;
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or InvalidDataException)
            {
                // Encrypted (server) data that the key does not open: when no daily copy opens either, the key is wrong,
                // not the file — refuse and touch nothing instead of starting over with an empty database.
                if (_key != null && ex is SqliteException { SqliteErrorCode: 26 } && (NewestBackup() is not { } copy || !OpensWithKey(copy)))
                {
                    SqliteConnection.ClearAllPools();
                    throw new Rackline.Services.KeyStoreException(L.T("Klucze danych nie otwierają bazy serwera (są z innej instalacji albo zostały zmienione). Dane pozostały bez zmian — przywróć folder kluczy lub użyj klucza odzyskiwania."));
                }
                // Keep the damaged file and fall back to the newest daily backup.
                var corrupt = FilePath + $".uszkodzona-{DateTime.Now:yyyyMMdd-HHmmss}";
                SqliteConnection.ClearAllPools();
                File.Move(FilePath, corrupt);
                foreach (var side in new[] { "-wal", "-shm" }) if (File.Exists(FilePath + side)) File.Move(FilePath + side, corrupt + side);
                var backup = NewestBackup();
                if (backup != null)
                {
                    File.Copy(backup, FilePath);
                    Db = ReadSqlite(FilePath);
                    Migrate();
                    StartupNoticeIsError = true;
                    StartupNotice = L.T($"Baza danych była uszkodzona — przywrócono kopię z {File.GetLastWriteTime(backup):dd.MM.yyyy HH:mm}. Uszkodzony plik zachowano: {Path.GetFileName(corrupt)}");
                    return;
                }
                StartupNoticeIsError = true;
                StartupNotice = L.T($"Baza danych była uszkodzona i nie ma kopii zapasowej — utworzono nową. Uszkodzony plik zachowano: {Path.GetFileName(corrupt)}");
            }
        }
        else if (File.Exists(LegacyJsonPath))
        {
            // One-time import of the JSON database used up to 3.2. The JSON file is kept (renamed) as a backup.
            Db = JsonSerializer.Deserialize<AppDatabase>(File.ReadAllText(LegacyJsonPath)) ?? SeedData.Create();
            Db.Settings.Language = Rackline.Infrastructure.L.Polish;   // data from before 3.2: a Polish installation
            Migrate(save: false);
            Save();
            var verify = ReadSqlite(FilePath);
            if (verify.Devices.Count != Db.Devices.Count || verify.Users.Count != Db.Users.Count)
                throw new InvalidDataException(L.T("Weryfikacja importu do SQLite nie powiodła się — plik JSON pozostaje bez zmian."));
            var kept = LegacyJsonPath + ".przed-sqlite.bak";
            if (!File.Exists(kept)) File.Move(LegacyJsonPath, kept);
            StartupNotice = L.T($"Dane przeniesiono do bazy SQLite ({Db.Devices.Count} urządzeń, {Db.Users.Count} użytkowników). Poprzedni plik zachowano jako {Path.GetFileName(kept)}.");
            BackupIfDue();
            return;
        }

        if (CreateNew != null) Db = CreateNew();
        else
        {
            Db = SeedData.Create();
            Provisioning.ApplyTo(Db); // administrator account chosen in the installer, if any
        }
        Save();
        BackupIfDue();
    }

    /// <summary>Settings from the database. A database from before 3.17 has no language: it stays Polish (only a new
    /// installation follows the Windows language).</summary>
    public static AppSettings ReadSettings(string json)
    {
        var s = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new AppSettings();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty(nameof(AppSettings.Language), out _)) s.Language = Rackline.Infrastructure.L.Polish;
        return s;
    }

    private AppDatabase ReadSqlite(string path)
    {
        using var c = SqlCipher.Open(path, _key, SqliteOpenMode.ReadWrite);
        using (var check = c.CreateCommand())
        {
            check.CommandText = "PRAGMA quick_check;";
            if (check.ExecuteScalar() as string != "ok") throw new InvalidDataException("PRAGMA quick_check: baza uszkodzona");
        }
        CreateSchema(c);
        var db = new AppDatabase();
        var meta = new Dictionary<string, string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM meta;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) meta[r.GetString(0)] = r.GetString(1);
        }
        if (meta.TryGetValue("schema", out var schema) && int.TryParse(schema, out var sv)) db.SchemaVersion = sv;
        if (meta.TryGetValue("settings", out var settings)) db.Settings = ReadSettings(settings);

        _lastWritten.Clear();
        foreach (var t in Tables)
        {
            var list = t.Get(db);
            var sb = new StringBuilder();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT data FROM {t.Name} ORDER BY pos;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var json = r.GetString(0);
                sb.Append(json).Append('\n');
                list.Add(JsonSerializer.Deserialize(json, t.Item, Json));
            }
            _lastWritten[t.Name] = sb.ToString();
        }
        if (meta.TryGetValue("settings", out var s0)) _lastWritten["meta:settings"] = s0;
        return db;
    }

    /// <summary>Schema migrations (applies to SQLite and to the imported JSON alike).</summary>
    private void Migrate(bool save = true)
    {
        if (Db.SchemaVersion >= 3) return;
        if (Db.SchemaVersion < 2)
        {
            var sample = SeedData.Create().Devices.Select(d => (d.Host, d.Ip)).ToHashSet();
            foreach (var d in Db.Devices.Where(d => sample.Contains((d.Host, d.Ip)))) d.IsDemo = true;
        }
        // Schema 3: explicit access method (SNMP-disabled devices were ping-only).
        foreach (var d in Db.Devices.Where(d => !d.SnmpEnabled && d.Access == "snmp")) d.Access = "ping";
        Db.SchemaVersion = 3;
        if (save) Save();
    }

    // ── Save ───────────────────────────────────────────────────

    /// <summary>Writes all changed tables in a single transaction.</summary>
    public void Save()
    {
        if (Backend != null) { Backend.Save(Db); Saved?.Invoke(); return; }
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(Directory);
            // Serialise first (outside the transaction) and skip tables that did not change.
            var pending = new List<(Table T, List<(string Key, string Json)> Rows, string Blob)>();
            foreach (var t in Tables)
            {
                var rows = t.Get(Db).Cast<object>().Select(o => (Key: t.Key(o) ?? "", Json: JsonSerializer.Serialize(o, t.Item, Json))).ToList();
                var blob = string.Concat(rows.Select(r => r.Json + "\n"));
                if (_lastWritten.TryGetValue(t.Name, out var last) && last == blob) continue;
                pending.Add((t, rows, blob));
            }
            var settings = JsonSerializer.Serialize(Db.Settings, Json);
            var settingsChanged = !_lastWritten.TryGetValue("meta:settings", out var ls) || ls != settings;
            if (pending.Count == 0 && !settingsChanged && File.Exists(FilePath)) return;

            using var c = SqlCipher.Open(FilePath, _key);
            CreateSchema(c);
            using var tx = c.BeginTransaction();
            using (var m = c.CreateCommand())
            {
                m.Transaction = tx;
                m.CommandText = "INSERT INTO meta(key, value) VALUES ('schema', $s), ('settings', $set), ('app_version', $v) " +
                                "ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                m.Parameters.AddWithValue("$s", Db.SchemaVersion.ToString());
                m.Parameters.AddWithValue("$set", settings);
                m.Parameters.AddWithValue("$v", Infrastructure.AppInfo.Version);
                m.ExecuteNonQuery();
            }
            foreach (var (t, rows, _) in pending)
            {
                Exec(c, $"DELETE FROM {t.Name};", tx);
                using var ins = c.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = $"INSERT INTO {t.Name}(pos, key, data) VALUES ($p, $k, $d);";
                var p = ins.Parameters.Add("$p", SqliteType.Integer);
                var k = ins.Parameters.Add("$k", SqliteType.Text);
                var d = ins.Parameters.Add("$d", SqliteType.Text);
                for (var i = 0; i < rows.Count; i++)
                {
                    p.Value = i; k.Value = rows[i].Key; d.Value = rows[i].Json;
                    ins.ExecuteNonQuery();
                }
            }
            tx.Commit();
            foreach (var (t, _, blob) in pending) _lastWritten[t.Name] = blob;
            _lastWritten["meta:settings"] = settings;
            if (_backupDay != DateTime.Today) { _backupDay = DateTime.Today; BackupIfDue(); }
        }
        Saved?.Invoke();
    }

    // ── Backups ────────────────────────────────────────────────

    /// <summary>Once a day: consistent copy (SQLite online backup) to backups\rackline-yyyyMMdd.db, keeping 14 days.</summary>
    public void BackupIfDue()
    {
        if (Backend != null) return;   // the server keeps its own copies
        try
        {
            System.IO.Directory.CreateDirectory(BackupsDirectory);
            var target = Path.Combine(BackupsDirectory, $"rackline-{DateTime.Now:yyyyMMdd}.db");
            if (!File.Exists(target) && File.Exists(FilePath)) BackupTo(target);
            foreach (var old in System.IO.Directory.GetFiles(BackupsDirectory, "rackline-*.db").OrderByDescending(f => f).Skip(KeepBackups))
                File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException) { /* best effort */ }
    }

    public void BackupTo(string target)
    {
        lock (_gate)
        {
            using var src = SqlCipher.Open(FilePath, _key);
            using var dst = SqlCipher.Open(target, _key);
            src.BackupDatabase(dst);
        }
    }

    private bool OpensWithKey(string path)
    {
        try
        {
            using var c = SqlCipher.Open(path, _key, SqliteOpenMode.ReadOnly);
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
            cmd.ExecuteScalar();
            return true;
        }
        catch (SqliteException) { return false; }
    }

    private string? NewestBackup() =>
        System.IO.Directory.Exists(BackupsDirectory) ? System.IO.Directory.GetFiles(BackupsDirectory, "rackline-*.db").OrderByDescending(f => f).FirstOrDefault() : null;

    /// <summary>Writes a complete database (restore from a Rackline backup) into a new rackline.db.</summary>
    public void ReplaceWith(AppDatabase db)
    {
        if (Backend != null) throw new InvalidOperationException(L.T("Baza jest na serwerze Rackline — tej operacji nie wykonuje się w aplikacji."));
        System.IO.Directory.CreateDirectory(Directory);
        Db = db;
        _lastWritten.Clear();
        Save();
    }

    /// <summary>Notice set by the start-up restore (shown once).</summary>
    public void SetStartupNotice(string text) { StartupNotice = text; StartupNoticeIsError = false; }

    /// <summary>Discards all local data and restores the sample data.</summary>
    public void Reset()
    {
        if (Backend != null) throw new InvalidOperationException(L.T("Baza jest na serwerze Rackline — tej operacji nie wykonuje się w aplikacji."));
        Db = SeedData.Create();
        _lastWritten.Clear();
        Save();
    }
}

public static class PasswordHasher
{
    private const int Iterations = 210_000;

    public static (string Salt, string Hash) Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    public static bool Verify(string password, string? salt, string? hash)
    {
        if (salt is null || hash is null) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(salt), Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(hash));
    }
}
