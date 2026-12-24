# HCE: czy w sygnale jest informacja o nośnej? — 24.12.2026

**Decyzja: nie luzować produkcyjnego LOCKED, nie łączyć A+C.** Zostawić ekstrakcję harmoniczną jako źródło hipotez. Problem nie sprowadza się do rozdzielczości w hercach. Najpierw tracimy czas mowy i część widma; później krótkie okno dowodów potrafi bardzo pewnie wybrać niewłaściwy numer zęba. Dłuższy odcinek tej samej wypowiedzi często zawiera informację, której nie ma w bieżącym oknie. Audio odbiornika nie usuwa tej niejednoznaczności.

**Najmocniejsze rozróżnienia:**

1. Wśród 610 okien mowy na antenie tylko 245 miało w pobliżu analizę standardowej ścieżki. W czterech wybranych fragmentach — ani jednego. Żadna zmiana progu LOCKED nie odzyska okna, które nie weszło do HCE.
2. Przy ciągłym podaniu tych samych emisji do ekstraktora C zmiana punktu odniesienia wraz z granicami pasma dała **150 vs 29** świeżych blokad w mowie. Przy stałych granicach i tych samych dwóch punktach odniesienia: **71 vs 71**. To kontrola wpływu wycinka widma, nie dowód, że jedno przesunięcie jest poprawne.
3. Na nowym materiale ze znaną RF luźna akceptacja produkcyjnego maksimum dała **63/187 decyzji z błędem >20 Hz**, w tym 26 zgodnych z niezerowym aliasem F0 z WAV. Przy 16 s agregacji i przewadze ≥20% wynik P mieścił się w ±20 Hz w 19/19 i 18/18 zaakceptowanych prób, ale przy 6 s było już 2/11 i 1/14 błędów. To nie jest bezpieczna reguła online.
4. W rzeczywistym równoczesnym odbiorze na 3,715 MHz LSB zarejestrowano wspólne tło, **bez potwierdzonej mowy**. Odstęp czasowy i względne przesunięcie widma można zmierzyć; skuteczności FTX‑1 na mówiącej stacji z tej próby wyprowadzić nie można. Na tym tle prosty ACF40 zgłosił 17 blokad w PCM z FTX‑1 i zero w demodulacji programowej.

## Co dokładnie porównano

Oznaczenia **algorytmów**: P = produkcyjna polityka domyślna Baseline + ekstraktor pikowy, bez opcjonalnych zmiennych eksperymentalnych. A = te same piki i fitter + eksperymentalne Stationary z poprzedniego [raportu](HCE-Extraction.pl.md). C = projekcja widma, D = autokorelacja widma, oba ze Stationary. Małe c/d = pominięcie całego wywołania ekstraktora pików, jego cech oraz bramki eligible. T/U = osobna ablacja kryteriów A/C, nigdy połączenie ekstraktorów. **Tory** to RF (A z pytania), IQ→PCM (B) i FTX→PCM (C); np. „B/C” oznacza ekstraktor C na programowo zdemodulowanym PCM. Nie porównuję eksperymentalnego Stationary jako rzekomego domyślnego HCE.

Instrumentacja dotyczy wyłącznie jednorazowej kopii kodu w katalogu testowym. Weryfikacja z archiwalnym ABCD: 31 446 zgodnych zestawów ID, czasu, wszystkich zwróconych grzebieni, decyzji LOCKED i RF blokady (A/C/D × 10 482). Zegar replay 25 Hz, analiza ok. 10 Hz; okna 32768/500 kS/s, Hann 65,536 ms, 15,26 Hz/bin. Bez zwrotnego wpływu na detektor; limit kosztu wyłączony w replay. Zapis dotyczy wyboru przed rastrem. Testy nie zmieniają produkcyjnych parametrów ani danych treningowych.

## 10 indywidualnych emisji LSB

Trzy nagrania RSPdxR2 z katalogu [IQ](../bin/HCE-IQ-2026-12-24/): I = 115430961, II = 115944954, III = 120417229. Skan LSB 7060–7200 kHz co 500 Hz, audio 250–2920 Hz, Silero VAD ONNX 8 kHz co 32 ms, bez informacji HCE. Wybrano wyraźne fragmenty z wysokim prawdopodobieństwem mowy i energią ponad tłem; nie wybierano według powodzenia LOCKED. To **10 odcinków na 7 kanałach**, nie dowód na 10 różnych nadawców. Ocena słyszalności jest instrumentalna, nie ręczna transkrypcja. Kanał skanu to etykieta, nie wzorzec RF.

