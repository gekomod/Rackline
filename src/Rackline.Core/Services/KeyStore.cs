using System.Security.Cryptography;
using System.Text;

namespace Rackline.Services;

/// <summary>The key directory or the recovery key does not open the server's data.</summary>
public sealed class KeyStoreException : Exception
{
    public KeyStoreException(string message) : base(message) { }
}

/// <summary>32 random bytes that never leave this machine; together with the installation ID they make the machine key.</summary>
public interface IMachineSecret
{
    byte[] LoadOrCreate();
}

/// <summary>Windows: the secret protected with DPAPI for this computer (LocalMachine), readable by the service account.</summary>
public sealed class DpapiMachineSecret : IMachineSecret
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Rackline.Server.Machine.v1");
    private readonly string _path;
    public DpapiMachineSecret(string path) => _path = path;

    public byte[] LoadOrCreate()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI");
        if (File.Exists(_path))
            try { return ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.LocalMachine); }
            catch (CryptographicException) { throw new KeyStoreException($"Cannot read the machine key {_path} (was it copied from another computer?)"); }
        var secret = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllBytes(_path, ProtectedData.Protect(secret, Entropy, DataProtectionScope.LocalMachine));
        return secret;
    }
}

/// <summary>Linux / Docker: the secret in a file readable only by the service user (0600), outside the data directory.</summary>
public sealed class FileMachineSecret : IMachineSecret
{
    private readonly string _path;
    public FileMachineSecret(string path) => _path = path;

    public byte[] LoadOrCreate()
    {
        if (File.Exists(_path))
        {
            var b = File.ReadAllBytes(_path);
            if (b.Length != 32) throw new KeyStoreException($"The machine key {_path} is damaged.");
            return b;
        }
        var secret = RandomNumberGenerator.GetBytes(32);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new FileStream(_path, options)) f.Write(secret);
        return secret;
    }
}

public sealed record KeyOpenResult(byte[] Dek, string? NewRecoveryKey);

/// <summary>
/// Rackline Server keys (3.18). A random data key (DEK) encrypts the database, history, configuration backups and backups.
/// It is stored twice: wrapped by the machine key (KEK = HKDF-SHA256(machine secret, salt = SHA-256(installation ID),
/// "rackline-db-v1")) in the key directory, and wrapped by the recovery key next to the data — the recovery key itself is
/// shown once and never stored, so a copied data directory opens only with it.
/// </summary>
public sealed class KeyStore
{
    private static readonly byte[] Magic = "RLK1"u8.ToArray();
    private readonly string _keyDir, _recoveryFile;
    private readonly IMachineSecret _machine;

    public KeyStore(string keyDir, string recoveryFile, IMachineSecret machine)
    {
        _keyDir = keyDir;
        _recoveryFile = recoveryFile;
        _machine = machine;
    }

    private string WrapFile => Path.Combine(_keyDir, "dek.wrap");
    private string IdFile => Path.Combine(_keyDir, "install.id");

    /// <summary>Random ID of this installation (license binding, key salt); created with the key directory.</summary>
    public string InstallId
    {
        get
        {
            if (File.Exists(IdFile) && File.ReadAllText(IdFile).Trim() is { Length: 32 } id) return id;
            Directory.CreateDirectory(_keyDir);
            var created = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            File.WriteAllText(IdFile, created);
            return created;
        }
    }

    /// <summary>Opens the data key; creates it (and returns the new recovery key) only when there is no data yet.</summary>
    public KeyOpenResult OpenOrCreate(bool dataExists)
    {
        if (File.Exists(WrapFile))
            return new KeyOpenResult(Unwrap(File.ReadAllBytes(WrapFile), Kek()) ?? throw new KeyStoreException(
                $"The key directory {_keyDir} does not open the data of this server (keys from another machine?). Use: rackline-server recover <recovery key>"), null);
        if (dataExists)
            throw new KeyStoreException($"The data is encrypted but the key directory {_keyDir} has no keys. Restore it, or use: rackline-server recover <recovery key>");
        var (dek, recovery) = Create();
        return new KeyOpenResult(dek, recovery);
    }

    /// <summary>New data key and recovery key (the caller re-encrypts the data with the new key).</summary>
    public (byte[] Dek, string RecoveryKey) Rekey() => Create();

    /// <summary>Opens the data key with the recovery key and wraps it for this machine.</summary>
    public byte[] Recover(string recoveryKey)
    {
        var raw = ParseRecovery(recoveryKey) ?? throw new KeyStoreException("The recovery key has the wrong format (8 groups of 4 characters).");
        if (!File.Exists(_recoveryFile)) throw new KeyStoreException($"No recovery data: {_recoveryFile}");
        var dek = Unwrap(File.ReadAllBytes(_recoveryFile), RecoveryKek(raw)) ?? throw new KeyStoreException("The recovery key does not open this data.");
        Write(WrapFile, Wrap(dek, Kek()));
        return dek;
    }

    private (byte[] Dek, string Recovery) Create()
    {
        var dek = RandomNumberGenerator.GetBytes(32);
        var raw = RandomNumberGenerator.GetBytes(20);
        Write(WrapFile, Wrap(dek, Kek()));
        Write(_recoveryFile, Wrap(dek, RecoveryKek(raw)));
        return (dek, FormatRecovery(raw));
    }

    private byte[] Kek() => HKDF.DeriveKey(HashAlgorithmName.SHA256, _machine.LoadOrCreate(), 32,
        SHA256.HashData(Encoding.ASCII.GetBytes(InstallId)), "rackline-db-v1"u8.ToArray());

    private static byte[] RecoveryKek(byte[] raw) => HKDF.DeriveKey(HashAlgorithmName.SHA256, raw, 32, "rackline-recovery"u8.ToArray(), "rackline-db-v1"u8.ToArray());

    private static void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }

    private static byte[] Wrap(byte[] dek, byte[] kek)
    {
        var buf = new byte[4 + 12 + 16 + dek.Length];
        Magic.CopyTo(buf, 0);
        RandomNumberGenerator.Fill(buf.AsSpan(4, 12));
        using var aes = new AesGcm(kek, 16);
        aes.Encrypt(buf.AsSpan(4, 12), dek, buf.AsSpan(32), buf.AsSpan(16, 16), Magic);
        return buf;
    }

    private static byte[]? Unwrap(byte[] buf, byte[] kek)
    {
        if (buf.Length != 4 + 12 + 16 + 32 || !buf.AsSpan(0, 4).SequenceEqual(Magic)) return null;
        var dek = new byte[32];
        try
        {
            using var aes = new AesGcm(kek, 16);
            aes.Decrypt(buf.AsSpan(4, 12), buf.AsSpan(32), buf.AsSpan(16, 16), dek, Magic);
            return dek;
        }
        catch (CryptographicException) { return null; }
    }

    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>20 bytes → 32 base32 characters in 8 groups of 4 ("ABCD-EFGH-…").</summary>
    public static string FormatRecovery(byte[] raw)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in raw)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Base32[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        var s = sb.ToString();
        return string.Join('-', Enumerable.Range(0, s.Length / 4).Select(i => s.Substring(i * 4, 4)));
    }

    private static byte[]? ParseRecovery(string text)
    {
        var s = new string(text.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (s.Length != 32) return null;
        var raw = new byte[20];
        int buffer = 0, bits = 0, n = 0;
        foreach (var c in s)
        {
            var v = Base32.IndexOf(c);
            if (v < 0) return null;
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { raw[n++] = (byte)(buffer >> (bits - 8)); bits -= 8; }
        }
        return raw;
    }
}
