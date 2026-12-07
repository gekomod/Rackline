using System.Security.Cryptography;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>Effective license of this installation.</summary>
public sealed record LicenseState(
    LicenseTier Tier, LicenseData? Data, bool IsTrial, DateTime? Expires, int? DaysLeft,
    TierLimits Limits, int MaxDevices, int MaxUsers, string Status, StatusKind Kind, string? Problem)
{
    public string TierName => TierLimits.Name(Tier);
    public bool IsPaid => Tier != LicenseTier.Customer;
}

/// <summary>
/// Offline licensing: keys are signed with ECDSA P-256 by tools/LicenseGen; only the public key is here.
/// No key, an invalid key or an expired one (after a 14-day grace period) means the free Customer tier.
/// Limits are soft: going over a limit blocks adding more, it never removes data or stops monitoring.
/// </summary>
public static class Licensing
{
    /// <summary>SubjectPublicKeyInfo of the issuer key (Rackline-LicenseGen pubkey).</summary>
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEwslBabH3/DLjR1yWmbd3AAh1vDeSimr835g8jQydO27loEzFZ/ndQ1gykpz6fcQ7lfsrTl6mU7xbvzGqXk49ug==";
    public const int TrialDays = 30;
    public const int GraceDays = 14;
    /// <summary>Machine binding and trial mark: registry in the app, files on Rackline Server (3.18).</summary>
    public static ILicenseHost Host { get => TenantScope.Current?.LicenseHost ?? _host; set { _host = value; Invalidate(); } }
    private static ILicenseHost _host = new RegistryLicenseHost();

    /// <summary>Last evaluated license and what it was evaluated for (per company scope in the cloud).</summary>
    internal sealed class Cache
    {
        public LicenseState? Current;
        public string? ForKey;
        public DateTime? ForTrial;
        public DateTime ForDay;
    }

    private static readonly Cache _processCache = new();
    private static Cache Cached => TenantScope.Current is { LicenseHost: not null } scope ? scope.License : _processCache;

    public static event Action? Changed;

    /// <summary>An app connected to Rackline Server (3.18): the server's license, as the server reports it.</summary>
    public static LicenseState? Remote { get => _remote; set { _remote = value; Changed?.Invoke(); } }
    private static LicenseState? _remote;

    /// <summary>The license state from the server's /api/license answer.</summary>
    public static LicenseState FromServer(string tier, bool trial, string status, string? problem, int maxDevices, int maxUsers)
    {
        var t = Enum.TryParse<LicenseTier>(tier, out var parsed) ? parsed : LicenseTier.Customer;
        return new LicenseState(t, null, trial, null, null, TierLimits.For(t), maxDevices, maxUsers, status, problem == null ? StatusKind.Ok : StatusKind.Warn, problem);
    }

    /// <summary>License for the given settings (cached until the key, the trial or the date changes).</summary>
    public static LicenseState Current(AppSettings s)
    {
        if (Remote != null) return Remote;
        var c = Cached;
        if (c.Current != null && c.ForKey == s.LicenseKey && c.ForTrial == s.LicenseTrialStarted && c.ForDay == DateTime.Today) return c.Current;
        c.ForKey = s.LicenseKey; c.ForTrial = s.LicenseTrialStarted; c.ForDay = DateTime.Today;
        return c.Current = Evaluate(s.LicenseKey, s.LicenseTrialStarted, DateTime.Today);
    }

    public static LicenseState Evaluate(string? key, DateTime? trialStarted, DateTime today)
    {
        string? problem = null;
        if (key is { Length: > 0 })
        {
            var d = Decode(key, out problem);
            if (d != null)
            {
                if (d.Machine is { Length: > 0 } m && !m.Equals(MachineId, StringComparison.OrdinalIgnoreCase))
                    problem = L.T($"Licencja {d.Id} jest przypisana do innej instalacji ({m}).");
                else if (d.Expires is { } exp && today > exp.Date.AddDays(GraceDays))
                    problem = L.T($"Licencja {TierLimits.Name(d.Tier)} wygasła {exp:dd.MM.yyyy}.");
                else return FromData(d, today);
            }
        }
        if (trialStarted is { } t && today < t.Date.AddDays(TrialDays))
        {
            var end = t.Date.AddDays(TrialDays - 1);
            var left = (int)(end - today).TotalDays + 1;
            var l = TierLimits.For(LicenseTier.Pro);
            return new(LicenseTier.Pro, null, true, end, left, l, l.Devices, l.Users,
                L.T($"Wersja próbna Pro · zostało {left} {Pl(left)}"), left <= 5 ? StatusKind.Warn : StatusKind.Info, problem);
        }
        var c = TierLimits.For(LicenseTier.Customer);
        if (problem == null && trialStarted != null) problem = L.T("Wersja próbna Pro zakończyła się.");
        return new(LicenseTier.Customer, null, false, null, null, c, c.Devices, c.Users,
            L.T("Customer · bezpłatna"), problem != null ? StatusKind.Warn : StatusKind.Ok, problem);
    }

