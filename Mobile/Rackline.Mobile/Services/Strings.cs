using System.Globalization;

namespace Rackline.Mobile.Services;

/// <summary>Interface texts in Polish and English; the phone's language decides (Polish only for "pl").</summary>
public static class Strings
{
    private static readonly Dictionary<string, (string Pl, string En)> Texts = new()
    {
        ["Server"] = ("Serwer", "Server"),
        ["Email"] = ("E-mail", "E-mail"),
        ["Password"] = ("Hasło", "Password"),
        ["SignIn"] = ("Zaloguj", "Sign in"),
        ["SignOut"] = ("Wyloguj", "Sign out"),
        ["SignInHint"] = ("Zaloguj się kontem Rackline Server lub chmury Rackline.", "Sign in with your Rackline Server or Rackline cloud account."),
        ["FillIn"] = ("Podaj adres e-mail i hasło.", "Enter your e-mail and password."),
        ["Unverified"] = ("Konto czeka na potwierdzenie adresu e-mail — dokończ je w aplikacji Rackline na komputerze.", "The account waits for e-mail confirmation — finish it in the Rackline desktop app."),
        ["TrustTitle"] = ("Certyfikat serwera", "Server certificate"),
        ["TrustBody"] = ("Serwer używa własnego certyfikatu. Porównaj jego odcisk SHA-256 z wynikiem polecenia „rackline-server id” na serwerze (albo z oknem połączenia w aplikacji na komputerze):\n\n{0}\n\nZaufać temu serwerowi?",
            "The server uses its own certificate. Compare its SHA-256 fingerprint with the output of \"rackline-server id\" on the server (or the connection window of the desktop app):\n\n{0}\n\nTrust this server?"),
        ["Trust"] = ("Zaufaj", "Trust"),
        ["Cancel"] = ("Anuluj", "Cancel"),
        ["Devices"] = ("Urządzenia", "Devices"),
        ["Alerts"] = ("Alerty", "Alerts"),
        ["Ok"] = ("OK", "OK"),
        ["Warn"] = ("Ostrzeżenie", "Warning"),
        ["Down"] = ("Awaria", "Down"),
        ["AllClients"] = ("Wszyscy klienci", "All clients"),
        ["Search"] = ("Szukaj: nazwa, IP, model", "Search: name, IP, model"),
        ["Updated"] = ("Zaktualizowano {0}", "Updated {0}"),
        ["NoDevices"] = ("Brak urządzeń", "No devices"),
        ["State"] = ("Stan", "State"),
        ["Address"] = ("Adres IP", "IP address"),
        ["Client"] = ("Klient", "Client"),
        ["Type"] = ("Typ", "Type"),
        ["Model"] = ("Model", "Model"),
        ["Location"] = ("Lokalizacja", "Location"),
        ["Uptime"] = ("Czas pracy", "Uptime"),
        ["LastPoll"] = ("Ostatni odczyt", "Last poll"),
        ["Resources"] = ("Zasoby", "Resources"),
        ["Cpu"] = ("CPU", "CPU"),
        ["Memory"] = ("Pamięć", "Memory"),
        ["Temperature"] = ("Temperatura", "Temperature"),
        ["Wan"] = ("Łącze WAN", "WAN link"),
        ["WanIn"] = ("Pobieranie", "Download"),
        ["WanOut"] = ("Wysyłanie", "Upload"),
        ["TopClients"] = ("Najaktywniejsi klienci", "Top clients"),
        ["History"] = ("Historia", "History"),
        ["Hour"] = ("1 h", "1 h"),
        ["Day"] = ("24 h", "24 h"),
        ["NoData"] = ("Brak danych", "No data"),
        ["PollNow"] = ("Odpytaj teraz", "Poll now"),
        ["PollStarted"] = ("Odpytywanie rozpoczęte — wyniki za chwilę.", "Polling started — results in a moment."),
        ["NoPermission"] = ("Brak uprawnień do tej operacji.", "You have no permission for this operation."),
        ["DeviceGone"] = ("Tego urządzenia nie ma już na liście.", "This device is no longer on the list."),
        ["Open"] = ("Otwarte", "Open"),
        ["Events"] = ("Zdarzenia (24 h)", "Events (24 h)"),
        ["NoAlerts"] = ("Brak otwartych alertów", "No open alerts"),
        ["NoEvents"] = ("Brak zdarzeń", "No events"),
    };

    public static bool Polish => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl";

    public static string Get(string key) =>
        Texts.TryGetValue(key, out var t) ? (Polish ? t.Pl : t.En) : key;

    public static string Get(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Get(key), args);
}

/// <summary>{loc:Tr Key} in XAML.</summary>
[ContentProperty(nameof(Key))]
public sealed class TrExtension : IMarkupExtension<string>
{
    public string Key { get; set; } = "";
    public string ProvideValue(IServiceProvider serviceProvider) => Strings.Get(Key);
    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}
