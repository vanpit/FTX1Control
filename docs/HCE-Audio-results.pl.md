# HCE Audio — pomiar porównawczy, 24.12.2026

[Wnioski i audyt RF dla 10 emisji](HCE-RF-Audio-audit.pl.md)

## Tryb na żywo w aplikacji

W sekcji **Analiza harmoniczna (HCE)** zaznacz **Eksperymentalna analiza HCE Audio**. Domyślnie wyłączona, niezależna od przełącznika HCE RF. Tolerancja porównania: 20 Hz (5–50 co 5). Obie wartości są w `sdr-spectrum.json`. Nie trzeba restartować aplikacji, ustawiać zmiennych ani włączać zapisu nagrań. Źródłem jest skonfigurowane wejście audio radia: lewy MAIN, prawy SUB, mono tylko MAIN. Wybór kanału widma ekranowego nie przełącza analizy. Brak potwierdzenia RX SSB, CLAR lub pasma filtra wstrzymuje analizę danego odbiornika.

Analiza używa C + Stationary na niezależnych buforach, 64 ms, 16 kHz, nominalnie 10 analiz/s. Po zmianie odbioru odrzuca stare okna i czeka 150 ms przed gromadzeniem nowych. Przyjęto zmierzone opóźnienie 75 ms, nie uniwersalną korekcję częstotliwości. Nie stosuje się przesunięcia −1,65 Hz z pojedynczego pomiaru. Dopasowanie wymaga jednej zgodnej detekcji w paśmie; do zielonego koloru ostatnie potwierdzenia RF i audio muszą być oddalone w czasie o najwyżej 0,5 s. HOLD nie stanowi nowego potwierdzenia.

Na dolnym wodospadzie RF przy włączonych cieniach: szary = standard, fioletowy = RF, niebieski = audio, zielony = zgodność (pozycja RF). RF ma pierwszeństwo przy niezgodności. Różnica to częstotliwość po rastrze minus prezentowana estymata. Dla 0 Hz pozostaje tylko etykieta. Audio nie steruje radiem, trackerem ani decyzją RF.

Liczniki sesji: `%LOCALAPPDATA%\FTX1Control\hce-audio-stats.json` co 10 s w trybie eksperymentalnym, również bez okna diagnostyki. Pokrycie liczone z próbek stanu ok. 10 razy/s (RF na detekcję, audio na kanał); epizody nie liczą powrotów HOLD → LOCKED. Porównania odrębnych par czasów potwierdzenia osobno dla MAIN/SUB, ostatnia różnica = audio minus RF. CPU w ms to skumulowany czas wątków analizy, bez renderowania i kosztu samego WASAPI. Poniżej historyczny eksperyment offline i zasady opcjonalnego zapisu par IQ/PCM.

## Wyniki eksperymentu offline

**Audio warto zachować jako tor badawczy, nie jako potwierdzenie poprawności nośnej.** Na znanej RF projekcja widma na PCM z IQ była dokładna w zaakceptowanych oknach, ale świeży wynik zajmował tylko 2,56% okien. Wspólna pomyłka o cały ząb wystąpiła nawet przy zgodności dwóch estymat. Dla fizycznego FTX‑1 mamy pomiar opóźnienia i kontrolę bez potwierdzonej mowy, nie wynik skuteczności na mowie.

## Źródła i odniesienie

