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
