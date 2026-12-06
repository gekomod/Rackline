using System.IO;
using System.Text.RegularExpressions;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.18: Rackline Server keys — data key wrapped by a machine key, plus a recovery key shown once.</summary>
public class KeyStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("rl-keys-").FullName;
    private string KeyDir => Path.Combine(_root, "keys");
    private string Recovery => Path.Combine(_root, "data", "dek.recovery");

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class FixedSecret : IMachineSecret
    {
        private readonly byte _b;
        public FixedSecret(byte b) => _b = b;
        public byte[] LoadOrCreate() => Enumerable.Repeat(_b, 32).ToArray();
    }

    private KeyStore Store(byte machine = 1, string? keyDir = null) => new(keyDir ?? KeyDir, Recovery, new FixedSecret(machine));

    [Fact]
    public void First_open_creates_dek_and_recovery()
    {
        var r = Store().OpenOrCreate(dataExists: false);
        Assert.Equal(32, r.Dek.Length);
        Assert.NotNull(r.NewRecoveryKey);
        Assert.True(File.Exists(Path.Combine(KeyDir, "dek.wrap")));
        Assert.True(File.Exists(Recovery));
        Assert.Matches("^[0-9a-f]{32}$", Store().InstallId);
    }

    [Fact]
    public void Second_open_same_dek_no_recovery()
    {
        var first = Store().OpenOrCreate(false);
        var second = Store().OpenOrCreate(true);
        Assert.Equal(first.Dek, second.Dek);
        Assert.Null(second.NewRecoveryKey);
        Assert.Equal(Store().InstallId, Store().InstallId);
    }

    [Fact]
    public void Other_machine_secret_throws()
    {
        Store(1).OpenOrCreate(false);
        Assert.Throws<KeyStoreException>(() => Store(2).OpenOrCreate(true));
    }

    [Fact]
    public void Data_exists_without_keys_throws_not_creates()
    {
        var ex = Assert.Throws<KeyStoreException>(() => Store().OpenOrCreate(dataExists: true));
        Assert.Contains("recover", ex.Message);
        Assert.False(File.Exists(Path.Combine(KeyDir, "dek.wrap")));
    }

    [Fact]
    public void Recover_on_new_machine_returns_same_dek()
    {
        var first = Store(1).OpenOrCreate(false);
        var newKeys = Path.Combine(_root, "keys-new");
        var other = Store(9, newKeys);
        Assert.Throws<KeyStoreException>(() => other.Recover("AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA-AAAA"));
        Assert.Equal(first.Dek, other.Recover(first.NewRecoveryKey!.ToLowerInvariant().Replace("-", " ")));
        Assert.Equal(first.Dek, Store(9, newKeys).OpenOrCreate(true).Dek);   // rewrapped for the new machine
    }

    [Fact]
    public void Rekey_replaces_dek_and_recovery()
    {
        var first = Store().OpenOrCreate(false);
        var (dek, recovery) = Store().Rekey();
        Assert.NotEqual(first.Dek, dek);
        Assert.Equal(dek, Store().OpenOrCreate(true).Dek);
        Assert.Equal(dek, Store(5, Path.Combine(_root, "k2")).Recover(recovery));
    }

    [Fact]
    public void Recovery_key_format()
    {
        var key = Store().OpenOrCreate(false).NewRecoveryKey!;
        Assert.Matches(new Regex("^([A-Z2-7]{4}-){7}[A-Z2-7]{4}$"), key);
    }

    [Fact]
    public void File_machine_secret_is_stable_and_private()
    {
        var path = Path.Combine(_root, "etc", "machine.key");
        var a = new FileMachineSecret(path).LoadOrCreate();
        Assert.Equal(32, a.Length);
        Assert.Equal(a, new FileMachineSecret(path).LoadOrCreate());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void Dpapi_machine_secret_is_stable_and_not_plain()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "keys", "machine.key");
        var a = new DpapiMachineSecret(path).LoadOrCreate();
        Assert.Equal(a, new DpapiMachineSecret(path).LoadOrCreate());
        Assert.NotEqual(a, File.ReadAllBytes(path));
    }
}
