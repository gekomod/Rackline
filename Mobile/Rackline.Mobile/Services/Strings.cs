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
        ["SigningIn"] = ("Logowanie…", "Signing in…"),
        ["Restoring"] = ("Przywracam poprzednią sesję…", "Restoring your session…"),
        ["Connecting"] = ("Łączę z serwerem…", "Connecting to the server…"),
        ["LoadingDevices"] = ("Zalogowano. Pobieram urządzenia…", "Signed in. Loading devices…"),
        ["Edit"] = ("Edytuj", "Edit"),
        ["EditDevice"] = ("Edycja urządzenia", "Edit device"),
        ["Save"] = ("Zapisz", "Save"),
        ["Saving"] = ("Zapisuję…", "Saving…"),
        ["Loading"] = ("Wczytuję…", "Loading…"),
        ["Saved"] = ("Zapisano zmiany.", "Changes saved."),
        ["CheckNote"] = ("To test usługi — adres i typ zmienisz w aplikacji na komputerze.", "This is a service check — change its address and type in the desktop app."),
        ["SignOut"] = ("Wyloguj", "Sign out"),
        ["SignInHint"] = ("Zaloguj się kontem Rackline Server lub chmury Rackline.", "Sign in with your Rackline Server or Rackline cloud account."),
        ["FillIn"] = ("Podaj adres e-mail i hasło.", "Enter your e-mail and password."),
        ["Unverified"] = ("Konto czeka na potwierdzenie adresu e-mail — dokończ je w aplikacji Rackline na komputerze.", "The account waits for e-mail confirmation — finish it in the Rackline desktop app."),
        ["TrustTitle"] = ("Certyfikat serwera", "Server certificate"),
        ["TrustBody"] = ("Serwer używa własnego certyfikatu. Porównaj jego odcisk SHA-256 z wynikiem polecenia „rackline-server id” na serwerze (albo z oknem połączenia w aplikacji na komputerze):\n\n{0}\n\nZaufać temu serwerowi?",
            "The server uses its own certificate. Compare its SHA-256 fingerprint with the output of \"rackline-server id\" on the server (or the connection window of the desktop app):\n\n{0}\n\nTrust this server?"),
        ["Trust"] = ("Zaufaj", "Trust"),
        ["ChangedTitle"] = ("Uwaga: certyfikat się zmienił", "Warning: the certificate has changed"),
        ["ChangedBody"] = ("Ten serwer przedstawia INNY certyfikat niż ten, któremu zaufano wcześniej. Tak bywa po ponownej instalacji serwera, ale może to też oznaczać, że ktoś przechwytuje połączenie. Nie loguj się, dopóki nie porównasz nowego odcisku z wynikiem „rackline-server id” na serwerze:\n\n{0}",
            "This server presents a DIFFERENT certificate than the one trusted before. That happens after reinstalling the server, but it can also mean someone is intercepting the connection. Do not sign in until you compare the new fingerprint with the output of \"rackline-server id\" on the server:\n\n{0}"),
        ["TrustNew"] = ("Zaufaj nowemu", "Trust the new one"),
        ["Cancel"] = ("Anuluj", "Cancel"),
        ["Overview"] = ("Przegląd", "Overview"),
        ["Online"] = ("Online", "Online"),
        ["Offline"] = ("Offline", "Offline"),
        ["Muted"] = ("Wyciszone", "Muted"),
        ["Morning"] = ("Dzień dobry, {0}", "Good morning, {0}"),
        ["Afternoon"] = ("Dzień dobry, {0}", "Good afternoon, {0}"),
        ["Evening"] = ("Dobry wieczór, {0}", "Good evening, {0}"),
        ["StateAt"] = ("stan na {0}", "as of {0}"),
        ["NeedAttention"] = ("{0} {1} uwagi", "{0} need attention"),
        ["AllGood"] = ("wszystko działa", "all good"),
        ["ClientsDevices"] = ("{0} · {1}", "{0} · {1}"),
        ["ActiveAlerts"] = ("Aktywne alerty", "Active alerts"),
        ["Attention"] = ("Wymaga uwagi", "Needs attention"),
        ["CritWarn"] = ("{0} krytyczne · {1} ostrzeżenia", "{0} critical · {1} warnings"),
        ["OfflineWarn"] = ("{0} offline · {1} z ostrzeżeniem", "{0} offline · {1} with warning"),
        ["Availability"] = ("{0} offline", "{0} offline"),
        ["All"] = ("Wszystkie", "All"),
        ["ChooseClient"] = ("Wybierz klienta", "Choose client"),
        ["Account"] = ("Konto", "Account"),
        ["DeviceInfo"] = ("Informacje", "Details"),
        ["Severity"] = ("Ważność", "Severity"),
        ["AlertsSub"] = ("{0} aktywnych · {1} krytyczne", "{0} active · {1} critical"),
        ["Active"] = ("Aktywne", "Active"),
        ["Events24"] = ("Zdarzenia 24 h", "Events 24 h"),
        ["Devices"] = ("Urządzenia", "Devices"),
        ["Alerts"] = ("Alerty", "Alerts"),
        ["Ok"] = ("OK", "OK"),
        ["Warn"] = ("Ostrzeżenie", "Warning"),
        ["Down"] = ("Awaria", "Down"),
        ["AllClients"] = ("Wszyscy klienci", "All clients"),
        ["Search"] = ("Szukaj urządzenia, IP, modelu…", "Search device, IP, model…"),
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

    /// <summary>"3 serwery", "1 switch", "5 routerów" (Polish) or "3 servers" (English).</summary>
    public static string Count(int n, string type)
    {
        (string One, string Few, string Many, string En) w = type switch
        {
            "Server" => ("serwer", "serwery", "serwerów", "servers"),
            "Switch" => ("switch", "switche", "switchy", "switches"),
            "Router" => ("router", "routery", "routerów", "routers"),
            "AccessPoint" => ("access point", "access pointy", "access pointów", "access points"),
            "Ups" => ("UPS", "UPS-y", "UPS-ów", "UPS units"),
            "Storage" => ("macierz", "macierze", "macierzy", "storage"),
            "Hypervisor" => ("hypervisor", "hypervisory", "hypervisorów", "hypervisors"),
            "Service" => ("usługa", "usługi", "usług", "services"),
            "client" => ("klient", "klientów", "klientów", "clients"),
            "device" => ("urządzenie", "urządzenia", "urządzeń", "devices"),
            "issue" => ("sprawa wymaga", "sprawy wymagają", "spraw wymaga", "issues need"),
            _ => (type, type, type, type),
        };
        if (type == "client" && Polish) return $"{n} {(n == 1 ? "klient" : Rackline.Mobile.Client.Format.PluralPl(n, "klient", "klientów", "klientów"))}";
        return Polish ? $"{n} {Rackline.Mobile.Client.Format.PluralPl(n, w.One, w.Few, w.Many)}" : $"{n} {(n == 1 ? w.En.TrimEnd('s') : w.En)}";
    }

    /// <summary>The segment title of a device type: "Serwery", "Switche"…</summary>
    public static string TypeTitle(string type) => (type, Polish) switch
    {
        ("Server", true) => "Serwery",
        ("Switch", true) => "Switche",
        ("Router", true) => "Routery",
        ("AccessPoint", true) => "Access pointy",
        ("Ups", true) => "UPS",
        ("Storage", true) => "Macierze",
        ("Hypervisor", true) => "Hypervisory",
        ("Service", true) => "Usługi",
        ("Server", false) => "Servers",
        ("Switch", false) => "Switches",
        ("Router", false) => "Routers",
        ("AccessPoint", false) => "Access points",
        ("Ups", false) => "UPS",
        ("Storage", false) => "Storage",
        ("Hypervisor", false) => "Hypervisors",
        ("Service", false) => "Services",
        _ => type,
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
