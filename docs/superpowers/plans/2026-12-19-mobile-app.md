# Rackline Mobile Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Aplikacja .NET MAUI w `Mobile/` (Android + iOS) do podglądu urządzeń i alertów z Rackline Server / chmury.

**Architecture:** Logika bez UI (DTO, klient HTTP, filtry, formatowanie) w bibliotece `net10.0` `Mobile/Rackline.Mobile.Client`, testowanej xUnit. Aplikacja MAUI `Mobile/Rackline.Mobile` (`net10.0-android;net10.0-ios`) to cienka warstwa stron + ViewModeli nad klientem. Serwer bez zmian.

**Tech Stack:** .NET 10 SDK 10.0.400, .NET MAUI (workloady `maui-android`, `maui-ios`), CommunityToolkit.Mvvm, xUnit, System.Text.Json (Web defaults), GitHub Actions `macos-latest`.

**Spec:** `docs/superpowers/specs/2026-12-19-mobile-app-design.md`

## Global Constraints
- Domyślny serwer: `https://cloud.rackline.pl`.
- Hasło nigdy nie jest zapisywane; token w `SecureStorage` pod kluczem `rackline.token`, adres serwera w `Preferences` `rackline.server`, e-mail `rackline.email`.
- Bez wyłączania weryfikacji TLS. `http://` dozwolone (serwer w LAN) — Android: `usesCleartextTraffic=true`, iOS: `NSAllowsLocalNetworking`.
- `ApplicationDisplayVersion` = `$(RacklineVersion)` z `Directory.Build.props` (plik w korzeniu jest dziedziczony automatycznie). `ApplicationId` = `pl.rackline.mobile`.
- Odświeżanie automatyczne co 60 s tylko gdy strona jest widoczna.
- Teksty PL/EN przez `Resources/Strings/AppResources.resx` + `AppResources.en.resx` (PL domyślny, neutralny).
- Projekty mobilne poza `build.ps1` i poza istniejącym `src/`. Bez zmian w `src/`.
- JSON z serwera: camelCase, enumy jako stringi (`"Ok"`, `"Warn"`, `"Down"`, `"Info"`, `"Muted"`), `MetricSample.t` = sekundy unix.

## Review Focus
1. Adres serwera wpisany bez schematu / ze spacją / z `/` na końcu (`cloud.rackline.pl/`) → normalizowany do `https://cloud.rackline.pl`. Test w Task 2.
2. Token wygasł podczas automatycznego odświeżania (401) → `SessionExpiredException`, aplikacja wraca do logowania z komunikatem, bez pętli błędów. Test w Task 2 (+ obsługa w Task 4).
3. Odpowiedź błędu nie-JSON (502 HTML z proxy, timeout, brak sieci) → `ApiException` z czytelnym komunikatem, nie crash. Test w Task 2.
4. Brak metryk (`cpu: null`, puste `top`, `seen: null`) → wyświetlane „—”, wykres z pustą historią pokazuje „Brak danych”. Test w Task 3.
5. Wyszukiwanie z wielkimi literami / polskimi znakami / po IP fragmentem → dopasowanie bez rozróżniania wielkości liter. Test w Task 3.

---

### Task 1: Narzędzia i szkielet rozwiązania

**Files:**
- Create: `Mobile/Rackline.Mobile.sln`, `Mobile/Rackline.Mobile.Client/Rackline.Mobile.Client.csproj`, `Mobile/Rackline.Mobile.Tests/Rackline.Mobile.Tests.csproj`, `Mobile/Rackline.Mobile/` (szablon `dotnet new maui`), `Mobile/global.json` (SDK 10.0.400, rollForward latestFeature)
- Modify: `.gitignore` (nic — `bin/ obj/` już są)

- [ ] **Step 1:** `dotnet workload install maui-android maui-ios` (uprawnienia admina mogą być potrzebne — wtedy poprosić użytkownika o `! dotnet workload install ...`).
- [ ] **Step 2:** `dotnet new maui -n Rackline.Mobile -o Mobile/Rackline.Mobile`; ustaw `TargetFrameworks` = `net10.0-android;net10.0-ios` (bez maccatalyst/windows), `ApplicationId`, `ApplicationTitle`=`Rackline`, `ApplicationDisplayVersion`=`$(RacklineVersion)`, `ApplicationVersion` = liczba z wersji (MAJOR*10000+MINOR*100+PATCH, liczona MSBuild-em).
- [ ] **Step 3:** Biblioteka `net10.0` + projekt xUnit referujący bibliotekę; aplikacja referuje bibliotekę. Wszystko w `Rackline.Mobile.sln`.
- [ ] **Step 4:** Zainstaluj Android SDK: `dotnet build Mobile/Rackline.Mobile -f net10.0-android -t:InstallAndroidDependencies -p:AndroidSdkDirectory=%LOCALAPPDATA%\Android\Sdk -p:AcceptAndroidSDKLicenses=true`.
- [ ] **Step 5:** Weryfikacja: `dotnet build Mobile/Rackline.Mobile -f net10.0-android` → `Build succeeded`; `dotnet test Mobile/Rackline.Mobile.Tests` → 0 testów, sukces.
- [ ] **Step 6:** Commit `Mobile: szkielet aplikacji MAUI (Android, iOS) i biblioteki klienta`.

