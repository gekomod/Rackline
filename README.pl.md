<p align="center">
  <img src="docs/logo.svg" width="64" alt="Rackline">
</p>

<h1 align="center">Rackline</h1>

<p align="center">
  <b>Serwery, switche i routery wszystkich klientów w jednym oknie.</b><br>
  Aplikacja na Windows dla firm MSP i administratorów sieci.
</p>

<p align="center">
  <a href="https://github.com/gekomod/Rackline/releases/latest"><img src="https://img.shields.io/github/v/release/gekomod/Rackline?color=4f46e5" alt="Wydanie"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-4f46e5" alt="Windows">
  <img src="https://img.shields.io/badge/licencja-MIT-12b76a" alt="MIT">
</p>

<p align="center">
  <a href="README.md">🇬🇧 English</a> · 🇵🇱 Polski
</p>

<p align="center">
  <img src="docs/screenshots/overview.png" alt="Rackline — przegląd" width="900">
</p>

## Pobieranie

| Pakiet | Rozmiar |
| --- | --- |
| [**Rackline-Setup-3.2.0-x64.msi**](https://github.com/gekomod/Rackline/releases/latest) — instalator dla Windows | 86 MB |
| `winget install Rackline.Console` | — |
| [Rackline-Server-3.2.0.zip](https://github.com/gekomod/Rackline/releases/latest) — serwer zespołowy (Windows Server / Docker) | 142 MB |

## Funkcje

- **Monitoring w czasie rzeczywistym** — SNMP v2c/v3, ICMP, WMI i SSH; CPU, pamięć, temperatura, ruch na portach i PoE co 60 s.
- **Konsola SSH / Telnet w kartach** — fragmenty poleceń per producent, wysyłanie do wielu sesji, nagrywanie sesji.
- **Automatyczne kopie konfiguracji** — codzienny backup, wykrywanie zmian, porównanie wersji, przywracanie jednym kliknięciem.
- **Konfiguracja portów** — stan, opis, VLAN-y (access/trunk), PoE i prędkość dla MikroTik, Allied Telesis i Cisco, z podsumowaniem zmian przed zastosowaniem.
- **Aktualizacje Linux przez SSH** — lista pakietów apt / dnf / yum do aktualizacji z oznaczeniem poprawek bezpieczeństwa, aktualizacja wszystkich lub zaznaczonych, restart, gdy jest wymagany.
- **Zapora, DHCP i WireGuard w MikroTiku** — reguły filtra i NAT z licznikami, przekierowanie portów, stałe dzierżawy DHCP, klienci WireGuard z kluczami i gotową konfiguracją.
- **Routing, kolejki i diagnostyka w MikroTiku** — trasy statyczne ze stanem sąsiadów OSPF/BGP, kolejki proste (limity pasma), ping, traceroute i Torch uruchamiane z routera.
- **Skrypty, CAPsMAN i kontenery w MikroTiku** — skrypty routera z edytorem i harmonogram, punkty dostępowe CAPsMAN, radia i klienci Wi-Fi, kontenery RouterOS (start / stop, autostart, dodawanie z obrazu).
- **Firmware serwerów Dell i HPE** — wersje komponentów porównane z katalogiem Dell i repozytorium HPE, sprawdzone pobranie pakietu i instalacja przez Redfish (iDRAC8/9, iLO 6), wgrywanie własnego pakietu.
- **Topologia sieci** — wykrywana z LLDP/CDP w warstwie 2 i 3.
- **Alerty i dyżury** — progi, okna serwisowe, Teams / e-mail / SMS.
- **Wielu klientów** — osobne środowiska, role, sejf poświadczeń, logowanie przez Microsoft Entra ID.
- **Interfejs po polsku i po angielsku** — według języka Windows albo wyboru w Ustawienia → Ogólne.

## Obsługiwani producenci

Cisco (IOS, IOS-XE, NX-OS) · MikroTik RouterOS · HPE/Aruba (ArubaOS-Switch, AOS-CX) · Juniper Junos · Ubiquiti UniFi · Dell iDRAC · HPE iLO · Windows Server · Linux · Proxmox VE · VMware ESXi · Hyper-V · Synology · QNAP · UPS (APC, UPS-MIB)

## Zrzuty ekranu

| Przegląd | Urządzenia |
| --- | --- |
| ![](docs/screenshots/overview.png) | ![](docs/screenshots/devices.png) |
| **Konsola** | **Kopie konfiguracji** |
| ![](docs/screenshots/console.png) | ![](docs/screenshots/backups.png) |

## Wymagania systemowe

| | |
| --- | --- |
| System | Windows 10 22H2 lub Windows 11, 64-bit |
| Procesor | 2 rdzenie, x64 |
| Pamięć RAM | 500 MB |
| Dysk | 500 MB |
| Środowisko | .NET 8 Desktop Runtime (w instalatorze) |
| Sieć | UDP 161/162, 514 · TCP 22, 443 |

## Cennik

| Community | MSP | Enterprise |
| --- | --- | --- |
| **0 zł** · do 50 urządzeń, 1 użytkownik, MIT | **4 zł / urządzenie / mies.** · bez limitu klientów, 25 użytkowników | **Wycena** · serwer HA, audyt, SLA 24/7 |

## FAQ

<details><summary>Czy Rackline jest open-source?</summary>
Tak, kod jest na licencji MIT. Plan Customer działa bez klucza (50 urządzeń, 1 użytkownik); Pro i Master to klucz licencji działający offline (Ustawienia → Licencja), który znosi limity i dodaje raporty, szablony i wsparcie.
</details>
<details><summary>Gdzie są przechowywane hasła do urządzeń?</summary>
W zaszyfrowanym sejfie (AES-256) na Twoim komputerze lub serwerze. Poświadczenia nie opuszczają Twojej infrastruktury.
</details>
<details><summary>Czy potrzebuję serwera?</summary>
Nie. Do pracy w pojedynkę wystarczy aplikacja; serwer zespołowy służy do współdzielenia klientów, alertów i kopii.
</details>

## Changelog

**3.2.0** — 28.11.2026
- Nowe: porównywanie wersji konfiguracji i przywracanie
- Nowe: moduł Juniper Junos przez NETCONF
- Poprawka: ponowne łączenie SSH po uśpieniu komputera

[Wszystkie wydania →](https://github.com/gekomod/Rackline/releases)

## Współpraca

Zgłoszenia i pull requesty są mile widziane. Zobacz [CONTRIBUTING.md](CONTRIBUTING.md).

## Licencja

[MIT](LICENSE) © 2026 Rackline
