# Rackline 3.11 — konfiguracja portów (MikroTik, Allied Telesis, Cisco)

Data: 2026-12-05 · Status: zaakceptowany przez użytkownika (2026-12-05)

## Po co

Rackline dziś tylko **pokazuje** porty (stan, opis, VLAN, prędkość, ruch, PoE). Użytkownik chce zmieniać
konfigurację portów z Rackline, bez Winboxa / panelu WWW / CLI, w obecnym stylu aplikacji (zakładki karty
urządzenia, tabele, okna formularzy) — nie surowy edytor. To pierwsze z serii wydań (3.12 aktualizacje apt,
3.13 MikroTik: firewall/NAT, DHCP, WireGuard, 3.14 firmware Dell/HPE).

Sprzęt użytkownika: **MikroTik** (RouterOS 7), **Allied Telesis AT-GS948MX**, **Cisco w serwerowni** (model
nieznany — urządzenie obecnie wyłączone).

## Cele

- Edycja pojedynczego portu z zakładki **Interfejsy** w karcie urządzenia.
- MikroTik: włącz/wyłącz, opis (comment), VLAN access (PVID) / trunk (tagged VLAN-y na bridge), PoE
  (auto-on / off), prędkość + auto-negocjacja.
- Allied Telesis GS948MX (SNMP z zapisem + SSH do zapisu na stałe): włącz/wyłącz, opis, VLAN access (PVID + untagged member);
  po zmianie `write` przez SSH (AlliedWare Plus), żeby przetrwała restart.
- Cisco (SSH + CLI): włącz/wyłącz (`shutdown`), opis, access VLAN, trunk (allowed VLAN-y, native VLAN), PoE
  (`power inline auto|never`); po zmianie zapis do startup-config.
- Bezpieczeństwo: podsumowanie zmiany przed wysłaniem, ochrona przed odcięciem Rackline, wpis w zdarzeniach,
  odświeżenie odczytu po zmianie.

## Nie-cele (3.11)

- Inne marki switchy (Aruba, Juniper, TP-Link…), zmiany hurtowe na wielu portach / urządzeniach,
  tworzenie / usuwanie VLAN-ów na urządzeniu (wybór tylko spośród istniejących), LACP / bonding, STP,
  porty wirtualne (bridge, vlan, wg, ppp) — tylko porty fizyczne.
- Trunk i PoE na Allied Telesis (SNMP nie daje tego pewnie) — w kolejnej wersji, jeśli będzie potrzeba.

## Anty-cele (porażka, nawet gdy „działa”)

- Rackline odcina sam siebie albo uplink bez wyraźnego potwierdzenia.
- Zmiana na Cisco ginie po restarcie (brak zapisu do startup-config) albo jest zapisana mimo błędu polecenia.
- Interfejs odbiega od stylu aplikacji albo nie mieści się przy wysokości okna 740 px.

## Ograniczenia

- Uprawnienie: **Change** („Aktualizacje, zasilanie i szablony MikroTik” → zmienić opis na „Aktualizacje,
  zasilanie, porty i szablony”, z migracją zapisanych ról — `EnsureMatrix` porównuje nazwy dokładnie). Bez uprawnienia przycisk edycji jest ukryty.
- Urządzenia demo (`IsDemo`) — edycja niedostępna.
- Brak sprzętu testowego: weryfikacja na lokalnym stanowisku (fałszywy RouterOS REST, agent SNMP, serwer SSH
  z symulacją CLI Cisco) + harness bez GUI. GUI testowane tylko w osobnym katalogu `--data`.
- Wersja: `RacklineVersion` 3.11.0 w `Directory.Build.props`.

## Podejścia (rozważone)

| Urządzenie | Wybrane | Odrzucone i dlaczego |
|---|---|---|
| MikroTik | REST (`/interface`, `/interface/ethernet`, `/interface/bridge/port`, `/interface/bridge/vlan`), bez REST — SSH z poleceniami RouterOS (jak `MikroTikUpdates`) | — jedyna sensowna droga, spójna z resztą kodu |
| Allied Telesis | **SNMP SET + `write` przez SSH** (wybór użytkownika; switch odpowiada po SNMP i SSH, CLI AlliedWare Plus jest już używane w `PowerControl.SwitchReload`): IF-MIB `ifAdminStatus`, `ifAlias`; Q-BRIDGE-MIB `dot1qPvid`, `dot1qVlanStaticEgressPorts` / `UntaggedPorts` | SSH/CLI AlliedWare — więcej możliwości, ale nie da się sprawdzić składni na tym firmware |
| Cisco | **SSH + CLI** (ten sam login co kopie konfiguracji); dialekt wykrywany z `show version`: Catalyst IOS / IOS-XE oraz Small Business (SG/CBS) | SNMP SET — bez VLAN trunk / PoE, wymaga community RW |