### Task 2: Klient API

**Files:**
- Create: `Mobile/Rackline.Mobile.Client/Dto.cs`, `RacklineApi.cs`, `ApiException.cs`, `ServerAddress.cs`
- Test: `Mobile/Rackline.Mobile.Tests/RacklineApiTests.cs`, `ServerAddressTests.cs`, `FakeHandler.cs`

**Interfaces:**
- Produces (Dto.cs, rekordy wzorowane 1:1 na serwerze):
  `UserInfo(string Email, string Name, string Role, string? Scope, string Initials)`,
  `LoginResult(string Token, DateTime Expires, UserInfo User)`,
  `WebDevice(...)`, `WebClient(...)`, `WebAlert(...)`, `WebQuality(...)`, `WebSpeed(...)`, `WebSummary(...)` — pola dokładnie jak w `src/Rackline.Server/WebPanel.cs:57-63` (Status/Severity jako `string`),
  `MetricSample(long T, double? Cpu, double? Mem, double? Temp, double? WanIn, double? WanOut, bool? Up)`,
  `EventEntry(long Id, DateTime Time, string Host, string Client, string Kind, string Severity, string Message, string? Detail)`.
- `static string ServerAddress.Normalize(string input)` — trim, dopisz `https://` gdy brak schematu, usuń końcowe `/`; pusty → `ArgumentException`.
- `class RacklineApi(HttpClient http)`: `Uri BaseAddress {get;set;}`, `string? Token {get;set;}`,
  `Task<LoginResult> LoginAsync(string email, string password, CancellationToken ct=default)` (ustawia `Token`),
  `Task LogoutAsync()`, `Task<WebSummary> SummaryAsync(ct)`, `Task<List<MetricSample>> HistoryAsync(string host, int minutes, ct)` (`maxPoints=120`),
  `Task<List<EventEntry>> EventsAsync(DateTime from, DateTime to, int limit, ct)`, `Task PollAsync(ct)`.
- `ApiException(string message, int? status, string? reason)`; `SessionExpiredException : ApiException` (401 na żądaniu z tokenem).

- [ ] **Step 1: Testy (FakeHandler zwraca zadane status + body, zapisuje żądania):**
  - `Normalize("cloud.rackline.pl/ ") == "https://cloud.rackline.pl"`, `Normalize("http://10.0.0.5:5080/") == "http://10.0.0.5:5080"`, `Normalize("  ")` rzuca `ArgumentException`.
  - `LoginAsync` wysyła `POST /api/login` z `{"email":..,"password":..}`, zwraca token, ustawia `Token`; kolejne `SummaryAsync` ma nagłówek `Authorization: Bearer <token>`.
  - 401 `{"error":"Nieprawidłowy e-mail lub hasło."}` przy logowaniu → `ApiException` z `Message` = ten tekst, `Status`=401 (nie `SessionExpiredException`).
  - 403 `{"error":"..","reason":"unverified"}` → `Reason == "unverified"`.
  - 401 na `SummaryAsync` z tokenem → `SessionExpiredException`.
  - 502 z body `<html>Bad Gateway</html>` → `ApiException`, `Status`=502, komunikat ogólny (nie HTML).
  - `HttpRequestException` z handlera → `ApiException` z komunikatem o braku połączenia; `TaskCanceledException` (timeout, ct nieanulowany) → komunikat o przekroczeniu czasu.
  - `SummaryAsync` deserializuje próbkę JSON z `"status":"Down","cpu":null` → `DeviceList[0].Status=="Down"`, `Cpu==null`.
  - `HistoryAsync("sw 1", 60, ..)` → URL `/api/history/query?host=sw%201&minutes=60&maxPoints=120`.
- [ ] **Step 2:** `dotnet test Mobile/Rackline.Mobile.Tests` → FAIL (brak typów).
- [ ] **Step 3:** Implementacja. Komunikaty błędów ogólnych po polsku/angielsku z `CultureInfo.CurrentUICulture` (prosty słownik w `ApiException`, bo biblioteka nie ma resx). JSON: `JsonSerializerDefaults.Web`.
- [ ] **Step 4:** `dotnet test` → PASS.
- [ ] **Step 5:** Commit `Mobile: klient API Rackline (logowanie, podsumowanie, historia, zdarzenia)`.

