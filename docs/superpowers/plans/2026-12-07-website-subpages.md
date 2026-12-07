# Strona rackline.pl — podstrony: plan wdrożenia

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Zastąpić jednostronicowy eksport narzędzia projektowego zwykłymi stronami HTML z podstronami Funkcje, Chmura,
Cennik, Pobierz, Dokumentacja, Kontakt, Prywatność, Regulamin i 404.

**Architecture:** Statyczne pliki w katalogu głównym repozytorium (GitHub Pages z main, ścieżka `.`). Każda podstrona to
`<folder>/index.html` z tym samym nagłówkiem i stopką; wspólne `assets/site.css` i `assets/site.js`. Oba języki w HTML
(`data-lang`), skrypt ukrywa drugi język i dociąga z API GitHub najnowsze wydanie (przyciski pobierania, lista zmian).

**Tech Stack:** HTML, CSS, czysty JS (bez bibliotek, bez budowania); Python 3 (`-I`) do sprawdzania; Chrome do renderu.

**Spec:** `docs/superpowers/specs/2026-12-07-website-subpages-design.md`

## Global Constraints
- Bez kroku budowania i bez zewnętrznych usług poza `api.github.com` (jak dziś); bez formularzy.
- Wygląd jak dziś: Plus Jakarta Sans / JetBrains Mono, kolory `#4f46e5` `#4338ca` `#101828` `#475467` `#eef2ff`,
  max-width 1200px, karty z promieniem 16–18px.
- Każdy tekst widoczny dla użytkownika w dwóch wersjach: `data-lang="pl"` i `data-lang="en"`.
- Repozytorium: `gekomod/Rackline`; strona wydań `https://github.com/gekomod/Rackline/releases`.
- Przycisk pobierania aplikacji nigdy nie wskazuje pliku z „server” w nazwie; MSI wg języka (`pl-PL.msi` / `en-US.msi`).
- Prywatność i Regulamin oznaczone „Projekt / Draft”, dane administratora puste (`[do uzupełnienia]` / `[to be completed]`).
- Chmura: „Wkrótce · opcjonalnie”; przycisk „Załóż konto” nieaktywny (nie prowadzi do rejestracji).
- Ścieżki w HTML względne do korzenia przez `/` (domena własna rackline.pl, więc `/assets/site.css` działa); `CNAME` bez zmian.

## Review Focus
- Wejście bez JS lub przy błędzie API GitHub: przyciski pobierania prowadzą do `…/releases/latest`, lista zmian pokazuje
  komunikat z linkiem „Wszystkie wydania” — sprawdzane w zadaniu 2 (`site_check.py`: `href` w HTML ≠ pusty) i w renderze zadania 6.
- Telefon 375 px: menu zwija się do przycisku, nic nie wystaje poza ekran — render w zadaniu 6 (`scrollWidth <= innerWidth`).
- Język przeglądarki angielski przy pierwszej wizycie: strona po angielsku; po wyborze PL zostaje PL na każdej podstronie — zadanie 6.
- Wydanie zawierające tylko pliki serwera / bez EXE: przycisk aplikacji nie bierze pliku serwera — test `pickApp` w zadaniu 2.
- Stare odnośniki `rackline.pl/#download` itp.: kotwice na stronie głównej przekierowują na podstrony — zadanie 3.

---

### Task 1: Zasoby i sprawdzarka

**Files:**
- Create: `assets/fonts/jakarta-latin.woff2` (z `845821ba…`), `assets/fonts/jakarta-latin-ext.woff2` (`0bf0e006…`),
  `assets/fonts/mono-latin.woff2` (`af091927…`), `assets/fonts/mono-latin-ext.woff2` (`3de8c624…`) — pliki zmienne,
  `font-weight: 400 800` (Jakarta) i `400 500` (Mono), zakresy unicode jak w eksporcie.