- **RF** (tor A): widmo SDRplay; **B**: ten sam IQ po demodulacji; **FTX** (tor C): wybrany kanał już działającego WASAPI. Po ukośniku jest **algorytm**, nie tor: P = produkcyjny Baseline, A = piki + Stationary, C = projekcja + Stationary. Brak hybrydy. Porównanie kontrolowane wymusza wejście na tym samym kanale w obu torach. Skuteczność z normalnym wykrywaniem sygnałów opisano osobno w audycie RF.
- Po włączeniu zapisu flagami odgałęzienie po dekodowaniu PCM jest przed buforem FFT, wygładzaniem, wzmocnieniem i ogranicznikiem wizualizacji. Podtrzymuje tę samą usługę niezależnie od widoczności OSD. IQ pochodzi z istniejącego zdarzenia SDR. Kopie bloków z czasem monotonicznym trafiają do kolejki 128 bloków; zapis poza wątkiem audio, maks. 120 s. Estymacja odbywa się **offline**. Nie uruchamia się drugiego WASAPI.
- Mapowanie operatora: **lewy = MAIN, prawy = SUB**. Jeden wybrany kanał na zapis, nie suma i nie automatycznie aktywne VFO. Końcowa wersja wymaga stereo, żeby nie uznać mono za MAIN. Wykonany zapis poprzedza dodanie tego zabezpieczenia; zapisał kanał 0, nie liczbę kanałów wejściowych. Testy obejmują obie referencje; fizycznie sprawdzono tylko kanał 0. Dane z CAT: potwierdzone Hz i tryb danego odbiornika, plus podpisany CLAR dla RX lub RX+TX (1/3), bez niego dla OFF lub TX-only. Stan niepotwierdzony, TX, oczekująca korekta nie są przyjmowane. Replay odrzuca m.in. zmianę stanu wewnątrz próby, zmianę formatu/sesji PCM i zgłoszone zgubione bloki.
- Dla s = +1 USB, −1 LSB: audio zęba n to n·F0 + s·(RF − RX). Przesunięcie δ modulo F0 daje **RF = RX + s·(δ + k·F0)**. Np. +80 Hz względem RX daje +80 Hz na USB, −80 Hz na LSB przed redukcją modulo. Numer k trzeba rozstrzygnąć niezależnie. Bez zaokrąglania do rastra.
- B: przesunięcie zespolone do RX, sprzężenie dla LSB, resampling polifazowy do 16 kHz, dodatnia część 100–3600 Hz, część rzeczywista, domyślnie Butterworth 5. rzędu 300–2850 Hz. FTX: wybrane PCM 48 kHz → 16 kHz bez ponownej demodulacji. Istniejący silnik dostaje dodatnią połowę FFT Hann 1024 (64 ms) z osią RF odwróconą dla LSB, bez lustrzanej kopii. To test offline, nie pomiar opóźnienia potoku czasu rzeczywistego.
- Referencja prób kontrolowanych: nominalny kanał +137 Hz, a nie prawdziwa nośna. Te same końce okien od 0,1 s (mieści się najdłuższe okno), odstępy 80/120 ms. N obejmuje też ciszę. LOCKED (L) i HOLD (H) liczone oddzielnie, pokrycie jako udział okien, nie sekund. Epizod zaczyna się po braku rozwiązania; powrót z HOLD nie jest nowym epizodem. TTFL = mediana sekund od początku klipu do pierwszego L tylko w udanych klipach. Kolejne okna nie są niezależnymi próbami statystycznymi.

## Znana nośna — 24 pliki, 3792 wspólne okna na wariant

[Metryki i czasy](../bin/HceAudit/report/audio-blind-metrics.csv) · [wszystkie błędy L i H](../bin/HceAudit/report/audio-blind-errors.csv) · [źródła mowy](../bin/HceAudit/blind/sources.txt). Błędy dotyczą liniowej różnicy RF, nie fazy modulo. MAE i P95 w Hz tylko dla L. Podzbiór poniżej: domyślne pasmo.

| Tor/metoda | L / H | epizody / pliki z L | TTFL s | ≤10 / ≤20 Hz | błędne L / H >20 Hz | MAE / P95 |
|---|---:|---:|---:|---:|---:|---:|
| RF/P i B/P (każdy) | 0 / 0 | 0 / 0 | — | — | 0 / 0 | — |
| RF/A | 31 / 355 | 10 / 10 | 12,27 | 31 / 31 | 0 / 0 | 2,10 / 3,84 |
| RF/C | 66 / 720 | 16 / 12 | 4,77 | 66 / 66 | 0 / 0 | 2,15 / 4,19 |
| B/A | 31 / 546 | 13 / 11 | 5,07 | 29 / 29 | 2 / 62 | 9,81 / 66,26 |
| B/C | 97 / 1021 | 16 / 13 | 5,39 | 97 / 97 | 0 / 0 | 1,98 / 5,01 |
| B/ACF40 | 241 / 1850 | 26 / 21 | 3,19 | 205 / 226 | 15 / 347 | 24,90 / 145,40 |
| B/śledzenie40 | 231 / 1963 | 27 / 22 | 4,23 | 191 / 214 | 17 / 422 | 22,59 / 161,30 |
| B/cepstrum40 | 375 / 2050 | 30 / 24 | 3,39 | 185 / 187 | 188 / 1613 | 115,38 / 335,20 |