### Task 3: Filtrowanie i formatowanie

**Files:**
- Create: `Mobile/Rackline.Mobile.Client/DeviceFilter.cs`, `Format.cs`
- Test: `Mobile/Rackline.Mobile.Tests/DeviceFilterTests.cs`, `FormatTests.cs`

**Interfaces:**
- `static IReadOnlyList<WebDevice> DeviceFilter.Apply(IEnumerable<WebDevice> devices, string? client, string? search)` — zachowuje kolejność serwera; `client` null/"" = wszyscy; `search` dopasowuje Host, Ip, Model, Client (`Contains`, `OrdinalIgnoreCase`).
- `static IReadOnlyList<string> DeviceFilter.Clients(IEnumerable<WebDevice>)` — unikalne, posortowane `StringComparer.CurrentCultureIgnoreCase`, bez pustych.
- `static string Format.Percent(double?)` → `"42%"` / `"—"`; `Format.Temp(double?)` → `"48 °C"` / `"—"`; `Format.Bps(double?)` → `"950 b/s"`, `"12.3 Mb/s"`, `"1.2 Gb/s"` (podstawa 1000) / `"—"`; `Format.Status(string)` → klucz koloru `"ok"|"warn"|"down"|"other"`.

- [ ] **Step 1: Testy:** filtr `"SW-ŁÓDŹ"` znajduje host `sw-łódź-01`; `"10.0.1"` znajduje `10.0.1.15`; klient `"Acme"` + search `null` zwraca tylko Acme w kolejności wejściowej; `Clients` pomija `""`. `Percent(null)=="—"`, `Percent(41.6)=="42%"`, `Bps(12_300_000)` w kulturze `pl-PL` == `"12,3 Mb/s"`, w `en-US` == `"12.3 Mb/s"` (format wg bieżącej kultury), `Temp(null)=="—"`.
- [ ] **Step 2:** `dotnet test` → FAIL.
- [ ] **Step 3:** Implementacja.
- [ ] **Step 4:** `dotnet test` → PASS.
- [ ] **Step 5:** Commit `Mobile: filtrowanie urządzeń i formatowanie wartości`.

### Task 4: Aplikacja — logowanie, pulpit, szczegóły, alerty

**Files:**
- Create (w `Mobile/Rackline.Mobile/`): `Services/Session.cs`, `Pages/LoginPage.xaml(.cs)`, `ViewModels/LoginViewModel.cs`, `Pages/DashboardPage.xaml(.cs)`, `ViewModels/DashboardViewModel.cs`, `Pages/DevicePage.xaml(.cs)`, `ViewModels/DeviceViewModel.cs`, `Controls/MetricChart.cs` (`IDrawable` dla `GraphicsView`), `Pages/AlertsPage.xaml(.cs)`, `ViewModels/AlertsViewModel.cs`, `Converters/StatusColorConverter.cs`, `Resources/Strings/AppResources.resx`, `AppResources.en.resx`
- Modify: `AppShell.xaml` (TabBar: Urządzenia, Alerty; trasa `device`; trasa `login`), `MauiProgram.cs` (DI: `HttpClient` z `Timeout=20 s`, `RacklineApi`, `Session`, VM, strony), `Platforms/Android/AndroidManifest.xml` (INTERNET, cleartext), `Platforms/iOS/Info.plist` (`NSAllowsLocalNetworking`), `Resources/AppIcon` i `Splash` (logo z `docs/logo.svg`, kolor `#4f46e5`)

**Interfaces:**
- Consumes: wszystko z Task 2 i 3.
- `class Session`: `Task<bool> RestoreAsync()` (czyta Preferences/SecureStorage, ustawia `RacklineApi.BaseAddress/Token`, weryfikuje przez `SummaryAsync`; `SessionExpiredException` → czyści token, false), `Task SignInAsync(string server, string email, string password)`, `Task SignOutAsync()`, `UserInfo? User`, `WebSummary? Last` (ostatnie podsumowanie, dzielone przez strony).

