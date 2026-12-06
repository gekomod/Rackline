using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Data;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.Tests;

/// <summary>Review fixes of 3.17: bindings survive the XAML translator, upgraded databases stay Polish,
/// alerts match whatever language they were created in.</summary>
[Collection("Language")]
public class Localization317ReviewTests : IDisposable
{
    public void Dispose() => L.SetLanguage(L.Polish);

    private sealed class Source : INotifyPropertyChanged
    {
        private string _state = "Aktywne";
        public string State { get => _state; set { _state = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State))); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void Translator_leaves_a_bound_text_bound()
    {
        L.Use(L.English, new() { ["Aktywne"] = "Active" });
        OnSta(() =>
        {
            var src = new Source();
            var tb = new TextBlock { DataContext = src };
            tb.SetBinding(TextBlock.TextProperty, new Binding(nameof(Source.State)));
            tb.Measure(new System.Windows.Size(300, 40));
            _ = tb.Inlines.Count;   // the inlines of a laid-out bound TextBlock hold the bound text as a run
            XamlTranslator.Translate(tb);
            Assert.Equal("Aktywne", tb.Text);   // data is not translated by the XAML translator
            src.State = "Zawieszone";
            Assert.Equal("Zawieszone", tb.Text);
            Assert.NotNull(BindingOperations.GetBindingExpression(tb, TextBlock.TextProperty));
        });
    }

    [Fact]
    public void Translator_translates_literal_text_and_runs()
    {
        L.Use(L.English, new() { ["Klienci"] = "Clients", ["Pobieranie "] = "Download " });
        OnSta(() =>
        {
            var plain = new TextBlock { Text = "Klienci" };
            XamlTranslator.Translate(plain);
            Assert.Equal("Clients", plain.Text);

            var src = new Source();
            var mixed = new TextBlock { DataContext = src };
            mixed.Inlines.Add(new System.Windows.Documents.Run("Pobieranie "));
            var first = (System.Windows.Documents.Run)mixed.Inlines.FirstInline;
            var bound = new System.Windows.Documents.Run { DataContext = src };
            bound.SetBinding(System.Windows.Documents.Run.TextProperty, new Binding(nameof(Source.State)));
            mixed.Inlines.Add(bound);
            XamlTranslator.Translate(mixed);
            Assert.Equal("Download ", first.Text);
            Assert.Equal("Aktywne", bound.Text);
            src.State = "Zawieszone";
            Assert.Equal("Zawieszone", bound.Text);
        });
    }

    [Fact]
    public void Settings_from_before_317_keep_polish()
    {
        Assert.Equal("pl", LocalStore.ReadSettings("{\"Theme\":\"light\"}").Language);
        Assert.Equal("", LocalStore.ReadSettings("{\"Theme\":\"light\",\"Language\":\"\"}").Language);
        Assert.Equal("en", LocalStore.ReadSettings("{\"Language\":\"en\"}").Language);
    }

    private static (AppDatabase Db, Device D) Db()
    {
        var d = new Device { Host = "sw1", Client = "Test" };
        var db = new AppDatabase();
        db.Devices.Add(d);
        return (db, d);
    }

    [Fact]
    public void Alert_raised_in_english_resolves_in_polish()
    {
        var (db, d) = Db();
        L.Use(L.English, new() { ["Urządzenie nie odpowiada"] = "Device not responding" });
        Assert.True(Alerts.Raise(db, d, StatusKind.Down, "Urządzenie nie odpowiada", L.T("Urządzenie nie odpowiada"), "x"));
        L.SetLanguage(L.Polish);
        Assert.False(Alerts.Raise(db, d, StatusKind.Down, "Urządzenie nie odpowiada", L.T("Urządzenie nie odpowiada"), "x"));   // no duplicate
        Alerts.Resolve(db, d, "Urządzenie nie odpowiada", "ok");
        Assert.All(db.Alerts, a => Assert.True(a.IsResolved));
    }

    [Fact]
    public void Alert_from_before_317_without_key_still_resolves()
    {
        var (db, d) = Db();
        db.Alerts.Add(new Alert { Host = "sw1", Message = "Stan sprzętu: krytyczny", Severity = StatusKind.Down });
        Alerts.Resolve(db, d, "Stan sprzętu", "ok");
        Assert.True(db.Alerts[0].IsResolved);
    }

    [Fact]
    public void Day_words_of_stored_times_are_translated_on_screen()
    {
        L.Use(L.English, new() { ["dziś"] = "today", ["Błąd"] = "Error" });
        Assert.Equal("today 02:00", TrConverter.Translate("dziś 02:00"));
        Assert.Equal("Error · 02:05", TrConverter.Translate("Błąd · 02:05"));
    }
}