- Create: `assets/img/hero.png` (z `7c05f1ba…png`), `assets/img/vendors/<slug>.svg` dla 8 dostawców (ścieżki `d` z listy
  `vendors` w eksporcie, `viewBox="0 0 24 24"`, `fill` = kolor `c`), `assets/img/cloud.svg` (logo chmury: chmura z
  trzema kreskami serwera, gradient `#6366f1`→`#4338ca`), `assets/img/logo.svg` (kopia `docs/logo.svg`).
- Create: `tools/site_check.py`.

**Interfaces:**
- Produces: `python -I tools/site_check.py [root]` — kod 0 gdy OK, inaczej lista błędów. Sprawdza każdy `*.html` poza
  `docs/`, `src/`, `tests/`, `tools/`, `installer/`, `packaging/`: (1) każdy wewnętrzny `href`/`src` zaczynający się od
  `/` wskazuje istniejący plik lub folder z `index.html`; (2) każdy element z `data-lang="pl"` ma sąsiada (następne
  rodzeństwo) z `data-lang="en"`, i odwrotnie; (3) każda strona ma `<link href="/assets/site.css">`,
  `<script src="/assets/site.js" defer>`, `<header class="site-head">` i `<footer class="site-foot">`; (4) brak pustych `href`.

- [ ] **Step 1:** Napisz `site_check.py` (html.parser ze standardowej biblioteki) i uruchom na pustym zestawie stron —
  Run: `python -I tools/site_check.py .` Expected: błędy dla obecnego `index.html` (brak `site.css`, brak `site-head`).
- [ ] **Step 2:** Wyciągnij czcionki, zrzut, loga dostawców i narysuj `cloud.svg`; otwórz `cloud.svg` w Chrome i obejrzyj.
- [ ] **Step 3: Commit** `git add assets tools/site_check.py` → „Strona: zasoby i sprawdzarka podstron”.

### Task 2: Wspólny wygląd i skrypt

**Files:**
- Create: `assets/site.css`, `assets/site.js`, `assets/site.test.html` (strona testowa skryptu, nie linkowana).

**Interfaces:**
- Consumes: zasoby z zadania 1.
- Produces (klasy CSS używane przez wszystkie strony): `.site-head`, `.nav` (linki z `aria-current="page"` na bieżącej),
  `.lang-toggle` (przyciski `data-set-lang="pl|en"`), `.menu-btn`, `.wrap` (max 1200px), `.hero`, `.kicker`, `.section`,
  `.grid-2/3/4`, `.card`, `.card.soon` (przerywana ramka), `.badge`, `.badge.soon`, `.btn`, `.btn.primary`, `.btn.ghost`,
  `.btn[disabled]`, `.table`, `.faq details`, `.steps ol`, `.code` (Mono), `.changelog`, `.site-foot`.
- Produces (`site.js`, IIFE, eksport do testów jako `window.Rackline`):
  - `lang()` → `'pl'|'en'`: `localStorage['rackline-lang']`, inaczej `navigator.language` zaczyna się od `pl` → `pl`, inaczej `en`.
  - `setLang(l)`: zapisuje, ustawia `<html lang>` i `document.documentElement.dataset.lang`; CSS ukrywa
    `[data-lang]:not([data-lang=<l>])` przez `html[data-lang="pl"] [data-lang="en"]{display:none}` i odwrotnie.
  - `pickApp(assets, lang)` → `{exe, msi}`: tylko pliki bez `server` w nazwie; `exe` = `/setup.*\.exe$/i` lub `/\.exe$/i`;
    `msi` = `/pl-PL\.msi$/i` dla pl, `/en-US\.msi$/i` dla en, inaczej `/\.msi$/i`.
  - `pickServer(assets)` → lista `{key:'exe'|'deb'|'tar', asset}` wg `/server-setup.*\.exe$/i`, `/_amd64\.deb$/i`, `/linux-x64\.tar\.gz$/i`.
  - `parseNotes(body, pl)` → `[[tag,text]]` — przeniesiona bez zmian z eksportu (template.html, metoda `parseNotes`).
  - Wypełnianie: elementy `[data-dl="exe|msi|srv-exe|srv-deb|srv-tar"]` dostają `href` i nazwę/rozmiar w `[data-dl-name]`;
    `[data-ver]` dostaje `v<wersja>`; `[data-changelog]` dostaje 6 ostatnich wydań (bez draft/prerelease); błąd → komunikat
    PL/EN z eksportu. Bez JS: HTML ma `href="https://github.com/gekomod/Rackline/releases/latest"`.
  - `.menu-btn` przełącza klasę `open` na `.site-head`.