B/C: maks. 5,48 Hz, L/H 2,56%/26,93% wobec RF/C 1,74%/18,99%. Znak zgodny dla korekt ujemnych/dodatnich LSB 57/6 i USB 28/6. Nie są to 97 niezależnych blokad. B/A: 7729 USB, 3,07 i 4,39 s, 14 346 090,83 zamiast 14 346 219,20 Hz (−128,37 Hz, zgodne z przesunięciem o −1 ząb przy F0 ok. 123,51 Hz w pierwszym oknie). Dla ACF40 6 z 15 błędów pasuje do niezerowego aliasu referencyjnego. Łącznie rejestr obejmuje 13 809 błędnych publikacji wszystkich testowanych profili i metod, także powtórzenia HOLD. Brak wiarygodnego F0 nie wyklucza aliasu.

## Metody czasowe i pasmo

ACF: moduł znormalizowanej autokorelacji zespolonej sygnału analitycznego. Alternatywy: rzeczywiste cepstrum logarytmu widma oraz ACF z premią wokół poprzedniego F0 (18 Hz). Faza korelacji przy interpolowanym okresie daje δ = arg(Σ conj(z[n])·z[n+τ])·F0/(2π). Równorzędne aliasy w ±500 Hz co 2 Hz; 3 s głosów, ≥6 wspierających i ≥50%, rozpiętość F0 ≥20 Hz, przewaga ≥20% względem punktów dalej niż 25 Hz, trzy ostatnie maksima w 20 Hz, bieżąca reszta ≤18 Hz, HOLD 5 s. Tylko kontrola eksperymentalna. Trafienia F0 ±3% w 2008 oznaczonych oknach: B/C 710, ACF40 632, śledzenie40 630, cepstrum40 248.

| ms | ACF L/błędne | cepstrum L/błędne | śledzenie L/błędne |
|---:|---:|---:|---:|
|20|220/24|182/124|179/27|
|40|241/15|375/188|231/17|
|60|199/32|428/246|184/28|
|80|203/21|370/205|182/16|
|100|202/29|325/161|200/33|

B/C, L/epizody: domyślnie 97/16; 500–2200 Hz 55/11; 150–3300 Hz 78/17; NOTCH 1 kHz Q10 75/14; tłumienie CONTOUR 900–1600 Hz 34/11; AGC z RMS 50 ms 65/12; NB >4σ 63/11; DNR odejmowanie widmowe STFT 78/17. Bez błędu L >20 Hz w tych próbach B/C. **To programowe modele zaburzeń, nie algorytmy Yaesu.** Nie przełączano DSP radia. Niektóre modele korzystają z całego pliku, nie służą do wyznaczania opóźnienia online.

[Zgodność](../bin/HceAudit/report/audio-blind-joint.csv): ten sam czas, różnica ≤20 Hz, bez uśredniania. RF/C i B/C: 33/33 zgodne, bez błędu. RF/C-S i ACF40: 130/133 zgodnych, błędy RF 2→0. Niebramkowane maksimum RF/C i ACF40: 202/241 zgodnych, 33→2 błędy. Ale RF/A-S i B/A: 22/22 zgodne, w tym **jeden wspólny błąd**. Wspólne IQ i ta sama struktura harmoniczna nie dają niezależności.

## Antena

[10 emisji osobno](../bin/HceAudit/report/audio-air-cases.csv) · [metryki](../bin/HceAudit/report/audio-air-metrics.csv). N = 1120, brak prawdy RF. L/H, epizody, TTFL:

| metoda | RF | B |
|---|---|---|
| P | 10/162, 4, 3,91 s | 15/161, 3, 3,15 s |
| A | 111/546, 7, 2,87 s | 80/374, 6, 3,51 s |
| C | 164/575, 8, 3,11 s | 149/558, 8, 2,97 s |

C: te same 8 klipów, bez E04 i E10, 110 równoczesnych L zgodnych do 20 Hz. Puste pola błędów przy nieznanej RF oznaczają brak oceny, **nie** bezbłędność. Archiwalne IQ nie zawierają towarzyszącego USB z FTX‑1.

