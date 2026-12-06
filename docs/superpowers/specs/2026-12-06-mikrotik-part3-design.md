# MikroTik część 3 (3.16): skrypty i harmonogram, CAPsMAN, kontenery

## Cel
Kontynuacja „pełnej obsługi MikroTika” (3.13 zapora/DHCP/WireGuard, 3.15 routing/kolejki/narzędzia). Użytkownik chce
zarządzać z Rackline tym, po co dziś otwiera Winboxa: skryptami zapisanymi na routerze i ich harmonogramem, punktami
dostępowymi Wi-Fi zarządzanymi przez CAPsMAN i kontenerami RouterOS 7.

## Zakres
Trzy nowe zakładki urządzenia MikroTik (REST albo SSH, uprawnienie do zmian, tak jak 3.13/3.15):

- **Skrypty** — `/system/script` i `/system/scheduler` w jednej zakładce (dwie karty).
  - Skrypty: nazwa, właściciel, ostatnie uruchomienie, liczba uruchomień, błąd składni (`invalid`), komentarz, podgląd kodu.
    Uruchom (z potwierdzeniem i pierwszymi liniami kodu), edytuj kod (tylko REST — przez SSH `print terse` nie oddaje
    wiernie wielu linii, więc edycja na podstawie odczytu mogłaby zepsuć skrypt), nowy skrypt, usuń.
  - Harmonogram: nazwa, co uruchamia, start, interwał w słowach („co 5 min”, „przy starcie”), następne uruchomienie,
    licznik. Włącz / wyłącz, zmiana interwału i godziny, nowe zadanie (uruchamia wybrany skrypt), usuń.
- **CAPsMAN** — trzy warianty menu wykrywane automatycznie: `interface/wifi/capsman` (RouterOS 7.13+),
  `interface/wifiwave2/capsman`, `caps-man` (pakiet wireless). Punkty dostępowe (tożsamość, adres, model, wersja, stan),
  interfejsy radiowe (SSID, kanał, stan), klienci (MAC, SSID, sygnał, prędkości, czas). Akcje: „Prowizjonuj” AP,
  włącz / wyłącz interfejs, rozłącz klienta.
- **Kontenery** — `/container` (RouterOS 7.4+ z pakietem container): obraz, interfejs veth, katalog, stan, autostart,
  konfiguracja rejestru. Start / stop, autostart przy uruchomieniu routera, usuń (tylko zatrzymany), nowy kontener z obrazu.

## Poza zakresem
Edytor uprawnień skryptów (nowy skrypt dostaje domyślne uprawnienia RouterOS), konfiguracja CAPsMAN od zera
(konfiguracje, kanały, bezpieczeństwo), access-list Wi-Fi, montowania / zmienne środowiskowe kontenerów, konsola kontenera,
ustawianie `device-mode` (wymaga fizycznego potwierdzenia na routerze — pokazujemy tylko komunikat routera).

## Podejścia
1. **Trzy zakładki w nowym view-modelu `MikroTikSystemViewModel`, wzorzec 3.15 (wybrane)** — te same Show / Run / Apply /
   Optional, czysta logika w `Services/MikroTik/{Scripts,Capsman,Containers}.cs` testowana jednostkowo, widok w kartach.
2. Rozszerzenie `MikroTikToolsViewModel` o kolejne zakładki — plik ma już ponad 400 linii; odrzucone.
3. Wspólny generyczny „edytor menu RouterOS” — bliski surowemu Winboxowi, czego użytkownik nie chce; odrzucone.

## Szczegóły
- Wielowierszowy kod przez SSH: `MikroTikPortPlan.ToCli` zamienia znaki nowej linii, CR i tabulacji na sekwencje `\n`,
  `\r`, `\t` w cudzysłowie. Przez SSH limit 4000 znaków kodu (dłuższe — przez REST).
- `FormField.IsMultiline` — pole kodu w FormDialog (czcionka o stałej szerokości, Enter i Tab w polu).
- Nazwy nowych skryptów i zadań: litery, cyfry, `_ . -` (nazwa ze spacją psuje `on-event`). Zadanie dla skryptu o nazwie
  ze spacją dostaje `on-event=/system script run "nazwa"`.
- Interwał: składnia RouterOS (`1d`, `1h30m`, `00:05:00`, `1w2d 03:00:00`, `0` = jednorazowo); start: `startup` albo `HH:MM[:SS]`.
- CAPsMAN: wybierany wariant z punktami dostępowymi, inaczej pierwszy dostępny; brak wszystkich — komunikat, jak włączyć.
- Kontener: obraz `[rejestr/]nazwa[:tag]`, katalog bez `..`, interfejs z listy `/interface/veth`; bez rejestru w konfiguracji
  i bez hosta w nazwie obrazu — ostrzeżenie w formularzu (Docker Hub wymaga `registry-url=https://registry-1.docker.io`).
- Każda zmiana: potwierdzenie, zdarzenie `action` z nazwą użytkownika, ponowny odczyt.

## Decyzje własne (bez pytań — użytkownik prosił o samodzielną pracę)
Podział na trzy zakładki, edycja kodu tylko przez REST, brak edytora uprawnień, brak konfiguracji CAPsMAN od zera.
