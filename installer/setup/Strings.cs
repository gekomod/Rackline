using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

#nullable disable

namespace RacklineSetup
{
    /// <summary>
    /// Texts of the installer and uninstaller in Polish and English. XAML binds to the indexer (<c>{Binding S[key]}</c>);
    /// changing <see cref="Language"/> refreshes every bound text. Placeholders {0}, {1} must match in both languages (tested).
    /// </summary>
    public sealed class Strings : INotifyPropertyChanged
    {
        /// <summary>Texts of the running installer (set once at startup, the language may change on the welcome screen).</summary>
        public static Strings Current { get; set; } = new Strings(Detect(CultureInfo.CurrentUICulture.Name, null));

        public static string T(string key) => Current[key];
        public static string Tf(string key, params object[] args) => Current.F(key, args);

        /// <summary>A saved choice wins; otherwise Polish Windows → Polish, any other language → English.</summary>
        public static string Detect(string uiCulture, string saved) =>
            saved == "pl" || saved == "en" ? saved
            : (uiCulture ?? "").StartsWith("pl", StringComparison.OrdinalIgnoreCase) ? "pl" : "en";

        private string _language;
        public Strings(string language) { _language = language == "pl" ? "pl" : "en"; }

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>"pl" or "en".</summary>
        public string Language
        {
            get => _language;
            set
            {
                var v = value == "pl" ? "pl" : "en";
                if (v == _language) return;
                _language = v;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            }
        }

        public bool IsPolish => _language == "pl";
        public CultureInfo Culture => CultureInfo.GetCultureInfo(IsPolish ? "pl-PL" : "en-US");

        /// <summary>Rackline Server setup (built with -p:Server=true): its own texts in <see cref="Server"/> win over the app's.</summary>
        public bool IsServer { get; set; }

        public string this[string key] =>
            IsServer && Server.TryGetValue(key, out var s) ? (IsPolish ? s.Pl : s.En)
            : All.TryGetValue(key, out var t) ? (IsPolish ? t.Pl : t.En) : "[" + key + "]";

        public string F(string key, params object[] args) => string.Format(Culture, this[key], args);