**Próba równoczesna:** [stan](../bin/HceAudit/report/live-20261224-145328-952.json), [wyrównanie](../bin/HceAudit/report/live-20261224-145328-952-alignment.csv), [VAD](../bin/HceAudit/report/live-20261224-145328-952-vad.csv), [wyniki](../bin/HceAudit/report/audio-live-20261224-145328-952-metrics.csv). 117 s po odcięciu brzegów, MAIN 3 715 000 Hz LSB, CLAR 0, szerokość 3000 Hz, SHIFT 0, NOTCH i CONTOUR wyłączone, kody AGC 4, NB 0, DNR 3. SDR 1 MS/s, środek 3 650 000 Hz. Początek strumienia z mediany czasu pakietu minus skumulowany czas próbek. Korelacja wybielonych log-widm STFT (64 ms, krok 5 ms, FFT 2048) w ±500 ms i ±125 Hz. Korelacja 0,651; FTX później o 75,34 ms, w 11 odcinkach po 10 s od 75,54 do 75,11 ms. Korekcja dryftu interpolacją PCM. Przesunięcie audio +1,65 Hz, czyli dla LSB różnica RF FTX−B ≈ −1,65 Hz. Korekta tylko do porównania, nie bezwzględna kalibracja.

VAD >0,65: 0 s, maksima B/FTX 0,089/0,045. Brak standardowej detekcji w ±550 Hz. Przy wymuszeniu 1164 okien RF i B dla P/A/C bez L. FTX P/C bez L; A jeden L (24,47 s, 3 714 995,53 Hz) i 50 H. ACF40 na FTX 17 L/491 H w 7 epizodach, śledzenie 18/515 w 8, cepstrum 56/793 w 9, na B wszystkie trzy bez L. To podejrzane decyzje na tle, nie dowiedzione błędy RF. **Do rozdzielenia wpływu odbiornika i demodulacji na mowie konieczny jest nowy wspólny zapis podczas słyszalnej wypowiedzi.** Bez znanej nośnej również wtedy zmierzymy zgodność, nie dokładność absolutną.

## Koszt i odtworzenie

CPU procesu .NET na ramkę PCM P/A/C: 75,63/74,57/92,68 µs (po 1000 rozgrzewki, 29 336 na wariant, z amortyzowanym odczytem, bez logowania i demodulacji). Benchmark RF na 40 przygotowanych widmach A/C/D: 1,771/4,323/3,281 ms, P95 1,955/4,370/3,342 ms. Inna jednostka pracy; nie jest to porównanie CPU całych odbiorników. Kolumny cpu50/95 w tabelach okien to czasy wykonania w µs, dla Pythona zegar ścienny, nie CPU procesu.

Z katalogu repozytorium: .NET 10, Python 3.13, NumPy 2.4.2, SciPy 1.18.1, matplotlib 3.11.2, soundfile 0.14.0, onnxruntime 1.32, silero-vad 6.3 (model ONNX). Potrzebne oryginalne trzy katalogi bin/HCE-IQ*, poprzednie bin/HceRfAB do regresji i [LibriSpeech test-clean](https://www.openslr.org/resources/12/test-clean.tar.gz) w bin/HceAudit/test-clean.tar.gz. Polecenia odtwarzają wyniki w bin/HceAudit, nie nadpisują poprzedniego benchmarku.

~~~powershell
$t = 'Tests/SsbSignalDetectorChecks'
dotnet build $t -c Release -o bin/HceAudit/pcm
python -B "$t/hce_blind.py"
python -B "$t/hce_air_scan.py"
python -B "$t/hce_audit_replay.py" air blind
python -B "$t/hce_audit_replay.py" air fixed
python -B "$t/hce_audit.py"
python -B "$t/hce_air_report.py"
python -B "$t/hce_controls.py"
python -B "$t/hce_extract_report.py" bin/HceRfAB ABCD validation holdout
python -B "$t/hce_audio.py"
# Tylko z lokalnym plikiem pary:
python -B "$t/hce_pair.py" bin/HceAudit/live/20261224-145328-952.pair
python -B "$t/hce_audio_report.py"
python -B "$t/hce_verify.py"
dotnet bin/HceAudit/pcm/SsbSignalDetectorChecks.dll --hce-only
dotnet build FTX1Control.csproj -c Release
~~~

Nowy pomiar: uruchomić ten sam [standardowy Release](../AGENTS.md) z bin/Release/FTX1Control.exe, bez drugiej instancji. Tylko dla tego procesu ustawić FTX1_HCE_PAIR na absolutny katalog zapisu, FTX1_HCE_DEVICE na dokładny skonfigurowany AudioInputDeviceId. Wymaga działającego strumienia SDR i stabilnego RX SSB. Zostawić kanał i DSP bez zmian. Po zamknięciu pliku uruchomić hce_pair.py z jego ścieżką i ponownie hce_audio_report.py. Nie ustawiać zmiennych globalnie. Bez obu parametrów zapis nie rusza. Pakiet wyników nie zawiera surowych nagrań ani konfiguracji urządzenia.