Ogólny edytor menu w stylu Winboxa — odrzucony przez użytkownika (ma zostać obecny styl).

## Jak działa (decyzje)

### Interfejs
- Zakładka **Interfejsy**: przy każdym porcie fizycznym ikona „edytuj” (widoczna z uprawnieniem Change,
  gdy urządzenie obsługuje edycję). Kliknięcie otwiera okno `FormDialogViewModel` „Port ether5 · {host}”.
- Pola zależne od urządzenia (niedostępne nie są pokazywane):
  - Stan: Włączony / Wyłączony
  - Opis
  - Cisco: Tryb Access / Trunk; VLAN (access) albo VLAN-y allowed („10,20,30-35”) + native VLAN
  - MikroTik: **VLAN bez tagu (PVID)** i **VLAN-y z tagiem** — dwa niezależne pola, bez przełącznika
    Access/Trunk, żeby porty „mieszane” (PVID + tagged) nie traciły VLAN-ów po cichu
  - Allied Telesis: VLAN (access)
  - Listy VLAN-ów: tylko istniejące na urządzeniu
  - PoE: Auto / Wyłączone (gdy port ma PoE)
  - Prędkość: Auto / 10 / 100 / 1000 Mb/s… (tylko MikroTik)
- Przed wysłaniem drugi ekran okna: **podsumowanie zmian** („ether5: VLAN 10 → 20, opis: „…” → „…””) i
  przycisk „Zastosuj”. Bez zmian — „Zastosuj” nieaktywny.
- Po wysłaniu: toast, odświeżenie odczytu urządzenia, wpis w zdarzeniach (`Hub.Event(..., "action", ...)`,
  „Port ether5: …”, z nazwą użytkownika Rackline). Błąd → zdarzenie z błędem + toast, bez zmiany stanu w UI.

### Ochrona przed odcięciem
- „Port zarządzania” = port, przez który widać Rackline: wpis FDB/ARP z MAC-iem bramy/komputera Rackline
  albo port, na którym jest IP zarządzania (MikroTik: interfejs z adresem `device.Ip`). Także port oznaczony
  jako uplink / WAN (`PickWan`).
- Dla takiego portu wyłączenie, zmiana VLAN access, usunięcie natywnego VLAN-u z trunku oraz wyłączenie PoE
  wymagają zaznaczenia pola „Rozumiem, że mogę stracić połączenie z urządzeniem”. Komunikat mówi, dlaczego
  port uznano za port zarządzania.
- Gdy nie da się ustalić portu zarządzania — bez blokady, ale ostrzeżenie w podsumowaniu.

### MikroTik
- Port = `/interface/ethernet` (fizyczny). Włącz/wyłącz: `interface/ethernet/set` `disabled`. Opis:
  `comment`. Prędkość: `auto-negotiation`, `speed`. PoE: `poe-out` (`auto-on`/`off`) gdy pole istnieje.
- VLAN: tylko gdy port jest w bridge z `vlan-filtering=yes`. PVID = `bridge/port` `pvid` + port jako
  untagged we wpisie `/interface/bridge/vlan` tego VLAN-u (zdjęty z untagged starego). VLAN-y z tagiem =
  port w `tagged` wybranych wpisów (dodanie / zdjęcie tylko tego portu). Wpis z kilkoma `vlan-ids`
  (np. `10,20`), którego zmiana dotyczyłaby tylko części VLAN-ów, jest najpierw rozdzielany na osobne wpisy
  z tymi samymi portami — rozdzielenie widać w podsumowaniu. Bridge bez vlan-filtering → pola VLAN
  ukryte z informacją „bridge bez filtrowania VLAN”. Brak wpisu VLAN — nie tworzymy (nie-cel), lista pokazuje
  tylko istniejące.
