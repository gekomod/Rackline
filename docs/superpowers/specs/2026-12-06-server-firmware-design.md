# 3.14 — firmware serwerów Dell / HPE (projekt)

## Cel i powód

Administrator widzi w Rackline, które komponenty serwera (BIOS, iDRAC/iLO, RAID, NIC, dyski) mają nowsze
firmware u producenta. Może je zainstalować przez Redfish bez osobnego narzędzia (OME, SUM, iLOrest).
Na końcu roadmapy, bo to najbardziej ryzykowna funkcja: zły pakiet albo przerwana aktualizacja może unieruchomić serwer.

Sprzęt użytkownika do testu przed wydaniem: **Dell R730 (iDRAC8)**, **HPE DL380 Gen9 (iLO 4)**.

## Decyzje użytkownika

- Zakres: porównanie z katalogiem i instalacja przez Redfish, plus wgrywanie pakietu z pliku (np. DUP .exe ze strony Dell).
- Katalogi producentów nie obejmują R730 ani DL380 Gen9:
  - Dell usunął 13G z `Catalog.xml.gz`, zostały 2 pozycje z 2016 r.
  - HPE dla Gen9 ma tylko paczki RPM bez GUID-ów.
- Dla takich modeli Rackline mówi to wprost i nie pokazuje fałszywego „aktualne”.
- iLO 4: tylko wersje, bez instalacji.

## Źródła danych (sprawdzone 06.12.2026)

**Dell:** `https://downloads.dell.com/catalog/Catalog.xml.gz`
- Rozmiar: 1,5 MB gz, UTF-16, ok. 1000 `SoftwareComponent`.
- Atrybuty: `path`, `vendorVersion`, `releaseDate`, `rebootRequired`, `hash` (SHA-256), `hashMD5`, `size`.
- `Criticality` 1 = Recommended, 2 = Urgent, 3 = Optional.
- `SupportedDevices/Device@componentID` (także dla PCI) i `SupportedSystems/Brand/Model@systemID` (4 znaki hex, np. R640 = 0716).
- Ten sam `componentID` występuje dla różnych generacji, np. iDRAC 25227. Najpierw filtrujemy po `systemID`, potem po `componentID`.

**HPE:** `https://downloads.linux.hpe.com/SDR/repo/fwpp-gen{10,11,12}/current/fwrepodata/fwrepo.json`
- Słownik `plik → {version, date, description, deviceclass, target[], reboot_required}`.
- Bierzemy tylko `.fwpkg`. Dopasowanie po GUID-ach `Oem.Hpe.Targets` z FirmwareInventory.
- ROM serwera ma wspólny target `…0205`, więc dodatkowo dopasowujemy rodzinę ROM (np. „U30”) z opisu.
- Brak skrótów, ale pakiety `.fwpkg` są podpisane i iLO je weryfikuje.

**Cache:**
- Katalogi zapisywane w `<folder danych>\catalog\`, odświeżane po 7 dniach albo na żądanie.
- Brak sieci → ostatnia kopia z datą.
- Zapytania to wyłącznie GET publicznych plików, bez danych użytkownika.

## Instalacja przez Redfish (wybór wg `UpdateService`)

1. **`MultipartHttpPushUri`** (DMTF; iDRAC9 4.x+, iLO 6, Lenovo, Supermicro):
   - `multipart/form-data` z częściami `UpdateParameters` (JSON `{"Targets":[],"@Redfish.OperationApplyTime":"OnReset"|"Immediate"}`) i `UpdateFile`.
   - Odpowiedź 202 + `Location` zadania.
2. **Dell `HttpPushUri` = `/redfish/v1/UpdateService/FirmwareInventory`** (iDRAC8 2.40+, iDRAC9 < 4.00):
   - GET kolekcji → `ETag`.
   - POST pliku (pole `file`) z `If-Match` → `Location` „Available-…”.
   - `UpdateService.SimpleUpdate` z `{"ImageURI": Location}` → 202 + `Location` zadania (JID).
3. Inne (iLO 4, iLO 5 bez multipart, `/cgi-bin/uploadFile`): brak instalacji z Rackline. Przycisk „Pobierz pakiet” i link do panelu.

**Zadanie:** odpytywanie co 5 s, maks. 60 min.
- Pola DMTF Task (`TaskState`, `PercentComplete`, `Messages`) albo Dell Job (`JobState`, `PercentComplete`, `Message`).
- Stany końcowe: zakończone, błąd, „zaplanowane — przy następnym uruchomieniu serwera”.
- Przy „zaplanowanym” dostępny jest przycisk „Uruchom ponownie serwer” (`GracefulRestart` przez istniejący `ResetAsync`).

## Zabezpieczenia

- Potwierdzenie w stylu „danger” z nazwą komponentu, wersjami i informacją o restarcie.
- Ostrzeżenie, żeby nie wyłączać zasilania.
- Domyślny czas zastosowania: „przy następnym uruchomieniu” (`OnReset`). „Od razu” trzeba wybrać świadomie.
- Pakiet z katalogu: pobierany przez HTTPS, rozmiar i SHA-256 (albo MD5) muszą się zgadzać. Inaczej przerwanie, nic nie trafia do kontrolera.
- Starszej wersji niż zainstalowana nie oferujemy.
- Plik własny: rozszerzenie `.exe` / `.fwpkg` / `.bin` / `.signed.flash` / `.d9` / `.pldm`, maks. 2 GB. Kontroler sam weryfikuje podpis.
- Jedna instalacja naraz na urządzenie. Zdarzenia z nazwą użytkownika Rackline (start, wynik).
- Zakładka widoczna dla serwerów z loginem Redfish (`RedfishProbe.CanUse`). Instalacja wymaga `CanChange`.

## Podejścia rozważone

- **A. iDRAC sam porównuje z repozytorium Dell (OEM `InstallFromRepository`).** Dokładne, ale wymaga dostępu iDRAC do internetu (często go nie ma) i nie działa dla HPE. Odrzucone.
- **B. Rackline pobiera katalog i pakiety, wgrywa je do kontrolera (wybrane).** Działa bez internetu po stronie BMC, jeden model dla Dell i HPE.
- **C. Lokalny serwer HTTP w Rackline + `SimpleUpdate` pull.** Wymaga reguły zapory Windows i otwartego portu. Odrzucone.

## Pozostawione budowniczemu

Układ zakładki „Firmware” w stylu zakładek MikroTik (lista z plakietkami, przyciski w nagłówku), komunikaty, testy na atrapie Redfish (HTTP).
