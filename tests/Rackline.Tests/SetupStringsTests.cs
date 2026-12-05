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
