using System.IO;
using Rackline.Infrastructure;
using System.Net.Http;
using System.Security.Cryptography;

namespace Rackline.Services.Firmware;

public sealed record FwCatalogResult(FwCatalog? Catalog, string? Warning);

/// <summary>Vendor catalogs cached in &lt;data folder&gt;\catalog, refreshed after 7 days or on request; offline → last copy with a warning.</summary>
public sealed class FirmwareCatalogStore
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    private readonly string _dir;
    private readonly HttpClient _http;
    private readonly string _dellUrl;
    private readonly Func<string, string> _hpeUrl, _hpeBase;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public FirmwareCatalogStore(string folder, HttpClient http, string? dellUrl = null, Func<string, string>? hpeUrl = null, Func<string, string>? hpeBase = null)
    {
        _dir = Path.Combine(folder, "catalog");
        _http = http;
        _dellUrl = dellUrl ?? DellCatalog.Url;
        _hpeUrl = hpeUrl ?? HpeRepo.Url;
        _hpeBase = hpeBase ?? HpeRepo.Base;
    }

    /// <summary>HttpClient for vendor downloads: normal certificate checks, generic agent name, long timeout for packages.</summary>
    public static HttpClient NewClient()
    {
        // Dell DUPs reach 1 GB (RAID, iDRAC): 2 h covers a slow link; a stalled transfer ends as a readable timeout error.
        var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Rackline");
        return http;
    }

    public async Task<FwCatalogResult> ForAsync(FwController c, bool refresh, CancellationToken ct)
    {
        try { return await Load(c, refresh, ct); }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or System.Text.Json.JsonException or EndOfStreamException)
        {
            // A proxy page or a cut download in the cache: drop it so the next refresh fetches a fresh copy.
            foreach (var f in Directory.Exists(_dir) ? Directory.GetFiles(_dir, c.Vendor + "-*") : Array.Empty<string>()) try { File.Delete(f); } catch (IOException) { }
            return new(null, L.T($"Katalog producenta jest uszkodzony ({ex.Message}) — kliknij „Odśwież”, aby pobrać go ponownie."));
        }
    }

    private async Task<FwCatalogResult> Load(FwController c, bool refresh, CancellationToken ct)
    {
        switch (c.Vendor)
        {
            case "dell":
            {
                var (path, warning) = await Fetch(_dellUrl, "dell-Catalog.xml.gz", "Dell (downloads.dell.com)", refresh, ct);
                if (path == null) return new(null, warning);
                await using var fs = File.OpenRead(path);
                var cat = await Task.Run(() => DellCatalog.Parse(fs, c.SystemId, c.Model), ct);
                return new(cat, warning);
            }
            case "hpe":
            {
                if (HpeRepo.Generation(c.Model) is not { } gen)
                    return new(null, L.T("HPE nie publikuje repozytorium pakietów .fwpkg dla serwerów Gen9 i starszych — porównanie z katalogiem nie jest dostępne. Wersje komponentów są poniżej."));
                var (path, warning) = await Fetch(_hpeUrl(gen), $"hpe-{gen}-fwrepo.json", $"HPE ({gen})", refresh, ct);
                if (path == null) return new(null, warning);
                var list = HpeRepo.Parse(await File.ReadAllTextAsync(path, ct), gen, _hpeBase(gen));
                return new(new FwCatalog("HPE", File.GetLastWriteTime(path).Date, list.Count > 0, list), warning);
            }
            default:
                return new(null, L.T("Porównanie z katalogiem producenta obsługuje serwery Dell i HPE."));
        }
    }

    private async Task<(string? Path, string? Warning)> Fetch(string url, string file, string label, bool refresh, CancellationToken ct)
    {
        var path = Path.Combine(_dir, file);
        if (!refresh && File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < MaxAge) return (path, null);
        await Gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(_dir);
            var tmp = path + ".part";
            using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var outFile = File.Create(tmp);
                await resp.Content.CopyToAsync(outFile, ct);
            }
            File.Move(tmp, path, overwrite: true);
            return (path, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            if (File.Exists(path)) return (path, L.T($"Nie udało się odświeżyć katalogu {label} ({ex.Message}) — pokazuję ostatnią pobraną kopię z {File.GetLastWriteTime(path):dd.MM.yyyy}."));
            return (null, L.T($"Nie udało się pobrać katalogu {label}: {ex.Message}. Sprawdź dostęp Rackline do internetu."));
        }
        finally { Gate.Release(); }
    }
}

