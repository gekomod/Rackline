using System.IO;
using System.Text.RegularExpressions;
using Rackline.Models;
using Renci.SshNet;
using Rackline.Infrastructure;

using Rackline.Data;

namespace Rackline.Services;

/// <summary>
/// Pulls the running configuration over SSH and keeps versions in %LOCALAPPDATA%\Rackline\configs\{host}\.
/// A new version file is written only when the configuration actually changed.
/// </summary>
public static class ConfigBackup
{
    public sealed record Outcome(bool Changed, int Versions, ConfigDiff? Diff, string? Error)
    {
        public string Command { get; init; } = "";
        public string? File { get; init; }
        public long Bytes { get; init; }
        public int Lines { get; init; }
    }

    // Lines that change on every export and would make every backup look different.
    private static readonly Regex Volatile = new(
        @"^(! Last configuration change|! NVRAM config last updated|ntp clock-period|# \w{3}/\d{2}/\d{4} \d{2}:\d{2}:\d{2} by RouterOS|# [a-z]{3}/\d{2}/\d{4}|## Last commit:|#conf_file_ver=|Current configuration : \d+ bytes|Building configuration)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Ansi = new(@"\x1b\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);

    public static string FolderFor(string root, string host) => Path.Combine(root, string.Concat(host.Split(Path.GetInvalidFileNameChars())));

