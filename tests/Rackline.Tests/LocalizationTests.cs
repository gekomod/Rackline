using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.ViewModels;

namespace Rackline.Tests;

/// <summary>Tests that switch the global language run alone (other tests expect Polish texts).</summary>
[CollectionDefinition("Language", DisableParallelization = true)]
public sealed class LanguageCollection { }

[Collection("Language")]
public class LocalizationTests : IDisposable
{
    public void Dispose() => L.SetLanguage(L.Polish);

    [Fact]
    public void Interpolated_key_uses_numbered_placeholders()
    {
        var dst = "10.0.0.0/8";
        var n = 1234;
        Assert.Equal("Usunięto trasę {0} przez {1} ({2})", L.KeyOf($"Usunięto trasę {dst} przez {n:N0} ({n,6})"));
        Assert.Equal("Zbiór {{a}} ma {0}", L.KeyOf($"Zbiór {{a}} ma {n}"));
    }

    [Fact]
    public void Polish_returns_the_source_text()
    {
        L.SetLanguage(L.Polish);
        var x = 3;
        Assert.Equal("Zapisz", L.T("Zapisz"));
        Assert.Equal("Usunięto 3 trasy", L.T($"Usunięto {x} trasy"));
    }

    [Fact]
    public void Translation_with_placeholders_and_fallbacks()
    {
        L.Use(L.English, new() { ["Zapisz"] = "Save", ["Usunięto trasę {0} przez {1}"] = "Removed route {0} via {1}", ["Zepsute {0}"] = "Broken {1}" });
        var dst = "10.0.0.0/8"; var gw = "wg1";
        Assert.Equal("Save", L.T("Zapisz"));
        Assert.Equal("Removed route 10.0.0.0/8 via wg1", L.T($"Usunięto trasę {dst} przez {gw}"));
        Assert.Equal("Bez tłumaczenia", L.T("Bez tłumaczenia"));
        Assert.Equal("Zepsute 5", L.T($"Zepsute {5}"));   // a translation with a wrong placeholder falls back to Polish
    }

    [Fact]
    public void Plural_forms_in_english_use_one_or_many()
    {
        L.Use(L.English, new() { ["trasa"] = "route", ["tras"] = "routes" });
        Assert.Equal("route", Fmt.Pl(1, "trasa", "trasy", "tras"));
        Assert.Equal("routes", Fmt.Pl(3, "trasa", "trasy", "tras"));
        L.SetLanguage(L.Polish);
        Assert.Equal("trasy", Fmt.Pl(3, "trasa", "trasy", "tras"));
    }

    [Theory]
    [InlineData("Kopia Rackline", "Kopia Rackline nieudana")]
    [InlineData("Usługa niedostępna", "Usługa niedostępna: {0}")]
    [InlineData("Wolna odpowiedź usługi", "Wolna odpowiedź usługi ({0} ms)")]
    [InlineData("Zasilanie z baterii UPS", "Zasilanie z baterii UPS — brak prądu w sieci")]
    [InlineData("Niski poziom baterii UPS", "Niski poziom baterii UPS ({0}%)")]
    [InlineData("Przeciążenie UPS", "Przeciążenie UPS ({0}%)")]
    [InlineData("Brak odczytu", "Brak odczytu {0}")]
    [InlineData("Wysokie obciążenie CPU", "Wysokie obciążenie CPU ({0}%)")]
    [InlineData("Wysokie użycie pamięci", "Wysokie użycie pamięci ({0}%)")]
    [InlineData("Wysoka temperatura", "Wysoka temperatura ({0} °C)")]
    [InlineData("Wysoki ruch WAN", "Wysoki ruch WAN ({0} Mb/s)")]
    [InlineData("Mało miejsca na dysku", "Mało miejsca na dysku ({0})")]
    [InlineData("Stan sprzętu", "Stan sprzętu: krytyczny")]
    [InlineData("Stan sprzętu", "Stan sprzętu: ostrzeżenie")]
    [InlineData("Stan sprzętu", "Stan sprzętu: problem krytyczny w wirtualizacji")]
    [InlineData("Stan sprzętu", "Stan sprzętu: ostrzeżenie wirtualizacji")]
    [InlineData("Interfejs WAN", "Interfejs WAN {0} nieaktywny")]
    [InlineData("Trap sprzętowy:", "Trap sprzętowy: {0}")]
    [InlineData("Raport e-mail nieudany", "Raport e-mail nieudany ({0})")]
    [InlineData("Port {0} bez linku", "Port {0} bez linku (trap)")]
    public void Translated_alert_message_starts_with_its_translated_key(string key, string message)
    {
        // Alerts.Raise / Resolve find an open alert by message prefix: the English message must start with the English key.
        var map = L.Load(L.English);
        string T(string s) => map.TryGetValue(s, out var t) ? t : s;
        Assert.StartsWith(T(key), T(message));
    }