/// <summary>Downloads a package from the vendor and checks it before anything reaches the controller.</summary>
public static class FirmwareDownload
{
    private static readonly string[] Extensions = { ".exe", ".fwpkg", ".bin", ".signed.flash", ".pldm", ".d9", ".hpb", ".flash" };
    public const long MaxOwnFile = 2L * 1024 * 1024 * 1024;

    public static bool IsPackageFile(string name) => Extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private const long ReportEvery = 1 << 20;
    public static readonly TimeSpan KeepDownloads = TimeSpan.FromDays(1);

    /// <summary>Removes per-install folders left behind by a crash or a closed app.</summary>
    private static void CleanUp(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var d in Directory.GetDirectories(folder))
            if (DateTime.Now - Directory.GetLastWriteTime(d) > KeepDownloads)
                try { Directory.Delete(d, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Downloads into its own subfolder of <paramref name="folder"/>, so two installs of the same package never share a file.</summary>
    public static async Task<string> DownloadAsync(HttpClient http, FwPackage p, string folder, IProgress<long>? progress, CancellationToken ct)
    {
        var uri = new Uri(p.Url);
        if (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) throw new InvalidDataException(L.T("Pakiet musi być pobierany przez HTTPS."));
        // Only .fwpkg (signed ZIP checked by iLO) may come without a checksum; Dell lists SHA-256 / MD5 for every DUP.
        if (p.Sha256 == null && p.Md5 == null && !p.FileName.EndsWith(".fwpkg", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T($"Katalog nie podaje sumy kontrolnej pakietu {p.FileName} — instalacja z katalogu przerwana. Możesz pobrać pakiet sam i wgrać go z pliku."));
        CleanUp(folder);
        var dir = Path.Combine(folder, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        var name = string.Concat(p.FileName.Split(Path.GetInvalidFileNameChars())).Trim('.', ' ');
        var path = Path.Combine(dir, name.Length > 0 ? name : "package.bin");
        var tmp = path + ".part";
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            long total = 0, reported = 0;
            var head = new byte[4];
            var headLen = 0;
            using (var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!resp.IsSuccessStatusCode) throw new HttpRequestException(L.T($"Serwer producenta odpowiedział HTTP {(int)resp.StatusCode} dla {p.FileName}."));
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tmp);
                var buf = new byte[1 << 16];
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    if (headLen < head.Length) { var k = Math.Min(n, head.Length - headLen); Array.Copy(buf, 0, head, headLen, k); headLen += k; }
                    sha.AppendData(buf, 0, n);
                    md5.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    total += n;
                    if (total - reported >= ReportEvery) { reported = total; progress?.Report(total); }
                }
            }
            if (reported != total) progress?.Report(total);
            if (p.Size > 0 && total != p.Size) throw new InvalidDataException(L.T($"Pobrany plik ma {total} B, katalog podaje {p.Size} B — instalacja przerwana."));
            if (p.Sha256 != null && Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant() != p.Sha256)
                throw new InvalidDataException(L.T("Suma SHA-256 pobranego pliku nie zgadza się z katalogiem producenta — instalacja przerwana."));
            if (p.Sha256 == null && p.Md5 != null && Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant() != p.Md5)
                throw new InvalidDataException(L.T("Suma MD5 pobranego pliku nie zgadza się z katalogiem producenta — instalacja przerwana."));
            // Dell DUP is a Windows executable ("MZ"), .fwpkg a ZIP ("PK"); anything else (an HTML error page) is not a package.
            var magic = System.Text.Encoding.ASCII.GetString(head, 0, Math.Min(headLen, 2));
            if (p.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && magic != "MZ" || p.FileName.EndsWith(".fwpkg", StringComparison.OrdinalIgnoreCase) && magic != "PK")
                throw new InvalidDataException(L.T("Pobrany plik nie jest pakietem firmware (serwer producenta zwrócił coś innego) — instalacja przerwana."));
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex)
        {
            try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new HttpRequestException(L.T($"Pobieranie {p.FileName} przerwane — przekroczono czas oczekiwania na serwer producenta. Spróbuj ponownie."), ex);
            throw;
        }
    }
}
