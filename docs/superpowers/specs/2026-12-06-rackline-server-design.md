# Rackline 3.18 — Rackline Server (Windows + Linux)

## Cel i powód
Dziś Rackline działa tylko przy otwartej aplikacji, a każdy użytkownik Windows ma własną bazę
(`%LOCALAPPDATA%\Rackline`). Rackline Server:
- odpytuje urządzenia, zbiera alerty, robi kopie konfiguracji i wysyła raporty **całą dobę**, bez otwartej aplikacji;
- trzyma **jedną wspólną, zaszyfrowaną bazę** dla kilku administratorów (limit użytkowników z licencji dotyczy prawdziwych kont);
- działa na **Windows i na Linuksie** („nie każdy ma Windowsa, a na Linuksie jest stabilniej”).

## Cele
- Serwer bez okna: usługa Windows i usługa systemd na Linuksie (x64 i arm64), bez instalowania .NET (self-contained).
- Aplikacja okienkowa: przy uruchomieniu „Lokalnie” (jak dziś) albo „Połącz z serwerem” (adres, login, hasło).
- Migracja lokalnej bazy na serwer jednym przyciskiem (z hasłami urządzeń zaszyfrowanymi ponownie kluczem serwera).
- Baza, historia, kopie konfiguracji i kopie zapasowe na serwerze **zaszyfrowane** (sekcja Szyfrowanie).
- Licencja sprawdzana na serwerze; klient w trybie serwerowym nie potrzebuje własnej licencji.

## Poza zakresem (3.18)
- Interfejs WWW (może przyjść później na tym samym API).
- Pośredniczenie serwera w działaniach interaktywnych (konsola SSH, narzędzia MikroTik, firmware): w 3.18 klient łączy się
  z urządzeniem **bezpośrednio** (ta sama sieć / VPN), dostając dane logowania od serwera. Proxy przez serwer — 3.19.
- Zmiany na żywo u innych klientów z rozwiązywaniem konfliktów na poziomie pól — w 3.18 rekord wygrywa ostatni zapis,
  powiadomienie o zmianie odświeża dane klienta (sekcja Synchronizacja).
- macOS.

## Antycele
- Polska/lokalna wersja Rackline nie może się zmienić w wyglądzie ani zachowaniu, gdy serwer nie jest używany.
- Baza ani hasła urządzeń nie mogą być czytelne po skopiowaniu katalogu danych serwera na inną maszynę.
- tools/LicenseGen, klucze `*.pem` i `*.lic` nigdy na GitHub (obowiązuje jak dotąd).

## Podejścia
1. **Wspólny rdzeń + serwer z API + obecna aplikacja jako klient (wybrane).** Logika (`Services`, `Data`, `Models`) do biblioteki
   `Rackline.Core` (`net8.0`, bez WPF). `Rackline.Server` (ASP.NET Core) uruchamia ten sam silnik i wystawia HTTPS API
   z powiadomieniami (SignalR). WPF zostaje klientem. Jeden silnik, zero zmian wyglądu.
2. Serwer tylko odpytuje, klienci czytają wspólną bazę wprost (PostgreSQL / plik SQLite w udziale). Odrzucone: baza
   otwarta w sieci, brak kontroli uprawnień, hasła urządzeń u każdego klienta.
3. Serwer ze stroną WWW zamiast WPF. Odrzucone na 3.18: przepisanie całego interfejsu; możliwe później na API z podejścia 1.

## Projekt

### Podział kodu
- `src/Rackline.Core` (`net8.0`): obecne `Services/**`, `Data/**`, `Models/**`, `Infrastructure/Localization.cs` (część `L`,
  bez `XamlTranslator`/`TrConverter`, które zostają w WPF), `Assets/i18n/**` jako zasoby osadzone.
  Zależności specyficzne dla Windows zastąpione abstrakcjami:
  - `Dispatcher` / `DispatcherTimer` → `IUiContext` (`Post(Action)`; w WPF: Dispatcher, na serwerze: wykonanie w miejscu
    pod blokadą silnika) i `System.Threading.PeriodicTimer`.
  - `ObservableObject` w modelach — zostaje w Core (czyste `INotifyPropertyChanged`, bez WPF); `ICommand` z `Device.EditCommand`
    przeniesiony do ViewModelu.
  - `Secrets` (DPAPI CurrentUser) → `ISecretProtector`: lokalnie DPAPI jak dziś (te same bajty, zgodność istniejących baz),
    na serwerze AES-256-GCM kluczem pochodnym od klucza danych (prefiks `srv1:`).
  - `Licensing`: rejestr → `ILicenseHost` (Windows: rejestr jak dziś; Linux/serwer: plik w katalogu danych; identyfikator
    maszyny: `MachineGuid` / `/etc/machine-id`).
