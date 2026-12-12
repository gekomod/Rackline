using System.IO;
using System.Security.Cryptography;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.19: one process, many companies — keys, license and language follow the company's scope.</summary>
[Collection("Secrets")]
public class TenantScopeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-scope-").FullName;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static TenantScope Scope(string? language = null) =>
        new() { Protector = new AesGcmProtector(RandomNumberGenerator.GetBytes(32)), FileKey = RandomNumberGenerator.GetBytes(32), Language = language };

    [Fact]
    public void Secrets_use_the_scope_protector()
    {
        var a = Scope();
        var b = Scope();
        string cipher;
        using (a.Enter()) cipher = Secrets.Protect("haslo-a")!;
        using (a.Enter()) Assert.Equal("haslo-a", Secrets.Unprotect(cipher));
        using (b.Enter()) Assert.Equal("", Secrets.Unprotect(cipher));
    }

    [Fact]
    public async Task Scope_flows_through_await_TaskRun_and_timers()
    {
        var a = Scope();
        using (a.Enter())
        {
            await Task.Yield();
            Assert.Same(a.Protector, Secrets.Protector);
            Assert.Same(a.Protector, await Task.Run(() => Secrets.Protector));
            var seen = new TaskCompletionSource<ISecretProtector>();
            using var timer = new System.Threading.Timer(_ => seen.TrySetResult(Secrets.Protector), null, 10, Timeout.Infinite);
            Assert.Same(a.Protector, await seen.Task);
        }
        Assert.Null(TenantScope.Current);
    }

    [Fact]
    public void Outside_a_scope_the_static_value_applies()
    {
        var before = Secrets.Protector;
        var a = Scope();
        using (a.Enter()) Assert.Same(a.Protector, Secrets.Protector);
        Assert.Same(before, Secrets.Protector);
    }

    [Fact]
    public void Scopes_nest_and_restore()
    {
        var a = Scope();
        var b = Scope();
        using (a.Enter())
        {
            using (b.Enter()) Assert.Same(b, TenantScope.Current);
            Assert.Same(a, TenantScope.Current);
        }
    }

    [Fact]
    public void Language_is_per_scope()
    {
        using (Scope("en").Enter()) Assert.Equal("You do not have permission for this operation.", L.T("Brak uprawnień do tej operacji."));
        using (Scope("pl").Enter()) Assert.Equal("Brak uprawnień do tej operacji.", L.T("Brak uprawnień do tej operacji."));
    }

    [Fact]
    public void License_state_is_per_scope()
    {
        var a = new TenantScope { LicenseHost = new FileLicenseHost("aaaa", Path.Combine(_dir, "a-trial")) };
        var b = new TenantScope { LicenseHost = new FileLicenseHost("bbbb", Path.Combine(_dir, "b-trial")) };
        string ma, mb;
        using (a.Enter()) ma = Licensing.MachineId;
        using (b.Enter()) mb = Licensing.MachineId;
        Assert.NotEqual(ma, mb);

        var settings = new Rackline.Models.AppSettings();
        using (a.Enter()) Assert.Null(Licensing.StartTrial(settings));
        using (b.Enter()) Assert.False(Licensing.TrialUsed(new Rackline.Models.AppSettings()));
    }

    [Fact]
    public void File_key_is_per_scope()
    {
        var path = Path.Combine(_dir, "a.cfg");
        using (Scope().Enter()) FileVault.Write(path, "konfiguracja firmy A");
        using (Scope().Enter())
        {
            string? text = null;
            try { text = FileVault.Read(path); } catch (InvalidDataException) { }
            Assert.NotEqual("konfiguracja firmy A", text);
        }
    }

    [Fact]
    public void Background_errors_go_to_the_scope_sink()
    {
        var got = new List<string>();
        var a = new TenantScope { ErrorSink = (_, where) => got.Add(where) };
        using (a.Enter()) BackgroundErrors.Report(new InvalidOperationException(), "firma-a");
        BackgroundErrors.Report(new InvalidOperationException(), "poza");
        Assert.Equal(new[] { "firma-a" }, got);
    }
}
