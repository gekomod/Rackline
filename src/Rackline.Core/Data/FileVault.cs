using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Rackline.Data;

/// <summary>
/// Text files Rackline keeps next to the database (configuration backups). In the app they stay plain text, as before;
/// Rackline Server sets <see cref="Key"/> and writes them AES-256-GCM encrypted ("RLV1" | nonce | tag | cipher).
/// Reading accepts both forms, so plain files from before keep working.
/// </summary>
public static class FileVault
{
    private static readonly byte[] Magic = "RLV1"u8.ToArray();

    /// <summary>File key (32 bytes) or null for plain files.</summary>
    public static byte[]? Key { get => Services.TenantScope.Current is { } scope ? scope.FileKey : _key; set => _key = value; }
    private static byte[]? _key;

    public static void Write(string path, string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        if (Key is not { } key) { File.WriteAllBytes(path, data); return; }
        var buf = new byte[4 + 12 + 16 + data.Length];
        Magic.CopyTo(buf, 0);
        RandomNumberGenerator.Fill(buf.AsSpan(4, 12));
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(buf.AsSpan(4, 12), data, buf.AsSpan(32), buf.AsSpan(16, 16), Magic);
        File.WriteAllBytes(path, buf);
    }

    /// <summary>Lines like <see cref="File.ReadAllLines(string)"/>.</summary>
    public static string[] ReadLines(string path)
    {
        var lines = Read(path).Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    public static string Read(string path)
    {
        var buf = File.ReadAllBytes(path);
        if (buf.Length < 32 || !buf.AsSpan(0, 4).SequenceEqual(Magic)) return Encoding.UTF8.GetString(buf).TrimStart('\uFEFF');
        if (Key is not { } key) throw new InvalidDataException($"{Path.GetFileName(path)}: encrypted file, no key");
        var plain = new byte[buf.Length - 32];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(buf.AsSpan(4, 12), buf.AsSpan(32), buf.AsSpan(16, 16), plain, Magic);
        }
        catch (CryptographicException) { throw new InvalidDataException($"{Path.GetFileName(path)}: cannot decrypt"); }
        return Encoding.UTF8.GetString(plain);
    }
}

/// <summary>SQLite connections, encrypted with SQLCipher when a key is given (raw 256-bit key, no passphrase derivation).</summary>
public static class SqlCipher
{
    static SqlCipher() => SQLitePCL.Batteries_V2.Init();

    public static SqliteConnection Open(string path, byte[]? key, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        c.Open();
        if (key != null)
        {
            using var k = c.CreateCommand();
            k.CommandText = $"PRAGMA key = \"x'{Convert.ToHexString(key)}'\";";
            k.ExecuteNonQuery();
        }
        return c;
    }
}
