# Rackline — aplikacja Windows

Natywna aplikacja desktopowa **WPF (.NET 8)** zbudowana na podstawie projektu „Rackline v2” z Claude Design.
Działa lokalnie, bez serwera i bez zewnętrznej bazy: ten komputer sam odpytuje urządzenia przez **SNMP** i **ICMP**
oraz łączy się z nimi przez **SSH**.

## Szybki start

| Co | Gdzie |
|---|---|
| **Instalator (kreator)** | `artifacts\Rackline-Setup-<wersja>.exe` (np. 3.3.0) |
| Instalator MSI (GPO / Intune, cicha instalacja) | `artifacts\installer\Rackline-<wersja>-x64-pl-PL.msi` / `…-en-US.msi` |
| Login | konto ustawione w kroku „Konto administratora” instalatora |
| Login bez kreatora (MSI / dane przykładowe) | `a.kowalczyk@msp-serwis.pl` / `Rackline2026!` |
| Dane | `%LOCALAPPDATA%\Rackline\rackline.db` (SQLite) + `metrics\`, `configs\`, `sessions\`, `backups\` |
| Wersja | jedno źródło: `Directory.Build.props` (`RacklineVersion`) — podnoś przy każdym wydaniu |

## Praca w tle, powiadomienia i progi

- **Zasobnik:** zamknięcie okna chowa Rackline do zasobnika — monitoring, kopie i powiadomienia działają dalej.
  Menu ikony: Otwórz, Odśwież wszystkie, Wstrzymaj powiadomienia na 1 h, Zakończ. Ponowne uruchomienie programu
  pokazuje działające okno. Autostart po zalogowaniu (`Rackline.exe --tray`) — Ustawienia → Powiadomienia.
- **Powiadomienia** (Ustawienia → Powiadomienia): Windows (z ikony w zasobniku), e-mail (SMTP: STARTTLS / SSL / bez),
  Telegram (bot), Discord (webhook). Minimalna ważność, powiadomienie o rozwiązaniu, cisza nocna (awarie mogą przechodzić),
  grupowanie zdarzeń z ~20 s w jedną wiadomość, przycisk „Test” i lista ostatnich wysyłek z błędami.
- **Progi alertów** (Ustawienia → Progi alertów): CPU, RAM, zajętość dysku, temperatura, ruch WAN — globalnie,
  dla klienta i dla urządzenia (Edytuj → Ustawienia zaawansowane); puste = dziedzicz, 0 = wyłączone; histereza przy kasowaniu.
- **Tryb serwisowy** urządzenia (szczegóły urządzenia): na wybrany czas bez alertów i powiadomień.

## Historia, zdarzenia, raporty (3.6)

- **Historia** (`history.db`, SQLite): próbki z 48 h, 15-minutowe średnie przez **400 dni**, dostępność każdego odczytu (SLA).
  Stare pliki `metrics\*.json` są importowane, folder zostaje jako `metrics.imported`. Eksport CSV: szczegóły urządzenia → „Eksport metryk (CSV)”.
- **Zdarzenia** (menu Monitoring): oś czasu — alerty, Syslog, trapy SNMP, kopie, akcje (tryb serwisowy, aktualizacje, zasilanie, szablony),
  sesje SSH, zmiany w inwentarzu; filtry okres / rodzaj / urządzenie / szukaj, eksport CSV.
- **Syslog (UDP 514) i trapy SNMP v1/v2c/inform (UDP 162)**: dopasowanie po adresie źródłowym, alerty dla komunikatów krytycznych,
  linkDown/linkUp, trapów sprzętowych iDRAC/iLO; ochrona przed zalewem (30/s na źródło). Instalator dodaje regułę zapory.
  Ustawienia → Sondy → „Syslog i trapy SNMP” (porty, poziomy, gotowe polecenia dla MikroTik / Allied / iDRAC / Linux).
- **Zasilanie** (szczegóły urządzenia): Wake-on-LAN (MAC wykrywany z tablic ARP / klientów routera) oraz włącz / wyłącz / restart
  serwera przez **Redfish** (iDRAC, iLO, Supermicro, Lenovo) — tylko operacje obsługiwane przez kontroler, z potwierdzeniem.
- **Szablony MikroTik** (menu Narzędzia): biblioteka skryptów RouterOS ze zmiennymi `{{nazwa}}` (+ `{{host}} {{ip}} {{client}} {{rackline_ip}}`),
  podgląd, kopia konfiguracji przed zmianą, wykonanie na wielu routerach (REST `/execute` lub SSH) z wynikiem dla każdego.
- **Raporty PDF** (menu Narzędzia): klient + okres → dostępność (SLA), przestoje, incydenty z czasem trwania, WAN, kopie.

## Mapa, wyszukiwarka, audyt, kopia, uprawnienia (3.7)

- **Mapa sieci:** ruch na połączeniach (grubość wg obciążenia; ≥50 % pomarańczowa, ≥80 % czerwona; etykieta ↓/↑ i % łącza),
  przeciąganie węzłów myszą (pozycja zapamiętywana dla widoku klienta, „Układ automatyczny” przywraca), eksport PNG (2×) lub SVG (Visio).
- **Wyszukaj MAC / IP** (Narzędzia, albo wpisz MAC / IP w górnym polu wyszukiwania): port switcha (port z wieloma adresami
  oznaczony jako łącze w górę), router (ARP), klient Xiaomi (LAN / Wi-Fi), od kiedy i kiedy ostatnio — historia w `history.db`.
- **Audyt bezpieczeństwa** (Narzędzia): Telnet / FTP / HTTP bez HTTPS, RDP, certyfikaty (wygasłe / wygasające / samopodpisane),
  SNMP „public”, MikroTik przez REST (usługi bez ograniczeń, konto „admin”, brak reguł zapory / drop w input, MNDP na wszystkich
  interfejsach, firmware RouterBOARD, RouterOS 6), dyski z ostrzeżeniem (iDRAC / iLO), logowanie jako root, brak kopii. Tylko odczyt; eksport CSV.
- **Kopia Rackline** (Ustawienia): .zip z bazą, historią i kopiami konfiguracji do folderu / NAS, codziennie z retencją;
  hasło kopii szyfruje sekrety AES-256-GCM (przywrócenie na innym komputerze). Przywrócenie odbywa się przy ponownym
  uruchomieniu; poprzednie dane trafiają do `przed-przywroceniem-…`.
- **Uprawnienia:** tabela w Ustawienia → Użytkownicy i role jest egzekwowana (Pełny = uprawnienie). Domyślnie: konsola SSH,
  aktualizacje, zasilanie i szablony — tylko Administrator; Inżynier sieci — edycja urządzeń i operacje; Technik L1 — operacje;
  Audytor — podgląd. „Dostęp do klientów” (jeden lub kilku po przecinku) ogranicza wszystkie widoki, raporty i zdarzenia.

## iLO / iDRAC przez Redfish, gauge, tryb ciemny (3.8)

- **Redfish przy każdym odczycie** (`Services/RedfishProbe.cs`): gdy urządzenie to iLO / iDRAC i ma login kontrolera
  (poświadczenie z hasłem; wystarczy konto tylko do odczytu), do odczytu SNMP dochodzi HTTPS Redfish: pobór mocy z pojemnością
  i min / śr. / maks. kontrolera, zasilacze z napięciem wejściowym, napięcia, temperatury z progami, wentylatory (% lub RPM).
  Karty sieciowe (EthernetInterfaces → HPE BaseNetworkAdapters → Chassis NetworkAdapters, plus port samego iLO) co 15 min,
  logi IML / IEL / SEL (`$expand=.`, stronicowanie, do 300 wpisów) co 5 min. Błąd Redfish nie przerywa odczytu SNMP —
  widać go w banerze karty „Sprzęt” razem z czasem ostatniego udanego odczytu. iLO bez SNMP też działa (sam Redfish).
- Karty sieciowe także z SNMP iLO (`cpqNicIfPhysAdapterTable`, 1.3.6.1.4.1.232.18.2.3.1.1).
- **Karta „Sprzęt”**: gauge (pobór mocy / pojemność, napięcie wejściowe, temperatura wlotu, CPU, wentylatory), wykres poboru
  mocy z 24 h (kolumna `pwr` w `samples` / `agg` w `history.db`, eksport CSV `pobor_mocy_W`), grupy „Napięcia” i „Karty sieciowe”,
  źródło przy każdym wpisie logu. Panel boczny przewija się (pełny box „Zasilanie”).
- **Alerty → „Usuń wszystkie”** (w zakresie widocznych klientów; aktywne problemy wrócą przy następnym odczycie).
- **Tryb ciemny**: przycisk księżyc / słońce na pasku tytułu; `Settings.Theme` = light | dark | system.
  `Infrastructure/ThemeManager.cs` trzyma pary kolorów jasny / ciemny i podmienia pędzle w `Application.Resources`
  (dlatego w XAML pędzle motywu są `DynamicResource`); kolory budowane w kodzie biorą się z `Palette` (przebudowa przy zmianie).
  Nowy kolor w widoku = klucz w `ThemeManager.Colors` + `Theme.xaml`, nigdy `#hex` na sztywno.

## Usługi, UPS, NAS, wirtualizacja, terminy, aktualizacje (3.9)

- **Testy usług** (`Access = "check"`, `Device.Check`, `Services/ServiceProbe.cs`): HTTP(S) (kody OK np. `200-399`, tekst na
  stronie, certyfikat i data jego wygaśnięcia), port TCP, DNS (zapytanie A wprost do serwera z pola adresu) i ping. Czas
  odpowiedzi trafia do kolumny `lat` w `history.db` (eksport CSV `czas_odpowiedzi_ms`). Alert „Usługa niedostępna” po dwóch
  nieudanych próbach, „Wolna odpowiedź usługi” powyżej progu `SlowMs`.