SNR* = 10 log10(P/P10−1), P z 200 ms, P10 z całego zapisu na tym kanale, dolne ograniczenie −20 dB. Obejmuje możliwe QRM i błąd tła. Najpierw <2 dB = cisza/tło, następnie >65% energii w jednym binie = ton, następnie VAD ≥0,65 = mowa, reszta = inne (również zakłócenia, spółgłoski, niepewne fragmenty). Brak okien spełniających osobny próg tonu w tej dziesiątce. Nie utożsamiam „inne” z potwierdzonym QRM. M/C/I = mowa/cisza/inne w oknach. „Wejście” = liczba okien mowy z analizą detektora ±65 ms i ±550 Hz; pomiar pokrycia, nie przypisanie 1:1. Pozostałe kolumny: mediana/P90 SNR* mowy, lokalne maksima wygładzonej obwiedni względem kanału, liczba grzebieni top 1 P w mowie / mediana F0. Wykresy i zestawienie P dotyczą kontrolowanego wejścia +137 Hz, a nie prawdziwej nośnej.

| Odcinek | IQ, czas s | kHz | M/C/I | Wejście | SNR* dB | Obwiednia Hz | P: n / F0 Hz |
|---|---|---:|---:|---:|---:|---|---:|
| [E01](../bin/HceAudit/report/E01.png) | I 16–36 | 7148 | 119/51/30 | 48 | 5,4/8,8 | 438, 148, 1979 | 86 / 169 |
| [E02](../bin/HceAudit/report/E02.png) | I 89–97 | 7168,5 | 36/25/19 | 15 | 10,9/14,9 | 446, 1163, 1941 | 13 / 193 |
| [E03](../bin/HceAudit/report/E03.png) | I 90–101 | 7189 | 50/36/24 | 0 | 10,1/12,6 | 545, 1643 | 38 / 186 |
| [E04](../bin/HceAudit/report/E04.png) | I 134–140 | 7090 | 26/27/7 | 0 | 9,0/11,1 | 406, 1810 | 17 / 139 |
| [E05](../bin/HceAudit/report/E05.png) | II 0–9 | 7196 | 55/24/10 | 0 | 10,2/11,9 | 419, 1075, 1380 | 41 / 169 |
| [E06](../bin/HceAudit/report/E06.png) | II 92–99 | 7113 | 29/31/10 | 3 | 10,3/12,4 | 411, 1831, 1312 | 20 / 169 |
| [E07](../bin/HceAudit/report/E07.png) | II 71–96 | 7148 | 134/76/40 | 86 | 6,1/9,1 | 454, 148, 2437 | 104 / 173 |
| [E08](../bin/HceAudit/report/E08.png) | II 67–76 | 7168,5 | 54/33/3 | 30 | 9,8/12,6 | 476, 1850 | 31 / 172 |
| [E09](../bin/HceAudit/report/E09.png) | III 0–11 | 7127 | 67/27/15 | 63 | 8,2/9,8 | 419, 2784, 2296 | 55 / 159 |
| [E10](../bin/HceAudit/report/E10.png) | III 62–70 | 7168,5 | 40/26/14 | 0 | 9,0/13,1 | 247, 1834, 1239 | 20 / 180 |

**Jak czytać dowody.** Na wykresach od góry: SNR* i segmentacja, widmo i piki P, F0 P/c/d, wszystkie kopie trzech grzebieni P (niebieski/pomarańczowy/zielony; blade odcięte przez próg jakości 82%; czarne znaczniki = standardowa baza), mapy dowodów P i C z najlepszą i drugą RF. Każda mapa ma własną skalę. Osie RF są względem kanału. Absolutne RF wszystkich kandydatów i ich rangi są w [aliases.csv](../bin/HceAudit/report/aliases.csv); piki w [peaks.csv](../bin/HceAudit/report/peaks.csv), dopasowania ±15 Hz do najlepszego grzebienia w [teeth.csv](../bin/HceAudit/report/teeth.csv). To wszystkie hipotezy dopuszczone przez zakres AliasRange z maksymalnie trzech zwróconych dopasowań, nie surowe propozycje odrzucone wewnątrz fittera. Numer zęba jest względny. [Obwiednie](../bin/HceAudit/report/envelopes.csv) uśredniono w mocy i wygładzono σ=4 biny.