    private static LicenseState FromData(LicenseData d, DateTime today)
    {
        var l = TierLimits.For(d.Tier);
        int? left = d.Expires is { } e ? (int)(e.Date - today).TotalDays + 1 : null;
        var (status, kind) = left switch
        {
            null => (L.T($"{TierLimits.Name(d.Tier)} · bezterminowa"), StatusKind.Ok),
            <= 0 => (L.T($"{TierLimits.Name(d.Tier)} · wygasła {d.Expires:dd.MM.yyyy} — okres przejściowy do {d.Expires!.Value.AddDays(GraceDays):dd.MM.yyyy}"), StatusKind.Down),
            <= 30 => (L.T($"{TierLimits.Name(d.Tier)} · wygasa za {left} {Pl(left.Value)}"), StatusKind.Warn),
            _ => (L.T($"{TierLimits.Name(d.Tier)} · ważna do {d.Expires:dd.MM.yyyy}"), StatusKind.Ok),
        };
        return new(d.Tier, d, false, d.Expires, left, l, d.MaxDevices ?? l.Devices, d.MaxUsers ?? l.Users, status, kind, null);
    }

    /// <summary>The issuer key keys are checked against; tests sign their own keys (the real private key never leaves LicenseGen).</summary>
    internal static string IssuerPublicKey = PublicKey;

    public static LicenseData? Decode(string key, out string? error)
    {
        using var pub = ECDsa.Create();
        pub.ImportSubjectPublicKeyInfo(Convert.FromBase64String(IssuerPublicKey), out _);
        var data = LicenseFormat.Decode(key, pub, out error);
        if (error != null) error = L.T(error);   // LicenseFormat is shared with LicenseGen (no localization there): translate its message here
        return data;
    }

    /// <summary>Installs a key; returns an error message or null.</summary>
    public static string? Activate(AppSettings s, string key)
    {
        var d = Decode(key, out var error);
        if (d == null) return error;
        if (d.Machine is { Length: > 0 } m && !m.Equals(MachineId, StringComparison.OrdinalIgnoreCase))
            return L.T($"Ten klucz jest przypisany do innej instalacji ({m}). Identyfikator tej instalacji: {MachineId}.");
        if (d.Expires is { } exp && DateTime.Today > exp.Date) return L.T($"Ten klucz wygasł {exp:dd.MM.yyyy}.");
        s.LicenseKey = LicenseFormat.Normalize(key);
        Invalidate();
        return null;
    }

    public static void Remove(AppSettings s) { s.LicenseKey = null; Invalidate(); }

    /// <summary>Starts the one-time 30-day Pro trial; returns an error message or null.</summary>
    public static string? StartTrial(AppSettings s)
    {
        if (TrialUsed(s)) return L.T("Wersja próbna Pro była już używana na tym komputerze.");
        s.LicenseTrialStarted = DateTime.Today;
        Host.MarkTrial(DateTime.Today);
        Invalidate();
        return null;
    }

    /// <summary>The trial is remembered in the database and in HKCU, so a fresh database does not reset it.</summary>
    public static bool TrialUsed(AppSettings s)
    {
        if (s.LicenseTrialStarted != null) return true;
        return Host.TrialUsed();
    }

    public static void Invalidate() { Cached.Current = null; Changed?.Invoke(); }

    /// <summary>ID of this installation, bound into keys issued for one computer.</summary>
    public static string MachineId => Host.MachineId;

    // ── Limit checks (soft: they only stop adding more) ──

    public static int CountDevices(AppDatabase db) => db.Devices.Count(d => !d.IsDemo);
    public static int CountUsers(AppDatabase db) => db.Users.Count(u => u.PasswordHash != null || !SampleEmails.Contains(u.Email));

    private static HashSet<string>? _sampleEmails;
    private static HashSet<string> SampleEmails => _sampleEmails ??= Data.SeedData.Create().Users.Select(u => u.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when <paramref name="adding"/> more devices fit in the license, otherwise the reason.</summary>
    public static string? CheckDevices(AppDatabase db, int adding = 1)
    {
        var lic = Current(db.Settings);
        if (lic.MaxDevices == TierLimits.Unlimited) return null;
        var have = CountDevices(db);
        if (have + adding <= lic.MaxDevices) return null;
        var free = Math.Max(0, lic.MaxDevices - have);
        return L.T($"Licencja {lic.TierName} obejmuje {lic.MaxDevices} urządzeń (masz {have}") + (adding > 1 ? L.T($", wolnych miejsc: {free}") : "") +
               L.T("). Rozszerz licencję w Ustawienia → Licencja.");
    }

    public static string? CheckUsers(AppDatabase db)
    {
        var lic = Current(db.Settings);
        if (lic.MaxUsers == TierLimits.Unlimited || CountUsers(db) < lic.MaxUsers) return null;
        return lic.MaxUsers == 1
            ? L.T("Licencja Customer obejmuje 1 użytkownika. Konta zespołu wymagają licencji Pro (Ustawienia → Licencja).")
            : L.T($"Licencja {lic.TierName} obejmuje {lic.MaxUsers} użytkowników. Rozszerz licencję w Ustawienia → Licencja.");
    }

    /// <summary>Null when the feature (reports, templates) is in the license.</summary>
    public static string? CheckFeature(AppDatabase db, string feature)
    {
        var lic = Current(db.Settings);
        var ok = feature switch { "reports" => lic.Limits.Reports, "templates" => lic.Limits.Templates, _ => true };
        return ok ? null : L.T($"{(feature == "reports" ? L.T("Raporty PDF i e-mail") : L.T("Szablony MikroTik"))} są dostępne w licencji Pro i Master. Włącz 30-dniową wersję próbną albo wprowadź klucz w Ustawienia → Licencja.");
    }

    private static string Pl(int n) => n == 1 ? L.T("dzień") : L.T("dni");
}
