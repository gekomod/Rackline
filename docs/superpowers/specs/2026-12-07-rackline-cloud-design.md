# Rackline 3.19 — chmura Rackline (wiele firm na jednym serwerze) i kolektor

## Cel i powód
Firma może pracować na trzy sposoby: **lokalnie**, na **własnym serwerze** (gdy ma zasoby) albo w **chmurze Rackline** —
serwerze głównym prowadzonym przez wydawcę (gdy nie chce lub nie może stawiać własnego). Chmura jest opcją, nigdy wymogiem
(tak mówi strona). Firmy zakładają konto w chmurze same, bez umowy. Każda widzi tylko swoje dane, a jej urządzenia są
odpytywane z jej sieci przez **kolektor** — bez VPN i otwierania portów.

## Cele
- Tryb chmury serwera: wiele firm w jednym procesie, każda z **osobnym zaszyfrowanym plikiem bazy i własnym kluczem**.
- Rejestracja z aplikacji („Załóż konto w chmurze Rackline”): firma, imię, e-mail, hasło → kod z e-maila → gotowe.
  Wersja próbna Pro 30 dni, potem klucz licencji albo plan Customer (jak dziś).
- Przenoszenie bazy w obie strony: lokalna / własny serwer → chmura i chmura → własny serwer.
- Kolektor: usługa w sieci firmy, łączy się sama z serwerem (chmurą albo własnym), odpytuje urządzenia, odbiera Syslog
  i trapy, robi kopie konfiguracji. Działa także z własnym serwerem (kilka lokalizacji, jeden serwer).
- Narzędzia właściciela chmury: lista firm, zużycie, blokada, usunięcie.

## Poza zakresem (3.19)
- Płatności kartą i automatyczne wystawianie licencji — licencje nadal kluczem od wydawcy (LicenseGen lokalnie).
- Pośredniczenie kolektora w działaniach interaktywnych (konsola SSH, narzędzia MikroTik, firmware, konfiguracja portów):
  aplikacja dalej łączy się z urządzeniem bezpośrednio, jak w 3.18. Proxy przez kolektor — 3.20.
- Interfejs WWW, panel właściciela w aplikacji (w 3.19: API + wiersz poleceń).
- Wysoka dostępność / wiele maszyn chmury.

## Antycele
- Dane jednej firmy widoczne dla innej — w API, powiadomieniach, logach, kopiach, komunikatach błędów.
- Tryb lokalny zmieniony w wyglądzie lub zachowaniu.
- Serwer 3.18 (np. Dell użytkownika) po aktualizacji nie otwiera swoich danych albo zmienia ich układ.
- Chmura jako jedyna droga — każda funkcja chmury musi mieć odpowiednik na własnym serwerze.
- tools/LicenseGen, `*.pem`, `*.lic` na GitHubie.

## Podejścia (wybrane: B)
- **A. Kontener na firmę za bramą.** Najmocniejsze odgrodzenie, serwer 3.18 prawie bez zmian; ale ~0,2–0,7 GB RAM na firmę
  (Dell: 730 MB w spoczynku) i rejestracja musiałaby tworzyć kontenery — dużo infrastruktury. Odrzucone.
- **B. Jeden proces, firma = osobny plik bazy + własny klucz + własny silnik (wybrane przez użytkownika).** Dane nie mieszają się
  nawet na dysku, przeniesienie firmy to wydanie jej bazy; odpytuje kolektor, więc firma kosztuje serwer niewiele.
  Wymaga przypisania globalnego stanu procesu do firmy.
- **C. Wspólna baza z kolumną „firma”.** Najtańsza, ale jeden błąd filtra = wyciek; łamie model „jedna baza = jedna firma”. Odrzucone.

## Projekt

### 1. Kontekst firmy w rdzeniu (Rackline.Core)
Globalny stan procesu, który dziś zakłada jedną firmę: `Secrets.Protector`, `FileVault.Key`, `Licensing.Host`,
`BackgroundErrors.Sink`, `L` (język: `Language`, `_map`). Każdy dostaje **wartość otoczenia** (`AsyncLocal`) z
`TenantScope`: silnik firmy ustawia ją na swoim `EngineThread` i w każdym zadaniu, które startuje (AsyncLocal płynie przez
`await`, `Task.Run` i timery). Bez ustawionego zakresu obowiązuje dzisiejsza wartość statyczna — aplikacja i serwer
jednofirmowy działają bez zmian. Test: dwa silniki w jednym procesie, każdy szyfruje/odszyfrowuje swoim kluczem, alert
w swoim języku; sekret firmy A nie otwiera się w zakresie firmy B.