W tabeli poniżej sumuję rzeczywiste tablice dowodów P w momentach mowy, bez kasowania historii przy pauzach. Są to zachodzące na siebie historie 3 s, nie niezależne głosy. Drugi punkt = najwyższy bin poza ±20 Hz, q = jego wynik / wynik lidera. S/R = okna z bieżącym zwycięzcą ±20 Hz od maksimum sumy, przewagą ≥20% i ≥5 wsparciami / ile z nich P odrzucił. To **retrospektywna** diagnoza, nie reguła dostrajania. P/C = świeże blokady w mowie, nie epizody. Ostatnia kolumna: najczęstsze współwystępujące weta P w całej mowie odcinka.

| ID | Lider / konkurent RF Hz | q | S/R | P/C | Co blokuje i jak czytać wynik |
|---|---|---:|---:|---:|---|
| E01 | 7148005 / 7148155 | 0,54 | 43/43 | 0/28 | przewaga 94, świeże wsparcie 79; powtarzalny lider także w E07 |
| E02 | 7168731 / 7168549 | 0,39 | 29/27 | 2/1 | świeże 28, konsensus 18; mało grzebieni mimo dobrego SNR |
| E03 | 7189005 / 7189183 | 0,66 | 16/15 | 1/9 | przewaga 44, wynik 31; bez wymuszenia brak analizy |
| E04 | 7089997 / 7090135 | 0,56 | 14/14 | 0/0 | przewaga 24, konsensus 23; krótka mowa, brak potwierdzenia między bazami |
| E05 | 7195999 / 7196143 | 0,86 | 8/8 | 0/23 | przewaga 52, konsensus 45; silny konkurent P, lepsza separacja C (q=0,49) |
| E06 | 7112999 / 7113129 | 0,33 | 28/22 | 6/8 | świeże 14, czas/liczba 8; stabilny wynik, w realnym torze prawie brak wejścia |
| E07 | 7148005 / 7148157 | 0,46 | 51/51 | 0/51 | przewaga 121, konsensus 120; agregat powtarza E01, krótkie wyniki nie |
| E08 | 7168735 / 7169119 | 0,54 | 19/19 | 0/8 | konsensus 47, wynik 44; realna ścieżka C dała 7168732 Hz |
| E09 | 7127003 / 7127155 | 0,49 | 36/36 | 0/22 | konsensus 51, przewaga 44; dobra dostępność okien, problem nie w samym detektorze |
| E10 | 7168733 / 7168909 | 0,70 | 25/25 | 0/0 | konsensus 40, świeże 34; zgodność z E02/E08 nie dowodzi wzorca |

Uderzająca jest powtarzalność okolicy 7 168 73x Hz, **nie** 7 168 500 Hz. Nie wolno wyznaczać błędu względem rastra. W P 260/269 opisanych powyżej silnych okien nie otrzymało blokady, lecz test znanej RF pokazuje, że stabilny alias również spełnia podobne warunki. W E06 dwa położenia pasma dają 12 zgodnych prostych akceptacji P z rozpiętością czasu 2,48 s; w E04 i E08 ani jednej. Nie ma jednej odpowiedzi dla wszystkich emisji.

### Gdzie znikają blokady

W 382 rzeczywistych analizach dopasowanych do odcinków było 239 przypisanych do mowy, 126 do tła, 17 do innych. To inne liczenie niż 245 pokrytych punktów siatki. P/A/C/D dały 0/1/7/2 świeże blokady, w samej mowie 0/1/6/2. Na kompletnych trzech plikach **wszystkie 16 blokad P przypadło poza 40 m**, około 6,889 MHz. Silne ścieżki 7,076 MHz nie zostały automatycznie uznane za mowę.

