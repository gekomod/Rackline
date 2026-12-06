using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;

namespace Rackline.Infrastructure;

/// <summary>
/// Interface language (3.17). Polish is the source language: the Polish text in the code is the key, other languages are
/// JSON dictionaries embedded from Assets/i18n/&lt;lang&gt;/*.json ("Polish text" → "translation"). A missing key shows the Polish text.
/// <para>In code: <c>L.T("Zapisz")</c>, or an interpolated string <c>L.T($"Usunięto trasę {dst}")</c> — its key is
/// "Usunięto trasę {0}", the translation uses the same {0}, {1}… placeholders.</para>
/// <para>In XAML literal texts need nothing: <see cref="XamlTranslator"/> translates TextBlock / Run / placeholder texts at their first
/// layout, and string content (buttons, tabs, list items, tooltips) goes through the implicit string DataTemplate with <see cref="TrConverter"/>.
/// Values the code compares (tab names, choice options) stay Polish in view models and are translated only on screen.</para>
/// </summary>
public static class L
{
    public const string Polish = "pl", English = "en";
    public static readonly string[] Languages = { Polish, English };

    private static Dictionary<string, string> _map = new();

    /// <summary>Current language code ("pl" or "en"); set once at startup — changing it needs a restart.</summary>
    public static string Language { get; private set; } = Polish;
    public static bool IsPolish => Language == Polish;

    /// <summary>"pl", "en" or "" (follow Windows: Polish for a Polish Windows, otherwise English).</summary>
    public static string Resolve(string? setting) =>
        setting is Polish or English ? setting : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl" ? Polish : English;

    public static void SetLanguage(string? setting)
    {
        Language = Resolve(setting);
        _map = Language == Polish ? new() : Load(Language);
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
        if (_map.Count > 0 && _map.TryGetValue(text, out var t)) { translated = t; return true; }
        translated = text;
        return false;
    }

    /// <summary>Translated text (the Polish text when there is no translation).</summary>
    public static string T(string text) => _map.Count > 0 && _map.TryGetValue(text, out var t) ? t : text;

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

/// <summary>Translates a bound string on screen (tab names, choice options): {Binding Converter={StaticResource Tr}}.</summary>
public sealed class TrConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string s ? Translate(s) : value;

    /// <summary>The translation; stored times like "dziś 02:00" / "wczoraj 14:10" / "Błąd · 02:05" get their first word translated.</summary>
    public static string Translate(string s)
    {
        if (L.TryTranslate(s, out var t)) return t;
        var space = s.IndexOf(' ');
        return space > 0 && s[..space] is "dziś" or "wczoraj" or "Błąd" ? L.T(s[..space]) + s[space..] : s;
    }
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Translates literal texts written in XAML at an element's first layout: TextBlock.Text and its Runs, TextBox placeholders (Tag),
/// Window.Title. Bound values are left alone (view models translate them). Registered only for a language other than Polish.
/// </summary>
public static class XamlTranslator
{
    private static bool _registered;