- `src/Rackline` (WPF, `net8.0-windows`) odwołuje się do `Rackline.Core`. Testy dalej w `tests/Rackline.Tests` (+ testy serwera).
- `src/Rackline.Server` (`net8.0`, ASP.NET Core minimal API + SignalR): `UseWindowsService()` i `UseSystemd()`.
- `src/Rackline.Client` w WPF: `IStore` z dwiema implementacjami — `LocalStore` (dziś) i `RemoteStore` (API).

### Magazyn i synchronizacja
- `LocalStore` już zapisuje rekordy jako (tabela, klucz, JSON). Serwer jest źródłem prawdy:
  - `GET /api/db` — migawka bazy (bez sekretów w jawnej postaci, tylko dla zalogowanego, z filtrem uprawnień ról);
  - `PUT /api/records/{table}` — zmienione/usunięte rekordy z `Save()` klienta (klient liczy różnicę względem ostatniej migawki);
  - SignalR `changed(table, keys, version)` → klienci pobierają zmienione rekordy; alerty, stany urządzeń i metryki tak samo.
- Konflikt: ostatni zapis rekordu wygrywa; klient z nieaktualną wersją rekordu dostaje odświeżenie i komunikat.
- Historia metryk (`history.db`) tylko na serwerze; wykresy przez `GET /api/history/{device}?from&to`.
- Kopie konfiguracji (`configs/`) tylko na serwerze; podgląd/różnice/pobranie przez API.

### Dostęp i bezpieczeństwo
- HTTPS (Kestrel) na porcie 8743. Certyfikat: własny wygenerowany przy instalacji (klient przy pierwszym połączeniu pokazuje
  odcisk SHA-256 do potwierdzenia, potem go przypina) albo podany przez administratora (PFX/PEM).
- Logowanie istniejącymi kontami Rackline (PBKDF2 jak dziś) → token sesji (losowy, 256 bit, ważny 12 h, odnawiany);
  blokada po 5 nieudanych próbach na 5 min. Uprawnienia ról sprawdza serwer przy każdym zapisie i każdym odczycie sekretu.
- Sekrety urządzeń: `GET /api/secrets/{credential}` tylko dla ról z dostępem do urządzenia, zapis w dzienniku zdarzeń.

### Szyfrowanie bazy na serwerze
Pomysł z wyprowadzeniem klucza z identyfikatora instalacji i skrótu numeru licencji — przyjęty w części:
- **Klucz danych (DEK)**: losowe 256 bit przy pierwszym starcie serwera. Szyfruje całą bazę i `history.db` (SQLCipher,
  `SQLitePCLRaw.bundle_e_sqlcipher` — Windows i Linux, x64/arm64), pliki `configs/` i kopie zapasowe (AES-256-GCM).
- **Klucz maszyny (KEK)** = HKDF-SHA256(sekret maszyny, sól = SHA-256(identyfikator instalacji), info = `rackline-db-v1`).
  Sekret maszyny: losowy plik chroniony DPAPI **LocalMachine** (Windows) albo plik `0600` należący do użytkownika usługi
  `rackline` (Linux). DEK zapisany zaszyfrowany KEK-iem (`keys/dek.wrap`).
- **Numer licencji nie jest częścią klucza.** Jest widoczny w aplikacji i w pliku `.lic` (nie jest tajny), a przy odnowieniu
  licencji się zmienia — baza stałaby się nie do odczytania. Wiązanie z instalacją daje identyfikator maszyny.
- **Klucz odzyskiwania**: przy pierwszym starcie serwer pokazuje (konsola/log instalatora i strona „Bezpieczeństwo” w aplikacji
  dla administratora, jednorazowo) klucz 32 znaków base32 w grupach; DEK zapisany drugi raz zaszyfrowany nim (`keys/dek.recovery`).
  Potrzebny przy przenosinach serwera na inny sprzęt i odtwarzaniu kopii gdzie indziej.