W 239 oknach mowy rzeczywistego toru P: za niska surowa pewność 218, konsensus 195, przewaga 186, różnorodność 174, świeże wsparcie 170, liczba/czas 107, ciągłość 62, alias fazy 8, potwierdzenie 2, brak dowodów 1. Weta współwystępują. P wymaga ≥4 wsparć w rozpiętości ≥1,5 s, rozrzutu F0 ≥25 Hz i po składaniu ≥17,5 Hz, przewagi ≥34%, konsensusu ≥72% (−8 pp dla dotychczasowej RF), siły aliasu ≤0,72, ciągłości ≥60%, maksimum wewnętrznego, niepewności ≤13 Hz oraz świeżej jakości ≥0,52 i energii ≥0,30. Próg 70/65; nowa RF wymaga ponownego potwierdzenia w 10 Hz po ≥130 ms, nie później niż 800 ms. Stationary wymaga dodatkowo sześciu ciasnych trafień top 1 do 6 Hz i testu zmienności. [Pełna lista wet i trajektorii](../bin/HceAudit/report/decisions.csv) pokazuje surowe warunki przed ograniczeniem pewności do 39.

Kontrola: identyczne IQ i czas, w kopii replay zamiast krótkich detekcji podano stały przedział od 300 do 2900 Hz po stronie LSB, dla kanału +137 albo −171 Hz. Przy ruchomym pasmie P uzyskał 425/311 grzebieni i 9/0 blokad w mowie; A 104/21, C 150/29, D 134/29 blokad. Po unieruchomieniu pasma względem kanału i przesuwaniu tylko bazy: P 9/14, A 60/62, C 71/71, D 65/65. Dla C w obu próbach dokładnie 382 grzebienie. **Nie** dowodzi to, że faktyczny detektor ma zawsze taki sam błąd krawędzi. Wskazuje wrażliwość na wycinek i na brak ciągłości. [Kontrole](../bin/HceAudit/report/controls.csv).

## Walidacja z niezależnym RF

