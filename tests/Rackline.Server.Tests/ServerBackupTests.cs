using Rackline.Services;

namespace Rackline.Server.Tests;

/// <summary>The app's "Kopia Rackline" (plain JSON + history) must never run on the server, whose data is encrypted.</summary>
public class ServerBackupTests
{
    [Fact]
    public async Task Server_does_not_run_the_apps_full_backup_even_when_migrated_settings_ask_for_it()
    {
        using var s = new TestServer();
        var folder = Path.Combine(s.Root, "kopie");
        try
        {
            s.CreateClient();
            var made = await await s.Engine.Thread.InvokeAsync(() =>
            {
                s.Engine.Store.Db.Settings.FullBackupDaily = true;
                s.Engine.Store.Db.Settings.FullBackupFolder = folder;
                s.Engine.Store.Db.Settings.LastFullBackup = DateTime.MinValue;
                return s.Engine.Hub.FullBackupIfDueAsync();
            });
            Assert.Null(made);
            Assert.False(Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(), "no plain dump of the encrypted database");
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }

    [Fact]
    public void Failed_full_backup_leaves_no_partial_file()
    {
        using var s = new TestServer();
        var folder = Path.Combine(s.Root, "kopie");
        try
        {
            s.CreateClient();
            // The server's history database is SQLCipher: a plain copy of it fails half-way through the backup.
            Assert.ThrowsAny<Exception>(() => s.Engine.Thread.Invoke(() => RacklineBackup.Create(s.Engine.Store, s.Engine.Hub.Metrics, folder, null)));
            Assert.Empty(Directory.EnumerateFiles(folder));
        }
        finally { s.Dispose(); s.DeleteFiles(); }
    }
}
