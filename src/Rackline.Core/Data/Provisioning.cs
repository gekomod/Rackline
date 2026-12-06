using System.IO;
using System.Text.Json;
using Rackline.Models;

namespace Rackline.Data;

/// <summary>
/// First-run settings written by the installer (Rackline-Setup.exe, step "Konto administratora")
/// to %ProgramData%\Rackline\provision.json. Applied once, when a Windows user's database is created:
/// the administrator account replaces the sample one and, optionally, sample data is removed.
/// Only a salted PBKDF2 hash is stored — never the password.
/// </summary>
public static class Provisioning
{
    private sealed class Settings
    {
        public string? AdminName { get; set; }
        public string? AdminEmail { get; set; }
        public string? PasswordSalt { get; set; }
        public string? PasswordHash { get; set; }
        public bool KeepSampleData { get; set; } = true;
    }

    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rackline", "provision.json");

    /// <summary>Applies the installer's settings to a freshly created database. Returns true when applied.</summary>
    public static bool ApplyTo(AppDatabase db)
    {
        Settings? s;
        try
        {
            if (!File.Exists(FilePath)) return false;
            s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
        if (s?.AdminEmail is not { Length: > 0 } || s.PasswordHash is null || s.PasswordSalt is null) return false;

        var admin = db.Users.FirstOrDefault(u => u.Role == "Administrator") ?? new User { Role = "Administrator", Scope = "Wszyscy klienci" };
        admin.Name = s.AdminName is { Length: > 0 } n ? n : s.AdminEmail;
        admin.Email = s.AdminEmail;
        admin.Initials = Initials(admin.Name);
        admin.PasswordSalt = s.PasswordSalt;
        admin.PasswordHash = s.PasswordHash;
        admin.Mfa = "—";
        admin.LastActive = "nigdy";
        admin.State = "Aktywne";
        admin.Status = StatusKind.Ok;
        db.Settings.RememberedEmail = admin.Email;

        if (!s.KeepSampleData)
        {
            db.Devices.RemoveAll(d => d.IsDemo);
            db.Alerts.Clear();
            db.Backups.Clear();
            db.Topology.Clear();
            db.Users.Clear();
            db.Users.Add(admin);
            db.Clients.Clear();
            db.Clients.Add(new Client { Name = "Moja firma", Initials = "MF", Sla = "99,9%", AvatarIndex = 0 });
        }
        else if (!db.Users.Contains(admin))
        {
            db.Users.Insert(0, admin);
        }
        return true;
    }

    private static string Initials(string name)
    {
        var p = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return p.Length switch
        {
            0 => "?",
            1 => p[0][..Math.Min(2, p[0].Length)].ToUpperInvariant(),
            _ => $"{p[0][0]}{p[^1][0]}".ToUpperInvariant(),
        };
    }
}
