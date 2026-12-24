# Rackline Mobile

Aplikacja na Androida i iPhone'a do podglądu urządzeń i alertów z **Rackline Server** albo **chmury Rackline** — na dyżurze, bez laptopa.

- logowanie kontem Rackline (adres serwera, e-mail, hasło; w telefonie zostaje tylko token sesji, nigdy hasło),
- liczniki OK / Ostrzeżenie / Awaria, lista urządzeń (awarie na górze), filtr po kliencie, wyszukiwarka,
- szczegóły urządzenia: stan, CPU, pamięć, temperatura, łącze WAN, najaktywniejsi klienci, wykres 1 h / 24 h, „Odpytaj teraz”,
- edycja urządzenia („Edytuj” w szczegółach): adres IP, klient, typ, model, lokalizacja — wymaga uprawnienia do edycji urządzeń; przy teście usługi adres i typ zmienia się tylko w aplikacji na komputerze,
- otwarte alerty i zdarzenia z ostatnich 24 h,
- odświeżanie pociągnięciem w dół i co 60 s, gdy ekran jest widoczny; język polski / angielski wg telefonu; jasny i ciemny motyw.

Aplikacja korzysta z tego samego API co panel WWW serwera — serwer nie wymaga zmian. Powiadomień push na razie nie ma.

## Adres serwera i certyfikat

| Wpisany adres | Połączenie |
| --- | --- |
| `cloud.rackline.pl` (domyślny) | `https://cloud.rackline.pl` |
| `192.168.1.10` lub `serwer.firma.pl` | `https://…:8743` — port Rackline Server |
| `serwer.firma.pl:443` | serwer za reverse proxy na 443 |

Rackline Server ma własny certyfikat. Przy pierwszym logowaniu aplikacja pokazuje jego odcisk SHA-256 — porównaj go
z wynikiem `rackline-server id` na serwerze (albo z oknem połączenia w aplikacji na komputerze) i stuknij **Zaufaj**.
Telefon zapamiętuje odcisk dla tego serwera i odrzuca każdy inny certyfikat. Certyfikat zaufany przez system (np. Let's Encrypt)
jest przyjmowany bez pytania.

## Budowa

```
Mobile/
  Rackline.Mobile/          aplikacja .NET MAUI (net10.0-android, net10.0-ios)
  Rackline.Mobile.Client/   klient API, filtry, formatowanie (net10.0, bez UI)
  Rackline.Mobile.Tests/    testy xUnit klienta
  build-android.ps1         APK do artifacts/
```

Wymagania: .NET SDK 10 i workloady `dotnet workload install maui-android maui-ios`.
Wersja aplikacji to `RacklineVersion` z `Directory.Build.props`.

```powershell
dotnet test Mobile/Rackline.Mobile.Tests
```

## Android

```powershell
# pierwsze uruchomienie: instaluje Android SDK i OpenJDK do %LOCALAPPDATA%\Android
.\Mobile\build-android.ps1 -InstallDependencies
# kolejne
.\Mobile\build-android.ps1
```

Wynik: `artifacts\Rackline-Mobile-<wersja>.apk`. Bez zmiennych `RACKLINE_KEYSTORE` / `RACKLINE_KEYSTORE_PASS`
(opcjonalnie `RACKLINE_KEY_ALIAS`) APK jest podpisany kluczem debug — do testów. Klucz do wydań tworzy się raz:

```powershell
& "$env:LOCALAPPDATA\Android\openjdk\bin\keytool.exe" -genkeypair -v -keystore rackline.keystore -alias rackline -keyalg RSA -keysize 2048 -validity 10000
```

Plik `*.keystore` / `*.jks` trzymaj poza repozytorium (jest w `.gitignore`) — bez niego nie da się wydać aktualizacji tej samej aplikacji.

Uruchomienie na telefonie podłączonym kablem (Opcje programisty → Debugowanie USB; na Xiaomi także „Instaluj przez USB”):

```powershell
dotnet build Mobile/Rackline.Mobile/Rackline.Mobile.csproj -t:Run -f net10.0-android `
  -p:AndroidSdkDirectory=$env:LOCALAPPDATA\Android\Sdk -p:JavaSdkDirectory=$env:LOCALAPPDATA\Android\openjdk
```

## iPhone

Aplikację na iOS kompiluje i podpisuje tylko macOS. Są dwie drogi:

1. **GitHub Actions** — workflow `.github/workflows/mobile-ios.yml` buduje aplikację na macOS przy każdej zmianie w `Mobile/`
   (wersja na symulator, bez podpisu: sprawdza, że kod iOS się kompiluje).
2. **Mac** z Xcode i .NET 10 (`dotnet workload install maui-ios`).

Do instalacji na iPhone'ach potrzebne jest konto **Apple Developer Program** (99 USD rocznie):

1. W [developer.apple.com](https://developer.apple.com) zarejestruj identyfikator aplikacji `pl.rackline.mobile`,
   utwórz certyfikat *Apple Distribution* i profil *App Store* dla tego identyfikatora; zainstaluj je na Macu.
2. Zbuduj podpisany pakiet:
   ```bash
   dotnet publish Mobile/Rackline.Mobile/Rackline.Mobile.csproj -f net10.0-ios -c Release \
     -p:ArchiveOnBuild=true -p:RuntimeIdentifier=ios-arm64 \
     -p:CodesignKey="Apple Distribution: <firma> (<TEAMID>)" -p:CodesignProvision="<nazwa profilu>"
   ```
3. Wyślij `.ipa` do App Store Connect (aplikacja **Transporter** albo `xcrun altool --upload-app`), a potem udostępnij testerom
   przez **TestFlight** albo opublikuj w App Store.

Podpis w GitHub Actions wymaga dodania certyfikatu (.p12), hasła i profilu jako sekretów repozytorium — do zrobienia, gdy będzie konto Apple.
