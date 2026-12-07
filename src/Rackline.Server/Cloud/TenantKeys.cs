using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Rackline.Server.Cloud;

/// <summary>
/// The data key of a company in the cloud: a random 32-byte key in keys/tenants/&lt;id&gt;.key, wrapped (AES-GCM, the
/// company id as associated data) with a key derived from the server's master data key (HKDF "rackline-tenant:&lt;id&gt;").
/// A key file copied to another company's name, or opened with another master key, does not open.
/// </summary>
public static partial class TenantKeys
{
    private static readonly byte[] Magic = "RLTK1"u8.ToArray();
    private const int NonceSize = 12, TagSize = 16, KeySize = 32;

    [GeneratedRegex("^[a-z0-9]{26}$")]
    private static partial Regex IdPattern();

    /// <summary>A company id made by <see cref="CloudRegistry"/>: 26 characters a–z, 0–9 (a file name, never a path).</summary>
    public static bool IsValidId(string? id) => id != null && IdPattern().IsMatch(id);

    public static string FileOf(string keyDir, string tenantId) => Path.Combine(keyDir, "tenants", tenantId + ".key");

    public static byte[] LoadOrCreate(string keyDir, string tenantId, byte[] masterDek)
    {
        if (!IsValidId(tenantId)) throw new ArgumentException($"Invalid company id {tenantId}", nameof(tenantId));
        var file = FileOf(keyDir, tenantId);
        var wrap = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterDek, KeySize, null, Encoding.ASCII.GetBytes("rackline-tenant:" + tenantId));
        var ad = Encoding.ASCII.GetBytes(tenantId);
        if (File.Exists(file)) return Unwrap(File.ReadAllBytes(file), wrap, ad, file);

        var key = RandomNumberGenerator.GetBytes(KeySize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[KeySize];
        var tag = new byte[TagSize];
        using (var gcm = new AesGcm(wrap, TagSize)) gcm.Encrypt(nonce, key, cipher, tag, ad);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using var f = new FileStream(file, options);
            f.Write(Magic); f.Write(nonce); f.Write(tag); f.Write(cipher);
            f.Flush(true);
        }
        catch (IOException) when (File.Exists(file))
        {
            return Unwrap(File.ReadAllBytes(file), wrap, ad, file);   // made at the same moment by another thread
        }
        return key;
    }

    private static byte[] Unwrap(byte[] data, byte[] wrap, byte[] ad, string file)
    {
        if (data.Length != Magic.Length + NonceSize + TagSize + KeySize || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException($"{file} is not a Rackline company key.");
        var key = new byte[KeySize];
        using var gcm = new AesGcm(wrap, TagSize);
        gcm.Decrypt(data.AsSpan(Magic.Length, NonceSize), data.AsSpan(Magic.Length + NonceSize + TagSize, KeySize),
            data.AsSpan(Magic.Length + NonceSize, TagSize), key, ad);
        return key;
    }
}