- Polecenie `rackline-server rekey` (nowy DEK) i `rackline-server recover <klucz>` (nowa maszyna).

### Instalacja i paczki
- Windows: `Rackline-Server-3.18.0-x64.msi` (usługa „Rackline Server”, dane w `%ProgramData%\Rackline\Server`, reguła zapory 8743).
- Linux: `rackline-server-3.18.0-linux-{x64,arm64}.tar.gz` z `install.sh` (użytkownik `rackline`, `/opt/rackline-server`,
  dane `/var/lib/rackline`, jednostka systemd z utwardzeniem: `ProtectSystem=strict`, `NoNewPrivileges`), paczka `.deb`
  i obraz Docker (`Dockerfile` w repo; obrazu nie publikujemy w rejestrze w 3.18).
- Konfiguracja: `appsettings.json` / zmienne środowiskowe (port, certyfikat, katalog danych). Pierwsze konto administratora:
  `rackline-server init-admin` albo migracja bazy z aplikacji.
- ICMP na Linuksie: `Ping` .NET działa bez roota (gniazdo ICMP datagram); jednostka systemd dodaje `AmbientCapabilities=CAP_NET_RAW`
  na wypadek dystrybucji z wyłączonym `net.ipv4.ping_group_range`. Odbiornik trapów/syslog na portach < 1024: `CAP_NET_BIND_SERVICE`.

### Klient
- Ekran startowy logowania: wybór „Ten komputer” / „Serwer Rackline” (adres, login, hasło, zapamiętanie adresu).
- Ustawienia → Ogólne: „Przenieś bazę na serwer” (administrator, potwierdzenie, raport liczby przeniesionych rekordów).
- W trybie serwerowym aplikacja nie uruchamia własnego odpytywania ani harmonogramu; pasek stanu pokazuje połączenie
  i ponawia je co 5 s po zerwaniu (tylko odczyt do czasu powrotu połączenia).

### Licencja
- Serwer weryfikuje licencję (ta sama `LicenseFormat`, bez `L.T`); limity urządzeń i użytkowników egzekwowane przy zapisie.
- Plan Customer: serwer działa z 1 użytkownikiem i 50 urządzeniami (jak lokalnie). Wersja próbna Pro dostępna też na serwerze.
  *(do potwierdzenia przez właściciela)*
- Identyfikator serwera = losowy identyfikator instalacji (sekcja Szyfrowanie), nie `MachineGuid` ani `/etc/machine-id`
  (stabilny po reinstalacji systemu i w Dockerze, pokazywany przez `rackline-server id` i w aplikacji).
- Klucz bez przypisania do maszyny działa na serwerze od razu. Klucz przypisany do komputera z Windows jest na serwerze
  odrzucany z komunikatem „Licencja przypisana do innej instalacji — poproś o klucz dla identyfikatora serwera …”;
  wydawca wystawia nowy klucz dla identyfikatora serwera (lokalny LicenseGen, bez zmian formatu). Migracja bazy
  **nie** przenosi `LicenseKey` przypisanego do innej maszyny (raport o tym informuje), nieprzypisany przenosi.

### Rozstrzygnięcia po przeglądzie projektu (decyzje budującego)
- **Druga i kolejna migracja** do serwera z danymi: scalanie bez nadpisywania. Klienci, urządzenia (po hoście), profile
  danych logowania, szablony, użytkownicy (po e-mailu) — dodawane, gdy ich nie ma; istniejące zostają, raport podaje
  liczbę dodanych i pominiętych. Limity licencji sprawdzane przed migracją: przekroczenie = migracja odrzucona w całości.
  Ustawienia serwera nie są nadpisywane migracją (poza pierwszą, do pustego serwera).
- **Sekret maszyny poza katalogiem danych:** Linux `/etc/rackline/machine.key` (0600, właściciel `rackline`), identyfikator
  instalacji `/etc/rackline/install.id`; Windows `%ProgramData%\Rackline\Server\keys` z DPAPI LocalMachine. Skopiowanie
  `/var/lib/rackline` bez `/etc/rackline` nie daje dostępu. Docker: oba pliki jako osobno montowany sekret
  (`/run/secrets/rackline-machine-key`); bez niego serwer odmawia startu, chyba że `RACKLINE_ALLOW_KEY_IN_DATA=1`
  (świadomie słabsza ochrona, opisana w dokumentacji).
