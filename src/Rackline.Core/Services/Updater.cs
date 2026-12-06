using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>A newer Rackline release on GitHub.</summary>
public sealed record AppRelease(Version Version, string Tag, string Notes, string PageUrl, string AssetName, string AssetUrl, long Size, string? Sha256, bool UsesSetup);

/// <summary>
/// Application updates from GitHub Releases (gekomod/Rackline): checks the latest release, downloads the installer that
/// matches how Rackline was installed (Rackline-Setup.exe → /update, MSI → msiexec /passive), verifies its SHA-256
/// against the digest GitHub publishes for the asset and starts it. The installer closes Rackline and starts it again.
/// </summary>
public static class Updater
{
    public const string Repo = "gekomod/Rackline";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    static Updater()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Rackline/" + Infrastructure.AppInfo.Version);
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static Version Current => Version.TryParse(Infrastructure.AppInfo.Version.Split('-', '+')[0], out var v) ? v : new Version(0, 0);

    /// <summary>Installed with Rackline-Setup.exe (its uninstall key exists) — otherwise the MSI is used.</summary>
    public static bool InstalledWithSetup
    {
        get
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Rackline");
                return k?.GetValue("InstallLocation") is string;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Latest release newer than the running version, or null.</summary>
    public static async Task<AppRelease?> CheckAsync(CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V').Split('-')[0], out var version) || version <= Current) return null;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        var setup = InstalledWithSetup;
        JsonElement? pick = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (setup ? name.StartsWith("Rackline-Setup", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                      : name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) { pick = a; break; }
        }
        if (pick is not { } asset) return null;
        var digest = asset.TryGetProperty("digest", out var dg) && dg.GetString() is { } ds && ds.StartsWith("sha256:") ? ds[7..] : null;
        return new AppRelease(version, tag, root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            root.GetProperty("html_url").GetString() ?? $"https://github.com/{Repo}/releases",
            asset.GetProperty("name").GetString()!, asset.GetProperty("browser_download_url").GetString()!, asset.GetProperty("size").GetInt64(), digest, setup);
    }

    /// <summary>Downloads the installer to %TEMP%\Rackline-update and verifies size and SHA-256. Returns the file path.</summary>
    public static async Task<string> DownloadAsync(AppRelease u, IProgress<double>? progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Rackline-update");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, u.AssetName);
        var tmp = path + ".part";
        using (var resp = await Http.GetAsync(u.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tmp);
            var buf = new byte[1 << 16];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                progress?.Report(u.Size > 0 ? Math.Min(1, done / (double)u.Size) : 0);
            }
        }
        var info = new FileInfo(tmp);
        if (u.Size > 0 && info.Length != u.Size) { File.Delete(tmp); throw new InvalidDataException(L.T($"Pobrany plik ma {info.Length} B zamiast {u.Size} B — spróbuj ponownie.")); }
        if (u.Sha256 != null)
        {
            string hash;
            await using (var f = File.OpenRead(tmp)) hash = Convert.ToHexString(await SHA256.HashDataAsync(f, ct));
            if (!hash.Equals(u.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(tmp); throw new InvalidDataException(L.T("Suma kontrolna SHA-256 pobranego instalatora się nie zgadza — instalacja przerwana.")); }
        }
        File.Move(tmp, path, true);
        return path;
    }

    /// <summary>Starts the installer (asks for administrator rights). The installer closes and restarts Rackline.</summary>
    public static void Launch(AppRelease u, string path)
    {
        var psi = u.UsesSetup
            ? new ProcessStartInfo(path, "/update") { UseShellExecute = true, Verb = "runas" }
            : new ProcessStartInfo("msiexec.exe", $"/i \"{path}\" /passive /norestart") { UseShellExecute = true, Verb = "runas" };
        Process.Start(psi);
    }
}