- Bez REST: te same zmiany jako polecenia RouterOS przez SSH (`/interface ethernet set [find name=…] …`).

### Allied Telesis (SNMP SET)
- Nowe pola w danych logowania: **community z zapisem** (v2c, szyfrowane jak `CommunityEnc`) lub
  użytkownik SNMPv3 z zapisem (te same pola v3 — v3 może mieć prawo zapisu). Bez community RW — przycisk
  edycji pokazuje podpowiedź, jak to ustawić.
- `SnmpSession` dostaje metodę `Set(oid, value)` (v2c i v3).
- Włącz/wyłącz: `ifAdminStatus` (1/2). Opis: `ifAlias`. VLAN access: `dot1qPvid.{bridgePort}` + bit portu w
  `dot1qVlanStaticEgressPorts` i `dot1qVlanStaticUntaggedPorts` nowego VLAN-u, zdjęcie bitu ze starego.
  Mapowanie ifIndex ↔ bridge port przez `dot1dBasePortIfIndex`.
- Po SET odczyt kontrolny tych samych OID-ów; niezgodność → błąd (bez zapisu).
- Zapis na stałe: po udanym SET sesja SSH (AlliedWare Plus: `enable`, `write` / `copy running-config
  startup-config`), ten sam login SSH co restart / kopie. Brak loginu SSH albo błąd zapisu → zmiana
  zostaje, ale zdarzenie i toast mówią wyraźnie „niezapisane na stałe — zginie po restarcie switcha”.
- SNMPv3: istniejący użytkownik v3 urządzenia (bez osobnego „użytkownika do zapisu”). v2c: nowe pole
  „community z zapisem”. Odmowa SET (`noAccess` / `notWritable` / `authorizationError`) → komunikat, co
  ustawić na switchu.
- Port bez odczytu SNMP (urządzenie dodane jako „tylko ping”) nie ma listy portów — w zakładce podpowiedź,
  że edycja wymaga odczytu SNMP.

### Cisco (SSH + CLI)
- Wymaga odczytu SNMP (lista portów); bez niego podpowiedź jak wyżej. Opcjonalne nowe pole „hasło enable”
  w danych logowania (szyfrowane); puste = login od razu z uprawnieniami 15.
- Wykrycie dialektu: `show version` → „Cisco IOS Software” / „IOS-XE” = Catalyst; „SG”/„CBS”/„Small
  Business” = SMB. Wynik zapamiętany w urządzeniu.
- Sesja interaktywna (shell, `terminal length 0`), `configure terminal`, `interface Gi1/0/5`, polecenia,
  `end`, potem `write memory` (Catalyst) / `write memory` lub `copy running-config startup-config` (SMB,
  z potwierdzeniem „Y”). Każda odpowiedź sprawdzana pod kątem `% Invalid` / `% Incomplete` / `% Error` —
  błąd przerywa przed zapisem.
- Polecenia: `shutdown`/`no shutdown`, `description …`, `switchport mode access`, `switchport access vlan N`,
  `switchport mode trunk`, `switchport trunk allowed vlan …`, `switchport trunk native vlan N`,
  `power inline auto|never`.
- Nazwa interfejsu z odczytu SNMP (ifName/ifDescr) — mapowana na nazwę CLI.

## Dla wykonawcy (do ustalenia przy budowie)

- Dokładne ułożenie pól w oknie, ikony i teksty — w stylu istniejących okien (zasilanie, tryb serwisowy).
- Rozszerzenie stanowiska testowego: fałszywy RouterOS REST z `bridge/vlan` i `ethernet/set`, agent SNMP
  przyjmujący SET (profil „allied”), serwer SSH symulujący CLI Catalyst, SMB i AlliedWare Plus (`write`).
- Sprawdzenie renderu okna przy 740 px i ~560 px.

## Decyzje projektanta (do sprawdzenia przez użytkownika)

- Opcjonalne „hasło enable” dla Cisco.
- MikroTik: pola PVID + tagged zamiast Access/Trunk; rozdzielanie wielo-VLAN-owych wpisów bridge.
- SNMPv3: istniejący użytkownik, bez osobnego do zapisu; v2c — osobne community z zapisem.
- Migracja nazwy uprawnienia Change.
