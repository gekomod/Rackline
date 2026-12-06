using System.Text.Json;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>RouterOS version, update channel, RouterBOARD firmware and installed packages.</summary>
public sealed class UpdateInfo
{
    public string Channel { get; set; } = "";
    public string Installed { get; set; } = "";
    public string? Latest { get; set; }
    public string Status { get; set; } = "";
    public string? Board { get; set; }
    public string? CurrentFirmware { get; set; }
    public string? UpgradeFirmware { get; set; }
    public List<(string Name, string Version, bool Disabled)> Packages { get; } = new();
    public DateTime Checked { get; set; } = DateTime.Now;

    public bool UpdateAvailable => Latest is { Length: > 0 } l && Installed.Length > 0 && Norm(l) != Norm(Installed);
    public bool FirmwareUpgradeAvailable => CurrentFirmware is { Length: > 0 } c && UpgradeFirmware is { Length: > 0 } u && Norm(c) != Norm(u);
    private static string Norm(string v) => v.Split(' ')[0].Trim();
}

/// <summary>
/// MikroTik updates: RouterOS (/system package update) and RouterBOARD firmware (/system routerboard),
/// over the REST API (RouterOS 7) or SSH (any RouterOS). Installing reboots the router.
/// </summary>
public static class MikroTikUpdates
{
    public static readonly IReadOnlyList<string> Channels = new[] { "stable", "long-term", "testing", "development" };

    public static bool Supported(Device d) => !d.IsDemo && (d.Access == "rest" || Vendors.Detect(d) == "MikroTik");

    private static bool UseRest(Device d) => d.Access == "rest";

    private static MikroTikRest Rest(Device d, CredentialProfile cred, Action<string> onTrusted) =>
        MikroTikRest.For(d, cred, (stored, _) => stored == null, onTrusted, 20000);

    private static string S(JsonElement e, string n) => MikroTikRest.S(e, n);

    // ── Read / check ───────────────────────────────────────────

    /// <param name="online">true = ask MikroTik's servers for the latest version (check-for-updates).</param>
    public static async Task<UpdateInfo> CheckAsync(Device d, CredentialProfile cred, bool online, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        if (!UseRest(d)) return await Task.Run(() => CheckSsh(d, cred, online, onHostKey), ct);
        using var api = Rest(d, cred, onTrusted);
        if (online)
        {
            try { await api.PostAsync("system/package/update/check-for-updates", new { once = "" }, ct); }
            catch (RestException ex) when (!ex.AuthFailed && !ex.Unreachable)
            {
                await api.PostAsync("system/package/update/check-for-updates", null, ct); // older 7.x without "once"
            }
        }
        var info = new UpdateInfo();
        var upd = await api.GetAsync("system/package/update", ct);
        // The check runs in the background on the router ("finding out latest version...") — wait up to ~20 s.
        for (var i = 0; online && i < 20 && (S(upd, "status").Contains("finding", StringComparison.OrdinalIgnoreCase)
                 || S(upd, "status").Contains("checking", StringComparison.OrdinalIgnoreCase) || S(upd, "latest-version").Length == 0 && S(upd, "status").Length == 0); i++)
        {
            await Task.Delay(1000, ct);
            upd = await api.GetAsync("system/package/update", ct);
        }
        info.Channel = S(upd, "channel");
        info.Installed = S(upd, "installed-version");
        info.Latest = S(upd, "latest-version") is { Length: > 0 } l ? l : null;
        info.Status = S(upd, "status");
        foreach (var rb in await api.ListAsync("system/routerboard", ct))
        {
            info.Board = S(rb, "model") is { Length: > 0 } m ? m : S(rb, "board-name");
            info.CurrentFirmware = S(rb, "current-firmware");
            info.UpgradeFirmware = S(rb, "upgrade-firmware");
        }
        foreach (var p in await api.ListAsync("system/package", ct))
            info.Packages.Add((S(p, "name"), S(p, "version"), S(p, "disabled") == "true"));
        if (info.Installed.Length == 0) info.Installed = info.Packages.FirstOrDefault(p => p.Name == "routeros").Version ?? "";
        return info;
    }

    public static async Task SetChannelAsync(Device d, CredentialProfile cred, string channel, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        if (!Channels.Contains(channel)) throw new ArgumentException(L.T("Nieznany kanał aktualizacji."));
        if (!UseRest(d)) { await Task.Run(() => Ssh(d, cred, onHostKey, $"/system package update set channel={channel}"), ct); return; }
        using var api = Rest(d, cred, onTrusted);
        await api.PostAsync("system/package/update/set", new { channel }, ct);
    }

