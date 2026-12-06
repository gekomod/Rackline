# Rackline 3.15 — MikroTik, część 2: routing, kolejki, narzędzia

## Cel

Użytkownik chce „pełnej obsługi MikroTika” w Rackline — tak, żeby do codziennej pracy nie trzeba było otwierać Winboxa.
Część 1 (3.13) dała zaporę i NAT, DHCP, WireGuard. Część 2 dzielę na dwa wydania, każde testowalne osobno:

- **3.15 (ten dokument):** routing, kolejki (QoS), narzędzia diagnostyczne.
- **3.16:** skrypty i harmonogram, CAPsMAN, kontenery.

Styl jak dotychczas: zakładki strony urządzenia, karta z tabelą, plakietki, formularze `FormDialog`, potwierdzenie przed każdą
zmianą, zdarzenie `action` z nazwą użytkownika. Bez surowego edytora w stylu Winboxa.

## Zakres 3.15

### Zakładka „Routing”
- Tabela `/ip route`: cel, brama (z `immediate-gw`), dystans, tablica routingu, rodzaj (połączona / statyczna / OSPF / BGP /
  DHCP / VPN…), stan (aktywna / nieaktywna / wyłączona), komentarz. Najpierw aktywne, potem według celu.
- Trasy statyczne: dodaj (cel, brama, dystans, tablica, komentarz), włącz / wyłącz, usuń. Trasy dynamiczne tylko do odczytu.
- Ostrzeżenie (potwierdzenie „niebezpieczne”) przy wyłączaniu / usuwaniu trasy domyślnej `0.0.0.0/0` i trasy, przez którą
  Rackline dociera do routera (cel obejmuje adres komputera z Rackline… — w praktyce: trasa domyślna i trasa obejmująca adres
  zarządzania nie z sieci połączonej).
- OSPF (`/routing/ospf/neighbor`) i BGP (`/routing/bgp/session`) — tylko podgląd: sąsiedzi / sesje ze stanem. RouterOS 6
  albo brak pakietu routing = krótka informacja zamiast błędu.

### Zakładka „Kolejki”
- Tabela `/queue/simple`: nazwa, cel, limit wysyłania / pobierania, bieżący ruch (`rate`), przesłane bajty, stan.
- Dodaj kolejkę (nazwa, cel: adres / podsieć / interfejs, limit wysyłania i pobierania, np. `10M`), zmień limity, włącz /
  wyłącz, usuń. Kolejki dynamiczne (PPPoE / hotspot) tylko do odczytu.
- Walidacja limitów: liczba z jednostką k / M / G (lub bez), 0 = bez limitu.
- `/queue/tree` — tylko informacja, ile jest kolejek drzewa (Rackline ich nie edytuje).

### Zakładka „Narzędzia”
- Ping (adres, liczba pakietów 1–20) — wyniki pakiet po pakiecie i podsumowanie (wysłane / odebrane / strata / min-śr-max).
- Traceroute (adres) — przeskoki z adresem, stratą i czasami.
- Torch (interfejs, czas 1–30 s) — najwięksi „zjadacze” łącza: źródło, cel, protokół/port, wysyłanie / pobieranie (bity/s).
- Niczego nie zmieniają na routerze; i tak wymagają roli z prawem zmian (jak pozostałe zakładki MikroTika — przeglądający nie
  uruchamia poleceń na routerach).
- REST: `POST /rest/ping`, `/rest/tool/traceroute`, `/rest/tool/torch` (wyniki jako JSON, dłuższy limit czasu). SSH: ping i
  traceroute jako tekst wyjścia CLI; Torch tylko przez REST (wyjście CLI to odświeżany ekran) — komunikat.

## Podejścia rozważone

1. **Rozszerzyć `MikroTikNetViewModel`** o trzy sekcje — jeden widok, ale plik ma już 500 linii i trzy zakładki.
2. **Nowy `MikroTikToolsViewModel` + `MikroTikToolsView`** z tym samym wzorcem sekcji (`Show(tab)`, `Run`, `Apply`) — wybrane:
   pliki zostają czytelne, zakładki 3.13 bez zmian.
3. Ogólny „przeglądarka menu RouterOS” — odrzucone (anty-cel: surowy edytor).

## Szczegóły dla wykonawcy

- Usługi: `Services/MikroTik/Routing.cs`, `Queues.cs`, `Diagnostics.cs` (parsowanie + budowanie `RosOp`, walidacja w `RosValidate`).
- `IRouterOs.ToolAsync(command, args, timeout, ct)` → `RosToolOutput(Rows, Text)`.
- `ParseTerse` zachowuje flagi (`flags`), także małe litery (trasy RouterOS 7: `DAc`, `As`, `Do`).
- Atrapa `FakeRouterOsRest`: odpowiedzi na polecenia (`Responses`).
