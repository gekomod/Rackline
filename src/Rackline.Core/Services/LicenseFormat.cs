using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

// Shared by Rackline and tools/LicenseGen (linked source). No WPF or app dependencies here.
namespace Rackline.Services;

/// <summary>License tiers. Customer is the free tier used when no valid license is installed.</summary>
public enum LicenseTier { Customer = 0, Pro = 1, Master = 2 }

/// <summary>Signed license payload (JSON inside the key).</summary>
public sealed class LicenseData
{
    /// <summary>Format version.</summary>
    public int V { get; set; } = 1;
    public string Id { get; set; } = "";
    public LicenseTier Tier { get; set; }
    public string Licensee { get; set; } = "";
    public string? Email { get; set; }
    public DateTime Issued { get; set; }
    /// <summary>Last day of validity (UTC date); null = perpetual.</summary>
    public DateTime? Expires { get; set; }
    /// <summary>Overrides the tier's device limit; null = tier default.</summary>
    public int? MaxDevices { get; set; }
    /// <summary>Overrides the tier's user limit; null = tier default.</summary>
    public int? MaxUsers { get; set; }
    /// <summary>Installation ID the key is bound to (Ustawienia → Licencja); null = any computer.</summary>
    public string? Machine { get; set; }
    public string? Note { get; set; }
}

/// <summary>What a tier allows. Limits of int.MaxValue mean "no limit".</summary>
public sealed record TierLimits(int Devices, int Users, int RetentionDays, bool Reports, bool Templates, string Support)
{
    public const int Unlimited = int.MaxValue;

    public static TierLimits For(LicenseTier tier) => tier switch
    {
        LicenseTier.Master => new(Unlimited, Unlimited, 3650, true, true, "Priorytetowe, SLA"),
        LicenseTier.Pro => new(Unlimited, 25, 365, true, true, "E-mail, dni robocze"),
        _ => new(50, 1, 7, false, false, "Społeczność (GitHub)"),
    };

    public static string Name(LicenseTier tier) => tier switch { LicenseTier.Master => "Master", LicenseTier.Pro => "Pro", _ => "Customer" };
}

/// <summary>
/// Key format: <c>RL1-&lt;base64url(json)&gt;.&lt;base64url(ECDSA P-256 / SHA-256 signature, IEEE P1363)&gt;</c>.
/// Rackline holds only the public key; the private key stays with the issuer (tools/LicenseGen).
/// </summary>
public static class LicenseFormat
{
    public const string Prefix = "RL1-";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Encode(LicenseData data, ECDsa privateKey)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        var sig = privateKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Prefix + B64(payload) + "." + B64(sig);
    }

    /// <summary>Checks the signature and parses the key; returns null with a reason on failure. Does not check expiry or machine.</summary>
    public static LicenseData? Decode(string key, ECDsa publicKey, out string? error)
    {
        error = null;
        var k = Normalize(key);
        if (!k.StartsWith(Prefix, StringComparison.Ordinal)) { error = "To nie jest klucz licencji Rackline (powinien zaczynać się od RL1-)."; return null; }
        k = k[Prefix.Length..];
        var dot = k.IndexOf('.');
        if (dot <= 0) { error = "Klucz jest niekompletny."; return null; }
        byte[] payload, sig;
        try { payload = Unb64(k[..dot]); sig = Unb64(k[(dot + 1)..]); }
        catch (FormatException) { error = "Klucz jest uszkodzony."; return null; }
        if (!publicKey.VerifyData(payload, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        { error = "Nieprawidłowy podpis — klucz nie został wydany dla Rackline albo został zmieniony."; return null; }
        try
        {
            var d = JsonSerializer.Deserialize<LicenseData>(payload, Json);
            if (d == null || d.V != 1) { error = "Nieobsługiwana wersja licencji — zaktualizuj Rackline."; return null; }
            return d;
        }
        catch (JsonException) { error = "Klucz jest uszkodzony."; return null; }
    }

    /// <summary>Key text without "#" comment lines (.lic header) and whitespace (wrapped e-mail lines).</summary>
    public static string Normalize(string? text)
    {
        var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => !l.StartsWith('#'));
        var k = new string(string.Concat(lines).Where(c => !char.IsWhiteSpace(c)).ToArray());
        var at = k.IndexOf(Prefix, StringComparison.Ordinal);
        return at > 0 ? k[at..] : k;
    }

    /// <summary>Stable ID of this Windows installation (hash of MachineGuid), e.g. 3F2A-91C0-7B4D-E812.</summary>
    public static string MachineId(string machineGuid)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("rackline-license|" + machineGuid.Trim().ToLowerInvariant()));
        var hex = Convert.ToHexString(h, 0, 8);
        return string.Join("-", Enumerable.Range(0, 4).Select(i => hex.Substring(i * 4, 4)));
    }

    public static string NewId() => "RL-" + DateTime.UtcNow.ToString("yyMMdd") + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Unb64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
