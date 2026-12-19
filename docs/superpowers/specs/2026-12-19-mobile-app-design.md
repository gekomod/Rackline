# Rackline Mobile — aplikacja na Androida i iPhone'a (projekt)

## Po co
Admin / technik MSP na dyżurze ma szybko zobaczyć z telefonu, co leży i jakie są otwarte alerty, bez laptopa.
Aplikacja jest klientem istniejącego API Rackline Server / chmury (cloud.rackline.pl) — serwer się nie zmienia.

## Cele
- Katalog `Mobile/` w repo, w nim jeden projekt .NET MAUI `Mobile/Rackline.Mobile` → Android (budowany na Windows) i iOS.
- Logowanie: adres serwera (domyślnie `https://cloud.rackline.pl`), e-mail, hasło → `POST /api/login` → token w SecureStorage.
  Obsługa błędów z pola `error` odpowiedzi (401, 403, 429, `reason=unverified`). Wylogowanie `POST /api/logout`.
- Pulpit: liczniki OK / Ostrzeżenie / Awaria, lista urządzeń (awarie na górze — kolejność z serwera), filtr po kliencie,
  wyszukiwarka (host, IP, model). Dane z `GET /api/web/summary`.
- Szczegóły urządzenia: stan, IP, klient, typ, model, lokalizacja, uptime, CPU/pamięć/temperatura, WAN in/out,
  top klienci; wykres CPU i pamięci z `GET /api/history/query?host=&minutes=60|1440`; przycisk „Odpytaj teraz”
  (`POST /api/poll`) — gdy serwer zwróci 403, komunikat o braku uprawnień.
- Alerty: otwarte alerty z podsumowania + zakładka „Zdarzenia” z `GET /api/history/events` (ostatnie 24 h, limit 200).
- Odświeżanie: pociągnięcie w dół i automatycznie co 60 s, gdy ekran jest widoczny.
- Język PL/EN wg języka telefonu; jasny/ciemny motyw wg systemu.
- Wersja aplikacji = `RacklineVersion` z `Directory.Build.props`.
- iOS: projekt ma cel `net10.0-ios`; workflow GitHub Actions na macOS buduje go (bez podpisu — podpis wymaga konta Apple Developer).
  Opis w `Mobile/README.md`, jak podpisać i wgrać.

## Poza zakresem (na teraz)
Powiadomienia push, konsola SSH, edycja konfiguracji/urządzeń, logowanie Entra ID, tryb offline, sklepy (Play/App Store).

## Anty-cele
- Aplikacja nie może trzymać hasła — tylko token. Nie może wyłączać weryfikacji TLS (wyjątek: jawnie zaznaczony
  przez użytkownika serwer z certyfikatem self-signed — przypięcie odcisku z `/api/health`? → **decyzja budującego: na start tylko poprawny TLS lub http w LAN**).
- Nie może ruszać serwera ani istniejących projektów `src/`.

## Podejścia
1. **.NET MAUI (wybrane)** — C# jak reszta Rackline, jeden kod na Android i iOS, rekordy DTO wzorowane na `WebPanel.WebSummary`.
   Minus: wymaga workloadów `maui-android`/`maui-ios` i Android SDK; iOS tylko na macOS.
2. Flutter — ładniejsze UI z pudełka, ale nowy język (Dart) i osobny zestaw narzędzi poza ekosystemem projektu.
3. Natywnie Kotlin + Swift — najlepsze dopasowanie do platform, ale dwa kody do utrzymania.

## Decyzje budującego
- MVVM bez zewnętrznych bibliotek albo z `CommunityToolkit.Mvvm`; wykres rysowany własnym `GraphicsView` (bez płatnych bibliotek).
- Projekt mobilny nie wchodzi do `build.ps1` ani instalatorów Windows; osobny skrypt `Mobile/build-android.ps1` → APK w `artifacts/`.
- Testy: projekt `Mobile/Rackline.Mobile.Tests` (net10.0) dla klienta API i logiki filtrów (bez UI).