- **UPS** (`Services/DeviceProbe.Storage.cs`): APC PowerNet (318) albo standardowy UPS-MIB (1.3.6.1.2.1.33) — bateria,
  czas podtrzymania, obciążenie, napięcia, wymiana baterii; alerty: praca z baterii, niski poziom, bateria do wymiany, przeciążenie.
- **NAS / dyski**: Synology (6574: dyski, RAID, DSM), QNAP (NAS-MIB 24681), `hrStorage` jako wolumeny na serwerach i NAS-ach.
  Redfish (`RedfishProbe.Storage.cs`): dyski i woluminy DMTF Storage albo HPE SmartStorage (co 15 min), `FirmwareInventory` (co 6 h).
- **Wirtualizacja** (`Access = "hv"`, `Services/HypervisorProbe.cs`): Proxmox VE (REST :8006, bilet albo token
  `użytkownik@realm!token` + sekret w polu hasła), VMware ESXi / vCenter (SOAP `/sdk`, PropertyCollector), Hyper-V (WMI
  `root\virtualization\v2`, pakiet System.Management). Wynik to grupy `node` / `vm` / `vol` / `fw` w karcie „Wirtualizacja”.
  Certyfikat przypinany przy pierwszym połączeniu (`CertThumbprint`), jak przy Redfish.
- **Inwentarz i terminy** (`ViewModels/InventoryViewModel.cs`, `Services/Scheduler.cs`): gwarancje urządzeń, licencje,
  domeny (RDAP przez rdap.org dwa razy dziennie) i certyfikaty z testów usług; alerty „Termin · …” — ostrzeżenie 30 dni,
  krytyczny 7 dni przed (przycisk „Przypomnienia” w Inwentarzu). Zakładka „Firmware” porównuje wersje komponentów między urządzeniami.
- **Raporty e-mail** (`ReportSchedule`): PDF za poprzedni miesiąc / tydzień, wysyłany o 7:00 przez SMTP z Ustawienia →
  Powiadomienia (wymagany adres „Od”); nieudana wysyłka = alert „Raport e-mail nieudany” i ponowna próba po godzinie.
- **Aktualizacja w aplikacji** (`Services/Updater.cs`): GitHub Releases `gekomod/Rackline` (`releases/latest`) przy starcie
  (po 20 s) i co 6 h; plik weryfikowany rozmiarem i SHA-256 (`digest` zasobu). Instalacja przez `Rackline-Setup.exe /update`
  (cicha, bez kreatora, zachowuje skróty i autostart) albo `msiexec /passive`.
- Status urządzenia: osiągalne ze stanem sprzętu „ostrzeżenie” / „krytyczny” ma status „Ostrzeżenie” (wcześniej „Online”).
  Alert sprzętowy ma teraz tytuł zaczynający się od klucza („Stan sprzętu: …”), więc się nie dubluje i rozwiązuje.

## Baza danych (SQLite)

- `rackline.db` — SQLite z dziennikiem WAL; każdy zapis to jedna transakcja (awaria prądu nie zostawi połowy zapisu).
  Tabela na kolekcję (urządzenia, klienci, użytkownicy, sejf, alerty…), w każdym wierszu klucz + rekord JSON.
  Hasła użytkowników: PBKDF2; hasła urządzeń / community: DPAPI (tylko to konto Windows je odczyta).
- Codzienna kopia `backups
ackline-RRRRMMDD.db` (14 dni). Uszkodzona baza jest odkładana jako
  `rackline.db.uszkodzona-…`, a aplikacja wstaje z najnowszej kopii.
- Przy pierwszym uruchomieniu wersji 3.3+ stary `rackline-db.json` jest importowany i zostaje jako
  `rackline-db.json.przed-sqlite.bak` (nie jest usuwany).

### Instalator Rackline-Setup.exe

Kreator wg projektu „Instalator aplikacji · 6 kroków” (natywny WPF, .NET Framework 4.8 wbudowany w Windows — ok. 1 MB + aplikacja):

1. **Witamy** — rzeczywiste sprawdzenie wymagań: Windows 10/11 64-bit, uprawnienia administratora, wolne miejsce, wykrycie poprzedniej wersji (aktualizacja).
2. **Licencja** — akceptacja warunków.
3. **Lokalizacja i składniki** — folder (domyślnie `C:\Program Files\Rackline`), skróty w menu Start / na pulpicie, uruchamianie przy logowaniu.
4. **Konto administratora** — imię, e-mail i hasło pierwszego konta oraz wybór, czy dodać dane przykładowe.
   Zapisywany jest tylko skrót hasła (PBKDF2) w `%ProgramData%\Rackline\provision.json`; aplikacja używa go przy tworzeniu nowej bazy.
   Jeśli dane już istnieją (aktualizacja), krok tylko o tym informuje — konto i dane zostają.
5. **Instalacja** — postęp na żywo (zamknięcie działającej aplikacji, pliki, „Aplikacje i funkcje”, skróty, autostart, konto).
6. **Zakończenie** — „Uruchom Rackline teraz” (uruchamia bez uprawnień administratora), „Pokaż informacje o wersji”.

Dezinstalator (`Uninstall.exe`, ten sam wygląd) jest w „Aplikacje i funkcje”; pyta, czy usunąć też dane użytkownika.
Cicho: `Uninstall.exe /uninstall /quiet` (dane zostają). Nie instaluj jednocześnie wersji MSI i Setup.exe.

**Języki instalatora (3.12): polski i angielski.** Kreator wybiera język Windows (polski → PL, każdy inny → EN);
przełącznik **PL | EN** jest na pasku tytułu do chwili rozpoczęcia instalacji, a `Rackline-Setup.exe /lang=en` wymusza język.
Wybór trafia do rejestru (`HKLM\…\Uninstall\Rackline`, wartość `Language`) i do `provision.json` (`"Language"`) —
dezinstalator i cicha aktualizacja (`/update`) używają tego samego języka, aplikacja odczyta go, gdy dostanie tłumaczenia.
Teksty: `installer/setup/Strings.cs` (każdy klucz PL + EN, te same `{0}` — pilnuje test `SetupStringsTests`);
licencja / informacje o wersji: `installer/License.txt` i `License.en.txt` → `python tools/make_license_rtf.py` tworzy
`License.rtf` / `License.en.rtf` dla MSI. MSI buduje się w dwóch kulturach (`installer/pl-PL.wxl`, `en-US.wxl`; okna WixUI są
tłumaczone przez WiX) — dwa pliki o tym samym UpgradeCode, wdrażaj jeden z nich.

1. **Urządzenia → Dodaj urządzenie** — adres IP, **login i hasło** (zapisywane przy urządzeniu, szyfrowane DPAPI),
   opcjonalnie SNMP community, oraz **typ**: MikroTik — REST API, MikroTik — SNMP, Router — SNMP, Switch + SNMP,
   Switch (ping), Access point, Serwer Linux / Windows, Inne — tylko ping.
   SNMP podajesz w formularzu: **v2c** (community) albo **v3** (użytkownik, SHA/SHA256/MD5, AES/DES, hasła auth/priv);
   błędy v3 są opisane wprost (nieznany użytkownik, złe hasło auth, błąd odszyfrowania).
   Typ **„Serwer — SSH (bez SNMP)”**: CPU, pamięć, dyski, interfejsy z ruchem, uptime i temperatura odczytywane przez SSH
   (Linux/BSD: /proc i df; Windows z OpenSSH: PowerShell/CIM). Wystarczy zwykły użytkownik, polecenia tylko odczytują.
2. **„Wykryj, co dostępne”** sprawdza równolegle ping, REST API RouterOS (443 → 80), SSH (baner), Winbox (8291) i SNMP,
   pokazuje wynik ✓/✗ i sam ustawia typ, nazwę (identity) i model. Przy typie „Wykryj automatycznie” dzieje się to przy zapisie.
3. Wspólne poświadczenie z **Ustawienia → Sejf poświadczeń** jest opcjonalne (Ustawienia zaawansowane formularza).
4. MikroTik (RouterOS 7): `/ip service enable www-ssl` (z certyfikatem) lub `www`; użytkownik z uprawnieniem `rest-api`/`api`.
   Certyfikat HTTPS routera jest zapamiętywany przy pierwszym połączeniu (zmiana = alert; reset w edycji urządzenia).
   Inne urządzenia: włącz SNMP (np. Cisco `snmp-server community <nazwa> RO`).

## Co pobiera z urządzeń

**MikroTik — zakładka Aktualizacje** (REST lub SSH): wersja zainstalowana / najnowsza, kanał (stable, long-term,
testing, development), aktualizacja RouterOS z restartem, firmware RouterBOARD, restart, lista pakietów — każda operacja
zmieniająca router wymaga potwierdzenia.

**Routery Xiaomi / Redmi (MiWiFi, np. BE6500)** — bez SNMP; API panelu WWW (logowanie hasłem administratora jak w przeglądarce,
SHA-256/SHA-1 + nonce): CPU, pamięć, uptime, WAN (prędkość, liczniki, IP, typ połączenia), lista klientów (topologia),
model i firmware, zakładka **Klienci** (nazwa, IP, MAC, LAN / Wi-Fi 2,4 / 5 GHz, czas online, ruch). Router jest rozpoznawany przy skanowaniu jako brama. Błędne hasło jest próbowane tylko raz na 15 min
(Xiaomi blokuje konto po kilku błędach).