- [ ] **Step 1:** Logowanie: pola Serwer (domyślnie z Preferences lub `https://cloud.rackline.pl`), E-mail, Hasło, przycisk „Zaloguj”, wskaźnik pracy, etykieta błędu z `ApiException.Message`. Start aplikacji: `RestoreAsync` → pulpit albo logowanie.
- [ ] **Step 2:** Pulpit: trzy kafle OK/Ostrzeżenie/Awaria (kolory: ok `#12b76a`, warn `#f79009`, down `#f04438`), Picker klienta (pozycja „Wszyscy klienci” + `DeviceFilter.Clients`), SearchBar, `RefreshView` + `CollectionView` (host, klient · IP, kropka statusu, CPU/pamięć). Dotknięcie → `device?host=`. Pasek: „Zaktualizowano HH:mm:ss”, menu „Wyloguj”.
- [ ] **Step 3:** Timer: `IDispatcherTimer` 60 s start w `OnAppearing`, stop w `OnDisappearing`; dotyczy pulpitu i alertów. Każdy `SessionExpiredException` (wspólny handler w `Session`) → `Shell.GoToAsync("//login")` + komunikat „Sesja wygasła — zaloguj się ponownie.”; inne `ApiException` → baner błędu nad listą, poprzednie dane zostają.
- [ ] **Step 4:** Szczegóły: dane z `Session.Last` dla hosta; sekcje Stan / Zasoby (`Format.*`) / WAN / Najaktywniejsi klienci (ukryta gdy pusta); przełącznik 1 h / 24 h → `HistoryAsync(host, 60|1440)`; `MetricChart` rysuje CPU i pamięć 0–100 %, oś czasu z `T`; pusta lista → tekst „Brak danych”. Przycisk „Odpytaj teraz” → `PollAsync`, po 5 s odśwież podsumowanie; 403 → „Brak uprawnień do tej operacji.”
- [ ] **Step 5:** Alerty: segment „Otwarte” (`Session.Last.Alerts`: czas, kolor ważności, host · klient, treść) i „Zdarzenia” (`EventsAsync(now-24h, now, 200)`, najnowsze na górze). Puste listy → „Brak otwartych alertów” / „Brak zdarzeń”.
- [ ] **Step 6:** Weryfikacja: `dotnet build Mobile/Rackline.Mobile -f net10.0-android -c Release` → sukces. Uruchom na emulatorze (jeśli dostępny: `dotnet build -t:Run -f net10.0-android`) wobec lokalnego Rackline Server z danymi testowymi (patrz pamięć „Rackline test bench”), sprawdź: logowanie złym hasłem, poprawne, pulpit, filtr, szczegóły z wykresem, alerty, wylogowanie, zrzut ekranu. Brak emulatora → zgłosić to użytkownikowi jako niezweryfikowane na urządzeniu.
- [ ] **Step 7:** Commit `Mobile: logowanie, pulpit urządzeń, szczegóły z wykresem, alerty`.

### Task 5: Budowanie Androida, iOS w CI, dokumentacja

**Files:**
- Create: `Mobile/build-android.ps1`, `.github/workflows/mobile-ios.yml`, `Mobile/README.md`
- Modify: `DEVELOPERS.md` (krótka sekcja „Aplikacja mobilna”), `Directory.Build.props` (podbicie wersji do `3.22.0`, zgodnie z regułą wersji)

- [ ] **Step 1:** `build-android.ps1`: `dotnet publish Mobile/Rackline.Mobile -f net10.0-android -c Release -p:AndroidPackageFormat=apk` → kopiuje APK do `artifacts/Rackline-Mobile-<wersja>.apk`. Podpis: jeśli ustawione zmienne `RACKLINE_KEYSTORE`, `RACKLINE_KEYSTORE_PASS` → `AndroidSigningKeyStore` itd.; inaczej klucz debug + ostrzeżenie. Keystore nigdy w repo (dopisz `*.keystore`, `*.jks` do `.gitignore`).
- [ ] **Step 2:** Workflow `mobile-ios.yml`: `workflow_dispatch` + push zmieniający `Mobile/**`; `macos-latest`, setup-dotnet 10.0.x, `dotnet workload install maui-ios`, `dotnet build Mobile/Rackline.Mobile -f net10.0-ios -c Release -p:BuildIpa=false` (bez podpisu), oraz `dotnet test Mobile/Rackline.Mobile.Tests`.
- [ ] **Step 3:** `Mobile/README.md` (PL): co robi aplikacja, wymagania, budowanie Androida, instalacja APK, iOS: wymagany Mac lub CI, konto Apple Developer, kroki podpisu (`CodesignKey`, `CodesignProvision`, `-p:ArchiveOnBuild=true`) i TestFlight.
- [ ] **Step 4:** Weryfikacja: `pwsh Mobile/build-android.ps1` → plik APK istnieje w `artifacts/`; `git status` nie pokazuje keystore ani plików LicenseGen.
- [ ] **Step 5:** Commit `3.22.0: aplikacja mobilna Rackline (Android, przygotowanie iOS)`.