- [ ] **Step 1: Test** — `assets/site.test.html` ładuje `site.js` i wypisuje `PASS`/`FAIL` dla przypadków:
  `pickApp([{name:'Rackline-Server-Setup-3.19.0.exe'},{name:'Rackline-Setup-3.19.0.exe'}],'pl').exe.name === 'Rackline-Setup-3.19.0.exe'`;
  `pickApp([{name:'Rackline-Server-Setup-3.19.0.exe'}],'pl').exe === undefined`;
  `pickApp([{name:'Rackline-3.19.0-pl-PL.msi'},{name:'Rackline-3.19.0-en-US.msi'}],'en').msi.name.endsWith('en-US.msi')`;
  `parseNotes('## Poprawki\n- Naprawiono logowanie', true)` daje `[['fix','Naprawiono logowanie']]`;
  `lang()` przy pustym localStorage i `navigator.language='en-GB'` → `'en'` (podmiana przez `Object.defineProperty`).
- [ ] **Step 2:** Otwórz `site.test.html` w Chrome (lokalny `python -m http.server` w katalogu głównym) — Expected: FAIL (brak site.js).
- [ ] **Step 3:** Napisz `site.css` i `site.js`.
- [ ] **Step 4:** Odśwież test — Expected: same PASS.
- [ ] **Step 5: Commit** „Strona: wspólny wygląd i skrypt”.

### Task 3: Strona główna, nagłówek, stopka, 404

**Files:**
- Modify (przepisanie): `index.html`. Create: `404.html`.

**Interfaces:**
- Consumes: klasy i `data-*` z zadania 2.
- Produces: kanoniczny nagłówek i stopka — każde kolejne zadanie kopiuje je dosłownie, zmieniając tylko `aria-current`.
  Zakładki (kolejność): Funkcje `/funkcje/`, Chmura `/chmura/` (z ikoną `cloud.svg` 16px), Cennik `/cennik/`,
  Dokumentacja `/dokumentacja/`, Kontakt `/kontakt/`; po prawej przełącznik PL/EN i przycisk „Pobierz” `/pobierz/`.
  Stopka: kolumny Produkt (Funkcje, Chmura, Cennik, Pobierz), Pomoc (Dokumentacja, Kontakt, GitHub Issues), Prawne
  (Prywatność, Regulamin chmury, Licencja MIT → `https://github.com/gekomod/Rackline/blob/main/LICENSE`).

- [ ] **Step 1:** Run `python -I tools/site_check.py .` — Expected: błędy dla `index.html` i brak `404.html`… (sprawdź, że 404 brakuje: dodaj do sprawdzarki wymaganie `404.html` w korzeniu).
- [ ] **Step 2:** Napisz `index.html`: hero (badge `[data-ver]`, tytuł/podtytuł z eksportu `hero`, przyciski
  „Pobierz dla Windows” `[data-dl=exe]` i „Zobacz kod na GitHub”, linia „Windows 10 / 11 · bezpłatnie do 50 urządzeń”,
  `hero.png`), pas logo dostawców (8 SVG z podpisami), trzy kafle trybów (teksty `modes.cards` z eksportu; kafel
  Chmura z `cloud.svg`, `.card.soon`) z linkami „Pobierz aplikację” / „Pobierz serwer” `/pobierz/#serwer` /
  „Więcej o chmurze” `/chmura/`, sekcja 3 skrótów (Funkcje, Cennik, Dokumentacja). Skrypt inline w `<head>`:
  przekierowania starych kotwic `#features`→`/funkcje/`, `#screens`→`/funkcje/#zrzuty`, `#download`→`/pobierz/`,
  `#server`→`/pobierz/#serwer`, `#pricing`→`/cennik/`, `#faq`→`/dokumentacja/#faq`, `#changelog`→`/dokumentacja/#zmiany`.
