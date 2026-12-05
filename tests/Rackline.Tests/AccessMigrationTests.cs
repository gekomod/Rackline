using Rackline.Models;

namespace Rackline.Tests;

public class AccessMigrationTests
{
    private const string OldChange = "Aktualizacje, zasilanie i szablony MikroTik";

    private static AppDatabase DbWithOldName()
    {
        var db = new AppDatabase();
        db.Roles.AddRange(new[] { "Administrator", "Inżynier sieci", "Technik L1", "Audytor" });
        foreach (var name in Access.All)
            db.Permissions.Add(new Permission { Name = name == Access.Change ? OldChange : name, Cells = new List<string> { "Pełny", "Pełny", "—", "—" } });
        return db;
    }

    [Fact] public void New_name() => Assert.Equal("Aktualizacje, zasilanie, porty i szablony", Access.Change);

    [Fact]
    public void Rename_keeps_admin_cells()
    {
        var db = DbWithOldName();
        Access.EnsureMatrix(db);
        Assert.Equal(new[] { "Pełny", "Pełny", "—", "—" }, db.Permissions.Single(p => p.Name == Access.Change).Cells);
        Assert.Equal(new[] { "Pełny", "Pełny", "—", "—" }, db.Permissions.Single(p => p.Name == Access.Console).Cells);
        Assert.DoesNotContain(db.Permissions, p => p.Name == OldChange);
    }
}
