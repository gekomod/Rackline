using Rackline.Server;
using Xunit;

namespace Rackline.Server.Tests;

/// <summary>A restart (update, reboot) must not sign everyone out: sessions are kept on disk, by token hash only.</summary>
public class SessionPersistenceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rl-sessions-").FullName;
    private string File_ => Path.Combine(_dir, "sessions.json");

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void A_session_survives_a_restart()
    {
        var (token, _) = new SessionStore(File_).Open("t1", "anna@firma.pl");
        Assert.Equal(("t1", "anna@firma.pl"), new SessionStore(File_).Touch(token));
    }

    [Fact]
    public void The_file_never_holds_the_token()
    {
        var (token, _) = new SessionStore(File_).Open("t1", "anna@firma.pl");
        Assert.DoesNotContain(token, File.ReadAllText(File_));
    }

    [Fact]
    public void A_closed_or_expired_session_does_not_come_back()
    {
        var now = DateTime.UtcNow;
        var s = new SessionStore(File_) { Now = () => now };
        var (closed, _) = s.Open("t1", "a@firma.pl");
        var (old, _) = s.Open("t1", "b@firma.pl");
        s.Close(closed);
        var later = new SessionStore(File_) { Now = () => now + SessionStore.Lifetime + TimeSpan.FromMinutes(1) };
        Assert.Null(later.Touch(closed));
        Assert.Null(later.Touch(old));
    }

    [Fact]
    public void Use_extends_the_session_also_after_a_restart()
    {
        var now = DateTime.UtcNow;
        var s = new SessionStore(File_) { Now = () => now };
        var (token, _) = s.Open("t1", "a@firma.pl");
        now += TimeSpan.FromHours(11);
        Assert.NotNull(s.Touch(token));
        s.Flush();
        var after = new SessionStore(File_) { Now = () => now + TimeSpan.FromHours(11) };   // 22 h after sign-in, 11 h after use
        Assert.NotNull(after.Touch(token));
    }

    [Fact]
    public void A_damaged_file_starts_with_no_sessions()
    {
        File.WriteAllText(File_, "{not json");
        var s = new SessionStore(File_);
        Assert.Null(s.Touch("anything"));
        var (token, _) = s.Open("t1", "a@firma.pl");
        Assert.NotNull(new SessionStore(File_).Touch(token));
    }
}
