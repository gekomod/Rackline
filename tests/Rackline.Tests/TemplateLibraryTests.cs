using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>3.19.3: built-in MikroTik templates are added once (stable ids) and duplicates from older versions go away.</summary>
public class TemplateLibraryTests
{
    [Fact]
    public void Built_in_templates_have_unique_stable_ids_names_and_scripts()
    {
        var all = TemplateEngine.Defaults();
        Assert.True(all.Count >= 20);
        Assert.All(all, t => Assert.StartsWith("mt-", t.Id));
        Assert.Equal(all.Count, all.Select(t => t.Id).Distinct().Count());
        Assert.Equal(all.Count, all.Select(t => t.Name).Distinct().Count());
        Assert.Equal(all.Count, all.Select(t => t.Script).Distinct().Count());
        // Every variable a template uses is either built in or one the user fills in — none is left half-written.
        Assert.All(all, t => Assert.DoesNotContain("{{ ", t.Script));
    }

    [Fact]
    public void Opening_the_page_again_adds_nothing()
    {
        var db = new AppDatabase();
        Assert.True(TemplateEngine.Reconcile(db));
        var count = db.Templates.Count;
        Assert.Equal(TemplateEngine.Defaults().Count, count);
        Assert.False(TemplateEngine.Reconcile(db));
        Assert.Equal(count, db.Templates.Count);
    }

    [Fact]
    public void Another_app_whose_flag_never_reached_the_server_does_not_add_the_defaults_again()
    {
        // The server's copy: the library and the list of added built-ins (synced); TemplatesSeeded stayed false there.
        var server = new AppDatabase();
        TemplateEngine.Reconcile(server);
        var other = new AppDatabase { Templates = server.Templates.ToList(), Settings = { SeededTemplates = server.Settings.SeededTemplates.ToList() } };
        Assert.False(TemplateEngine.Reconcile(other));
        Assert.Equal(server.Templates.Count, other.Templates.Count);
    }

    [Fact]
    public void Duplicates_from_older_versions_are_removed_and_the_new_built_ins_added_once()
    {
        var db = new AppDatabase { Settings = { TemplatesSeeded = true } };
        var legacy = TemplateEngine.Defaults().Take(7).ToList();
        // Three apps each seeded the 7 old defaults under random ids.
        for (var i = 0; i < 3; i++)
            db.Templates.AddRange(legacy.Select(t => new ScriptTemplate { Name = t.Name, Description = t.Description, Script = t.Script.Replace("\n", "\r\n"), Defaults = new(t.Defaults) }));
        db.Templates.Add(new ScriptTemplate { Name = "Mój skrypt", Script = "/ip dns set servers=9.9.9.9" });

        Assert.True(TemplateEngine.Reconcile(db));
        Assert.Equal(TemplateEngine.Defaults().Count + 1, db.Templates.Count);
        Assert.Single(db.Templates, t => t.Name == "Mój skrypt");
        Assert.Equal(db.Templates.Count, db.Templates.Select(t => t.Name).Distinct().Count());
    }

    [Fact]
    public void A_deleted_built_in_template_stays_deleted()
    {
        var db = new AppDatabase();
        TemplateEngine.Reconcile(db);
        db.Templates.RemoveAll(t => t.Id == "mt-hardening");
        TemplateEngine.Reconcile(db);
        Assert.DoesNotContain(db.Templates, t => t.Id == "mt-hardening");

        // Before 3.19.3 (flag set, no list): an old built-in the user deleted is not brought back either.
        var old = new AppDatabase { Settings = { TemplatesSeeded = true } };
        TemplateEngine.Reconcile(old);
        Assert.DoesNotContain(old.Templates, t => t.Id == "mt-syslog");
        Assert.Contains(old.Templates, t => t.Id == "mt-identity");
    }
}
