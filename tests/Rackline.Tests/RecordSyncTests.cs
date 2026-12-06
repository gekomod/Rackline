using System.Text;
using System.Text.Json;
using Rackline.Data;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.18: rows exchanged between Rackline Server and the app (records without live state and local preferences).</summary>
[Collection("Secrets")]
public class RecordSyncTests : IDisposable
{
    public void Dispose() => Secrets.Protector = new DpapiUserProtector();

    private static AppDatabase Db(params Device[] devices)
    {
        var db = new AppDatabase();
        db.Devices.AddRange(devices);
        return db;
    }

    private static Device Dev(string host, string location = "") => new() { Host = host, Ip = "10.0.0.1", Client = "K", Location = location };

    [Fact]
    public void Rows_exclude_live_state_and_client_preferences()
    {
        var d = Dev("sw-01");
        d.Status = StatusKind.Down; d.Uptime = "3 d"; d.Live = new DeviceLive { SysName = "sw" }; d.LastBackup = "dziś 02:00";
        var db = Db(d);
        db.Settings.Theme = "dark"; db.Settings.LastFullBackup = DateTime.Now; db.Settings.RetentionDays = 33;
        var rows = RecordSync.Rows(db);
        var json = rows["devices"].Single().Json;
        foreach (var p in new[] { "\"Status\"", "\"Uptime\"", "\"Live\"", "\"LastBackup\"" }) Assert.DoesNotContain(p, json);
        Assert.Contains("\"Host\":\"sw-01\"", json);
        var settings = rows[RecordSync.SettingsTable].Single().Json;
        Assert.DoesNotContain("Theme", settings);
        Assert.DoesNotContain("LastFullBackup", settings);
        Assert.Contains("\"RetentionDays\":33", settings);
    }

    [Fact]
    public void Diff_detects_add_edit_delete_by_key()
    {
        var before = RecordSync.Rows(Db(Dev("a"), Dev("b"), Dev("c")));
        var after = RecordSync.Rows(Db(Dev("a", "serwerownia"), Dev("c"), Dev("d")));
        var changes = RecordSync.Diff(before, after).Where(c => c.Table == "devices").OrderBy(c => c.Key).ToList();
        Assert.Equal(new[] { "a", "b", "d" }, changes.Select(c => c.Key));
        Assert.Contains("serwerownia", changes[0].Json);
        Assert.Null(changes[1].Json);   // deleted
        Assert.NotNull(changes[2].Json);
    }

    [Fact]
    public void Apply_updates_existing_object_in_place_and_keeps_live_state()
    {
        var existing = Dev("sw-01");
        existing.Status = StatusKind.Down; existing.Live = new DeviceLive { SysName = "live" };
        var db = Db(existing);
        var edited = RecordSync.Rows(Db(Dev("sw-01", "piętro 2")))["devices"].Single().Json;
        RecordSync.Apply(db, new RowChange("devices", "sw-01", edited));
        Assert.Same(existing, db.Devices.Single());
        Assert.Equal("piętro 2", existing.Location);
        Assert.Equal(StatusKind.Down, existing.Status);
        Assert.Equal("live", existing.Live!.SysName);
    }

    [Fact]
    public void Apply_adds_and_deletes()
    {
        var db = Db(Dev("a"));
        RecordSync.Apply(db, new RowChange("devices", "b", RecordSync.Rows(Db(Dev("b")))["devices"].Single().Json));
        RecordSync.Apply(db, new RowChange("devices", "a", null));
        Assert.Equal(new[] { "b" }, db.Devices.Select(d => d.Host));
        RecordSync.Apply(db, new RowChange("devices", "nie-ma", null));   // deleting a missing row is a no-op
    }

    [Fact]
    public void New_secret_marker_is_protected_on_apply()
    {
        Secrets.Protector = new AesGcmProtector(Enumerable.Repeat((byte)5, 32).ToArray());
        var db = new AppDatabase();
        var c = new CredentialProfile { Id = "c1", Name = "ssh", Username = "admin", PasswordEnc = RecordSync.NewSecret("hasło-x") };
        var json = JsonSerializer.Serialize(c, RecordSync.RecordJson);
        RecordSync.Apply(db, new RowChange("credentials", "c1", json));
        var stored = db.Credentials.Single().PasswordEnc!;
        Assert.StartsWith("srv1:", stored);
        Assert.Equal("hasło-x", Secrets.Unprotect(stored));
    }

    [Fact]
    public void Password_hash_is_never_sent_and_kept_when_missing()
    {
        var u = new User { Email = "a@b.pl", Name = "A", Role = "Administrator", PasswordHash = "HASH", PasswordSalt = "SALT" };
        var db = new AppDatabase(); db.Users.Add(u);
        var json = RecordSync.Rows(db)["users"].Single().Json;
        Assert.DoesNotContain("HASH", json);
        RecordSync.Apply(db, new RowChange("users", "a@b.pl", json.Replace("\"Name\":\"A\"", "\"Name\":\"Anna\"")));
        Assert.Equal("Anna", u.Name);
        Assert.Equal("HASH", u.PasswordHash);

        var changed = JsonSerializer.Serialize(new User { Email = "a@b.pl", Name = "Anna", Role = "Administrator", PasswordHash = "NEW", PasswordSalt = "NS" }, RecordSync.WriteJson);
        RecordSync.Apply(db, new RowChange("users", "a@b.pl", changed));
        Assert.Equal("NEW", u.PasswordHash);   // a new password set in the app reaches the server
    }

    [Fact]
    public void Settings_apply_skips_client_and_server_fields()
    {
        var db = new AppDatabase();
        db.Settings.Theme = "light"; db.Settings.LicenseKey = "KLUCZ"; db.Settings.RetentionDays = 90;
        var incoming = new AppSettings { Theme = "dark", LicenseKey = null, RetentionDays = 30 };
        RecordSync.Apply(db, new RowChange(RecordSync.SettingsTable, RecordSync.SettingsTable, JsonSerializer.Serialize(incoming, RecordSync.WriteJson)));
        Assert.Equal(30, db.Settings.RetentionDays);
        Assert.Equal("light", db.Settings.Theme);
        Assert.Equal("KLUCZ", db.Settings.LicenseKey);
    }

    [Fact]
    public void Live_state_roundtrip()
    {
        var server = Dev("sw-01");
        server.Status = StatusKind.Warn; server.Uptime = "5 d"; server.Live = new DeviceLive { SysName = "x", Cpu = 42 };
        var client = Dev("sw-01", "biuro");
        RecordSync.ApplyLive(client, RecordSync.Live(server));
        Assert.Equal(StatusKind.Warn, client.Status);
        Assert.Equal("5 d", client.Uptime);
        Assert.Equal(42, client.Live!.Cpu);
        Assert.Equal("biuro", client.Location);
    }
}