### 2. Serwer: tryb chmury
- `Rackline:Cloud:Enabled=true` włącza chmurę. Bez niej serwer działa jak 3.18 (jedna firma, ten sam układ danych i kluczy).
- Układ danych chmury: `cloud.db` (indeks firm, konta właściciela; SQLCipher kluczem głównym serwera) oraz
  `tenants/<id>/` — **układ katalogu danych 3.18** (rackline.db, history.db, configs, backups), szyfrowany kluczem firmy.
  Klucz firmy: losowy DEK zapisany w `keys/tenants/<id>.key`, owinięty kluczem wyprowadzonym z klucza głównego (HKDF,
  „rackline-tenant:<id>”). Kopia zapasowa chmury = folder danych + folder kluczy, jak w 3.18.
- `TenantEngine` = dzisiejszy `Engine` bez części procesowych (certyfikat, port, klucz główny), jeden na firmę, ładowany
  przy pierwszym użyciu i zwalniany po 30 min bez sesji, kolektora i zadań. W chmurze silnik firmy **nie odpytuje
  urządzeń i nie uruchamia odbiorników 514/162** (robi to kolektor); powiadomienia, raporty i alerty działają.
  Harmonogram raportów ładuje firmę, gdy raport jest należny.
- Logowanie: e-mail jest unikalny w całej chmurze (indeks e-mail → firma w `cloud.db`). Sesja niesie firmę; każde API
  rozwiązuje silnik z sesji, nigdy z parametru żądania. SignalR: grupa na firmę (`t:<id>`), nigdy `Clients.All`.
- Limity per firma z jej licencji (urządzenia, użytkownicy) — `FileLicenseHost(<id firmy>, tenants/<id>/trial)`;
  identyfikator firmy jest „identyfikatorem maszyny” dla kluczy z LicenseGen.

### 3. Rejestracja i nadużycia
- `POST /api/cloud/signup {company, name, email, password, language}` → firma w stanie „niepotwierdzona” + 6-cyfrowy kod
  e-mailem (SMTP chmury: `Rackline:Cloud:Smtp:*`). `POST /api/cloud/verify {email, code}` → firma aktywna, konto
  administratora, sesja. Kod ważny 30 min, 5 prób; ponowne wysłanie najwcześniej po 60 s.
- Limity: 3 rejestracje na IP na godzinę i 10 na dobę; niepotwierdzone usuwane po 7 dniach; hasło min. 10 znaków.
- Odpowiedzi nie zdradzają, czy e-mail istnieje (rejestracja na zajęty e-mail kończy się mailem „masz już konto”).
- `DELETE /api/cloud/account` (administrator firmy, z hasłem): firma usuwana po 30 dniach (do tego czasu można cofnąć
  u właściciela); pliki i klucz firmy kasowane.

### 4. Właściciel chmury
- Konta właściciela w `cloud.db`, tworzone poleceniem `rackline-server owner-add <e-mail>` (hasło ze stdin).
- API właściciela (`/api/owner/...`, osobna sesja): lista firm (nazwa, administrator, utworzona, ostatnia aktywność,
  urządzenia, użytkownicy, kolektory, plan, rozmiar danych), blokada / odblokowanie, usunięcie. Właściciel **nie ma**
  dostępu do danych firm (urządzeń, sekretów, kopii).
- Polecenia: `rackline-server tenants list|block|unblock|delete <id>` (przy zatrzymanej usłudze, jak `init-admin`).

### 5. Przenoszenie
- Do chmury: świeża firma (tylko konto zakładającego, bez urządzeń) przyjmuje `POST /api/migrate` od swojego
  administratora (sesja zamiast kodu konfiguracji). Konta z przenoszonej bazy: e-mail zajęty w innej firmie → odmowa
  z listą kolizji przed zapisem.