- [ ] **Step 3:** `404.html`: nagłówek, „Nie ma takiej strony / Page not found”, linki do strony głównej i Pobierz.
- [ ] **Step 4:** Run `python -I tools/site_check.py .` — Expected: błędy tylko o linkach do jeszcze nieistniejących podstron.
- [ ] **Step 5: Commit** „Strona: nowa strona główna i 404”.

### Task 4: Funkcje, Chmura, Cennik, Pobierz

**Files:**
- Create: `funkcje/index.html`, `chmura/index.html`, `cennik/index.html`, `pobierz/index.html`.

**Interfaces:**
- Consumes: nagłówek/stopka z zadania 3, `data-dl` z zadania 2.

- [ ] **Step 1:** `funkcje/`: 6 funkcji (`features.items` z eksportu) + sekcja `#zrzuty` z 4 zrzutami
  (`/docs/screenshots/overview|devices|console|backups.png`, podpisy `screens.tabs`) jako siatka (bez przełączania kart).
- [ ] **Step 2:** `chmura/`: duże `cloud.svg`, badge „Wkrótce · opcjonalnie / Coming soon · optional”; sekcje:
  „Dla kogo” (tekst karty Chmura z eksportu), „Jak to działa” — 3 kroki: zakładasz konto firmy e-mailem z kodem
  potwierdzającym; aplikacja łączy się z chmurą tak jak z własnym serwerem; kolektor w sieci firmy odpytuje urządzenia
  i robi kopie konfiguracji (chmura sama nie łączy się z Twoimi urządzeniami); „Dane oddzielone” — każda firma ma osobną,
  zaszyfrowaną bazę i własny klucz; „Bez zamykania drzwi” — przeniesienie bazy z/do chmury w obie strony, eksport w
  każdej chwili, usunięcie konta z 30 dniami na zmianę zdania; przycisk „Załóż konto” `disabled` z dopiskiem „rejestracja
  ruszy wraz z wydaniem chmury”; linki do Regulaminu i Prywatności.
- [ ] **Step 3:** `cennik/`: 3 plany z eksportu (`pricing.plans`, ceny PL `0 zł / 4 zł / Wycena`, EN `$0 / $1 / Custom`),
  przyciski: Customer → `/pobierz/`, Pro → `/pobierz/`, Master → `/kontakt/`; pod spodem 2 pytania z FAQ o licencję i open-source.
- [ ] **Step 4:** `pobierz/`: karta aplikacji (`[data-dl=exe]`, `[data-dl=msi]`, SHA w `[data-sha]`, tabela wymagań
  `req.rows`), sekcja `#serwer` (`dlTitle`, 3 pliki `[data-dl=srv-exe|srv-deb|srv-tar]`), przy każdym krótka instrukcja
  w `.code`: Windows — uruchom kreator, usługa „Rackline Server”, port 5443; Debian/Ubuntu — `sudo apt install ./rackline-server_*_amd64.deb`;
  Docker — `docker run -d --name rackline -p 5443:5443 -v rackline-data:/var/lib/rackline ghcr.io/gekomod/rackline-server`
  (sprawdź port, obraz i ścieżki z `packaging/` i `DEVELOPERS.md` przed wpisaniem; jeśli obrazu w rejestrze nie ma —
  instrukcja `docker build` z `packaging/docker`), link „Wszystkie wydania”.
