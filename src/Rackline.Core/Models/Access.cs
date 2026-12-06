namespace Rackline.Models;

/// <summary>
/// Role permissions (Ustawienia → Użytkownicy i role) and client scope of a user. The table in the settings is the
/// source of truth: a cell "Pełny" grants the permission. "Administrator" always has everything (no lock-out).
/// </summary>
public static class Access
{
    public const string View = "Podgląd urządzeń, metryk, zdarzeń i raportów";
    public const string Operate = "Operacje: odświeżanie, kopie, tryb serwisowy, alerty";
    public const string Edit = "Dodawanie, edycja i usuwanie urządzeń";
    public const string Console = "Konsola SSH";
    public const string Change = "Aktualizacje, zasilanie, porty i szablony";
    /// <summary>Earlier names of permissions, renamed in place so roles keep the admin's settings.</summary>
    private static readonly Dictionary<string, string> Renamed = new() { ["Aktualizacje, zasilanie i szablony MikroTik"] = Change };
    public const string Settings = "Ustawienia, użytkownicy, klienci i sejf";

    public static readonly string[] All = { View, Operate, Edit, Console, Change, Settings };

    // Default cells for the built-in roles: Administrator, Inżynier sieci, Technik L1, Audytor.
    private static readonly Dictionary<string, string[]> Defaults = new()
    {
        [View] = new[] { "Pełny", "Pełny", "Pełny", "Odczyt" },
        [Operate] = new[] { "Pełny", "Pełny", "Pełny", "—" },
        [Edit] = new[] { "Pełny", "Pełny", "—", "—" },
        [Console] = new[] { "Pełny", "—", "—", "—" },
        [Change] = new[] { "Pełny", "—", "—", "—" },
        [Settings] = new[] { "Pełny", "—", "—", "Odczyt" },
    };
    private static readonly string[] BuiltInRoles = { "Administrator", "Inżynier sieci", "Technik L1", "Audytor" };

    /// <summary>Replaces the decorative table from the design with the real permissions (once); keeps admin edits later.</summary>
    public static bool EnsureMatrix(AppDatabase db)
    {
        var renamed = false;
        foreach (var p in db.Permissions)
            if (Renamed.TryGetValue(p.Name, out var now)) { p.Name = now; renamed = true; }
        if (db.Permissions.Select(p => p.Name).SequenceEqual(All)) return renamed;
        if (db.Roles.Count == 0) db.Roles.AddRange(BuiltInRoles);
        db.Permissions.Clear();
        foreach (var name in All)
        {
            var cells = db.Roles.Select(role =>
            {
                var i = Array.IndexOf(BuiltInRoles, role);
                return i >= 0 ? Defaults[name][i] : name == View ? "Odczyt" : "—";
            }).ToList();
            db.Permissions.Add(new Permission { Name = name, Cells = cells });
        }
        return true;
    }

    public static bool Has(AppDatabase db, User user, string permission)
    {
        if (user.Role == "Administrator") return true;
        var p = db.Permissions.FirstOrDefault(x => x.Name == permission);
        var i = db.Roles.IndexOf(user.Role);
        return p != null && i >= 0 && i < p.Cells.Count && p.Cells[i] == "Pełny";
    }

    public static bool CanRead(AppDatabase db, User user, string permission)
    {
        if (Has(db, user, permission)) return true;
        var p = db.Permissions.FirstOrDefault(x => x.Name == permission);
        var i = db.Roles.IndexOf(user.Role);
        return p != null && i >= 0 && i < p.Cells.Count && p.Cells[i] == "Odczyt";
    }

    /// <summary>Clients the user may see; null = all. Scope: "Wszyscy klienci" or a comma separated list.</summary>
    public static HashSet<string>? Clients(User user)
    {
        if (user.Role == "Administrator" || string.IsNullOrWhiteSpace(user.Scope) || user.Scope.Trim() == "Wszyscy klienci") return null;
        return user.Scope.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