**MikroTik REST API** (`/rest`, Basic auth): zasoby, identity, temperatura, interfejsy z licznikami i prędkością,
PVID z bridge, sąsiedzi (MNDP/LLDP/CDP), ARP i tablica MAC bridge — te same wykresy, panel portów i topologia co przy SNMP.

**Serwery Dell iDRAC / HPE iLO (SNMP)** — zakładka **Sprzęt**: model, service tag / numer seryjny, ogólny stan,
temperatury, wentylatory, zasilacze i pobór mocy (co odczyt), procesory, moduły pamięci i dyski (co 15 min),
dziennik sprzętu SEL / IML (co 5 min). Alert „Stan sprzętu” z listą podzespołów wymagających uwagi.
Obciążenia CPU i zajętości RAM systemu operacyjnego kontroler nie zna — do tego SNMP w samym systemie.

**SNMP (co 15–300 s, konfigurowalne w *Ustawienia → Sondy*)**
- system: nazwa, opis/wersja, uptime
- interfejsy (IF-MIB, liczniki 64-bit): stan admin/link, prędkość, opis, ruch we/wy, błędy, VLAN (PVID, Q-BRIDGE-MIB)
- CPU, pamięć, temperatura, PoE — standardowe MIB-y + rozszerzenia MikroTik, Cisco, Juniper
- **WAN** z routera: interfejs wykrywany automatycznie (ether1, pppoe, wan, Gi0/0/0…) lub ustawiony ręcznie w edycji urządzenia

