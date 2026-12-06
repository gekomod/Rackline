# Rackline 3.17 — wielojęzyczność (PL + EN)

## Cel
Interfejs Rackline po angielsku dla klientów spoza Polski, bez zmiany wyglądu i zachowania polskiej wersji.

## Zakres
- Języki: polski (źródłowy) i angielski. Kolejne języki = kolejny folder `Assets/i18n/<kod>/`.
- Wybór: Ustawienia → Ogólne → „Język · Language” (Automatycznie / Polski / English). Automatycznie: polski dla polskiego
  Windows, inaczej angielski. Zmiana po ponownym uruchomieniu (bez przeładowania widoków na żywo).
- Poza zakresem: tłumaczenie danych użytkownika i danych z urządzeń, instalator (MSI ma już pl-PL i en-US), dokumentacja.

## Podejścia
1. **Polski tekst jako klucz + słowniki JSON (wybrane).** `L.T("…")` w C#, automatyczne tłumaczenie dosłownych tekstów XAML
   przy załadowaniu. Najmniej zmian w ~600 atrybutach XAML i ~1800 literałach C#; polski UI renderuje się identycznie,
   brak klucza degraduje się do polskiego. Koszt: zmiana polskiego tekstu wymaga zmiany klucza w JSON (pilnuje test).
2. Pliki .resx z identyfikatorami i `x:Static` w XAML — standard .NET, ale przepisanie każdego atrybutu XAML i każdego literału
   na identyfikator, ryzyko regresji polskiego UI, nieczytelny kod.
3. Przeładowanie na żywo (DynamicResource / INotifyPropertyChanged na tłumaczeniach) — dużo pracy dla rzadkiej czynności.

## Projekt
- `Infrastructure/Localization.cs`: `L` (język, słownik, `T(string)`, `T($"…")` przez interpolated string handler — klucz z `{0}`…),
  `TrConverter`, `XamlTranslator` (Loaded: TextBlock/Run, TextBox Tag/ToolTip, Window.Title; domyślny DataTemplate `string`).
  Wszystko aktywne tylko dla języka innego niż polski.
- Identyfikatory porównywane w kodzie zostają po polsku; tłumaczone tylko na ekranie.
- `Fmt.Pl` po angielsku: tłumaczenie formy pojedynczej albo mnogiej.
- Dane przykładowe tworzone w języku Windows (`L.SetLanguage(null)` przed `LocalStore`).
- Test pokrycia: każdy klucz z `L.T`, `Fmt.Pl` i dosłownych tekstów XAML ma tłumaczenie; znaczniki `{n}` zgodne.
