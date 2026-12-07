# Strona rackline.pl — podział na podstrony

## Po co
Strona główna ma już dziewięć sekcji jedna pod drugą (start, sprzęt, funkcje, zrzuty, pobieranie, serwer, cennik, FAQ,
lista zmian) i robi się nieczytelna. Dochodzi chmura Rackline, a z nią rejestracja, regulamin i polityka prywatności.
Każda rzecz ma mieć własną podstronę z prostym adresem do wysłania komuś (`rackline.pl/pobierz/`, `rackline.pl/chmura/`).

## Cele
- Krótka strona główna: czym jest Rackline, zrzut ekranu, loga obsługiwanego sprzętu, trzy sposoby pracy
  (Lokalnie / Własny serwer / Chmura) z linkami dalej.
- Podstrony: **Funkcje** (funkcje + zrzuty), **Chmura** (logo chmury, „opcjonalna — nie wymagana”, jak działa kolektor
  i rozdzielenie danych firm, stan „Wkrótce”), **Cennik**, **Pobierz** (aplikacja, serwer Windows / Linux / Docker,
  krótka instrukcja instalacji przy każdym), **Dokumentacja** (pierwsze kroki, FAQ, lista zmian), **Kontakt**
  (GitHub: Issues — błędy i propozycje, Discussions — pytania), **Prywatność**, **Regulamin chmury**, strona **404**.
- Wspólny nagłówek z zakładkami i przełącznikiem PL/EN oraz wspólna stopka na każdej podstronie.
- Wszystko, co dziś działa, zostaje: przełącznik języka (zapamiętany), przycisk pobierania z najnowszego wydania GitHub
  (aplikacja bez plików serwera, MSI według języka), linki serwera, loga dostawców.

## Poza zakresem / antycele
- Bez generatora stron i bez kroku budowania — GitHub Pages wystawia folder z main jak dziś.
- Bez formularzy i usług zewnętrznych (kontakt wyłącznie przez GitHub).
- Przycisk „Załóż konto w chmurze” nie prowadzi jeszcze do rejestracji (chmura „Wkrótce”).
- Nie zmieniamy wyglądu na nowy — ta sama kolorystyka, czcionki i karty co dziś.

## Podejścia
- A. Zakładki w jednym pliku (`#pobierz`) — najmniej pracy, ale jedna strona dla Google i plik dalej rośnie.
- **B. Osobne strony ze wspólnymi plikami — wybrane.** Prawdziwe adresy, każda podstrona osobno w wyszukiwarce,
  wspólne `assets/` w pamięci podręcznej przeglądarki.
- C. Generator (Astro / Hugo) — wygodny, ale dodaje narzędzie i krok budowania; za dużo na kilka podstron.

## Jak (B)
- Obecny `index.html` to eksport narzędzia projektowego (własny skrypt wykonawczy, zasoby w base64). Zostaje
  przepisany na zwykły HTML + jeden `assets/site.css` + jeden mały `assets/site.js` (język, menu na telefonie, pobieranie
  z API GitHub). Zasoby z eksportu wyciągnięte do `assets/` (czcionki woff2, zrzut ekranu PNG); loga dostawców jako SVG.
- Układ plików: `index.html`, `funkcje/`, `chmura/`, `cennik/`, `pobierz/`, `dokumentacja/`, `kontakt/`, `prywatnosc/`,
  `regulamin/` (każdy z `index.html`), `404.html`, `assets/`. `CNAME` bez zmian.
- Język: obie wersje tekstu w HTML (`data-lang="pl|en"`), przełącznik ukrywa drugą; wybór w `localStorage`, domyślnie
  według języka przeglądarki (moja decyzja: jedna strona na adres, bez osobnych `/en/`).
- Logo chmury: prosty znak SVG w kolorach Rackline, używany na stronie Chmura, w kafelku na stronie głównej i w zakładce.
- Prywatność i Regulamin: treść robocza oznaczona „projekt”, z polami administratora do uzupełnienia; publikowane
  przed otwarciem rejestracji w chmurze.
- Sprawdzenie: każda podstrona renderowana w przeglądarce (PL i EN, szerokość telefonu i komputera), linki wewnętrzne
  bez 404, przycisk pobierania wskazuje aplikację, nie serwer.

## Zostawione wykonawcy
Teksty skrócone na stronie głównej, dokładny podział treści FAQ / dokumentacji, kształt logo chmury, kolejność zakładek.