        public static readonly IReadOnlyDictionary<string, (string Pl, string En)> All = new Dictionary<string, (string Pl, string En)>
        {
            // Window, sidebar, footer
            ["title_install"] = ("Instalator Rackline {0}", "Rackline Setup {0}"),
            ["title_uninstall"] = ("Dezinstalator Rackline {0}", "Rackline Uninstaller {0}"),
            ["close"] = ("Zamknij", "Close"),
            ["tagline"] = ("Konsola MSP", "MSP console"),
            ["product"] = ("Rackline", "Rackline"),
            ["language"] = ("Język instalatora", "Setup language"),
            ["btn_cancel"] = ("Anuluj", "Cancel"),
            ["btn_back"] = ("Wstecz", "Back"),
            ["btn_next"] = ("Dalej", "Next"),
            ["btn_install"] = ("Zainstaluj", "Install"),
            ["btn_uninstall"] = ("Odinstaluj", "Uninstall"),
            ["btn_finish"] = ("Zakończ", "Finish"),

            // Steps
            ["step_welcome"] = ("Witamy", "Welcome"),
            ["step_license"] = ("Licencja", "License"),
            ["step_location"] = ("Lokalizacja i składniki", "Install location"),
            ["step_account"] = ("Konto administratora", "Admin account"),
            ["step_install"] = ("Instalacja", "Installation"),
            ["step_done"] = ("Zakończenie", "Finish"),
            ["step_confirm"] = ("Potwierdzenie", "Confirmation"),
            ["step_uninstall"] = ("Odinstalowanie", "Uninstallation"),

            // 1 · Welcome
            ["welcome_title"] = ("Witaj w instalatorze Rackline", "Welcome to Rackline Setup"),
            ["welcome_lead"] = ("Kreator zainstaluje konsolę do zarządzania serwerami, switchami i routerami. Przed kontynuacją zamknij inne aplikacje.",
                                "This wizard installs the console for managing servers, switches and routers. Close other applications before you continue."),
            ["req_header"] = ("Wymagania systemowe", "System requirements"),
            ["req_windows_unsupported"] = ("{0} — nieobsługiwany", "{0} — not supported"),
            ["req_admin"] = ("Uprawnienia administratora", "Administrator rights"),
            ["yes"] = ("Tak", "Yes"),
            ["no_admin"] = ("Brak", "Missing"),
            ["req_space"] = ("Wolne miejsce: {0}", "Free space: {0}"),
            ["req_space_free"] = ("{0} dostępne", "{0} available"),
            ["req_space_only"] = ("tylko {0}", "only {0}"),
            ["req_dotnet"] = ("Środowisko .NET 8", ".NET 8 runtime"),
            ["req_dotnet_meta"] = ("wbudowane w aplikację", "included in the app"),
            ["req_existing"] = ("Zainstalowana wersja {0}", "Installed version {0}"),
            ["req_existing_meta"] = ("zostanie zaktualizowana", "will be updated"),

            // 2 · License
            ["license_title"] = ("Umowa licencyjna", "License agreement"),
            ["license_lead"] = ("Przeczytaj warunki przed instalacją.", "Please read the terms before installing."),
            ["license_accept"] = ("Akceptuję warunki umowy licencyjnej", "I accept the terms of the license agreement"),
            ["license_decline"] = ("Nie akceptuję", "I do not accept"),

            // 3 · Location and components
            ["location_title"] = ("Lokalizacja i składniki", "Location and components"),
            ["location_lead"] = ("Wybierz folder i składniki do zainstalowania.", "Choose the folder and the components to install."),
            ["location_folder"] = ("Folder docelowy", "Destination folder"),
            ["browse"] = ("Przeglądaj…", "Browse…"),
            ["browse_title"] = ("Wybierz folder instalacji Rackline", "Choose the Rackline installation folder"),
            ["required"] = ("Wymagane: {0}", "Required: {0}"),
            ["free_on"] = ("Dostępne na {0} {1}", "Available on {0} {1}"),
            ["folder_invalid"] = ("Nieprawidłowy folder", "Invalid folder"),
            ["folder_full_path"] = ("Podaj pełną ścieżkę folderu.", "Enter the full folder path."),
            ["folder_no_space"] = ("Za mało miejsca na dysku.", "Not enough disk space."),
            ["folder_bad_path"] = ("Nieprawidłowa ścieżka.", "Invalid path."),
            ["comp_app"] = ("Konsola Rackline", "Rackline console"),
            ["comp_app_desc"] = ("Wymagane · monitoring SNMP, konsola SSH, kopie konfiguracji, topologia", "Required · SNMP monitoring, SSH console, configuration backups, topology"),
            ["comp_start"] = ("Skrót w menu Start", "Start menu shortcut"),
            ["comp_start_desc"] = ("Dla wszystkich użytkowników tego komputera", "For all users of this computer"),
            ["comp_desktop"] = ("Skrót na pulpicie", "Desktop shortcut"),
            ["comp_desktop_desc"] = ("Dla wszystkich użytkowników", "For all users"),
            ["comp_autostart"] = ("Uruchamiaj przy logowaniu do Windows", "Start when signing in to Windows"),
            ["comp_autostart_desc"] = ("Monitoring i zaplanowane kopie działają tylko, gdy aplikacja jest uruchomiona", "Monitoring and scheduled backups only run while the app is running"),

            // 4 · Account
            ["account_title"] = ("Konto administratora", "Administrator account"),
            ["account_lead"] = ("Rackline działa samodzielnie — bez serwera i zewnętrznej bazy.", "Rackline runs on its own — no server and no external database."),
            ["account_mode"] = ("Tryb samodzielny · baza lokalna", "Standalone mode · local database"),
            ["account_data_existing"] = ("Wykryto istniejące dane w {0} — Twoje konto i dane zostaną zachowane.", "Existing data found in {0} — your account and data will be kept."),
            ["account_data_new"] = ("Dane: {0} · hasła urządzeń szyfrowane Windows DPAPI", "Data: {0} · device passwords encrypted with Windows DPAPI"),
            ["account_name"] = ("Imię i nazwisko", "Full name"),
            ["account_email"] = ("E-mail (login)", "Email (sign-in)"),
            ["account_pass"] = ("Hasło (min. 8 znaków)", "Password (at least 8 characters)"),
            ["account_pass2"] = ("Powtórz hasło", "Repeat password"),
            ["account_sample"] = ("Dodaj dane przykładowe (urządzenia, alerty i mapa z projektu)", "Add sample data (devices, alerts and map from the demo project)"),
            ["err_name"] = ("Podaj imię i nazwisko.", "Enter your full name."),
            ["err_email"] = ("Podaj prawidłowy adres e-mail.", "Enter a valid email address."),
            ["err_pass_short"] = ("Hasło musi mieć co najmniej 8 znaków.", "The password must have at least 8 characters."),
            ["err_pass_mismatch"] = ("Hasła nie są identyczne.", "The passwords do not match."),

            // 5 · Progress
            ["progress_install"] = ("Instalowanie…", "Installing…"),
            ["progress_uninstall"] = ("Odinstalowywanie…", "Uninstalling…"),
            ["progress_install_lead"] = ("To potrwa około minuty.", "This takes about a minute."),
            ["progress_uninstall_lead"] = ("To potrwa kilka sekund.", "This takes a few seconds."),
            ["preparing"] = ("Przygotowanie", "Preparing"),
            ["ready"] = ("Gotowe", "Done"),

            // 6 · Done
            ["done_ready"] = ("Rackline jest gotowy", "Rackline is ready"),
            ["done_installed"] = ("Zainstalowano aplikację w {0}.", "The app was installed in {0}."),
            ["done_sign_in"] = (" Zaloguj się jako {0}.", " Sign in as {0}."),
            ["done_kept"] = (" Twoje dane i konto zostały zachowane.", " Your data and account were kept."),
            ["done_install_failed"] = ("Instalacja nie powiodła się", "Installation failed"),
            ["done_uninstalled"] = ("Rackline został odinstalowany", "Rackline was uninstalled"),
            ["done_removed_data"] = ("Usunięto program i Twoje dane.", "The program and your data were removed."),
            ["done_data_left"] = ("Twoje dane pozostały w {0}.", "Your data was kept in {0}."),
            ["done_uninstall_failed"] = ("Odinstalowanie nie powiodło się", "Uninstallation failed"),
            ["done_launch"] = ("Uruchom Rackline teraz", "Launch Rackline now"),
            ["done_notes"] = ("Pokaż informacje o wersji", "Show release notes"),

            // Uninstall · confirm
            ["uninstall_title"] = ("Odinstalowanie Rackline", "Uninstall Rackline"),
            ["uninstall_lead"] = ("Rackline {0} zostanie usunięty z folderu {1}.", "Rackline {0} will be removed from {1}."),
            ["uninstall_removed"] = ("Zostaną usunięte", "Will be removed"),
            ["uninstall_item_program"] = ("• program, skróty i wpis w „Aplikacje i funkcje”", "• the program, its shortcuts and the entry in “Apps & features”"),
            ["uninstall_item_autostart"] = ("• autostart przy logowaniu (jeśli był włączony)", "• starting at sign-in (if it was turned on)"),
            ["uninstall_remove_data"] = ("Usuń także moje dane", "Also remove my data"),
            ["uninstall_data_text"] = ("Baza, historia metryk, kopie konfiguracji i nagrania sesji z {0}. Bez zaznaczenia dane zostaną zachowane na wypadek ponownej instalacji.",
                                       "Database, metric history, configuration backups and session recordings in {0}. If not checked, the data is kept in case you install again."),
            ["confirm_cancel_install"] = ("Przerwać instalację Rackline?", "Cancel the Rackline installation?"),
            ["confirm_cancel_uninstall"] = ("Przerwać odinstalowanie?", "Cancel the uninstallation?"),

            // Engine: install steps and results
            ["st_close_app"] = ("Zamykanie działającej aplikacji", "Closing the running app"),
            ["st_copy"] = ("Kopiowanie aplikacji", "Copying the app"),
            ["st_register"] = ("Rejestracja w „Aplikacje i funkcje”", "Registering in “Apps & features”"),
            ["st_shortcuts_both"] = ("Skróty w menu Start i na pulpicie", "Start menu and desktop shortcuts"),
            ["st_shortcut_start"] = ("Skrót w menu Start", "Start menu shortcut"),
            ["st_shortcut_desktop"] = ("Skrót na pulpicie", "Desktop shortcut"),
            ["st_autostart_on"] = ("Uruchamianie przy logowaniu", "Starting at sign-in"),
            ["st_autostart_off"] = ("Wyłączenie autostartu", "Turning off autostart"),
            ["st_account"] = ("Konto administratora i dane startowe", "Administrator account and initial data"),
            ["m_closed"] = ("zamknięto", "closed"),
            ["m_not_running"] = ("nie była uruchomiona", "was not running"),
            ["m_registered"] = ("zarejestrowano", "registered"),
            ["m_created"] = ("utworzono", "created"),
            ["m_on"] = ("włączono", "turned on"),
            ["m_off"] = ("wyłączono", "turned off"),
            ["m_saved"] = ("zapisano", "saved"),
            ["m_files_in_use"] = ("część plików w użyciu", "some files are in use"),
            ["only_uninstaller"] = ("Ten plik jest dezinstalatorem — do instalacji użyj Rackline-Setup.exe.", "This file is the uninstaller — use Rackline-Setup.exe to install."),
            ["shortcut_desc"] = ("Rackline — konsola MSP do monitoringu sieci", "Rackline — MSP network monitoring console"),
            ["notes_file"] = ("Informacje o wersji.txt", "Release notes.txt"),

            // Engine: uninstall steps
            ["su_close_app"] = ("Zamykanie działającej aplikacji", "Closing the running app"),
            ["su_shortcuts"] = ("Usuwanie skrótów i autostartu", "Removing shortcuts and autostart"),
            ["su_files"] = ("Usuwanie plików programu", "Removing program files"),
            ["su_unregister"] = ("Wyrejestrowanie z „Aplikacje i funkcje”", "Removing from “Apps & features”"),
            ["su_user_data"] = ("Usuwanie danych użytkownika", "Removing user data"),
        };

