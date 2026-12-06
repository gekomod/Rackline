using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Rackline.Services;

/// <summary>Encrypts the secrets kept in the database (passwords, keys, tokens).</summary>
public interface ISecretProtector
{
    string? Protect(string? plain);
    /// <summary>The plain text, or "" when the cipher cannot be read (other key, other account, damaged).</summary>
    string Unprotect(string? cipher);
}

/// <summary>The app (as before 3.18): Windows DPAPI bound to the current Windows user.</summary>
public sealed class DpapiUserProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Rackline.Vault.v1");

    public string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI");
        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));
    }

    public string Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher) || !OperatingSystem.IsWindows()) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(cipher), Entropy, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return ""; }
        catch (FormatException) { return ""; }
    }
}

/// <summary>Rackline Server (3.18): AES-256-GCM with a key derived from the server's data key; "srv1:" + base64(nonce | tag | cipher).</summary>
public sealed class AesGcmProtector : ISecretProtector
{
    public const string Prefix = "srv1:";
    private readonly byte[] _key;

    public AesGcmProtector(byte[] key)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256 key must be 32 bytes", nameof(key));
        _key = key.ToArray();
    }

    public string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var data = Encoding.UTF8.GetBytes(plain);
        var buf = new byte[12 + 16 + data.Length];
        RandomNumberGenerator.Fill(buf.AsSpan(0, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(buf.AsSpan(0, 12), data, buf.AsSpan(28), buf.AsSpan(12, 16));
        return Prefix + Convert.ToBase64String(buf);
    }

    public string Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher) || !cipher.StartsWith(Prefix, StringComparison.Ordinal)) return "";
        try
        {
            var buf = Convert.FromBase64String(cipher[Prefix.Length..]);
            if (buf.Length < 28) return "";
            var plain = new byte[buf.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(buf.AsSpan(0, 12), buf.AsSpan(28), buf.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException) { return ""; }
        catch (FormatException) { return ""; }
    }
}

/// <summary>Where the license keeps its machine binding and the one-time trial mark.</summary>
public interface ILicenseHost
{
    /// <summary>ID of this installation, bound into keys issued for one computer.</summary>
    string MachineId { get; }
    bool TrialUsed();
    void MarkTrial(DateTime day);
}

/// <summary>The app: MachineGuid of Windows, the trial mark in HKCU (as before 3.18).</summary>
public sealed class RegistryLicenseHost : ILicenseHost
{
    private const string RegPath = @"Software\Rackline";
    private string? _id;

    public string MachineId => _id ??= Compute();

    private static string Compute()
    {
        if (OperatingSystem.IsWindows())
            try
            {
                using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                if (k?.GetValue("MachineGuid") is string g && g.Length > 0) return LicenseFormat.MachineId(g);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return LicenseFormat.MachineId(Environment.MachineName);
    }

    public bool TrialUsed()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { using var k = Registry.CurrentUser.OpenSubKey(RegPath); return k?.GetValue("LicenseTrial") != null; }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    public void MarkTrial(DateTime day)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { using var k = Registry.CurrentUser.CreateSubKey(RegPath); k.SetValue("LicenseTrial", day.ToString("yyyy-MM-dd")); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}

/// <summary>Rackline Server: the random installation ID (stable across OS reinstalls and in Docker), the trial mark in a file.</summary>
public sealed class FileLicenseHost : ILicenseHost
{
    private readonly string _trialPath;

    public FileLicenseHost(string installId, string trialPath)
    {
        MachineId = LicenseFormat.MachineId(installId);
        _trialPath = trialPath;
    }

    public string MachineId { get; }
    public bool TrialUsed() => File.Exists(_trialPath);

    public void MarkTrial(DateTime day)
    {
        try { File.WriteAllText(_trialPath, day.ToString("yyyy-MM-dd")); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
    }
}
