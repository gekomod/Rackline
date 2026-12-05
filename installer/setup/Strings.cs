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

        public string this[string key] => All.TryGetValue(key, out var t) ? (IsPolish ? t.Pl : t.En) : "[" + key + "]";

        public string F(string key, params object[] args) => string.Format(Culture, this[key], args);

        public static readonly IReadOnlyDictionary<string, (string Pl, string En)> All = new Dictionary<string, (string Pl, string En)>
        {
            // Window, sidebar, footer
            ["title_install"] = ("Instalator Rackline {0}", "Rackline Setup {0}"),
            ["title_uninstall"] = ("Dezinstalator Rackline {0}", "Rackline Uninstaller {0}"),
            ["close"] = ("Zamknij", "Close"),
            ["tagline"] = ("Konsola MSP", "MSP console"),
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
    }
}