    [Fact]
    public void Xaml_has_no_polish_text_outside_attributes()
    {
        // Text between tags (<TextBlock>Pobieranie <Bold>…) is neither scanned nor translated: write <Run Text="…"/> instead.
        var bad = new List<string>();
        foreach (var f in SourceTexts.Files("*.xaml"))
        {
            var xaml = Regex.Replace(File.ReadAllText(f), "<!--.*?-->", "", RegexOptions.Singleline);
            foreach (Match m in Regex.Matches(xaml, @">([^<>]+)<"))
                if (Regex.IsMatch(m.Groups[1].Value, "[ąćęłńóśźżĄĆĘŁŃÓŚŹŻ]|\\b(Dane|Urządzenia|podgląd|nazwa)\\b"))
                    bad.Add($"{Path.GetFileName(f)}: {m.Groups[1].Value.Trim()}");
        }
        Assert.True(bad.Count == 0, "Polish text content in XAML:\n" + string.Join("\n", bad));
    }

    [Fact]
    public void Resolve_follows_setting_or_windows()
    {
        Assert.Equal("en", L.Resolve("en"));
        Assert.Equal("pl", L.Resolve("pl"));
        Assert.Contains(L.Resolve(""), new[] { "pl", "en" });
    }

    [Fact]
    public void English_dictionary_loads_and_has_valid_placeholders()
    {
        var map = L.Load(L.English);
        Assert.NotEmpty(map);
        var bad = new List<string>();
        foreach (var (k, v) in map)
        {
            var need = Regex.Matches(k, @"(?<!\{)\{(\d+)\}(?!\})").Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            var have = Regex.Matches(v, @"(?<!\{)\{(\d+)\}(?!\})").Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
            if (!need.SequenceEqual(have)) bad.Add($"{k} → {v}");
        }
        Assert.True(bad.Count == 0, "Placeholders differ:\n" + string.Join("\n", bad.Take(40)));
    }

    /// <summary>Every L.T("…") / L.T($"…") / Fmt.Pl literal in the code and every literal text in XAML has an English translation.</summary>
    [Fact]
    public void Every_interface_text_has_an_english_translation()
    {
        var map = L.Load(L.English);
        // I18N_REPORT=<file>: writes every missing key and every Polish literal not passed to L.T, per file (migration helper).
        if (Environment.GetEnvironmentVariable("I18N_REPORT") is { Length: > 0 } report)
        {
            var byFile = new SortedDictionary<string, object>();
            foreach (var g in SourceTexts.All().Where(t => !map.ContainsKey(t.Key)).GroupBy(t => t.File))
                byFile[g.Key] = new { missing = g.Select(t => t.Key).Distinct().ToList(), unwrapped = new List<string>() };
            foreach (var (file, lit) in SourceTexts.Unwrapped())
            {
                if (!byFile.TryGetValue(file, out var o)) byFile[file] = o = new { missing = new List<string>(), unwrapped = new List<string>() };
                ((List<string>)o.GetType().GetProperty("unwrapped")!.GetValue(o)!).Add(lit);
            }
            File.WriteAllText(report, System.Text.Json.JsonSerializer.Serialize(byFile, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
        var missing = SourceTexts.All().Where(t => !map.ContainsKey(t.Key)).Select(t => $"{t.File}: {t.Key}").Distinct().ToList();
        Assert.True(missing.Count == 0, $"{missing.Count} texts without translation:\n" + string.Join("\n", missing.Take(60)));
    }
}

/// <summary>Finds translatable texts in the sources the way the app builds its keys.</summary>
public static class SourceTexts
{
    public static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) d = d.Parent;
            return Path.Combine(d!.FullName, "src");   // the app, Rackline.Core and Rackline.Server (3.18)
        }
    }