- [ ] **Step 5:** Run `python -I tools/site_check.py .` — Expected: błędy tylko o `dokumentacja/`, `kontakt/`, `prywatnosc/`, `regulamin/`.
- [ ] **Step 6: Commit** „Strona: Funkcje, Chmura, Cennik, Pobierz”.

### Task 5: Dokumentacja, Kontakt, Prywatność, Regulamin

**Files:**
- Create: `dokumentacja/index.html`, `kontakt/index.html`, `prywatnosc/index.html`, `regulamin/index.html`.

- [ ] **Step 1:** `dokumentacja/`: „Pierwsze kroki” (4 kroki: instalacja, pierwsze urządzenie/skan podsieci, poświadczenia
  w sejfie, alerty), „Tryby pracy” (lokalnie / serwer / chmura, link do Pobierz#serwer), `#faq` — 7 pytań z eksportu w
  `<details>`, `#zmiany` — `[data-changelog]` + link „Wszystkie wydania”, link do `DEVELOPERS.md` na GitHubie.
- [ ] **Step 2:** `kontakt/`: 3 karty — Błędy i propozycje → `https://github.com/gekomod/Rackline/issues/new/choose`,
  Pytania → `https://github.com/gekomod/Rackline/discussions`, Kod i pull requesty → repozytorium; dopisek o planie
  Master („napisz w Discussions, kategoria Q&A”). Bez e-maila i formularza.
- [ ] **Step 3:** `prywatnosc/`: baner „Projekt — dokument zostanie uzupełniony przed uruchomieniem chmury”; sekcje:
  Administrator (`[do uzupełnienia]` nazwa, adres, kontakt), strona www (bez cookies i analityki; przeglądarka pobiera
  dane wydań z api.github.com; hosting GitHub Pages), aplikacja i własny serwer (dane zostają u użytkownika, nic nie
  wysyłamy), chmura (dane konta: e-mail, nazwa firmy, hasło jako skrót; dane firmy w osobnej zaszyfrowanej bazie;
  e-maile z kodem; usunięcie konta — 30 dni, potem trwałe), prawa RODO (dostęp, sprostowanie, usunięcie, przeniesienie
  — eksport w aplikacji, skarga do PUODO), kontakt `[do uzupełnienia]`.
- [ ] **Step 4:** `regulamin/`: ten sam baner; sekcje: usługodawca `[do uzupełnienia]`, definicje, zakładanie konta
  (potwierdzenie e-mailem), obowiązki użytkownika (legalny sprzęt, poświadczenia), dostępność (bez gwarancji SLA w planach
  bez umowy), płatności (wg Cennika; `[do uzupełnienia]`), blokada konta (naruszenia), usunięcie i eksport danych,
  reklamacje (przez Kontakt), zmiany regulaminu, prawo właściwe polskie.
- [ ] **Step 5:** Run `python -I tools/site_check.py .` — Expected: `OK`, kod 0.
- [ ] **Step 6: Commit** „Strona: Dokumentacja, Kontakt, Prywatność, Regulamin”.

### Task 6: Render i poprawki

- [ ] **Step 1:** `python -m http.server 8765` w korzeniu worktree; w Chrome każda strona (10) w PL i EN przy 1280 px i
  375 px: zrzut ekranu i `document.documentElement.scrollWidth <= innerWidth` → Expected: true wszędzie, brak błędów w konsoli.
- [ ] **Step 2:** Pierwsza wizyta z `localStorage` wyczyszczonym: `/` po angielsku przy `navigator.language` en (sprawdź
  przez `localStorage.removeItem` + odczyt `Rackline.lang()`); wybór PL → `/pobierz/` po polsku.
- [ ] **Step 3:** Na `/pobierz/` i `/`: `href` przycisku aplikacji to plik bez „server” z najnowszego wydania;
  stare adresy `/#download` i `/#pricing` przechodzą na podstrony.
- [ ] **Step 4:** Poprawki z renderu, `site_check.py` → OK, **Commit** „Strona: poprawki po renderze”.
