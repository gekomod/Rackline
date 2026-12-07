using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Rackline.Infrastructure;

/// <summary>
/// Interface language (3.17). Polish is the source language: the Polish text in the code is the key, other languages are
/// JSON dictionaries embedded from Assets/i18n/&lt;lang&gt;/*.json ("Polish text" → "translation"). A missing key shows the Polish text.
/// <para>In code: <c>L.T("Zapisz")</c>, or an interpolated string <c>L.T($"Usunięto trasę {dst}")</c> — its key is
/// "Usunięto trasę {0}", the translation uses the same {0}, {1}… placeholders.</para>
/// <para>In XAML literal texts need nothing: XamlTranslator (WPF) translates TextBlock / Run / placeholder texts at their first
/// layout, and string content (buttons, tabs, list items, tooltips) goes through the implicit string DataTemplate with TrConverter (WPF).
/// Values the code compares (tab names, choice options) stay Polish in view models and are translated only on screen.</para>
/// </summary>
public static class L
{
    public const string Polish = "pl", English = "en";
    public static readonly string[] Languages = { Polish, English };

    private static Dictionary<string, string> _map = new();

    /// <summary>Current language code ("pl" or "en"); set once at startup — changing it needs a restart.</summary>
    public static string Language { get => Services.TenantScope.Current?.Language is { } scoped ? Resolve(scoped) : _language; private set => _language = value; }
    private static string _language = Polish;

    /// <summary>Translations of the current scope's language (3.19 cloud), otherwise the process ones.</summary>
    private static Dictionary<string, string> Map => Services.TenantScope.Current?.Map ?? _map;

    /// <summary>The translation map of a language (shared, loaded once); empty for Polish.</summary>
    public static Dictionary<string, string> MapFor(string language)
    {
        var lang = Resolve(language);
        if (lang == Polish) return new();
        lock (_byLanguage) { if (!_byLanguage.TryGetValue(lang, out var map)) _byLanguage[lang] = map = Load(lang); return map; }
    }
    public static bool IsPolish => Language == Polish;

    /// <summary>"pl", "en" or "" (follow Windows: Polish for a Polish Windows, otherwise English).</summary>
    public static string Resolve(string? setting) =>
        setting is Polish or English ? setting : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl" ? Polish : English;

    public static void SetLanguage(string? setting)
    {
        Language = Resolve(setting);
        _map = _language == Polish ? new() : Load(_language);
    }

    /// <summary>Merges every embedded Assets/i18n/&lt;lang&gt;/*.json; later files never override earlier keys.</summary>
    public static Dictionary<string, string> Load(string lang)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var asm = typeof(L).Assembly;
        var prefix = $"Rackline.Assets.i18n.{lang}.";
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new())
                if (v.Length > 0) map.TryAdd(k, v);
        }
        return map;
    }

    private static readonly Dictionary<string, Dictionary<string, string>> _byLanguage = new();

    /// <summary>The Polish text and its translation in every language — for matching texts that were stored in whatever
    /// language was active when they were written (alerts, events).</summary>
    public static IEnumerable<string> Forms(string key)
    {
        yield return key;
        foreach (var lang in Languages.Where(l => l != Polish))
        {
            Dictionary<string, string> map;
            lock (_byLanguage) { if (!_byLanguage.TryGetValue(lang, out map!)) _byLanguage[lang] = map = Load(lang); }
            if (map.TryGetValue(key, out var t) && t != key) yield return t;
        }
    }

    /// <summary>For tests: use this dictionary as the current translation.</summary>
    public static void Use(string language, Dictionary<string, string> map) { Language = language; _map = map; }

    public static bool TryTranslate(string text, out string translated)
    {
        var map = Map;
        if (map.Count > 0 && map.TryGetValue(text, out var t)) { translated = t; return true; }
        translated = text;
        return false;
    }

    /// <summary>Translated text (the Polish text when there is no translation).</summary>
    public static string T(string text) { var map = Map; return map.Count > 0 && map.TryGetValue(text, out var t) ? t : text; }

    /// <summary>Translated interpolated text: the key is the literal parts with {0}, {1}… in place of the holes.</summary>
    public static string T(ref Handler text) => text.Result();

    [InterpolatedStringHandler]
    public ref struct Handler
    {
        private readonly StringBuilder _key;
        private readonly List<string> _args;

        public Handler(int literalLength, int formattedCount)
        {
            _key = new StringBuilder(literalLength + formattedCount * 3);
            _args = new List<string>(formattedCount);
        }

        public void AppendLiteral(string s) => _key.Append(s.Replace("{", "{{").Replace("}", "}}"));

        public void AppendFormatted<TValue>(TValue value) => Add(value, null, 0);
        public void AppendFormatted<TValue>(TValue value, string? format) => Add(value, format, 0);
        public void AppendFormatted<TValue>(TValue value, int alignment) => Add(value, null, alignment);
        public void AppendFormatted<TValue>(TValue value, int alignment, string? format) => Add(value, format, alignment);
        public void AppendFormatted(string? value) => Add(value, null, 0);

        private void Add<TValue>(TValue value, string? format, int alignment)
        {
            var s = value is IFormattable f ? f.ToString(format, CultureInfo.CurrentCulture) : value?.ToString() ?? "";
            if (alignment > 0) s = s.PadLeft(alignment); else if (alignment < 0) s = s.PadRight(-alignment);
            _key.Append('{').Append(_args.Count).Append('}');
            _args.Add(s);
        }

        /// <summary>The key as a composite format ("Usunięto trasę {0}").</summary>
        public string Key => _key.ToString();

        public string Result()
        {
            var key = _key.ToString();
            var format = L.T(key);
            try { return string.Format(CultureInfo.CurrentCulture, format, _args.ToArray()); }
            catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, key, _args.ToArray()); }   // broken translation: fall back to Polish
        }
    }

    /// <summary>For tests: the key an interpolated string produces.</summary>
    public static string KeyOf(ref Handler text) => text.Key;
}