    /// <summary>Downloads and installs the latest RouterOS of the channel; the router reboots by itself.</summary>
    public static async Task<string> InstallAsync(Device d, CredentialProfile cred, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        try
        {
            if (!UseRest(d)) await Task.Run(() => Ssh(d, cred, onHostKey, "/system package update install"), ct);
            else
            {
                using var api = Rest(d, cred, onTrusted);
                await api.PostAsync("system/package/update/install", null, ct);
            }
        }
        // The router drops the connection when it reboots into the new version — that is the expected outcome.
        catch (Exception ex) when (ex is RestException { AuthFailed: false } || ex is Renci.SshNet.Common.SshConnectionException || ex is System.Net.Sockets.SocketException || ex is TimeoutException) { }
        return L.T("Pobieranie i instalacja rozpoczęte — router uruchomi się ponownie (zwykle 1–3 min).");
    }

    /// <summary>RouterBOARD firmware upgrade; takes effect after a reboot.</summary>
    public static async Task UpgradeFirmwareAsync(Device d, CredentialProfile cred, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        if (!UseRest(d)) { await Task.Run(() => Ssh(d, cred, onHostKey, "/system routerboard upgrade"), ct); return; }
        using var api = Rest(d, cred, onTrusted);
        await api.PostAsync("system/routerboard/upgrade", null, ct);
    }

    public static async Task RebootAsync(Device d, CredentialProfile cred, Action<string> onTrusted, Action<string> onHostKey, CancellationToken ct = default)
    {
        try
        {
            if (!UseRest(d)) await Task.Run(() => Ssh(d, cred, onHostKey, "/system reboot"), ct);
            else
            {
                using var api = Rest(d, cred, onTrusted);
                await api.PostAsync("system/reboot", null, ct);
            }
        }
        catch (Exception ex) when (ex is RestException { AuthFailed: false } || ex is Renci.SshNet.Common.SshConnectionException || ex is System.Net.Sockets.SocketException || ex is TimeoutException) { }
    }

    // ── SSH (RouterOS CLI) ─────────────────────────────────────

    private static string Ssh(Device d, CredentialProfile cred, Action<string> onHostKey, string command)
    {
        using var client = SshConnector.Create(d.Ip, d.SshPort, d, cred, (stored, _) => stored == null, onHostKey);
        client.Connect();
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(60);
        var output = cmd.Execute();
        try { client.Disconnect(); } catch (Exception) { }
        if (output.Contains("failure:") || output.Contains("bad command") || output.Contains("syntax error"))
            throw new InvalidOperationException(output.Trim());
        return output;
    }

    private static UpdateInfo CheckSsh(Device d, CredentialProfile cred, bool online, Action<string> onHostKey)
    {
        var text = Ssh(d, cred, onHostKey,
            (online ? "/system package update check-for-updates once; " : "") +
            "/system package update print; :put \"---rb---\"; /system routerboard print; :put \"---pkg---\"; /system package print terse");
        return ParseSsh(text);
    }

    private static readonly Regex KeyValue = new(@"^\s*([a-z-]+):\s*(.*)$", RegexOptions.Multiline);

    internal static UpdateInfo ParseSsh(string text)
    {
        var info = new UpdateInfo();
        var parts = text.Replace("\r", "").Split(new[] { "---rb---", "---pkg---" }, StringSplitOptions.None);
        string Get(string block, string key) => KeyValue.Matches(block).FirstOrDefault(m => m.Groups[1].Value == key)?.Groups[2].Value.Trim() ?? "";
        info.Channel = Get(parts[0], "channel");
        info.Installed = Get(parts[0], "installed-version");
        info.Latest = Get(parts[0], "latest-version") is { Length: > 0 } l ? l : null;
        info.Status = Get(parts[0], "status");
        if (parts.Length > 1)
        {
            info.Board = Get(parts[1], "model") is { Length: > 0 } m ? m : Get(parts[1], "board-name");
            info.CurrentFirmware = Get(parts[1], "current-firmware");
            info.UpgradeFirmware = Get(parts[1], "upgrade-firmware");
        }
        if (parts.Length > 2)
            foreach (var line in parts[2].Split('\n'))
            {
                var name = Regex.Match(line, @"\bname=(\S+)"); var ver = Regex.Match(line, @"\bversion=(\S+)");
                if (name.Success) info.Packages.Add((name.Groups[1].Value, ver.Success ? ver.Groups[1].Value : "", Regex.IsMatch(line, @"^\s*\d+\s+X\s")));
            }
        return info;
    }
}