        /// <summary>Texts of the Rackline Server setup that differ from the app's (same keys, same placeholders; new keys for server-only steps).</summary>
        public static readonly IReadOnlyDictionary<string, (string Pl, string En)> Server = new Dictionary<string, (string Pl, string En)>
        {
            ["title_install"] = ("Instalator Rackline Server {0}", "Rackline Server Setup {0}"),
            ["title_uninstall"] = ("Dezinstalator Rackline Server {0}", "Rackline Server Uninstaller {0}"),
            ["tagline"] = ("Serwer · wspólna baza", "Server · shared database"),
            ["product"] = ("Rackline Server", "Rackline Server"),

            ["welcome_title"] = ("Witaj w instalatorze Rackline Server", "Welcome to Rackline Server Setup"),
            ["welcome_lead"] = ("Kreator zainstaluje usługę Windows ze wspólną, szyfrowaną bazą Rackline. Aplikacje Rackline Twojego zespołu połączą się z nią przez HTTPS (port 8743).",
                                "This wizard installs the Windows service with the shared, encrypted Rackline database. Your team's Rackline apps connect to it over HTTPS (port 8743)."),
            ["req_dotnet_meta"] = ("wbudowane w serwer", "included in the server"),
            ["browse_title"] = ("Wybierz folder instalacji Rackline Server", "Choose the Rackline Server installation folder"),

            ["comp_app"] = ("Usługa Rackline Server", "Rackline Server service"),
            ["comp_app_desc"] = ("Wymagane · szyfrowana baza, odpytywanie urządzeń, kopie konfiguracji, powiadomienia; uruchamiana z systemem",
                                 "Required · encrypted database, device polling, configuration backups, notifications; starts with Windows"),
            ["comp_firewall"] = ("Reguły Zapory systemu Windows", "Windows Firewall rules"),
            ["comp_firewall_desc"] = ("HTTPS 8743 dla aplikacji, Syslog 514 i trapy SNMP 162 od urządzeń", "HTTPS 8743 for the apps, Syslog 514 and SNMP traps 162 from devices"),

            ["account_title"] = ("Pierwsze konto na serwerze", "First account on the server"),
            ["account_lead"] = ("Administrator serwera loguje się nim w aplikacji Rackline (Logowanie → Serwer Rackline).",
                                "The server administrator signs in with it in the Rackline app (Sign in → Rackline Server)."),
            ["account_mode"] = ("Baza szyfrowana · klucz związany z tym komputerem", "Encrypted database · key bound to this computer"),
            ["account_data_existing"] = ("Wykryto bazę serwera w {0} — konta i dane zostaną zachowane.", "A server database was found in {0} — accounts and data will be kept."),
            ["account_data_new"] = ("Dane: {0} · klucze w podfolderze keys (dostęp tylko dla usługi i administratorów)", "Data: {0} · keys in its keys folder (open only to the service and administrators)"),
            ["account_sample"] = ("Nie zakładaj konta — przeniosę bazę z aplikacji Rackline (kod konfiguracji pokażę na końcu)",
                                  "Do not create an account — I will move the database from the Rackline app (the setup code is shown at the end)"),

            ["progress_install_lead"] = ("Instalacja i pierwsze uruchomienie usługi potrwa około minuty.", "Installing and first starting the service takes about a minute."),
            ["done_ready"] = ("Rackline Server działa", "Rackline Server is running"),
            ["done_installed"] = ("Usługa działa z folderu {0} na porcie 8743.", "The service runs from {0} on port 8743."),
            ["done_sign_in"] = (" W aplikacji wybierz „Serwer Rackline” i zaloguj się jako {0}.", " In the app choose “Rackline Server” and sign in as {0}."),
            ["done_kept"] = (" Konta i dane serwera zostały zachowane.", " The server's accounts and data were kept."),
            ["done_migrate"] = (" W aplikacji: Ustawienia → Serwer Rackline → Przenieś bazę, z kodem konfiguracji poniżej.", " In the app: Settings → Rackline Server → Move the database, with the setup code below."),
            ["done_details_cert"] = ("Odcisk certyfikatu (porównaj przy pierwszym połączeniu):", "Certificate fingerprint (compare on the first connection):"),
            ["done_details_recovery"] = ("KLUCZ ODZYSKIWANIA — zapisz go teraz, nie zostanie pokazany ponownie:", "RECOVERY KEY — write it down now, it will not be shown again:"),
            ["done_details_setup"] = ("Kod konfiguracji (przeniesienie bazy z aplikacji):", "Setup code (moving the database from the app):"),
            ["done_details_hint"] = ("Kopię zapasową folderu danych i folderu keys przechowuj osobno.", "Keep backups of the data folder and the keys folder separately."),
            ["done_uninstalled"] = ("Rackline Server został odinstalowany", "Rackline Server was uninstalled"),
            ["done_removed_data"] = ("Usunięto usługę, program oraz bazę serwera z kluczami.", "The service, the program and the server database with its keys were removed."),
            ["done_data_left"] = ("Baza serwera i klucze pozostały w {0}.", "The server database and keys were kept in {0}."),

            ["uninstall_title"] = ("Odinstalowanie Rackline Server", "Uninstall Rackline Server"),
            ["uninstall_lead"] = ("Rackline Server {0} zostanie zatrzymany i usunięty z folderu {1}.", "Rackline Server {0} will be stopped and removed from {1}."),
            ["uninstall_item_program"] = ("• usługa Rackline Server, program i wpis w „Aplikacje i funkcje”", "• the Rackline Server service, the program and the entry in “Apps & features”"),
            ["uninstall_item_autostart"] = ("• reguły Zapory systemu Windows dodane przez instalator", "• the Windows Firewall rules added by the setup"),
            ["uninstall_remove_data"] = ("Usuń także bazę serwera i klucze (nieodwracalne)", "Also remove the server database and keys (cannot be undone)"),
            ["uninstall_data_text"] = ("Wspólna baza zespołu, historia, kopie konfiguracji i klucze z {0}. Bez zaznaczenia zostaną zachowane — ponowna instalacja je otworzy.",
                                       "The team's shared database, history, configuration backups and keys in {0}. If not checked, they are kept and a new installation opens them."),
            ["confirm_cancel_install"] = ("Przerwać instalację Rackline Server?", "Cancel the Rackline Server installation?"),

            ["st_close_app"] = ("Zatrzymywanie usługi Rackline Server", "Stopping the Rackline Server service"),
            ["st_copy"] = ("Kopiowanie serwera", "Copying the server"),
            ["st_service"] = ("Rejestracja usługi Windows", "Registering the Windows service"),
            ["st_firewall"] = ("Reguły Zapory systemu Windows", "Windows Firewall rules"),
            ["st_account"] = ("Szyfrowana baza i konto administratora", "Encrypted database and administrator account"),
            ["st_start"] = ("Uruchamianie usługi", "Starting the service"),
            ["m_stopped"] = ("zatrzymano", "stopped"),
            ["m_not_installed"] = ("nie była zainstalowana", "was not installed"),
            ["m_running"] = ("działa · port 8743", "running · port 8743"),
            ["m_new_db"] = ("nowa baza", "new database"),
            ["err_service"] = ("Usługa Rackline Server nie odpowiada. Szczegóły: Podgląd zdarzeń → Dzienniki Windows → Aplikacja (źródło RacklineServer).",
                               "The Rackline Server service does not answer. Details: Event Viewer → Windows Logs → Application (source RacklineServer)."),
            ["only_uninstaller"] = ("Ten plik jest dezinstalatorem — do instalacji użyj Rackline-Server-Setup.exe.", "This file is the uninstaller — use Rackline-Server-Setup.exe to install."),
            ["su_close_app"] = ("Zatrzymywanie usługi", "Stopping the service"),
            ["su_shortcuts"] = ("Usuwanie usługi i reguł zapory", "Removing the service and firewall rules"),
            ["su_user_data"] = ("Usuwanie bazy serwera i kluczy", "Removing the server database and keys"),
        };
    }
}