    internal static IEnumerable<string> Files(string pattern) =>
        Directory.EnumerateFiles(Root, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar));

    public static IEnumerable<(string File, string Key)> All() => Code().Concat(Xaml());

    private static readonly Regex Call = new(@"(?<![\w.])(L\.T|Fmt\.Pl)\(", RegexOptions.Compiled);

    public static IEnumerable<(string File, string Key)> Code()
    {
        foreach (var f in Files("*.cs"))
        {
            if (f.EndsWith("Localization.cs")) continue;
            var s = File.ReadAllText(f);
            var name = Path.GetFileName(f);
            foreach (Match m in Call.Matches(s))
            {
                var i = m.Index + m.Length;
                if (m.Groups[1].Value == "L.T")
                {
                    if (ReadLiteral(s, ref i) is { } key) yield return (name, key);
                    continue;
                }
                // Fmt.Pl(n, "one", "few", "many"): one and many are translated.
                var args = new List<string?>();
                SkipExpression(s, ref i);
                for (var a = 0; a < 3 && i < s.Length && s[i] == ','; a++)
                {
                    i++;
                    var j = i;
                    args.Add(ReadLiteral(s, ref j));
                    i = j;
                    SkipExpression(s, ref i);
                }
                if (args.Count == 3)
                {
                    if (args[0] != null) yield return (name, args[0]!);
                    if (args[2] != null) yield return (name, args[2]!);
                }
            }
        }
    }

    /// <summary>Skips to the next top-level ',' or ')' (strings and brackets aware).</summary>
    private static void SkipExpression(string s, ref int i)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '"' || (c is '$' or '@' && i + 1 < s.Length && s[i + 1] is '"' or '$' or '@')) { var j = i; if (ReadLiteral(s, ref j) == null && j == i) i++; else i = j; continue; }
            if (c == '\'') { i++; while (i < s.Length && s[i] != '\'') { if (s[i] == '\\') i++; i++; } i++; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (depth == 0) return; depth--; }
            else if (c == ',' && depth == 0) return;
            i++;
        }
    }

    /// <summary>Reads a C# string literal at i (after whitespace) and returns the translation key, or null when it is not a literal.</summary>
    public static string? ReadLiteral(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        var interp = false; var verbatim = false;
        var start = i;
        while (i < s.Length && s[i] is '$' or '@') { if (s[i] == '$') interp = true; else verbatim = true; i++; }
        if (i >= s.Length || s[i] != '"' || (i + 2 < s.Length && s[i + 1] == '"' && s[i + 2] == '"')) { i = start; return null; }
        i++;
        var key = new StringBuilder();
        var hole = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '"')
            {
                if (verbatim && i + 1 < s.Length && s[i + 1] == '"') { key.Append('"'); i += 2; continue; }
                i++;
                return key.ToString();
            }
            if (!verbatim && c == '\\')
            {
                var e = s[i + 1];
                i += 2;
                switch (e)
                {
                    case 'n': key.Append('\n'); break;
                    case 'r': key.Append('\r'); break;
                    case 't': key.Append('\t'); break;
                    case '0': key.Append('\0'); break;
                    case 'u': key.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: key.Append(e); break;
                }
                continue;
            }
            if (interp && c == '{')
            {
                if (s[i + 1] == '{') { key.Append("{{"); i += 2; continue; }
                i++;
                SkipHole(s, ref i);
                key.Append('{').Append(hole++).Append('}');
                continue;
            }
            if (interp && c == '}' && i + 1 < s.Length && s[i + 1] == '}') { key.Append("}}"); i += 2; continue; }
            if (!interp && (c == '{' || c == '}')) { key.Append(c); i++; continue; }
            key.Append(c);
            i++;
        }
        return null;
    }

    /// <summary>Skips an interpolation hole up to its closing '}' (nested brackets, strings and chars aware).</summary>
    private static void SkipHole(string s, ref int i)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '"' || (c is '$' or '@' && i + 1 < s.Length && s[i + 1] is '"' or '$' or '@')) { var j = i; if (ReadLiteral(s, ref j) != null) { i = j; continue; } }
            if (c == '\'') { i++; while (i < s.Length && s[i] != '\'') { if (s[i] == '\\') i++; i++; } i++; continue; }
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == '}') { if (depth == 0) { i++; return; } depth--; }
            i++;
        }
    }

    private static readonly Regex PolishLiteral = new(@"\$?@?""(?:[^""\\\r\n]|\\.)*[ąćęłńóśźżĄĆĘŁŃÓŚŹŻ](?:[^""\\\r\n]|\\.)*""", RegexOptions.Compiled);

    /// <summary>Heuristic for the migration: string literals with Polish letters that are not the argument of L.T / Fmt.Pl (comments skipped).</summary>
    public static IEnumerable<(string File, string Literal)> Unwrapped()
    {
        foreach (var f in Files("*.cs"))
        {
            if (f.EndsWith("Localization.cs")) continue;
            var name = Path.GetFileName(f);
            foreach (var line in File.ReadLines(f))
            {
                var code = line.TrimStart();
                if (code.StartsWith("//") || code.StartsWith("///") || code.StartsWith("*") || code.StartsWith("[")) continue;
                var cut = line.IndexOf("//", StringComparison.Ordinal);
                foreach (Match m in PolishLiteral.Matches(line))
                {
                    if (cut >= 0 && cut < m.Index && !line[..m.Index].Contains('"')) continue;
                    var before = line[..m.Index].TrimEnd();
                    if (before.EndsWith("L.T(") || Regex.IsMatch(before, @"Fmt\.Pl\([^()]*$")) continue;
                    yield return (name, m.Value);
                }
            }
        }
    }

    private static readonly Regex Element =new(@"<([A-Za-z][\w:.]*)\b([^<>]*?)/?>", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex Attr = new(@"\b(Text|Content|Header|ToolTip|Title|Tag)=""([^""]*)""", RegexOptions.Compiled);

    /// <summary>Literal display texts in XAML (what <see cref="XamlTranslator"/> and the string template translate).</summary>
    public static IEnumerable<(string File, string Key)> Xaml()
    {
        foreach (var f in Files("*.xaml"))
        {
            var name = Path.GetFileName(f);
            var s = File.ReadAllText(f);
            foreach (Match el in Element.Matches(s))
            {
                var tag = el.Groups[1].Value;
                if (tag is "Setter" or "DataTrigger" or "Trigger" or "Condition") continue;
                foreach (Match a in Attr.Matches(el.Groups[2].Value))
                {
                    var prop = a.Groups[1].Value;
                    if (prop == "Tag" && tag != "TextBox") continue;
                    if (prop == "Title" && tag is not ("Window" or "local:MainWindow")) continue;
                    var v = a.Groups[2].Value;
                    if (v.StartsWith("{}")) v = v[2..];
                    else if (v.StartsWith('{')) continue;
                    v = WebUtility.HtmlDecode(v);
                    if (!v.Any(char.IsLetter)) continue;
                    yield return (name, v);
                }
            }
        }
    }
}