Historia: 48 h dokładnie + 31 dni uśrednione (15 min) w `metrics\`. Na tej podstawie: wykres WAN 24 h / 7 dni / 30 dni,
sparkline'y CPU/RAM/temperatury/PoE, panel portów, tabela interfejsów.

**Alerty generowane automatycznie:** urządzenie nie odpowiada / ponownie odpowiada, brak odczytu REST API / SNMP, CPU ≥ 90 %,
interfejs WAN bez linku, nieudana kopia, wykryta zmiana konfiguracji.

**SSH**
- **Konsola** — prawdziwy terminal: klawisze idą bezpośrednio do urządzenia (Tab, `?`, strzałki/historia, Ctrl+C,
  stronicowanie `--More--`), kopiowanie zaznaczenia, wklejanie (Ctrl+V), wiele kart, podgląd drugiej sesji,
  wysyłanie do wielu sesji naraz, nagrywanie sesji do `sessions\`.
  Klucz hosta zapisywany przy pierwszym połączeniu; zmiana klucza = ostrzeżenie.
- **Dziennik kopii** (Kopie → Dziennik): każda próba z godziną, wynikiem, poleceniem, plikiem i pełną treścią błędu;
  „Konfiguracja” pokazuje treść ostatniej kopii, opis nad listą mówi, co jest kopiowane dla danego urządzenia.
- **Kopie konfiguracji** — `show running-config` / `/export terse` / `show configuration | display set` (wg producenta,
  można nadpisać), ręcznie lub wg harmonogramu; nowa wersja tylko przy zmianie, podgląd różnic, retencja.

## Licencje Customer / Pro / Master (3.10)

| Plan | Urządzenia | Użytkownicy | Kopie konfiguracji (maks.) | Raporty, szablony MikroTik |
|---|---|---|---|---|
| **Customer** (bez klucza) | 50 | 1 | 7 dni | — |
| **Pro** (wersja próbna 30 dni) | wg klucza, domyślnie bez limitu | 25 | 365 dni | ✓ |
| **Master** | bez limitu | bez limitu | 10 lat | ✓ |

- **Ustawienia → Licencja**: plan, wykorzystanie limitów, wklejenie klucza / plik `.lic`, jednorazowa 30-dniowa wersja próbna Pro
  (zapamiętana też w `HKCU\Software\Rackline`), identyfikator instalacji do kluczy przypisanych do komputera, porównanie planów.
- **Klucz**: `RL1-<base64url(JSON)>.<podpis ECDSA P-256>` — sprawdzany offline (`Services/LicenseFormat.cs`, `Services/Licensing.cs`).
  W aplikacji jest tylko klucz publiczny. Klucz może mieć własne limity urządzeń / użytkowników, datę ważności i identyfikator instalacji.
- **Limity są miękkie**: blokują dodawanie urządzeń (formularz, skan, „Dodaj rozpoznane”, import CSV) i kont oraz dłuższe przechowywanie kopii;
  nic nie jest usuwane, monitoring działa dalej. Raporty i Szablony MikroTik w planie Customer przenoszą do zakładki Licencja.
- Po wygaśnięciu klucz działa jeszcze **14 dni** (czerwony status + baner u góry), potem Rackline wraca do Customer.
- **Wydawanie kluczy**: generator `tools/LicenseGen` jest tylko lokalnie (poza repo, w `.gitignore`). Klucz prywatny leży w
  `%APPDATA%\Rackline-LicenseGen\signing-key.pem` — **zrób jego kopię**, nigdy nie dodawaj do repo (`*.pem`, `*.lic` są w `.gitignore`).
  Utrata klucza = nowa para kluczy, nowy klucz publiczny w `Licensing.cs` i ponowne wydanie wszystkich licencji.

## Konfiguracja portów (3.11)

Zakładka **Interfejsy** urządzenia → ikona ustawień w wierszu portu (tylko konta z uprawnieniem
„Aktualizacje, zasilanie, porty i szablony”). Formularz: stan portu, opis, VLAN bez tagu (PVID), VLAN-y z tagiem,
dla Cisco tryb access/trunk i native VLAN, PoE i prędkość — tylko to, co dane urządzenie obsługuje.
Przed zastosowaniem okno **Podsumowanie zmian** pokazuje każdą zmianę linia po linii.

| Urządzenie | Odczyt | Zapis | Trwały zapis |
|---|---|---|---|
| **MikroTik** RouterOS 7 | REST (lub SSH `print terse`) | REST `set/add` na `/interface/bridge/port` i `/interface/bridge/vlan` (lub SSH) | konfiguracja RouterOS jest zapisywana od razu |
| **Allied Telesis** (AlliedWare Plus, np. AT-GS948MX) | SNMP (Q-BRIDGE-MIB, IF-MIB) | SNMP SET + odczyt kontrolny | SSH: `write` (rezerwowo `copy running-config startup-config`) |
| **Cisco** Catalyst (IOS/IOS-XE) i Small Business | SSH (`show interfaces … switchport`, `show vlan brief`, `show power inline`) | SSH, tryb konfiguracji; błąd przerywa i wysyła `end` | `write memory` / `copy running-config startup-config` |

- **Dane logowania**: zapis SNMP v2c wymaga pola **Community z zapisem** (osobno od community do odczytu); Cisco z hasłem
  trybu uprzywilejowanego — pole **Hasło enable (Cisco)**. Oba w formularzu urządzenia i w sejfie poświadczeń.
- **Port zarządzania** (WAN albo port, na którym switch widzi MAC tego komputera): wyłączenie go lub zmiana VLAN-ów wymaga
  zaznaczenia „Rozumiem, że mogę stracić połączenie z urządzeniem”.
- VLAN-y spoza listy urządzenia są odrzucane. MikroTik: wspólny wpis `/interface/bridge/vlan` dla kilku portów jest rozdzielany,
  zmieniane są tylko VLAN-y danego portu (informacja w podsumowaniu).
- Każda zmiana trafia do dziennika zdarzeń (`action`) z nazwą użytkownika Rackline; po zastosowaniu urządzenie jest odpytywane ponownie.
- Kod: `Services/Ports/` (`PortDrivers.For` wybiera sterownik), formularz `ViewModels/PortEditor.cs`, testy `tests/Rackline.Tests`.
  Dawna nazwa uprawnienia „Aktualizacje, zasilanie i szablony MikroTik” jest automatycznie zmieniana na nową.

## Aktualizacje Linux (3.12)

Zakładka **Aktualizacje** serwera z Linuksem (dostęp SSH, opis systemu z Ubuntu/Debian/RHEL/Rocky/Alma/CentOS/Fedora itp.;
bez Synology, QNAP, UniFi, ESXi i RouterOS) — tylko konta z uprawnieniem „Aktualizacje, zasilanie, porty i szablony”.

- **Sprawdzenie**: jedno polecenie rozpoznaje uid, menedżer pakietów (`apt-get`, `dnf`, `yum`) i system (`/etc/os-release`).
  apt: `apt-get update -qq` (przez sudo; błąd sieci = ostrzeżenie), `apt list --upgradable`, `/var/run/reboot-required`.
  dnf/yum: `check-update` (kod 100 = są aktualizacje), `rpm -qa`, `updateinfo list security`, `needs-restarting -r`.
- **Aktualizacja** wszystkich albo zaznaczonych pakietów (przycisk „Zaznacz poprawki bezpieczeństwa”).
  apt: `apt-get -y upgrade --with-new-pkgs` z `--force-confdef --force-confold` (zostają obecne pliki konfiguracyjne, nic nie jest usuwane),
  zaznaczone: `install --only-upgrade`; dnf: `dnf -y upgrade`; yum: `yum -y update`. apt czeka do 5 min na blokadę dpkg
  (`DPkg::Lock::Timeout=300`, np. gdy działa unattended-upgrades).
- Aktualizacja działa **w tle na serwerze** (`trap '' HUP`, wynik w `/var/log/rackline-upgrade.log` i `.rc`); Rackline sprawdza ją
  co 5 s do 30 min. Zerwane połączenie ani zamknięcie programu nie przerywa dpkg / rpm — w oknie pojawia się „wynik nieznany”
  i wpis w dzienniku zdarzeń. W oknie ostatnie 40 linii dziennika.
- Wszystkie polecenia działają z `LC_ALL=C` (parsery czytają angielski tekst niezależnie od języka serwera); polecenie przez sudo
  dostaje `</dev/null`, więc hasło nie trafi do apt / dpkg, gdy sudo go nie pyta (NOPASSWD). Hasło ze znakiem nowej linii jest odrzucane.
- **sudo**: konto inne niż root używa `sudo -S` z hasłem urządzenia podanym na stdin (hasło nie trafia do wiersza poleceń).
  Złe hasło lub brak uprawnień sudo daje czytelny komunikat.
- Urządzenia monitorowane przez API (Proxmox `hv`, test HTTP, Xiaomi) nie mają tej zakładki — ich dane logowania nie służą do SSH.
- **Restart**: gdy system go wymaga, przycisk „Uruchom ponownie” planuje `shutdown -r +1`.
- Każda aktualizacja i restart trafiają do dziennika zdarzeń (`action`) z nazwą użytkownika Rackline.
- Kod: `Services/LinuxUpdates.cs` (parsery i przebieg na interfejsie `IShellRunner`), widok w `ViewModels/DevicePages.cs`,
  testy `tests/Rackline.Tests/LinuxUpdatesTests.cs`. zypper (SUSE) nie jest obsługiwany.

## MikroTik: zapora, DHCP, WireGuard (3.13)

Zakładki **Zapora**, **DHCP** i **WireGuard** routera MikroTik monitorowanego przez REST API albo SSH — tylko konta z uprawnieniem
„Aktualizacje, zasilanie, porty i szablony”. Odczyt i zmiany idą tą samą drogą co monitoring: REST (`POST /rest/<menu>/<polecenie>`)
albo polecenia CLI przez SSH (`print terse show-ids`, `set`, `add`, `remove`, `make-static`).

- **Zapora** — tabele filtra i NAT z licznikami (bajty, pakiety), dopasowaniem (protokół, stan połączenia, adresy i listy, porty,
  interfejsy i listy interfejsów) i komentarzem. Włącz / wyłącz / usuń (reguły dynamiczne tylko do odczytu).
  **Nowa reguła filtra**: łańcuch input / forward / output, akcja accept / drop / reject, protokół, adresy, port, interfejs, na początku
  (`place-before` pierwszej reguły) albo na końcu listy. **Przekierowanie portu**: `dst-nat` z interfejsu WAN na adres w LAN.
  Zmiany w łańcuchu input, które mogą odciąć dostęp (wyłączenie / usunięcie `accept`, włączenie lub dodanie `drop` / `reject`),
  wymagają potwierdzenia z ostrzeżeniem.
- **DHCP** — dzierżawy (najpierw stałe), serwery; „Ustaw jako stałą” (`make-static`), stała dzierżawa z formularza (MAC w dowolnym zapisie,
  odrzuca adres lub MAC, który ma już stałą dzierżawę), włącz / wyłącz / usuń.
- **WireGuard** — interfejsy (port, adres, klucz publiczny do skopiowania) i klienci (adres w tunelu, skąd, ostatnie połączenie, ruch).
  **Nowy klient**: klucze X25519 i klucz wspólny powstają w Rackline (BouncyCastle), proponowany jest pierwszy wolny adres w podsieci
  interfejsu; po dodaniu okno z gotową konfiguracją (Kopiuj / Zapisz .conf). Klucz prywatny klienta nie jest nigdzie zapisywany.
- Wartości są sprawdzane przed wysłaniem (adresy, zakresy portów, nazwy interfejsów, komentarze bez znaków sterujących).
  Każda zmiana trafia do dziennika zdarzeń (`action`) z nazwą użytkownika Rackline; po zmianie lista jest odczytywana ponownie.
- Kod: `Services/MikroTik/` (`RouterOsClient`, `Firewall`, `Dhcp`, `WireGuard`, `RosValidate`), widok `ViewModels/MikroTikNetwork.cs`
  i `Views/MikroTikNetworkView.xaml`, testy `tests/Rackline.Tests/MikroTikNetworkTests.cs`.

## MikroTik: routing, kolejki, narzędzia (3.15)

Zakładki **Routing**, **Kolejki** i **Narzędzia** — te same warunki i ta sama droga co zakładki z 3.13 (REST albo SSH, uprawnienie
„Aktualizacje, zasilanie, porty i szablony”, potwierdzenie przed każdą zmianą, zdarzenie `action` z nazwą użytkownika).

- **Routing** — trasy z `/ip/route` (sieć, brama, interfejs, dystans, tablica, rodzaj: połączona / statyczna / OSPF / BGP / DHCP / VPN),
  stan aktywna / nieaktywna / wyłączona. Przy dużej tablicy (pełne BGP, ponad 5000 prefiksów) przez REST czytane są tylko trasy
  niedynamiczne; wyświetlanych jest najwyżej 500 wierszy. Sąsiedzi OSPF (`/routing/ospf/neighbor`) i sesje BGP (`/routing/bgp/session`)
  — tylko podgląd, sekcje znikają, gdy menu nie istnieje. **Nowa trasa**: sieć (adres bez maski = /32, odrzuca ustawione bity hosta),
  brama (IPv4 lub interfejs), dystans 1–255, tablica, komentarz; duplikat jest odrzucany, druga trasa domyślna wymaga potwierdzenia.
  Wyłączenie / usunięcie aktywnej trasy domyślnej albo trasy, przez którą router odpowiada komputerowi z Rackline, wymaga potwierdzenia
  z ostrzeżeniem (adres lokalny wyznaczany przez połączenie UDP w stronę routera).
- **Kolejki** — kolejki proste (`/queue/simple`): cel, limit wysyłania / pobierania, bieżący ruch i liczniki bajtów. Zmiana limitów,
  włącz / wyłącz / usuń, nowa kolejka (nazwa unikalna, cel: adres = /32, sieć, interfejs lub lista po przecinku; limity `512k`, `10M`, `1G`,
  `0` = bez limitu). Kolejki dynamiczne (PPPoE, hotspot) tylko do odczytu; kolejki drzewa (`/queue/tree`) są tylko liczone.
- **Narzędzia** — ping (1–20 pakietów, podsumowanie strat i RTT), traceroute (3 rundy, ostatnia z wynikami) i Torch (1–30 s, przepływy
  uśrednione i posortowane, najwyżej 25). Przez REST wynik to tabela; przez SSH ping i traceroute pokazują tekst z CLI, a Torch
  wymaga REST (CLI odświeża ekran na żywo). Narzędzia niczego nie zmieniają w konfiguracji.
- Kod: `Services/MikroTik/` (`Routing`, `Queues`, `Diagnostics`, `RouterOsClient.ToolAsync`), widok `ViewModels/MikroTikTools.cs`
  i `Views/MikroTikToolsView.xaml`, testy `tests/Rackline.Tests/MikroTikPart2Tests.cs`.

## MikroTik: skrypty, CAPsMAN, kontenery (3.16)

Zakładki **Skrypty**, **CAPsMAN** i **Kontenery** — te same warunki co 3.13 / 3.15 (REST albo SSH, uprawnienie
„Aktualizacje, zasilanie, porty i szablony”, potwierdzenie przed zmianą, zdarzenie `action` z nazwą użytkownika).

- **Skrypty** (`/system/script`) — nazwa, właściciel, liczba i czas uruchomień, błąd składni (`invalid` / flaga `I`), zadania
  harmonogramu, które skrypt uruchamiają, początek kodu. Uruchom (potwierdzenie z kodem; w tle przez `/execute`, więc długi skrypt
  nie trafia na limit czasu polecenia), Edytuj (tylko REST — przez SSH `print terse`
  nie oddaje wiernie wielu linii, więc jest tylko podgląd „Kod” z Kopiuj / Zapisz .rsc), nowy skrypt, usuń (ostrzeżenie, gdy skrypt
  jest w harmonogramie). Nazwy nowych skryptów i zadań: litery, cyfry, `_ . -`. Przez SSH kod do 4000 znaków; znaki nowej linii,
  CR i tabulacje `MikroTikPortPlan.ToCli` zamienia na `\n`, `\r`, `\t`.
- **Harmonogram** (`/system/scheduler`) — co uruchamia, start (`startup` = przy starcie routera), interwał w słowach („co 1 dzień”,
  „jednorazowo”), następne uruchomienie. Włącz / wyłącz, zmiana godziny i interwału, nowe zadanie dla wybranego skryptu
  (skrypt o nazwie ze spacją: `on-event=/system script run "nazwa"`), usuń.
- **CAPsMAN** — wariant wykrywany po menu: `interface/wifi/capsman` (7.13+), `interface/wifiwave2/capsman`, `caps-man` (wireless);
  wybierany ten z punktami dostępowymi. Punkty (tożsamość, adres, model, wersja, stan) z „Prowizjonuj”, interfejsy radiowe
  (SSID, kanał, liczba klientów) z włącz / wyłącz (ostrzeżenie, gdy są klienci), klienci (MAC, SSID, sygnał z oceną, prędkości)
  z „Rozłącz” (`registration-table/remove`). Brak menu — komunikat o pakiecie wifi / wireless; wyłączony manager — notatka.
- **Kontenery** (`/container`, RouterOS 7.4+) — obraz, interfejs veth, katalog, stan (działa / zatrzymany / rozpakowywanie / błąd),
  autostart, rejestr z `/container/config`. Uruchom (też po błędzie) / zatrzymaj, autostart, usuń (nie gdy działa), nowy kontener
  (obraz, veth z `/interface/veth`, katalog bez `..` i niezajęty, autostart, `logging=yes`); obraz z Docker Hub bez ustawionego
  rejestru — dodatkowe potwierdzenie z poleceniem `registry-url`. `device-mode` nie jest zmieniany (wymaga potwierdzenia na routerze).
- `print terse` (SSH): klucze wewnątrz wartości w cudzysłowie (`[find name=ether1]` w skrypcie) nie są brane za pola, pierwsze wystąpienie
  klucza wygrywa. Menu z jednym wpisem (`container/config`, manager CAPsMAN) — `IRouterOs.GetAsync`: obiekt REST albo `print` w postaci
  `klucz: wartość` przez SSH.
- `FormField.IsMultiline` — wielowierszowe pole kodu w FormDialog. Styl `Input` respektuje teraz `VerticalContentAlignment`.
- Kod: `Services/MikroTik/` (`Scripts`, `Capsman`, `Containers`), widok `ViewModels/MikroTikSystem.cs` i `Views/MikroTikSystemView.xaml`,
  testy `tests/Rackline.Tests/MikroTikPart3Tests.cs`.

## Język interfejsu (3.17)

Interfejs po polsku i po angielsku. Ustawienia → Ogólne → „Język · Language”: Automatycznie (polski dla polskiego Windows,
inaczej angielski), Polski albo English; zmiana działa po ponownym uruchomieniu.

- Źródłem jest polski tekst w kodzie — on jest kluczem. Tłumaczenia: `src/Rackline/Assets/i18n/<język>/*.json`
  (`"tekst polski": "tłumaczenie"`), osadzone w exe i scalane; brak klucza = tekst polski.
- C#: `L.T("Zapisz")` albo `L.T($"Usunięto trasę {dst}")` — klucz `"Usunięto trasę {0}"` (dziury jako `{0}`, `{1}`…,
  tłumaczenie ma te same znaczniki). `Fmt.Pl(n, jeden, kilka, wiele)` po angielsku zwraca tłumaczenie `jeden` albo `wiele`.
- XAML: dosłowne teksty nie wymagają zmian — `XamlTranslator` tłumaczy przy załadowaniu `TextBlock.Text` / `Run`, `Tag`
  (podpowiedź pola) i `ToolTip` TextBox oraz `Window.Title`; tekstowa zawartość przycisków, zakładek i list idzie przez
  domyślny szablon `string` z `TrConverter`. Identyfikatory porównywane w kodzie (nazwy zakładek, opcje wyboru) zostają po
  polsku w view modelach — tłumaczone tylko na ekranie (`{Binding X, Converter={StaticResource Tr}}`).
- Nie tłumaczymy: poleceń wysyłanych do urządzeń, wartości zapisywanych w bazie, stałych i etykiet `case`.
  Dane przykładowe powstają w języku Windows.
- Baza sprzed 3.17 (brak klucza `Language` w ustawieniach) zostaje po polsku; tylko nowa instalacja idzie za Windows.
- Alert zapisuje polski klucz (`Alert.Key`) — dopasowanie Raise / Resolve nie zależy od języka komunikatu; starsze alerty
  bez klucza: prefiks komunikatu po polsku lub w dowolnym tłumaczeniu (`L.Forms`). Wartości porównywane w kodzie
  (`LastBackup` „dziś 02:00”, nazwy komponentów) zapisujemy po polsku, tłumaczymy na ekranie (`TrConverter.Translate`).
- Test `Every_interface_text_has_an_english_translation` pilnuje, że każdy tekst z `L.T` / `Fmt.Pl` i każdy dosłowny tekst
  XAML ma tłumaczenie; `I18N_REPORT=<plik>` zapisuje braki i polskie literały spoza `L.T` per plik.

## Rackline Server (3.18)

Wspólna baza dla zespołu: `src/Rackline.Server` (ASP.NET Core, .NET 8, jeden plik wykonywalny) trzyma bazę aplikacji
w SQLCipher i uruchamia ten sam silnik co aplikacja (`ServiceHub`: odpytywanie, kopie konfiguracji, powiadomienia,
odbiorniki Syslog / trapów). Aplikacja w trybie serwera (`RemoteBackend` w Rackline.Core) nie odpytuje urządzeń —
pobiera bazę, wysyła zmienione wiersze i słucha powiadomień SignalR.

**Instalacja**

| System | Plik | Uwagi |
| --- | --- | --- |
| Windows | `Rackline-Server-Setup-<wersja>.exe` | kreator jak instalator aplikacji; usługa `RacklineServer` (konto wirtualne `NT SERVICE\RacklineServer`), zapora 8743/tcp, 514, 162, 2055 i 6343/udp |
| Windows (GPO / Intune) | `RacklineServer-<wersja>-x64-<kultura>.msi` | to samo bez kreatora; konto: `rackline-server init-admin` w konsoli administratora |
| Windows (skrypt) | `Rackline-Server-Setup.exe /quiet /log=plik [/nofirewall] [/admin-email=… /admin-name=… /admin-password-file=…]` | plik hasła jest usuwany po odczytaniu; klucz odzyskiwania trafia do `/log` |
| Debian / Ubuntu | `rackline-server_<wersja>_amd64.deb` (`arm64`) | `apt install ./rackline-server_….deb`; usługa systemd `rackline-server` |
| Inne z systemd | `rackline-server-<wersja>-linux-x64.tar.gz` | `sudo ./install.sh` (`--no-start` bez uruchamiania) |
| Docker | `packaging/docker/Dockerfile` | `docker build -t rackline-server -f packaging/docker/Dockerfile artifacts/server/linux-x64`, potem `docker run -d -p 8743:8743 -v rackline-data:/var/lib/rackline -v rackline-keys:/etc/rackline rackline-server` |

Polecenia (`rackline-server …`; na Linuksie uruchamiane jako konto `rackline`): `version`, `id` (identyfikator
instalacji i odcisk certyfikatu), `health` (0, gdy serwer odpowiada lokalnie), `init-admin <e-mail> [imię]` (hasło ze
standardowego wejścia; zakłada konto albo ustawia nowe hasło — tylko przy zatrzymanej usłudze, działający serwer trzyma
blokadę `rackline.lock` i polecenie kończy się kodem 4; w Dockerze: `docker stop`, potem `docker run --rm -i` z tymi samymi
wolumenami i poleceniem `init-admin`), `recover <klucz odzyskiwania>`.
Port: `Rackline:Port` / zmienna `Rackline__Port` (domyślnie 8743). Ścieżki: `RACKLINE_DATA` / `RACKLINE_KEYS`.

**Dane i klucze**

- Windows: `%ProgramData%\Rackline\Server` (dane) i jego podfolder `keys`; serwer sam odcina dziedziczenie uprawnień
  (`ServerPaths.Secure`: SYSTEM, Administratorzy, konto usługi; konto uruchamiające tylko, gdy nie jest podniesionym
  administratorem). Linux: `/var/lib/rackline` (0750) i `/etc/rackline` (0700) dla konta `rackline`.
- Klucz danych (DEK) jest losowy; zapisany dwa razy: owinięty kluczem maszyny (HKDF z sekretu maszyny — DPAPI na Windows,
  plik 0600 na Linuksie — i identyfikatora instalacji, bez numeru licencji) oraz kluczem odzyskiwania (pokazany raz).
- Dane bez kluczy się nie otwierają: start kończy się jedną linią i kodem 3 (`RestartPreventExitStatus=3` w systemd),
  dane zostają nietknięte. Przeniesienie na inny komputer: skopiuj folder danych, `rackline-server recover <klucz>`.
- Kopia zapasowa: folder danych i folder kluczy przechowuj **osobno**.
- Certyfikat HTTPS: generowany przy pierwszym starcie (RSA 3072, 5 lat), PFX chroniony hasłem z klucza danych. Aplikacja
  pokazuje SHA-256 przy pierwszym połączeniu (TOFU) i przypina go w `client.json`; inny certyfikat = ponowne pytanie.
  Na Windows klucz certyfikatu ładowany jest do magazynu konta (Schannel nie przyjmuje kluczy tylko w pamięci).

**API** (HTTPS, nagłówek `Authorization: Bearer <token>` poza logowaniem i `/api/health`)

| Metoda i ścieżka | Do czego |
| --- | --- |
| `GET /api/health` | wersja, identyfikator instalacji, odcisk certyfikatu |
| `POST /api/login`, `POST /api/logout`, `GET /api/me`, `POST /api/me/password` | sesja (token 32 B, wygasa po bezczynności) |
| `GET /api/db`, `GET /api/records?since=`, `PUT /api/records` | baza i synchronizacja wierszy (wersja bazowa; przy konflikcie wygrywa serwer; 410 = pełne pobranie) |
| `GET /api/live` | stan na żywo (statusy, ostatnie odpytanie) |
| `GET /api/history/{range,query,availability,events,sightings}` | historia metryk i zdarzeń |
| `GET /api/configs/{host}[/{name}]`, `POST /api/devices/{host}/backup` | kopie konfiguracji |
| `POST /api/secrets/unprotect`, `PUT /api/devices/{host}/hostkey` | sekrety urządzeń (uprawnienia jak w aplikacji), klucz SSH hosta |
| `POST /api/poll` | odpytaj teraz |
| `GET/POST/DELETE /api/license`, `POST /api/license/trial` | licencja serwera (identyfikator maszyny serwera) |
| `GET /api/security`, `POST /api/security/ack` | klucz odzyskiwania do potwierdzenia przez administratora |
| `POST /api/migrate` | przeniesienie bazy aplikacji na pusty serwer (kod konfiguracji z `keys/setup.code`) |
| `/hub` (SignalR) | powiadomienia `changed`, `live`, `toast` |

**Budowanie i testy**

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -ServerOnly   # artifacts\server: setup, MSI, .deb, tar.gz
dotnet test tests\Rackline.Server.Tests                            # API, synchronizacja, klucze, TLS, CLI
```

Instalator serwera to ten sam projekt co instalator aplikacji (`installer/setup`, `-p:Server=true`): `ServerEngine.cs`
zamiast `Engine.cs`, teksty z `Strings.Server` nakładane na wspólne. Paczki Linux składa `packaging/linux/make-deb.py`
(czysty Python, bez dpkg). Pliki w `packaging/` mają zawsze końce linii LF (`.gitattributes`).

## Chmura Rackline (3.19)

Ten sam `rackline-server` może obsługiwać wiele firm naraz (serwer główny / chmura). Bez `Rackline:Cloud:Enabled=true`
działa dokładnie jak 3.18: jedna firma, te same pliki i klucze, te same odpowiedzi API.

**Konfiguracja** (`appsettings.json` albo zmienne `Rackline__Cloud__…`)

| Ustawienie | Znaczenie |
| --- | --- |
| `Rackline:Cloud:Enabled` | `true` włącza chmurę |
| `Rackline:Cloud:Smtp:Host`, `Port`, `User`, `Password`, `From`, `Ssl` | SMTP chmury do kodów rejestracji (domyślnie port 587 + STARTTLS, `Ssl=true` → 465) |
| `Rackline:Cloud:Mailer=log` | tylko do testów: kod rejestracji trafia do logu konsoli (kategoria `Rackline.Server.Secrets`), nic nie jest wysyłane |
| `Rackline:Cloud:Mailer=none` | chmura bez SMTP: rejestracja bez kodu — `/api/cloud/signup` od razu zakłada i potwierdza firmę i zwraca 200 `{token, expires, user}` (zajęty e-mail → 409); aplikacja pokazuje wtedy okno „Zapamiętaj te dane” (Kopiuj / Zapisz .txt, bez hasła) |
| `Rackline:Cloud:TrustProxy` | `true` za odwrotnym proxy: adres klienta (limity rejestracji) z pierwszego wpisu `X-Forwarded-For` |

**Układ danych**

- Klucz odzyskiwania nowej chmury trafia też do `recovery-key.txt` w folderze kluczy (tylko właściciel) — skopiuj go w bezpieczne miejsce i usuń plik.
- `cloud.db` (SQLCipher, klucz HKDF z klucza głównego, „rackline-cloud”): firmy, indeks e-mail → firma (e-mail jest unikalny
  w całej chmurze), oczekujące rejestracje (tylko skróty hasła i kodu), liczniki dla właściciela, konta właściciela.
- `tenants/<id>/` — układ katalogu danych 3.18 (rackline.db, history.db, configs, backups) zaszyfrowany kluczem firmy;
  `<id>` to 26 losowych znaków base32, nigdy nazwa ani e-mail.
- Klucz firmy: losowy, w `keys/tenants/<id>.key`, owinięty AES-GCM kluczem HKDF(klucz główny, „rackline-tenant:<id>”),
  z identyfikatorem firmy jako danymi powiązanymi. Kopia zapasowa chmury = folder danych + folder kluczy, osobno, jak w 3.18;
  `recover` odtwarza klucz główny, więc klucze firm otwierają się bez zmian.
- Silnik firmy (`TenantEngines`) ładuje się przy pierwszym żądaniu i jest zwalniany po 30 min bez żądań. W chmurze silnik
  **nie odpytuje urządzeń i nie słucha na 514/162** (robi to kolektor w sieci firmy); powiadomienia, raporty i alerty działają.
- Każda firma działa w swoim `TenantScope` (Rackline.Core): klucz sekretów, klucz plików, licencja, język, `ServiceHub.Current`;
  alert jednej firmy nigdy nie trafia do historii ani powiadomień innej. Sesja niesie firmę — API rozwiązuje silnik
  z sesji, nigdy z parametru; SignalR ma grupę na firmę (`t:<id>`).

**Rejestracja i konto firmy**

| Metoda i ścieżka | Do czego |
| --- | --- |
| `POST /api/cloud/signup {company, name, email, password, language}` | zawsze 202 przy poprawnych polach (także na zajęty e-mail — wtedy mail „masz już konto”); 400 puste pola / hasło < 10; 429 ponad 3 rejestracje z adresu na godzinę lub 10 na dobę |
| `POST /api/cloud/verify {email, code}` | 6 cyfr, 30 min, 5 prób (potem 410) → 200 `{token, expires, user}`: konto Administrator, wersja próbna Pro |
| `POST /api/cloud/resend {email}` | nowy kod najwcześniej po 60 s (inaczej 429) |
| `DELETE /api/cloud/account {password}` | administrator firmy: logowanie od razu zablokowane, dane kasowane po 30 dniach |
| `GET /api/export` | uprawnienie Ustawienia: baza (sekrety jako `new1:`) + kopie konfiguracji w kształcie `POST /api/migrate` — do przeniesienia na własny serwer |

`POST /api/migrate` w chmurze przyjmuje bazę aplikacji tylko od administratora **nowej** firmy (jego konto, bez urządzeń);
e-maile kont zajęte w innej firmie → 409 z listą `emails`, nic nie zmienione. `PUT /api/records` z kontem o e-mailu innej
firmy → 409. Niepotwierdzone firmy są usuwane po 7 dniach (`CloudJanitor`, co godzinę).

**Właściciel chmury**

- Konto: `rackline-server owner-add <e-mail>` (hasło ze standardowego wejścia, min. 12 znaków; w Dockerze `docker exec -i`).
- `POST /api/owner/login` (osobne sesje: token właściciela nie otwiera API firm i odwrotnie), `GET /api/owner/tenants`
  (nazwa, administrator, daty, liczba urządzeń i użytkowników, plan, rozmiar danych — **bez** danych firm),
  `POST /api/owner/tenants/{id}/block|unblock|restore`, `DELETE /api/owner/tenants/{id}` (kasowanie po 30 dniach).
  Blokada i usunięcie kończą sesje firmy, wysyłają aplikacjom `blocked` i zamykają ich połączenia SignalR.
- Wiersz poleceń: `rackline-server tenants list | block | unblock | delete | restore <id>` (działa też przy uruchomionej
  usłudze — nowe żądania i logowania sprawdzają rejestr; otwarte połączenia zamyka tylko API właściciela).

**Aplikacja**

- Logowanie: „Ten komputer” / „Własny serwer” / „Chmura Rackline”. Tryb zapisany w `client.json` jako `cloud`
  (`CloudUrl` — inny adres niż domyślny `https://cloud.rackline.pl/`, port 443; `CloudFingerprint` — odcisk potwierdzony,
  gdy certyfikat chmury nie ma zaufanego łańcucha).
- Certyfikat: serwer jak w 3.18 tylko przez przypięty odcisk; chmura przez łańcuch systemowy (`RemoteBackend.TrustSystemChain`)
  albo potwierdzony odcisk.
- „Załóż konto firmy” → `/api/cloud/signup` → panel kodu (`/api/cloud/verify` z hasłem z formularza, „Wyślij kod ponownie”).
  Logowanie na niepotwierdzoną firmę (`reason: "unverified"`) otwiera panel kodu. Po założeniu firmy, gdy lokalna baza ma
  własne urządzenia, aplikacja proponuje „Przenieść dane z tego komputera do chmury?” (`/api/migrate` sesją administratora).
- Ustawienia → Serwer Rackline w chmurze: „Przenieś dane do chmury”, „Przenieś na inny serwer…” (`/api/export` → zwykła
  migracja na serwer kodem konfiguracji albo kontem administratora), „Usuń konto firmy w chmurze…” (hasło → `DELETE
  /api/cloud/account`, aplikacja wraca do bazy lokalnej).

Testy: `CloudTests`, `SignupTests`, `CloudMigrationTests`, `OwnerTests`, `CloudClientTests` w `tests\Rackline.Server.Tests`.

## Integracje, zapory i przepływy (3.21)

**Powiadomienia: Slack, Microsoft Teams, webhook** (`NotifyFormats`, `Notifier`)

- Slack (incoming webhook, mrkdwn) i Teams (Workflows → „Post to a channel when a webhook request is received”,
  Adaptive Card 1.4) dostają zgrupowane podsumowania jak e-mail. Adresy są sekretami (`SlackWebhookEnc`, `TeamsWebhookEnc`).
- Webhook wysyła **osobne żądanie POST dla każdego alertu i rozwiązania**, po kolei. Formaty: `rackline` (stały JSON),
  `text`, `custom` — szablon z polami `{{event}} {{severity}} {{alert_id}} {{host}} {{ip}} {{client}} {{location}}
  {{message}} {{detail}} {{time}} {{source}}`; wartości są wstawiane jako escapowany JSON. Opcjonalny nagłówek
  `Nazwa: wartość` (np. `Authorization: Bearer …`), „-” go usuwa.

**Zgłoszenia w helpdesku** (`TicketService`, co 60 s)

- Otwiera zgłoszenie dla alertu otwartego, niewyciszonego, o ważności ≥ `MinSeverity`, trwającego dłużej niż `DelayMinutes`.
  E-mail na adres klienta (`Client.TicketEmail`) albo globalny; temat `[Rackline <8 znaków id>] …`, `Message-ID:
  <rackline-<id>@rackline.ticket>`. Zamknięcie (gdy `CloseOnResolve`) idzie jako `Re:` z `In-Reply-To` / `References` —
  helpdeski (Freshdesk, Zendesk, osTicket, HaloPSA, Autotask, ConnectWise przez e-mail) dopinają je do tego samego zgłoszenia.
- Webhook zgłoszeń: zdarzenia `ticket_open` / `ticket_close`. Błąd → `Alert.TicketError`, ponowienie po 10 min.

**Certyfikaty HTTPS urządzeń** (`DeviceCertificates`)

- Raz na dobę przy odczycie: port zapamiętany, port REST, 8006 (Proxmox), 443, 8443. Wynik w `DeviceLive.Cert*`, trafia do
  Inwentarz → Terminy (źródło „panel HTTPS urządzenia”) z alertami 30 / 7 dni jak pozostałe terminy.

**Zapory: FortiGate, pfSense, OPNsense** (`DeviceProbe.Firewall.cs`)

- Rozpoznanie (`Vendors.Detect`) przed Cisco — „fortios” zawiera „ios”. FortiGate: enterprise 12356 albo „fortigate”,
  „fortios”, „FGT…”; pfSense / OPNsense po sysDescr (enterprise 12325, BEGEMOT-PF-MIB).
- FortiGate (FORTINET-FORTIGATE-MIB): CPU `.101.4.1.3`, pamięć `.4`, sesje `.8`, wersja FortiOS, numer seryjny, tryb HA
  (`.101.13.1.1`), tunele IPsec (`.101.12.2.2.1`: faza 1 / 2, brama, stan). Każdy rozłączony tunel to alert
  `Tunel VPN · <nazwa>` (Down), rozwiązywany po połączeniu albo usunięciu tunelu. pfSense / OPNsense: liczba stanów pf.
- Kopie konfiguracji: FortiGate `show`, pfSense / OPNsense `cat /conf/config.xml` (konto z powłoką, np. admin / root).
- Profile w formularzu: „Zapora FortiGate — SNMP”, „Zapora pfSense / OPNsense — SNMP”. Zakładka „Zapora i VPN”.

**NetFlow / IPFIX / sFlow** (`FlowParser`, `FlowCollector`)

- UDP `FlowPort` (2055, NetFlow v5 / v9 / IPFIX) i `SflowPort` (6343, sFlow v5); oba porty przyjmują każdy format
  (rozpoznanie po nagłówku). Uruchamiane razem z odbiornikiem Syslog / trapów (`EventReceiver.Restarted`), także na Rackline
  Server; w chmurze nie (jak 514 / 162). Szablony v9 / IPFIX per eksporter i domena; próbkowanie (v5 `sampling_interval`,
  pola 34 / 50 / 305, sFlow `sampling_rate`) skaluje bajty i pakiety.
- Przepływy przypisywane do urządzenia po adresie nadawcy; nieznani nadawcy są tylko wymieniani w Ustawieniach.
  Co minutę do `history.db` (tabela `flows`) trafia 200 największych rozmów (źródło, cel, protokół, port usługi) na
  urządzenie i wiersz `*` z resztą — sumy się zgadzają. Przechowywanie 7 dni.
- Zakładka „Przepływy” (routery, przełączniki, AP): najaktywniejsze hosty, rozmowy (oba kierunki razem), usługi —
  1 h / 24 h / 7 dni; bez danych pokazuje polecenia dla MikroTika, FortiGate, pfSense / OPNsense i Cisco.
  Aplikacja połączona z serwerem czyta `GET /api/history/flows?host=&from=&to=`.
- Zapora instalatorów i Docker: 2055 i 6343/udp.
- 3.21.1 — chmura: przepływy odbiera **kolektor** (`CollectorClient.Flows`, `FlowCollector()` bez bazy): porty i
  włączenie z `CollectorConfig.FlowEnabled / FlowPort / SflowPort`, co rundę `FlowCollector.Take()` (200 + reszta na
  eksportera) jedzie w `CollectorReport.Flows`, a `CollectorApi.ApplyAsync` zapisuje je `FlowCollector.Store` (to samo
  dopasowanie po IP co lokalnie, maks. 500 paczek na raport). Kolektor podaje swój adres w sieci (`CollectorReport.LanIp`,
  `FlowExport.LocalAddressTowards` — trasa do urządzeń, bez wysyłania pakietów); widać go w Ustawienia → Kolektory
  i jest celem eksportu w trybie chmury. Obraz Dockera kolektora: `--network host` (UDP od urządzeń).
- 3.21.1 — **automatyczna konfiguracja eksportu** (`FlowExport`, `FlowExportUi`): przycisk w zakładce „Przepływy”
  i zbiorczo w Ustawienia → Sondy. Cel: ten komputer (tryb lokalny), host `ServerUrl` (serwer), `lanIp` kolektora
  (chmura) — do poprawienia w formularzu. Przez SSH:
  - MikroTik (exec): `active-flow-timeout=1m` (domyślne 30 min ukrywa długie połączenia), usunięcie starego celu na
    ten adres i port, `version=9`; RouterOS 6 — `address=IP:port`, 7 — `dst-address` / `port`; weryfikacja `print terse`.
  - Cisco IOS / IOS-XE (shell, `CiscoPortDriver.Enable`): Flexible NetFlow `RACKLINE` (exporter / record / monitor,
    `ip flow monitor RACKLINE input` na interfejsach `up/up` z adresem z `show ip interface brief`), gdy nie przejdzie —
    klasyczny `ip flow-export` + `ip flow ingress`; potem `write memory`. Cisco Small Business (CBS / SG) pomijane.
  - FortiGate (shell, prompt `#` / `$`): `config system netflow` + `config collectors` (7.2+), na starszych
    `set collector-ip`; `set netflow-sampler both` na interfejsach z adresem.
  - pfSense / OPNsense tylko podpowiedź (softflowd / Raportowanie → NetFlow). Ponowne uruchomienie nie dubluje
    konfiguracji. Wynik ze zrzutem sesji w oknie i zdarzenie urządzenia.

**Prometheus** (`PrometheusExporter`, `MetricsApi`)

- `GET /metrics` na Rackline Server, `Authorization: Bearer rlm_<firma>_<id>_<sekret>` (klucze w `metrics-keys.json`,
  jak klucze kolektorów: tylko skrót SHA-256). Klucze: `GET/POST /api/metrics-keys`, `DELETE /api/metrics-keys/{id}`
  (uprawnienie Ustawienia); Ustawienia → Prometheus / Grafana tworzy klucz i gotowy `prometheus.yml`.
- Metryki `rackline_*`: urządzenia (`device_up`, `device_status`, `device_cpu_percent`, `device_memory_percent`, …), WAN,
  interfejsy fizyczne, testy usług, `certificate_expiry_timestamp_seconds`, UPS, VM, `firewall_sessions`, `vpn_tunnel_up`,
  `alerts_open{severity}`. Etykiety: `host`, `client`; `device_info` także `ip`, `type`, `access`, `model`.

**Strona statusu klienta** (`StatusPages`, `StatusPageApi`)

- Edycja klienta → Strona statusu: włącz, tytuł, zakres (testy usług / wszystkie urządzenia / wybrane). Adres
  `/status/<firma>/<klucz 16 znaków>` — publiczny, bez logowania, bez skryptów, `noindex`, odświeżanie co 60 s, CSP.
  Pokazuje nazwę, stan (działa / problemy / awaria / serwis) i dostępność z 90 dni; nigdy adresów IP ani treści alertów.
- Limit 60 żądań na minutę na adres (z `X-Forwarded-For`, gdy `Rackline:Cloud:TrustProxy`), pamięć podręczna 60 s.
  Wymaga Rackline Server albo chmury (aplikacja lokalna nie wystawia strony).

Testy: `NotifyChannelsTests`, `TicketTests`, `DeviceCertificatesTests`, `FirewallVendorTests`, `FlowTests`,
`PrometheusExporterTests`, `StatusPageTests` (Rackline.Tests); `MetricsTests`, `StatusPageServerTests` (Rackline.Server.Tests).

## Aplikacja mobilna (3.22)

Katalog `Mobile/` — osobne rozwiązanie `Mobile/Rackline.Mobile.sln` (.NET 10), poza `build.ps1` i instalatorami Windows.
Szczegóły budowy, podpisu Androida i iPhone'a: `Mobile/README.md`.

- `Rackline.Mobile.Client` (net10.0, bez UI): `RacklineApi` — `POST /api/login`, `GET /api/web/summary`, `/api/history/query`,
  `/api/history/events`, `POST /api/poll`, `/api/logout`; rekordy DTO 1:1 z `WebPanel.WebSummary` (statusy jako stringi).
  Błędy jako `ApiException` z tekstem dla użytkownika (pole `error` serwera albo komunikat ogólny dla 502/HTML, braku sieci,
  limitu czasu); 401 na żądaniu z tokenem → `SessionExpiredException` (powrót do logowania).
- Certyfikat: `CertificateCheck` = reguła z `RemoteBackend.AcceptCertificate` — łańcuch zaufany przez telefon albo
  potwierdzony odcisk SHA-256 (`UntrustedCertificateException` z odciskiem przy pierwszym połączeniu). Adres bez portu
  → 8743, poza `cloud.rackline.pl` (`ServerAddress.Normalize`).
- `Rackline.Mobile` (MAUI, `net10.0-android;net10.0-ios`): token w `SecureStorage`, adres / e-mail / odciski w `Preferences`,
  odświeżanie co 60 s tylko na widocznej stronie (`RefreshingPage`), teksty PL/EN w `Services/Strings.cs`.
  Wersja = `RacklineVersion`, numer kompilacji MAJOR·10000 + MINOR·100 + PATCH.
- iOS budowany w `.github/workflows/mobile-ios.yml` (macOS, symulator, bez podpisu).

Testy: `dotnet test Mobile/Rackline.Mobile.Tests`.

## Firmware serwerów Dell / HPE (3.14)

Zakładka **Firmware** serwera z loginem kontrolera Redfish (iDRAC, iLO, Lenovo XCC, Supermicro). Lista komponentów z
`UpdateService/FirmwareInventory` porównana z katalogiem producenta; instalacja przez Redfish wymaga uprawnienia „Aktualizacje,
zasilanie, porty i szablony”. Projekt: `docs/superpowers/specs/2026-12-06-server-firmware-design.md`.

- **Katalogi** (pobierane przez Rackline, nie przez kontroler; cache `<folder danych>\catalog`, odświeżane po 7 dniach lub przyciskiem
  „Odśwież”, bez sieci — ostatnia kopia z ostrzeżeniem):
  - Dell `downloads.dell.com/catalog/Catalog.xml.gz` — dopasowanie po `SystemID` (Oem.Dell.DellSystem) lub nazwie modelu, potem po
    `componentID` z identyfikatora inwentarza (`Installed-159-…`). Model bez BIOS-u w katalogu (np. R730, 13G) = „producent nie publikuje”.
    Brane są tylko pakiety `.EXE` typu BIOS / FRMW przypisane do modeli (bez aplikacji i narzędzi ogólnych).
  - HPE `downloads.linux.hpe.com/SDR/repo/fwpp-gen10|11|12/current/fwrepodata/fwrepo.json` — tylko `.fwpkg`, dopasowanie po GUID-ach
    `Oem.Hpe.Targets` i rodzinie ROM („U30”, także pakiety kilku rodzin „U54/U46”); ROM bez rozpoznanej rodziny nie dostaje pakietu.
    Gen9 i starsze: brak repozytorium `.fwpkg` — iLO 4 (bez `UpdateService`) pokazuje wersje z `{system}/FirmwareInventory` (format OEM).
  - Starszej wersji niż zainstalowana Rackline nie proponuje; wersji w innym formacie („A00”) nie porównuje („nie można porównać”).
  - Uszkodzony katalog w cache = ostrzeżenie i usunięcie kopii.
- **Instalacja** — sposób wybierany według `UpdateService`:
  - `MultipartHttpPushUri` (iDRAC9 4.x+, iLO 6…): części `UpdateParameters` (`@Redfish.OperationApplyTime` = `OnReset` domyślnie albo
    `Immediate`) i `UpdateFile`. Nagłówki multipart pisane ręcznie (nazwy w cudzysłowie, bez `filename*`, granica bez cudzysłowu) —
    `MultipartFormDataContent` z .NET pisze je inaczej i część BMC to odrzuca.
  - Dell `HttpPushUri` (iDRAC8, iDRAC9 < 4.00): `ETag` kolekcji → upload z `If-Match` → `SimpleUpdate` z `ImageURI` „Available-…”;
    gdy `SimpleUpdate` się nie uda, wpis „Available-…” jest usuwany (`DELETE`). Odpowiedź 4xx/5xx na `$expand` = odczyt bez `$expand`.
  - Pozostałe (iLO 4, iLO 5 z `/cgi-bin/uploadFile`): bez instalacji z Rackline — „Pobierz pakiet” i „Panel kontrolera”.
  - Pakiet z katalogu jest pobierany przez HTTPS i sprawdzany (rozmiar, SHA-256 lub MD5, nagłówek MZ / PK) przed wysłaniem;
    pakiet `.exe` bez sumy w katalogu nie jest instalowany. Każde pobranie trafia do własnego podfolderu `<folder danych>\firmware`,
    stare (> 1 dzień) są sprzątane. „Wgraj z pliku…” przyjmuje własny pakiet (.exe, .fwpkg, .bin, .signed.flash, .pldm, .d9; do 2 GB) — podpis sprawdza kontroler.
  - Zadanie (DMTF Task lub Dell Job) jest śledzone co 5 s do 60 min (licznik i zegar); restart kontrolera w trakcie jest tolerowany
    (brak połączenia, 503, 401, strona HTML), „Scheduled” trwające 6 odczytów = zaplanowane na restart serwera. Id zadania z treści
    odpowiedzi ma pierwszeństwo przed `Location` wskazującym TaskMonitor; TaskMonitor odpowiadający 2xx bez stanu = zakończone.
    „Completed” przy `OnReset` z niezmienioną wersją = zaplanowane. Przycisk „Uruchom serwer ponownie” używa tylko `GracefulRestart`
    (kontroler bez tej opcji — komunikat, bez twardego resetu). Jedna instalacja naraz na serwer; zdarzenia `action` z nazwą
    użytkownika (start i wynik).
- Kod: `Services/Firmware/` (`FirmwareCatalog`, `FirmwareMatch`, `FirmwareService`, `FirmwareStore`, `RedfishHttp`), widok
  `ViewModels/ServerFirmware.cs` i `Views/ServerFirmwareView.xaml`, testy `tests/Rackline.Tests/FirmwareTests.cs` i `FirmwareEdgeTests.cs` (atrapy `FakeRedfish`,
  `FakeHttpFiles`).

## Budowanie

Wymagany tylko **.NET 8 SDK** (WiX i biblioteki pobierają się z NuGet):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1                 # aplikacja + MSI + Rackline Server
powershell -ExecutionPolicy Bypass -File .\build.ps1 -SkipInstaller  # tylko Rackline.exe
dotnet run --project src\Rackline                                    # uruchomienie deweloperskie
```

## Dane przykładowe

Urządzenia z projektu są oznaczone jako przykładowe — wyświetlają dane z projektu i **nie są odpytywane** ani dostępne w konsoli.
*Ustawienia → Ogólne → Usuń dane przykładowe* usuwa je, zostawiając Twoje urządzenia, sejf i użytkowników.

## Automatyczne wykrywanie urządzeń

Rackline sam szuka urządzeń do dodania (*Urządzenia → Wykryte w sieci*, baner „W sieci wykryto N urządzeń”):
- skanuje sieci tego komputera (wykrywane automatycznie) i zakresy z *Ustawienia → Sondy* — ping + tablica ARP
  (znajduje też hosty blokujące ping), nazwy z DNS,
- rozpoznaje urządzenia przez SNMP poświadczeniami z sejfu (typ, model) — rozpoznane można dodać jednym kliknięciem
  („Dodaj rozpoznane”), formularz dodawania wypełnia się sam (z działającym poświadczeniem),
- bez SNMP podpowiada typ po roli bramy sieci i adresie MAC (MikroTik, Ubiquiti); dodaje też sąsiadów LLDP/CDP
  zgłaszanych przez monitorowane urządzenia,
- uruchamia się co 60 min (ustawialne) i od razu po starcie; „Wykryj teraz” — na żądanie; „Ignoruj” ukrywa urządzenie.

Uruchomienie na osobnych danych (np. testy): `Rackline.exe --data C:\Folder\Testowy`.

## Topologia (wykrywana automatycznie)

Przy każdym odczycie SNMP aplikacja pobiera tablice sąsiadów:
**LLDP** (LLDP-MIB, z adresami zarządzania), **CDP** (Cisco) i **tablicę sąsiadów MikroTika** (MNDP/CDP/LLDP widziane przez RouterOS).
Z nich budowana jest mapa każdego klienta:

- węzły = urządzenia z inwentarza + **urządzenia spoza inwentarza** (np. AP, telefony, NAS) — z przyciskiem „Dodaj do inwentarza”
  (formularz wypełnia się nazwą, IP, typem i klientem),
- połączenia z portami po obu stronach i prędkością; 10G+ wyróżnione, łącza bez linku lub z błędami — czerwone i na liście problemów,
- „Internet” nad routerami z wykrytym WAN, automatyczny układ warstwowy (Internet → routery → switche → dostęp),
- zakładka **Sąsiedzi** w szczegółach urządzenia, eksport mapy do SVG (Visio).

Wymaga włączonego LLDP/CDP na urządzeniach (MikroTik: `/ip neighbor discovery-settings`, Cisco: `lldp run` / `cdp run`).
Dopóki klient nie ma własnych urządzeń, dla „Hotel Bałtyk” wyświetlana jest mapa przykładowa z projektu.

## Struktura

```
src/Rackline/
  Services/     SNMP (Snmp, DeviceProbe), monitoring i alerty (Monitoring), historia (MetricsStore),
                SSH (Ssh: połączenia, terminal), kopie i diff (ConfigBackup), DPAPI i producenci (Secrets)
  Models/       model danych
  Data/         LocalStore (SQLite), dane przykładowe, provisioning
  Data/         LocalStore (zapis atomowy, migracje), dane przykładowe, hasła PBKDF2
  ViewModels/   logika ekranów (MVVM)
  Views/        widoki XAML
  Controls/     ikony, wykresy, statusy
  Themes/       kolory, typografia i style z projektu
installer/setup/  kreator Rackline-Setup.exe + Uninstall.exe (WPF, .NET Framework 4.8)
installer/      projekt WiX v5 (MSI)
tools/          generator ikony i License.rtf (LicenseGen — tylko lokalnie, poza repo)
build.ps1       publikacja + instalator
```