Nowe 12 głosów [LibriSpeech test-clean, OpenSLR 12](https://www.openslr.org/12/), inne niż w dotychczasowym raporcie i w dev-clean. 16 s na głos × USB i LSB = 24 próby, nie 24 niezależnych mówców. [Lista klipów](../bin/HceAudit/blind/sources.txt). Trzy istniejące nagrania tła, inne wycinki częstotliwości niż wcześniej, nie niezależne odbiorniki. Sygnał 300–2850 Hz po kompresji, ścieżka opóźniona 0,73 ms ×0,65, 0,43 Hz, QSB 0,3–1, sąsiad 3050 Hz ×0,95. 6/10/16 dB to nominalna moc bezpośrednia do tła przed zanikami, nie SNR* tabeli. Sześć odstrojeń −193,6…+219,2 Hz; RF do oceny i przypisania detekcji ±550 Hz, nie do wyboru grzebienia. 0/8 prób 6 dB, 7/8 przy 10 i 8/8 przy 16 dB dostarczyło standardową detekcję. Pliki bez detekcji pozostają w mianowniku 24.

**Faza ≠ nośna.** W [skrypcie](../Tests/SsbSignalDetectorChecks/hce_extract_report.py) osobno: faza = |remainder(origin−RF,F0)| ≤11 Hz; origin = |origin−RF| ≤11 Hz bez zawijania; błąd decyzji = wybrana RF−wzorzec przed rastrem, oceniany przy 10 i 20 Hz. Origin to reprezentant, a nie rozwiązany alias. W dawnej walidacji 1316 okien dźwięcznych: A top 1 **48,56% fazy vs 15,96% origin**, C 56,08% vs 42,86%, D 54,03% vs 40,65%. W nowym zbiorze 870 okien dźwięcznych standardowej ścieżki: A 272/21, C 314/154, D 291/149 (liczby trafień faza/origin). F0 referencyjne z autokorelacji oryginalnego WAV; możliwe pomyłki oktawowe.

**Prosta reguła S**: bieżący zwycięzca, ostatnie trzy estymaty w ±20 Hz od niego, świeży dopuszczony alias w ±20 Hz, co najmniej 5 i 45% niepustych okien z takim aliasem w 3 s, przewaga ≥15%. Bez HOLD, żadnego wzorca, bez warunku ciasnej stacjonarności. L usuwa dodatkowo przewagę. T/U zachowują oryginalne głosowanie A/C, ale pomijają weto stacjonarności, rozszerzają wsparcie 11→20 i niepewność 13→20 Hz, zostawiają inne kryteria. Wyniki w 1654 oknach standardowych; „alias” = niezerowe k z |błąd−k·F0 WAV| ≤20 Hz, jedynie zgodność geometryczna.

| Reguła | Wybrano | ≤10 / ≤20 Hz | >20 Hz | Alias | Maks. błąd Hz |
|---|---:|---:|---:|---:|---:|
| P / A / C / D oryginalne | 0 / 15 / 9 / 5 | wszystkie wybrane ≤10 | 0 | 0 | — / 4,1 / 4,5 / 5,1 |
| P-S | 187 | 124 / 124 | 63 | 26 | 341,3 |
| A-S | 179 | 130 / 134 | 45 | 23 | 292,2 |
| C-S | 191 | 163 / 166 | 25 | 13 | 260,7 |
| D-S | 187 | 168 / 168 | 19 | 10 | 242,8 |
| T | 37 | 33 / 33 | 4 | 3 | 274,3 |
| U | 49 | 49 / 49 | 0 | 0 | 5,8 |

Usunięcie przewagi L zwiększa liczbę błędów P/A/C/D do 95/92/69/63. T pomylił się dla 7176 USB od 7,79 do 8,59 s o −273,4…−274,3 Hz (około −3 F0): 4 świeże okna, 10 publikacji LOCKED, 134 HOLD, **nie 144 niezależne pomyłki**. Na stałych wejściach również U zawiódł: 7729 USB, 6 i 4 świeże błędy około −86 Hz przy obu bazach. D/d +137: +85,13 Hz przy 15,47 s, F0 WAV 80,67 Hz. T +137: 5639 USB −97,1/−98,4 Hz i 7729 USB +87,2 Hz; −171: 7176 USB −93,1 Hz. [Wszystkie błędne decyzje i publikacje](../bin/HceAudit/report/false-locks.csv), [podsumowania](../bin/HceAudit/report/summary.csv), [wszystkie okna](../bin/HceAudit/report/validation.csv). Powtórzenia wariantów nie są niezależnymi próbami.

**Dłuższa agregacja diagnostyczna.** Suma istniejących kolejnych map, bez etykiet mowy i bez resetów, dla 3/6/9/12/16 s, przewaga nad najlepszym punktem poza ±20 Hz ≥20%. W 16 s A przyjął 15 i 17, C 23 i 21, D 22 i 19 z 24, bez błędów w przyjętych. Bez wymogu przewagi C przy −171 Hz myli się w 3/24 (do 378,2 Hz). Przy 6 s z przewagą C myli się w obu ustawieniach (+146,3 i −374,2 Hz). [Wszystkie końce okien](../bin/HceAudit/report/whole-clip.csv). To analiza po fakcie, wielokrotnie liczy nakładające się dowody, zakłada jednego nadawcę; nie jest propozycją wydłużenia HOLD ani niezależną walidacją nowego detektora.

**Bramka C/D.** Dawne eligible zależy od powodu zwróconego przez A i progu LevelDb = maksimum−dolny kwartyl ≥15 dB, nie od samego znalezienia grzebienia. W c/d pominięto także wywołanie A i sprawdzono identyczność grzebieni na dopuszczonych oknach. Na antenie odcięto 951/10 482; obejście przyniosło C +3, D +2 okna z grzebieniem, **zero zmian decyzji LOCKED**. Na nowej walidacji 362/1654, odpowiednio +1/+1, również zero zmian. C/D nie były niezależne, ale nie tu jest główny koszt. Pozostaje zależność od wspólnej detekcji i pasma; nie testowano niezależnego filtra mowy.

## HCE Audio i pomiar rzeczywisty

Szczegóły metody, strojenia, kosztu, błędów, porównania DSP i odtworzenia: [HCE Audio — wyniki](HCE-Audio-results.pl.md). [Lokalne dane](../bin/HceAudit/report/) i [pakiet bez surowych nagrań](../bin/HceAudit/HCE-audit.zip).

**Wniosek projektowy:** zostawić grzebienie i mapę RF jako pomiar pomocniczy. Nie rozwijać dalej samego strojenia progów krótkiego LOCKED. Następny rozstrzygający test powinien rozdzielić ciągłość przydziału sygnału, dobór pasma i akumulację niezależnych fragmentów dźwięcznych; koniecznie ze zmianami mówcy, sąsiadem oraz kontrolą bez mowy. Dopiero wtedy ocenić, czy dodatkowa informacja odbiornika rozstrzyga numer zęba. Nie wdrożono takiej zmiany.