    public static void Register()
    {
        if (_registered || L.IsPolish) return;
        _registered = true;
        // String content (buttons, tabs, list and combo items, tooltips) is shown through this template: translated on screen,
        // the bound value itself stays Polish. Added only for another language, so the Polish UI renders exactly as before.
        if (Application.Current is { } app)
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding { Converter = new TrConverter() });
            app.Resources[new DataTemplateKey(typeof(string))] = new DataTemplate(typeof(string)) { VisualTree = text };
        }
        // Loaded is broadcast only to elements with their own Loaded handlers, so a class handler never sees it.
        // SizeChanged is raised on every element at its first layout (and again when a collapsed one is first shown).
        EventManager.RegisterClassHandler(typeof(TextBlock), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, _) => Once((TextBlock)s, Translate)));
        EventManager.RegisterClassHandler(typeof(TextBox), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, _) => Once((TextBox)s, TranslateTag)));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, _) => Once((Window)s, TranslateTitle)));
    }

    private static readonly DependencyProperty DoneProperty = DependencyProperty.RegisterAttached("Done", typeof(bool), typeof(XamlTranslator), new PropertyMetadata(false));

    private static void Once<T>(T e, Action<T> translate) where T : DependencyObject
    {
        if ((bool)e.GetValue(DoneProperty)) return;
        e.SetValue(DoneProperty, true);
        translate(e);
    }

    /// <summary>True when the property holds a plain value written in XAML: locally, in a template, a style or a trigger
    /// (not a binding / template binding / resource / inherited or default value).</summary>
    private static bool Literal(DependencyObject o, DependencyProperty p)
    {
        var src = DependencyPropertyHelper.GetValueSource(o, p);
        return !src.IsExpression && !src.IsAnimated && src.BaseValueSource is not (BaseValueSource.Unknown or BaseValueSource.Default or BaseValueSource.Inherited);
    }

    /// <summary>Re-translates a TextBlock whose text comes from a style / template / trigger whenever that text changes
    /// (a binding to its own Text: no event handler, nothing kept alive).</summary>
    private static readonly DependencyProperty WatchProperty = DependencyProperty.RegisterAttached(
        "Watch", typeof(string), typeof(XamlTranslator), new PropertyMetadata(null, (d, _) => { if (d is TextBlock tb) Translate(tb); }));

    public static void Translate(TextBlock tb)
    {
        // Bound / template-bound text is data, never a key — and touching its inlines would replace the binding.
        if (DependencyPropertyHelper.GetValueSource(tb, TextBlock.TextProperty).IsExpression) return;
        // Several inlines (runs, bold, hyperlinks): translate each piece, the joined Text is not a key.
        if (tb.Inlines.Count > 1 || tb.Inlines.FirstInline is { } first && first is not Run)
        {
            foreach (var inline in tb.Inlines.ToList()) TranslateInline(inline);
            return;
        }
        if (Literal(tb, TextBlock.TextProperty))
        {
            // SetCurrentValue keeps the value source: a style or template trigger can still change the text later.
            if (tb.Text is { Length: > 0 } text && L.TryTranslate(text, out var t)) tb.SetCurrentValue(TextBlock.TextProperty, t);
            if (DependencyPropertyHelper.GetValueSource(tb, TextBlock.TextProperty).BaseValueSource != BaseValueSource.Local
                && BindingOperations.GetBindingExpression(tb, WatchProperty) == null)
                BindingOperations.SetBinding(tb, WatchProperty, new Binding(nameof(TextBlock.Text)) { RelativeSource = RelativeSource.Self, Mode = BindingMode.OneWay });
            return;
        }
        foreach (var inline in tb.Inlines.ToList()) TranslateInline(inline);
    }

    private static void TranslateInline(Inline inline)
    {
        switch (inline)
        {
            // Runs written as element text have no local value: any run that is not bound is literal text.
            case Run run when !DependencyPropertyHelper.GetValueSource(run, Run.TextProperty).IsExpression && L.TryTranslate(run.Text, out var t):
                run.SetCurrentValue(Run.TextProperty, t);
                break;
            case Span span:
                foreach (var child in span.Inlines.ToList()) TranslateInline(child);
                break;
        }
    }

    private static void TranslateTag(FrameworkElement e)
    {
        if (e.Tag is string tag && Literal(e, FrameworkElement.TagProperty) && L.TryTranslate(tag, out var t)) e.SetCurrentValue(FrameworkElement.TagProperty, t);
        if (e.ToolTip is string tip && Literal(e, FrameworkElement.ToolTipProperty) && L.TryTranslate(tip, out var tt)) e.SetCurrentValue(FrameworkElement.ToolTipProperty, tt);
    }

    private static void TranslateTitle(Window w)
    {
        if (Literal(w, Window.TitleProperty) && L.TryTranslate(w.Title, out var t)) w.SetCurrentValue(Window.TitleProperty, t);
    }
}