- **Funkcje tylko dla Windows na serwerze Linux:** Hyper-V (WMI) — urządzenie dostaje stan błędu „Monitoring Hyper-V wymaga
  serwera Rackline na Windows”, migracja ostrzega o takich urządzeniach. Na serwerze Windows Hyper-V działa z kontem
  podanym w profilu danych logowania (jak dziś). Powiadomienia systemowe: serwer wysyła je do połączonych klientów
  (SignalR `toast`), klient pokazuje je jak dziś. „Uruchamiaj z Windows” i zasobnik — tylko ustawienia klienta.
- **Język tekstów tworzonych przez serwer** (alerty, e-maile, raporty): jedno ustawienie serwera „Język serwera”
  (domyślnie język pierwszej migrowanej bazy, inaczej angielski). Alerty mają już `Key` (polski) — klient innego języka
  tłumaczy wyświetlany tekst przez `TrConverter` tam, gdzie to możliwe; reszta w języku serwera.
- **Ustawienia serwera i klienta:** `AppSettings` dzielone na `ClientSettings` (motyw, język, zasobnik, start z Windows,
  zapamiętany e-mail i adres serwera, układ topologii, ostatnio wybrane zakładki) w `%LOCALAPPDATA%\Rackline\client.json`
  oraz ustawienia silnika (odpytywanie, progi, SMTP, porty trap/syslog, retencja, folder pełnej kopii — ścieżka po
  stronie serwera, licencja) na serwerze. W trybie lokalnym oba dalej w lokalnej bazie (bez zmiany zachowania).
- **Nagrania sesji SSH** zostają na kliencie w 3.18 (to klient łączy się z urządzeniem); przesyłanie na serwer — 3.19 z proxy.
- **Stan bieżący urządzeń oddzielony od rekordu:** `Status`, `Live`, metryki bieżące i `LastSeen` należą do serwera i idą
  osobnym kanałem SignalR `live(deviceId, state)` (co cykl, zbiorczo); zapis rekordu urządzenia z klienta nie zawiera ich
  i ich nie nadpisuje. `HostKey` (TOFU SSH) zapisuje serwer; klient, który pierwszy łączy się bezpośrednio, wysyła go
  przez `PUT /api/devices/{id}/hostkey` tylko gdy serwer go jeszcze nie zna. Lokalny format bazy bez zmian.

## Wydania
- **3.18:** Core + serwer (Windows/Linux) + klient + szyfrowanie + migracja + paczki.
- **3.19:** proxy działań interaktywnych przez serwer, zmiany na żywo na poziomie pól, dziennik zmian per użytkownik.

## Pozostawione budującemu
Nazwy klas pomocniczych, kształt DTO API, układ ekranu połączenia (w stylu obecnego okna logowania),
dokładne komunikaty (po polsku, z tłumaczeniem EN jak w 3.17).

## Decyzje podjęte przy budowie (3.18)
- Synchronizacja: zmiany offline czekają w aplikacji w kolejce (zamiast interfejsu tylko do odczytu); przy konflikcie
  wygrywa wiersz serwera, aplikacja pokazuje, co zastąpiono.
- W trybie serwera aplikacja nie odpytuje urządzeń i nie robi kopii; historia, kopie konfiguracji, licencja i „odpytaj
  teraz” idą przez API serwera.
- Zaufanie do certyfikatu: TOFU z odciskiem SHA-256 do porównania z `rackline-server id`, przypięty w `client.json`
  (także dla kanału WebSocket).
- Windows: usługa na koncie wirtualnym `NT SERVICE\RacklineServer`; uprawnienia folderów danych i kluczy ustawia sam
  serwer (bez dziedziczenia z ProgramData), żeby działało tak samo z instalatora, MSI i z konsoli.
- Instalator serwera w stylu instalatora aplikacji (ten sam kreator), obok MSI dla wdrożeń; Linux: .deb, tar.gz
  z `install.sh`, obraz Docker; usługa systemd z utwardzeniem.
- Start z danymi bez kluczy: jedna linia i kod 3, bez ponawiania; dane nietknięte.
- Odroczone (przegląd końcowy): pierwszy klucz SSH hosta dla użytkownika z samym prawem Konsoli w trybie serwera.
