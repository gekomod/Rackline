using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Services;

namespace Rackline.Server.Cloud;

/// <summary>A company in the Rackline cloud.</summary>
/// <param name="Verified">When the administrator confirmed the e-mail (null: not yet — no sign-in).</param>
/// <param name="Blocked">Blocked by the cloud owner (no sign-in, sessions closed).</param>
/// <param name="DeleteAfter">Deleted by its administrator: the data is removed after this time.</param>
public sealed record Tenant(string Id, string Company, string AdminEmail, DateTime Created, DateTime? Verified, DateTime? Blocked, DateTime? DeleteAfter, DateTime LastActive);

/// <summary>What the owner sees of a company's data: counts and plan, updated on every save (never hosts, addresses or names).</summary>
public sealed record TenantStats(int Devices, int Users, string Plan);

/// <summary>A sign-up waiting for its code: the administrator's account (password hash only) and the code's hash.</summary>
public sealed record Signup(string TenantId, string Name, string PasswordSalt, string PasswordHash, string Language,
    string CodeSalt, string CodeHash, DateTime CodeExpires, int Attempts, DateTime LastSent, int Codes = 0);

/// <summary>
/// cloud.db — the index of the cloud's companies and of every account's e-mail (an e-mail belongs to one company in the
/// whole cloud: sign-in finds the company by it). SQLCipher, encrypted with a key derived from the server's master key.
/// </summary>
public sealed class CloudRegistry : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();
    private SqliteTransaction? _tx;

    public CloudRegistry(string path, byte[] key)
    {
        _db = SqlCipher.Open(path, key);
        Exec("""
            CREATE TABLE IF NOT EXISTS tenants (id TEXT PRIMARY KEY, company TEXT NOT NULL, admin_email TEXT NOT NULL, created TEXT NOT NULL,
              verified TEXT, blocked TEXT, delete_after TEXT, last_active TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS emails (email TEXT PRIMARY KEY COLLATE NOCASE, tenant TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS emails_tenant ON emails(tenant);
            CREATE TABLE IF NOT EXISTS signups (tenant TEXT PRIMARY KEY, name TEXT NOT NULL, password_salt TEXT NOT NULL, password_hash TEXT NOT NULL,
              language TEXT NOT NULL, code_salt TEXT NOT NULL, code_hash TEXT NOT NULL, code_expires TEXT NOT NULL, attempts INTEGER NOT NULL, last_sent TEXT NOT NULL, codes INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS stats (tenant TEXT PRIMARY KEY, devices INTEGER NOT NULL, users INTEGER NOT NULL, plan TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS owners (email TEXT PRIMARY KEY COLLATE NOCASE, password_salt TEXT NOT NULL, password_hash TEXT NOT NULL, created TEXT NOT NULL);
            """);
    }

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";   // Crockford base32, lower case

    /// <summary>A new company id: 26 characters (130 random bits).</summary>
    public static string NewId()
    {
        var bytes = RandomNumberGenerator.GetBytes(26);
        return string.Concat(bytes.Select(b => Alphabet[b & 31]));
    }

    private static string? Text(DateTime? t) => t?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime? Time(object v) => v is string s ? DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) : null;
    private static string Normalize(string email) => email.Trim();

    /// <summary>Runs the work in one transaction (callers hold the lock).</summary>
    private void InTransaction(Action work)
    {
        using var tx = _tx = _db.BeginTransaction();
        try { work(); tx.Commit(); }
        finally { _tx = null; }
    }

    private SqliteCommand Command(string sql)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        c.Transaction = _tx;
        return c;
    }

    private int Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Command(sql);
        foreach (var (n, v) in args) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return c.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Command(sql);
        foreach (var (n, v) in args) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return c.ExecuteScalar();
    }

    private List<Tenant> Query(string where, params (string Name, object? Value)[] args)
    {
        using var c = Command("SELECT id, company, admin_email, created, verified, blocked, delete_after, last_active FROM tenants " + where);
        foreach (var (n, v) in args) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = c.ExecuteReader();
        var list = new List<Tenant>();
        while (r.Read())
            list.Add(new Tenant(r.GetString(0), r.GetString(1), r.GetString(2), Time(r.GetValue(3))!.Value, Time(r.GetValue(4)), Time(r.GetValue(5)),
                Time(r.GetValue(6)), Time(r.GetValue(7))!.Value));
        return list;
    }

    /// <summary>A new, unverified company; its administrator's e-mail is claimed for it.</summary>
    /// <exception cref="InvalidOperationException">The e-mail belongs to another company.</exception>
    public Tenant Create(string company, string adminEmail)
    {
        var email = Normalize(adminEmail);
        var now = DateTime.UtcNow;
        var t = new Tenant(NewId(), company.Trim(), email, now, null, null, null, now);
        lock (_lock)
            InTransaction(() =>
            {
                if (Scalar("SELECT tenant FROM emails WHERE email = $e", ("$e", email)) != null)
                    throw new InvalidOperationException($"The e-mail {email} belongs to another company.");
                Exec("INSERT INTO tenants VALUES ($id, $c, $a, $cr, NULL, NULL, NULL, $la)", ("$id", t.Id), ("$c", t.Company), ("$a", email), ("$cr", Text(now)), ("$la", Text(now)));
                Exec("INSERT INTO emails VALUES ($e, $t)", ("$e", email), ("$t", t.Id));
            });
        return t;
    }

    public Tenant? Find(string id)
    {
        lock (_lock) return Query("WHERE id = $id", ("$id", id)).FirstOrDefault();
    }

    public IReadOnlyList<Tenant> All()
    {
        lock (_lock) return Query("ORDER BY created");
    }

    /// <summary>The company an account's e-mail belongs to (case ignored), or null.</summary>
    public string? TenantOfEmail(string email)
    {
        lock (_lock) return Scalar("SELECT tenant FROM emails WHERE email = $e", ("$e", Normalize(email))) as string;
    }

    /// <summary>Claims the e-mail for the company; false when it belongs to another company.</summary>
    public bool ClaimEmail(string tenantId, string email)
    {
        lock (_lock)
        {
            Exec("INSERT OR IGNORE INTO emails VALUES ($e, $t)", ("$e", Normalize(email)), ("$t", tenantId));
            return Scalar("SELECT tenant FROM emails WHERE email = $e", ("$e", Normalize(email))) as string == tenantId;
        }
    }

    public void ReleaseEmail(string tenantId, string email)
    {
        lock (_lock) Exec("DELETE FROM emails WHERE email = $e AND tenant = $t", ("$e", Normalize(email)), ("$t", tenantId));
    }

    /// <summary>
    /// The company's accounts are exactly these e-mails: new ones are claimed (unless another company has them), removed ones
    /// released. An empty list changes nothing (a company being set up keeps its administrator's e-mail).
    /// </summary>
    public void SyncEmails(string tenantId, IEnumerable<string> emails)
    {
        var wanted = emails.Select(Normalize).Where(e => e.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return;
        lock (_lock)
            InTransaction(() =>
            {
                var held = new List<string>();
                using (var c = Command("SELECT email FROM emails WHERE tenant = $t"))
                {
                    c.Parameters.AddWithValue("$t", tenantId);
                    using var r = c.ExecuteReader();
                    while (r.Read()) held.Add(r.GetString(0));
                }
                foreach (var e in held.Where(h => !wanted.Contains(h)))
                    Exec("DELETE FROM emails WHERE email = $e AND tenant = $t", ("$e", e), ("$t", tenantId));
                foreach (var e in wanted)
                    Exec("INSERT OR IGNORE INTO emails VALUES ($e, $t)", ("$e", e), ("$t", tenantId));
            });
    }

    public void Update(Tenant t)
    {
        lock (_lock)
            Exec("UPDATE tenants SET company = $c, admin_email = $a, verified = $v, blocked = $b, delete_after = $d, last_active = $la WHERE id = $id",
                ("$id", t.Id), ("$c", t.Company), ("$a", t.AdminEmail), ("$v", Text(t.Verified)), ("$b", Text(t.Blocked)), ("$d", Text(t.DeleteAfter)), ("$la", Text(t.LastActive)));
    }

    /// <summary>Removes the company and its e-mails from the index (its files are the caller's).</summary>
    public void Delete(string id)
    {
        lock (_lock)
            InTransaction(() =>
            {
                Exec("DELETE FROM emails WHERE tenant = $id", ("$id", id));
                Exec("DELETE FROM signups WHERE tenant = $id", ("$id", id));
                Exec("DELETE FROM stats WHERE tenant = $id", ("$id", id));
                Exec("DELETE FROM tenants WHERE id = $id", ("$id", id));
            });
    }

    public void SaveSignup(Signup s)
    {
        lock (_lock)
            Exec("INSERT OR REPLACE INTO signups VALUES ($t, $n, $ps, $ph, $l, $cs, $ch, $ce, $a, $ls, $co)", ("$t", s.TenantId), ("$n", s.Name),
                ("$ps", s.PasswordSalt), ("$ph", s.PasswordHash), ("$l", s.Language), ("$cs", s.CodeSalt), ("$ch", s.CodeHash),
                ("$ce", Text(s.CodeExpires)), ("$a", s.Attempts), ("$ls", Text(s.LastSent)), ("$co", s.Codes));
    }

    public Signup? SignupOf(string tenantId)
    {
        lock (_lock)
        {
            using var c = Command("SELECT tenant, name, password_salt, password_hash, language, code_salt, code_hash, code_expires, attempts, last_sent, codes FROM signups WHERE tenant = $t");
            c.Parameters.AddWithValue("$t", tenantId);
            using var r = c.ExecuteReader();
            return r.Read() ? new Signup(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
                Time(r.GetValue(7))!.Value, r.GetInt32(8), Time(r.GetValue(9))!.Value, r.GetInt32(10)) : null;
        }
    }

    public void DeleteSignup(string tenantId)
    {
        lock (_lock) Exec("DELETE FROM signups WHERE tenant = $t", ("$t", tenantId));
    }

    public void UpdateStats(string tenantId, TenantStats stats)
    {
        lock (_lock)
            Exec("INSERT OR REPLACE INTO stats VALUES ($t, $d, $u, $p)", ("$t", tenantId), ("$d", stats.Devices), ("$u", stats.Users), ("$p", stats.Plan));
    }

    public TenantStats? StatsOf(string tenantId)
    {
        lock (_lock)
        {
            using var c = Command("SELECT devices, users, plan FROM stats WHERE tenant = $t");
            c.Parameters.AddWithValue("$t", tenantId);
            using var r = c.ExecuteReader();
            return r.Read() ? new TenantStats(r.GetInt32(0), r.GetInt32(1), r.GetString(2)) : null;
        }
    }

    /// <summary>Creates the cloud owner's account or sets its new password.</summary>
    public void SetOwner(string email, string password)
    {
        var (salt, hash) = PasswordHasher.Hash(password);
        lock (_lock)
            Exec("INSERT INTO owners VALUES ($e, $s, $h, $c) ON CONFLICT(email) DO UPDATE SET password_salt = $s, password_hash = $h",
                ("$e", Normalize(email)), ("$s", salt), ("$h", hash), ("$c", Text(DateTime.UtcNow)));
    }

    /// <summary>True when the e-mail is an owner's and the password is right.</summary>
    public bool VerifyOwner(string email, string password)
    {
        string? salt = null, hash = null;
        lock (_lock)
        {
            using var c = Command("SELECT password_salt, password_hash FROM owners WHERE email = $e");
            c.Parameters.AddWithValue("$e", Normalize(email));
            using var r = c.ExecuteReader();
            if (r.Read()) (salt, hash) = (r.GetString(0), r.GetString(1));
        }
        if (salt == null) { PasswordHasher.Hash(password); return false; }   // the same work: no hint which e-mails are owners
        return PasswordHasher.Verify(password, salt, hash);
    }

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }
}