- Z chmury: `GET /api/export` (uprawnienie Ustawienia) zwraca ładunek migracji jak `MigrationPayload` (sekrety jako `new1:`
  w szyfrowanym połączeniu) + kopie konfiguracji; aplikacja wysyła go na docelowy serwer istniejącą ścieżką migracji.
  Historia metryk przenoszona w drugim kroku (jak przy migracji 3.18).

### 6. Aplikacja
- Okno startu: „Lokalnie”, „Połącz z serwerem”, **„Chmura Rackline”** (adres domyślny `https://cloud.rackline.pl`,
  do zmiany w ustawieniach zaawansowanych) → logowanie albo „Załóż konto” (firma, imię, e-mail, hasło, kod).
- Po założeniu konta z lokalną bazą: propozycja „Przenieś moje dane do chmury”.
- Ustawienia → Serwer: „Przenieś na inny serwer…”, „Usuń konto firmy w chmurze…”, lista kolektorów (dodaj = kod parowania,
  stan, ostatni kontakt, wersja, urządzenia), przypisanie urządzenia do kolektora w edycji urządzenia.
- Teksty pl i en (Assets/i18n), sprawdzenie okna przy 740 px wysokości.

### 7. Kolektor
- Ten sam plik wykonywalny co serwer: `rackline-server pair <adres> <kod>` paruje i zapisuje token kolektora + przypięty
  odcisk certyfikatu serwera; `Rackline:Mode=collector` (instalatory: wybór „Serwer” / „Kolektor”; Docker: zmienna).
- Parowanie: administrator firmy tworzy kolektor w aplikacji → kod jednorazowy (24 h). Token kolektora należy do firmy,
  można go unieważnić.
- Kolektor pobiera swoje urządzenia i potrzebne im sekrety (tylko przypisanych urządzeń, odszyfrowane dla niego
  w połączeniu TLS, trzymane tylko w pamięci), odpytuje tym samym kodem co serwer (DeviceProbe, MikroTikRest, …),
  odbiera Syslog/trapy, robi kopie konfiguracji. Wysyła: wyniki odpytywania, próbki historii, zdarzenia, kopie.
  Serwer stosuje wyniki tym samym kodem co własny poller.
- Bicie serca co 30 s; brak przez 3 min → alert „Kolektor offline”. Zaległe wyniki kolektor buforuje (do 24 h) i wysyła
  po powrocie połączenia.
- Urządzenie bez kolektora: na własnym serwerze odpytuje serwer (jak 3.18); w chmurze — nikt, dopóki nie przypisze się
  kolektora (aplikacja pokazuje „przypisz kolektor”).
- Zapas: gdy kolektor jest offline, otwarta aplikacja w trybie serwera może przejąć jego urządzenia i wysyłać wyniki tym
  samym API (aplikacja jako kolektor tymczasowy). Ostatni etap — może przejść do 3.20, jeśli wydłuży wydanie.

### Kolejność prac
1. Kontekst firmy w rdzeniu (1). 2. Tryb chmury serwera, logowanie, SignalR, licencja (2). 3. Rejestracja i nadużycia (3).
4. Właściciel (4). 5. Przenoszenie (5). 6. Aplikacja (6). 7. Kolektor: serwer + tryb kolektora + aplikacja (7).
8. Instalatory, Docker, dokumentacja, wydanie 3.19.0.

## Ograniczenia
- .NET 8, istniejące projekty: Rackline.Core, Rackline.Server, Rackline (WPF), testy xUnit.
- Serwer 3.18 musi się zaktualizować do 3.19 bez żadnych kroków (test na kopii danych z 3.18).
- Testy na Dellu tylko na osobnych kontenerach i wolumenach (`rackline-test-*`), nigdy na kontenerze `rackline`.
- Wersja: 3.19.0 przy wydaniu; każda dostawa podnosi numer.

## Decyzje zostawione wykonawcy (oznaczone jako moje)
- Nazwy klas i plików, dokładny kształt JSON API, czas zwalniania silnika firmy (30 min), limity rejestracji, długość
  kodów — można zmienić, jeśli testy pokażą lepsze wartości.
- Adres chmury `cloud.rackline.pl` — domyślny w aplikacji; właściciel wskazuje go, uruchamiając chmurę.