    public static Outcome Run(Device device, CredentialProfile cred, string root, SshConnector.HostKeyPolicy policy, Action<string> onTrusted)
    {
        string text;
        var command = Vendors.BackupCommand(device);
        try
        {
            using var client = SshConnector.Create(device.Ip, device.SshPort, device, cred, policy, onTrusted);
            client.Connect();
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(90);
            var result = cmd.Execute();
            if (string.IsNullOrWhiteSpace(result))
                return new Outcome(false, Count(root, device.Host), null,
                    string.IsNullOrWhiteSpace(cmd.Error) ? L.T($"Urządzenie nie zwróciło konfiguracji (kod wyjścia {cmd.ExitStatus?.ToString() ?? "?"}).") : L.T($"Błąd polecenia: {cmd.Error.Trim()}"))
                { Command = command };
            text = Normalize(result);
            client.Disconnect();
        }
        catch (Exception ex)
        {
            return new Outcome(false, Count(root, device.Host), null, SshConnector.Describe(ex) + $" ({ex.GetType().Name}: {ex.Message})") { Command = command };
        }
        var bytes = System.Text.Encoding.UTF8.GetByteCount(text);
        var lines = text.Split('\n').Length;

        var dir = FolderFor(root, device.Host);
        Directory.CreateDirectory(dir);
        var files = Directory.GetFiles(dir, "*.cfg").OrderBy(f => f).ToList();
        var previous = files.Count > 0 ? FileVault.Read(files[^1]) : null;
        if (previous != null && Comparable(previous) == Comparable(text))
            return new Outcome(false, files.Count, files.Count >= 2 ? Diff(files[^2], files[^1]) : null, null)
                { Command = command, File = files[^1], Bytes = bytes, Lines = lines };

        var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}.cfg");
        FileVault.Write(path, text);
        files.Add(path);
        return new Outcome(previous != null, files.Count, files.Count >= 2 ? Diff(files[^2], files[^1]) : null, null)
            { Command = command, File = path, Bytes = bytes, Lines = lines };
    }

    /// <summary>Newest saved version of a device's configuration, or null.</summary>
    public static string? LatestFile(string root, string host)
    {
        var dir = FolderFor(root, host);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.cfg").OrderBy(f => f).LastOrDefault() : null;
    }

    /// <summary>Deletes versions older than the retention period (always keeps the newest two).</summary>
    public static void Prune(string root, string host, int retentionDays)
    {
        var dir = FolderFor(root, host);
        if (!Directory.Exists(dir)) return;
        var files = Directory.GetFiles(dir, "*.cfg").OrderBy(f => f).ToList();
        foreach (var f in files.Take(Math.Max(0, files.Count - 2)))
            if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-retentionDays)) File.Delete(f);
    }

    public static int Count(string root, string host)
    {
        var dir = FolderFor(root, host);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.cfg").Length : 0;
    }

    private static string Normalize(string raw) =>
        string.Join("\n", Ansi.Replace(raw, "").Replace("\r", "").Split('\n').Select(l => l.TrimEnd())).Trim() + "\n";

    private static string Comparable(string text) =>
        string.Join("\n", text.Split('\n').Where(l => !Volatile.IsMatch(l.Trim())));

    private static string Label(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        return DateTime.TryParseExact(name, "yyyyMMdd-HHmmss", null, System.Globalization.DateTimeStyles.None, out var t)
            ? (t.Date == DateTime.Today ? L.T($"dziś {t:HH:mm}") : t.Date == DateTime.Today.AddDays(-1) ? L.T($"wczoraj {t:HH:mm}") : $"{t:dd.MM HH:mm}")
            : name;
    }

    /// <summary>Line diff (LCS on the changed middle) with 3 lines of context per hunk.</summary>
    public static ConfigDiff Diff(string oldFile, string newFile)
    {
        var a = FileVault.Read(oldFile).Split('\n');
        var b = FileVault.Read(newFile).Split('\n');
        int pre = 0;
        while (pre < a.Length && pre < b.Length && a[pre] == b[pre]) pre++;
        int suf = 0;
        while (suf < a.Length - pre && suf < b.Length - pre && a[^(suf + 1)] == b[^(suf + 1)]) suf++;

        var ma = a[pre..(a.Length - suf)];
        var mb = b[pre..(b.Length - suf)];
        var ops = new List<(char Kind, int OldNo, int NewNo, string Text)>();
        for (int i = 0; i < pre; i++) ops.Add((' ', i + 1, i + 1, a[i]));

        if (ma.Length * (long)mb.Length > 4_000_000)
        {
            // Too large for LCS — show as a block replacement.
            for (int i = 0; i < ma.Length; i++) ops.Add(('-', pre + i + 1, 0, ma[i]));
            for (int j = 0; j < mb.Length; j++) ops.Add(('+', 0, pre + j + 1, mb[j]));
        }
        else
        {
            var lcs = new int[ma.Length + 1, mb.Length + 1];
            for (int i = ma.Length - 1; i >= 0; i--)
                for (int j = mb.Length - 1; j >= 0; j--)
                    lcs[i, j] = ma[i] == mb[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            int x = 0, y = 0;
            while (x < ma.Length || y < mb.Length)
            {
                if (x < ma.Length && y < mb.Length && ma[x] == mb[y]) { ops.Add((' ', pre + x + 1, pre + y + 1, ma[x])); x++; y++; }
                else if (x < ma.Length && (y == mb.Length || lcs[x + 1, y] >= lcs[x, y + 1])) { ops.Add(('-', pre + x + 1, 0, ma[x])); x++; }
                else { ops.Add(('+', 0, pre + y + 1, mb[y])); y++; }
            }
        }
        for (int i = 0; i < suf; i++) ops.Add((' ', a.Length - suf + i + 1, b.Length - suf + i + 1, a[a.Length - suf + i]));

        // Keep changed lines plus 3 lines of context.
        var keep = new bool[ops.Count];
        for (int i = 0; i < ops.Count; i++)
            if (ops[i].Kind != ' ')
                for (int k = Math.Max(0, i - 3); k <= Math.Min(ops.Count - 1, i + 3); k++) keep[k] = true;

        var diff = new ConfigDiff
        {
            Title = $"{Label(newFile)} ↔ {Label(oldFile)}",
            Added = ops.Count(o => o.Kind == '+'),
            Removed = ops.Count(o => o.Kind == '-'),
            RestoreVersion = Path.GetFileName(oldFile),
        };
        var gap = false;
        for (int i = 0; i < ops.Count; i++)
        {
            if (!keep[i]) { gap = true; continue; }
            if (gap && diff.Lines.Count > 0) diff.Lines.Add(new DiffLine { Number = "⋯", Kind = ' ', Text = "" });
            gap = false;
            var o = ops[i];
            diff.Lines.Add(new DiffLine { Number = (o.Kind == '-' ? o.OldNo : o.NewNo).ToString(), Kind = o.Kind, Text = o.Text });
        }
        return diff;
    }
}
