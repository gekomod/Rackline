using System.IO;
using Microsoft.Data.Sqlite;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.18: Rackline Server keeps the database, history and configuration backups encrypted (SQLCipher, AES-GCM files).</summary>
[Collection("Secrets")]
public class EncryptedStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-enc-").FullName;
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    public void Dispose()
    {
        FileVault.Key = null;
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static Device Dev(string host) => new() { Host = host, Ip = "10.0.0.1", Client = "Klient" };

    private static bool OpensPlain(string path)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
        try { cmd.ExecuteScalar(); return true; }
        catch (SqliteException) { return false; }
    }

    [Fact]
    public void Plain_database_still_opens()
    {
        var s = new LocalStore(_dir);
        s.Load();
        s.Db.Devices.Add(Dev("plain-01"));
        s.Save();
        Assert.True(OpensPlain(s.FilePath));
        var again = new LocalStore(_dir);
        again.Load();
        Assert.Contains(again.Db.Devices, d => d.Host == "plain-01");
    }

    [Fact]
    public void Keyed_database_roundtrip_and_unreadable_without_key()
    {
        var s = new LocalStore(_dir, Key);
        s.Load();
        s.Db.Devices.Add(Dev("enc-01"));
        s.Save();
        Assert.False(OpensPlain(s.FilePath));
        Assert.DoesNotContain("enc-01", File.ReadAllText(s.FilePath));
        var again = new LocalStore(_dir, Key);
        again.Load();
        Assert.Contains(again.Db.Devices, d => d.Host == "enc-01");
        Assert.Null(again.StartupNotice);
    }

    [Fact]
    public void Keys_of_another_installation_refuse_to_open_and_leave_the_data_untouched()
    {
        var s = new LocalStore(_dir, Key);
        s.Load();
        s.Db.Devices.Add(Dev("enc-01"));
        s.Save();
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(s.FilePath);
        var files = Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray();

        var other = new LocalStore(_dir, Enumerable.Range(100, 32).Select(i => (byte)i).ToArray());
        Assert.Throws<KeyStoreException>(other.Load);

        SqliteConnection.ClearAllPools();
        Assert.Equal(files, Directory.GetFiles(_dir, "*", SearchOption.AllDirectories).OrderBy(f => f).ToArray());
        Assert.Equal(before, File.ReadAllBytes(s.FilePath));
        var again = new LocalStore(_dir, Key);
        again.Load();
        Assert.Contains(again.Db.Devices, d => d.Host == "enc-01");
    }

    [Fact]
    public void Keyed_daily_backup_is_encrypted_with_same_key()
    {
        var s = new LocalStore(_dir, Key);
        s.Load();
        var backup = Directory.GetFiles(s.BackupsDirectory, "rackline-*.db").Single();
        Assert.False(OpensPlain(backup));
        var target = Path.Combine(_dir, "copy.db");
        s.BackupTo(target);
        Assert.False(OpensPlain(target));
    }

    [Fact]
    public void History_keyed_roundtrip()
    {
        using (var h = new HistoryStore(_dir, Key))
            h.AddEvent("sw-01", "K", "test", StatusKind.Info, "zdarzenie-x");
        Assert.False(OpensPlain(Path.Combine(_dir, "history.db")));
        using var again = new HistoryStore(_dir, Key);
        Assert.Contains(again.Events(DateTime.Now.AddHours(-1), DateTime.Now.AddHours(1)), e => e.Message == "zdarzenie-x");
    }

    [Fact]
    public void FileVault_plain_when_no_key()
    {
        var p = Path.Combine(_dir, "a.cfg");
        FileVault.Write(p, "/ip address\nadd address=10.0.0.1");
        Assert.Equal("/ip address\nadd address=10.0.0.1", File.ReadAllText(p));
        Assert.Equal("/ip address\nadd address=10.0.0.1", FileVault.Read(p));
    }

    [Fact]
    public void FileVault_encrypted_has_header_and_roundtrips()
    {
        var p = Path.Combine(_dir, "b.cfg");
        FileVault.Key = Key;
        FileVault.Write(p, "secret community=tajna");
        var raw = File.ReadAllBytes(p);
        Assert.Equal("RLV1"u8.ToArray(), raw[..4]);
        Assert.DoesNotContain("tajna", System.Text.Encoding.Latin1.GetString(raw));
        Assert.Equal("secret community=tajna", FileVault.Read(p));
    }

    [Fact]
    public void FileVault_reads_legacy_plain()
    {
        var p = Path.Combine(_dir, "c.cfg");
        File.WriteAllText(p, "stary plik");
        FileVault.Key = Key;
        Assert.Equal("stary plik", FileVault.Read(p));
    }

    [Fact]
    public void Config_backup_diff_reads_through_vault()
    {
        FileVault.Key = Key;
        var a = Path.Combine(_dir, "1.cfg"); var b = Path.Combine(_dir, "2.cfg");
        FileVault.Write(a, "linia 1\nlinia 2");
        FileVault.Write(b, "linia 1\nlinia 3");
        var diff = ConfigBackup.Diff(a, b);
        Assert.Contains(diff.Lines, l => l.Text.Contains("linia 3"));
    }
}

public class FileVaultLinesTests
{
    [Fact]
    public void ReadLines_matches_File_ReadAllLines()
    {
        var p = Path.GetTempFileName();
        try
        {
            foreach (var text in new[] { "a\r\nb\r\n", "a\nb", "a\rb\n\n", "", "\n" })
            {
                File.WriteAllText(p, text);
                Assert.Equal(File.ReadAllLines(p), FileVault.ReadLines(p));
            }
        }
        finally { File.Delete(p); }
    }
}
