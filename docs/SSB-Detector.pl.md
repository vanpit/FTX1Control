# Detektor SSB

## Architektura

Detektor rozdziela przygotowanie widma, podstawową klasyfikację krawędzi i kształtu,
opcjonalną kontekstową detekcję emisji przylegających, selekcję/NMS kandydatów,
stabilizację nośnych oraz opcjonalną analizę czasowo-częstotliwościową.
Klasyfikacja nie zmienia wzmocnienia RF odbiornika.

## Parametry klasyfikacji

- **Czułość** łagodzi kryteria krawędzi, SNR, asymetrii, przecieku i dopasowania.
- **Historia widma** stabilizuje agregację, ale spowalnia reakcję po przerwach w mowie.
- **Mediana i percentyle P70/P75/P80/P90** sumarycznie opisują rozkład próbek;
  średnia mocy liniowej przedstawia energię i jest bardziej podatna na impulsy.
- **Minimalna i maksymalna szerokość nominalna** ograniczają zakres szerokości
  testowany przy krawędzi; różnią się od rzeczywistej zajętości widma.
- **Wyrazistość krawędzi, asymetria i przeciek** oceniają początek pasma,
  kształt USB/LSB i energię poza pasmem głównym.
- **Detekcja przylegających emisji** jest kontekstowa i nie zastępuje ani nie
  obniża podstawowych progów.
- **Eksperymentalna czułość** oblicza
  `EffectiveLevelScore = LevelScore ^ LevelExponent`; zapamiętane wartości nie
  działają po wyłączeniu modułu.
- **Tłumienie/separacja** usuwa duplikaty już poprawnie sklasyfikowanych
  kandydatów w NMS i jest oddzielne od odrzucenia klasyfikatora.
- **Śledzenie i podtrzymanie** rozdzielają nową detekcję, aktualizację śladu,
  podtrzymanie, stabilizację kierunkową i relokację krawędzi.

## Presety czułości

Preset czułości zmienia wyłącznie czułość detekcji, wyrazistość krawędzi,
asymetrię, tolerancję przecieku i eksperymentalną czułość. Nie zmienia historii
widma, agregacji FFT, szerokości pasma, detekcji kontekstowej, NMS, śledzenia,
offsetu nośnej, rastra ani ustawień analizy czasowej.

- Selektywny: 25, 4 dB, 3 dB, 45%.
- Zrównoważony: 50, 3 dB, 2 dB, 60%; odpowiada domyślnym wartościom projektu.
- Wysoka czułość: 80, 2.5 dB, 1.5 dB, 70%.
- Słabe sygnały (DX): 100, 2 dB, 1.5 dB, 75%, wykładnik 0.75 i próg dopasowania 0.15.

Presety są rozpoznawane z wartości i nie wymagają osobnego zapisu nazwy.
Niepasujące wartości pokazują Własny.

## Presety analizy czasowo-częstotliwościowej

Preset czasowy zmienia wyłącznie historię, okno, nakładanie, próbkowanie,
agregację, rozdzielczość, tolerancję częstotliwości i kryteria potwierdzeń.
Nie zmienia trybu analizy (Wyłączona, Tylko diagnostyka lub Dodatkowe detekcje),
parametrów klasyfikacji podstawowej ani warstw diagnostycznych. Analiza czasowa
wykorzystuje również współdzielone parametry podstawowe i ogólną czułość.

## Warstwy diagnostyczne

Warstwy widma, kształtu, poziomu i dopasowania, kontekstu, selekcji, śledzenia
oraz analizy czasowej pozostają niezależnie dostępne. Preset zmienia tylko
`SsbDiagnosticLayers`; nigdy nie zmienia opcji detektora, workera ani historii.

Wybór widoku bazowego jest osobny od warstw dodatkowych. Krzywe dBFS przedstawiają
poziom fizyczny, kontrasty dB — różnicę, oceny znormalizowane — heurystyki,
mnożnik przecieku równy 1 oznacza brak kary, a potwierdzenia są licznikami.
Brak danych modułu nie jest interpretowany jako wartość zero.

## Scenariusze diagnostyczne

- **Pominięcie słabej emisji:** włącz `EdgeScore`, `OnsetScore`, `OccupiedScore`,
  `LevelScore`, `EffectiveLevelScore`, `BaselineMatchScore` i `MatchScore`;
  obserwuj wyrazistość krawędzi, poziom i próg dopasowania.
- **Nieprawidłowa nośna:** włącz `Tracks`, `StabilizationBlocked`, `Regions`
  i `EdgeScore`; sprawdź offset, raster i odzysk śladu.
- **Łączenie emisji sąsiednich:** włącz warstwy kontekstowe i `Regions`;
  obserwuj lokalny szum, obszary energii i separację.
- **Wiele kandydatów:** włącz `BeforeSelection`, `ClassificationRejected`,
  `NmsRejected` i `Accepted`; rozróżnij odrzucenie klasyfikatora od NMS.
- **Dryf detekcji:** włącz ślady i stabilizację; sprawdź podtrzymanie i siłę
  kierunkową. Zachowano istniejące działanie siły zero.
- **Szerokopasmowe zakłócenie w analizie czasowej:** użyj trybu diagnostycznego
  i obserwuj `TemporalScore`, pewność i stabilność częstotliwości.
  To znane ograniczenie.
- **Worker nie nadąża:** obserwuj zapełnienie kolejki, oczekiwanie i czas analizy,
  pominięte okna oraz nieaktualne wyniki. Rozdzielczość i częstotliwość można
  dostrajać bez zmiany mechanizmu zbierania danych.
