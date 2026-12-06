using System.Text.RegularExpressions;
using RacklineSetup;

namespace Rackline.Tests;

/// <summary>Installer translations (installer/setup/Strings.cs is compiled into this project as a linked file).</summary>
public class SetupStringsTests
{
    [Theory, InlineData("pl-PL", null, "pl"), InlineData("en-US", null, "en"), InlineData("de-DE", null, "en"), InlineData("de-DE", "pl", "pl"), InlineData("pl-PL", "en", "en"), InlineData("pl-PL", "xx", "pl")]
    public void Language_from_saved_choice_or_windows(string ui, string? saved, string expected) => Assert.Equal(expected, Strings.Detect(ui, saved));

    [Fact]
    public void Every_key_has_both_languages()
    {
        Assert.NotEmpty(Strings.All);
        foreach (var (key, (pl, en)) in Strings.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(pl), key + " pl");
            Assert.False(string.IsNullOrWhiteSpace(en), key + " en");
        }
    }

    [Fact]
    public void Placeholders_match_between_languages()
    {
        static string Ph(string s) => string.Join(",", Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(x => x));
        foreach (var (key, (pl, en)) in Strings.All) Assert.True(Ph(pl) == Ph(en), key);
    }

    [Fact]
    public void English_text_has_no_polish_letters()
    {
        foreach (var (key, (_, en)) in Strings.All) Assert.False(Regex.IsMatch(en, "[ąćęłńóśźżĄĆĘŁŃÓŚŹŻ]"), key);
    }

    [Fact]
    public void Server_setup_texts_override_the_app_ones_and_are_complete()
    {
        Assert.NotEmpty(Strings.Server);
        static string Ph(string x) => string.Join(",", Regex.Matches(x, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(v => v));
        foreach (var (key, (pl, en)) in Strings.Server)
        {
            Assert.False(string.IsNullOrWhiteSpace(pl) || string.IsNullOrWhiteSpace(en), key);
            Assert.True(Ph(pl) == Ph(en), key);
            Assert.False(Regex.IsMatch(en, "[ąćęłńóśźżĄĆĘŁŃÓŚŹŻ]"), key);
            // An override keeps the placeholders the window passes for the app text.
            if (Strings.All.TryGetValue(key, out var app)) Assert.True(Ph(app.Pl) == Ph(pl), key + " placeholders differ from the app text");
        }
        var app2 = new Strings("pl");
        var server = new Strings("pl") { IsServer = true };
        Assert.Equal("Instalator Rackline 3.18.0", app2.F("title_install", "3.18.0"));
        Assert.Equal("Instalator Rackline Server 3.18.0", server.F("title_install", "3.18.0"));
        Assert.Equal(app2["btn_next"], server["btn_next"]);   // not overridden: shared text
    }

    [Fact]
    public void Switching_language_changes_text_and_notifies()
    {
        var s = new Strings("pl");
        var changed = new List<string?>();
        s.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var pl = s["btn_next"];
        s.Language = "en";
        Assert.NotEqual(pl, s["btn_next"]);
        Assert.Contains("Item[]", changed);
    }

    [Fact] public void Format_uses_arguments() => Assert.Contains("C:\\X", new Strings("en").F("done_installed", "C:\\X"));

    [Fact] public void Unknown_key_is_visible() => Assert.Equal("[nope]", new Strings("en")["nope"]);
}
