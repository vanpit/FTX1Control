# Detektor SSB

## Architektura

Detektor rozdziela przygotowanie widma, podstawową klasyfikację krawędzi i kształtu,
opcjonalną kontekstową detekcję emisji przylegających, selekcję/NMS kandydatów,
stabilizację nośnych oraz opcjonalną analizę czasowo-częstotliwościową.
Klasyfikacja nie zmienia wzmocnienia RF odbiornika.

[Analiza harmoniczna HCE](./SSB-Harmonic-Carrier.pl.md) działa po klasyfikacji
i stabilizacji. Udostępnia osobną ocenę mowy i opcjonalnie uściśla częstotliwość
nośnej przed zaokrągleniem do rastra.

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

## Zakresy detekcji

Opcja **Ogranicz zakres detekcji do zakresu SSB IARU Region 1** jest domyślnie
wyłączona. Po włączeniu filtruje publikowane detekcje podstawowe i czasowe,
w tym znaczniki panoramy i SSB SEEK. Istniejące wyniki poza zakresem znikają
natychmiast. Pełne widmo i wodospad SDR pozostają widoczne. Obecna lokalna
lista segmentów obejmuje HF; detekcje poza nią są odrzucane. Ograniczenie
stosuje się, gdy co najmniej połowa oszacowanego pasma emisji znajduje się
w uwzględnianych segmentach; nie potwierdza krajowych uprawnień nadawczych.

Po włączeniu maski wąskopasmowe są wyszukiwane i utrzymywane tylko w pobliżu
tych segmentów, z marginesem na kontekst widmowy detektora. Analiza stałej
energii pomija emisje, które nie spełniają tego samego kryterium pokrycia
pasma. Wyłączenie opcji przywraca filtrowanie całego widma.

## Lista detekcji OSD

Dodatkowa lista detekcji zmienia wyłącznie prezentację. Korzysta z aktualnych,
zaakceptowanych wyników detektora, zachowuje ich oryginalne wartości i nie
zmienia klasyfikatora, znaczników wodospadu, diagnostyki ani SSB SEEK. Można ją
sortować rosnąco według częstotliwości albo malejąco według
`SignalToNoiseDb`. Opcjonalny limit najpierw wybiera najsilniejsze wyniki, a
następnie stosuje wybrany porządek prezentacji. Nieprawidłowe SNR są traktowane
jak najsłabsze, a częstotliwość rozstrzyga remisy. Sortowanie siłowe stosuje
prezentacyjną histerezę 1,5 dB, aby ograniczyć przeskakiwanie wierszy.

Opcja **Ogranicz detekcje do pasm amatorskich (HAM)** jest domyślnie włączona.
Sprawdza wynikową częstotliwość strojenia każdej detekcji względem lokalnych,
półotwartych zakresów Regionu 1:
135,7–137,8 kHz, 472–479 kHz, 1,810–2,000 MHz, 3,500–3,800 MHz,
5,3515–5,3665 MHz, 7,000–7,200 MHz, 10,100–10,150 MHz, 14,000–14,350 MHz,
18,068–18,168 MHz, 21,000–21,450 MHz, 24,890–24,990 MHz, 28,000–29,700 MHz,
50–54 MHz, 70–70,5 MHz, 144–146 MHz i 430–440 MHz. Aplikacja obsługuje
strojenie poniżej 1 GHz, dlatego wyższe pasma amatorskie nie są uwzględnione.

Oficjalna [strona planowania pasm VHF i wyższych IARU Region 1](https://www.iaru-r1.org/about-us/committees-and-working-groups/vhf-uhf-shf-committee-c5/vhf-up-bandplanning/)
wskazuje aktualne plany Regionu 1 dla 50, 70 i 144 MHz oraz plan UHF. Strona
została zaktualizowana 19 września 2026 r. i odsyła do [VHF Handbook 10.03](https://www.iaru-r1.org/wp-content/uploads/2026/02/VHF_Handbook_V10_03_final.pdf).
Strona planu UHF zastrzega, że szczegóły 432 MHz nadal opierają się na starszym
wydaniu podręcznika. Pasmo 60 m pochodzi z [planu HF IARU Region 1](https://www.iaru-r1.org/wp-content/uploads/2021/06/hf_r1_bandplan.pdf),
obowiązującego od 16 października 2020 r.

To orientacyjne zakresy Regionu 1, a nie gwarancja krajowej alokacji ani
uprawnień do nadawania. Dostęp do 60 m podlega przepisom krajowym, dostępność
4 m zależy od kraju, a zakres 50–54 MHz nie jest jednolity. Filtr HAM działa
niezależnie od filtrowania segmentów DIGI; żaden z filtrów nie zmienia wyników
detektora, znaczników wodospadu, diagnostyki ani SSB SEEK.

Oddzielny filtr DIGI wykorzystuje lokalne segmenty tego samego planu HF.
Wyklucza segmenty z wyraźnym zakazem SSB, a następnie — zależnie od ustawienia —
segmenty wąskopasmowe DIGI i preferowane dla DIGI. Emisja jest pomijana dopiero,
gdy wykluczone segmenty obejmują co najmniej połowę oszacowanego zajętego pasma;
nakładające się zakresy są liczone jako suma zbiorów, bez podwójnego naliczania.
Granice dotyczą emitowanego widma, a nie wytłumionej nośnej. Przy braku granic
detektora szacunek wykorzystuje nośną, szerokość pasma (lub wartość zastępczą
2700 Hz) i kierunek USB/LSB. Jest to operatorski filtr pomocniczy, nie dowód
rodzaju modulacji sygnału. Aplikacja nie pobiera danych bandplanu podczas pracy.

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
