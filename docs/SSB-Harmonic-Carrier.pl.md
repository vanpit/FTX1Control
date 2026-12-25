# HCE — harmoniczna estymacja nośnej SSB

> Domyślnym estymatorem RF jest [HCE V2](HCE-V2.pl.md). Wersję opisaną poniżej jako bazową (V1, P) wybiera `FTX1_HCE_V1=1` przed startem aplikacji.

## Miejsce w aplikacji

HCE analizuje tylko emisje zaakceptowane przez istniejący detektor. Działa po fuzji Edge & Shape / Temporal-Frequency, doborze estymacji, stabilizacji i obliczeniu dotychczasowej pewności detekcji. Nie zmienia detektorów ani filtrów wejściowych. Skorygowane odczyty i decyzje filtra mowy są używane wyłącznie w publikacji wyników, nie wracają do trackera. Zapis badawczy nadal rejestruje klasyfikację bazową; zrzut diagnostyki zawiera również wyniki HCE.

Nośna bazowa zawiera dotychczasowy offset empiryczny. Zablokowana estymacja HCE jest **bezwzględną częstotliwością RF**, zastępuje bazę i nie otrzymuje tego offsetu drugi raz. DSP zwraca częstotliwość bez zaokrąglenia. Warstwa publikacji stosuje dopiero istniejące zaokrąglanie do rastra; przy wyłączonej korekcji lub braku blokady zwraca oryginalną wartość po rastrze. Wyłączenie HCE zwalnia jego bufory robocze i omija analizę.

Obliczenia odbywają się na istniejących wątkach detekcji/publikacji. Między analizami bazowymi HCE zbiera dodatkowe obserwacje i publikuje wybór nośnej bez ponownego uruchamiania standardowych detektorów. Zmiana wybranej nośnej lub jej źródła odświeża UI również bez zmiany rastra. HCE dysponuje jednym najnowszym wejściem, nie własną kolejką.

## Dane i geometria widma

- **SDRconnect, tryb IQ:** HCE czyta przesuniętą moc FFT Hann bez wyrównywania do wyglądu widma, ograniczania do bajtów i skalowania wodospadu. Bufor mocy jest kopiowany raz na próbkę analizy, a każdy track przegląda tylko potrzebny wycinek. Czas okna jest wyliczany z indeksu próbki IQ i rzeczywistej częstotliwości próbkowania.
- **SDRconnect, zbyt szerokie biny lub długie okno:** gdy 2,5 × Δf przekracza skonfigurowane minimum F0 lub pełna FFT obejmuje ponad 100 ms, HCE używa krótszego lokalnego okna IQ, jeśli spełnia ono wymaganie rozdzielczości: transponuje centrum analizowanego pasma, decymuje przez 4-stopniowy CIC i wykonuje osobną FFT Hann 1024. Cel częstotliwości po decymacji to 16 kS/s (całkowity współczynnik decymacji); przy 1 MS/s jest to ok. 16,13 kS/s, 15,75 Hz/bin i 63,5 ms obserwacji. Filtr CIC tłumi obrazy pasm składanych i ma spadek amplitudy przy brzegu; HCE nie używa fragmentu sięgającego poza zapas użytecznego pasma. Rozmiar dotychczasowego FFT panoramy się nie zmienia.
- **SDRconnect, widmo API bez IQ:** tylko detekcja bazowa. Widmo API nie zapewnia tu wiarygodnego niezależnego pomiaru harmonicznych.
- **SDRuno/UDP (FTXS):** HCE używa oryginalnych binów przed zmianami jasności/wzmocnienia w aplikacji. Odstęp binów to `SampleRateHz / FftSize`; częstotliwość środka odczytywana jest z nagłówka. Obsługiwany jest symetryczny wycinek rzeczywistej FFT. Protokół nie opisuje funkcji okna nadajnika danych ani nie udostępnia IQ. Za mała rozdzielczość, obcięty pas analizy i niewiarygodna geometria oznaczają fallback, nie interpolację rastra.

Przykładowe konfiguracje istniejącej FFT SDRconnect:

| Wejście IQ | 8192 (Hz/bin) | 16384 | 32768 |
|---|---:|---:|---:|
| 250 kS/s | 30,52 | 15,26 | 7,63 |
| 500 kS/s | 61,04 | 30,52 | 15,26 |
| 1 MS/s | 122,07 | 61,04 | 30,52 |
| 2 MS/s | 244,14 | 122,07 | 61,04 |
| 8 MS/s | 976,56 | 488,28 | 244,14 |

Przy minimum F0 równym 65 Hz ścieżka Hann wymaga odstępu ≤26 Hz/bin w całym zadanym zakresie. Częstotliwość wejściowa jest odczytywana ze strumienia, nie wnioskowana z wpisu o pasmie ani liczby widocznych pikseli. Odczyt SDRconnect bierze pod krótką blokadą tylko metadane bufora; kopiowanie odbywa się poza nią. Zmiana wersji bufora podczas kopiowania unieważnia obserwację. Powtórzone sekwencje i zbyt mocno nakładające się okna nie dostarczają kolejnych dowodów. Po nieciągłości, zmianie źródła, środka, trybu lub geometrii poprzednie dane nie są używane. Zmiana estymacji w obrębie tego samego tracka nie przesuwa zebranych hipotez RF.

## DSP

1. **Piki.** Fragment widma obejmuje zadane pasmo mowy, margines niepewności nośnej i sąsiednie biny. Zakres zaakceptowanej emisji ogranicza wpuszczanie sąsiadów. Globalny i lokalny dolny kwartyl dB szacują tło. Obwiednia niska/średnia/wysoka jest zachowana dla oceny mowy. Analiza pików używa nieprzekształconej lokalizacji maksimum: interpolacja trzech wartości logarytmu mocy, ograniczenia krzywizny, szerokości, SNR, prominence i względnej mocy w listku. Płaskie maksima dłuższe niż dwa biny, przycięte piki i niefinitywne próbki nie są źródłem precyzyjnej estymacji. W obliczeniach bierze udział do 64 pików. Interpolacja nie zwiększa rozdzielczości; jej własny błąd dla tonu Hann jest testowany.
2. **Pitch i faza grzebienia.** Po odbiciu LSB współrzędna robocza to (x=s(f-f_\text{base})), gdzie (s=+1) dla USB i (-1) dla LSB. Pary pików głosują za (|x_i-x_j|/k) dla (k=1\ldots12), z interpolacją do koszyków F0 co 2 Hz i malejącą wagą wraz z odstępem harmonicznych. Najsilniejsze hipotezy sprawdzane są w kilku fazach. Trzy iteracje dopasowania ważonego z ograniczeniem wpływu reszty (waga Hubera) doprecyzowują przecięcie i F0 w modelu (x=c+nF_0). Jeden pik może głosować tylko na najbliższy ząb, a na ząb przypada najwyżej jeden pik. Dopasowanie ocenia pokrycie oczekiwanych zębów, rozpiętość, SNR, liczbę pików, RMS oraz moc linii względem mocy nieprzypisanej i oczekiwanego przypadkowego pokrycia. Zachowywane są maksymalnie trzy odrębne F0; nie jest wymagana pierwsza harmoniczna.
3. **Akumulacja.** Dopuszczalne aliasy (c+kF_0) są rzutowane na siatkę 2 Hz zakotwiczoną w bezwzględnym RF. Każda ramka ma ograniczoną łączną wagę, dzieloną na alternatywy. Szerokość wkładu zależy od błędu dopasowania, rozdzielczości i ekstrapolacji poza obserwowane zęby. Wkłady wygasają wykładniczo i są odejmowane po wyjściu z okna. Interpolacja wierzchołka jest stosowana dopiero do rozkładu akumulacji. Osobne maksimum jest oddalone o co najmniej 20 Hz. Dodatkowy test okresów sprawdza, czy wspierające wartości F0 nadal umożliwiają wspólny alias nawet poza granicami narzuconymi przez tracker. Rozrzut F0 (P80 − P20) sprawdzany jest także po usunięciu skoków oktawowych. Nie wystarczy duża liczba ramek o stałym F0.
4. **Carrier Confidence.** To wynik heurystyczny (0–100), nie prawdopodobieństwo błędu. Ważone są jakość siatki, dominacja nad drugą hipotezą, zgodność w czasie, liczba obserwacji, rozrzut F0 i niepewność. Cztery niezależne obserwacje, wymagany czas, rozrzut F0, dominacja, zgodność ważona i dokładność są warunkami koniecznymi; nie można ich ominąć obniżeniem progu. Nowa nośna wymaga dodatkowego potwierdzenia w kolejnych oknach. Pas niepewności jest wskaźnikiem roboczym, nie formalnym przedziałem ufności.
5. **Speech Confidence.** Osobny wynik, dostępny bez korekty i bez blokady. Wagi wynoszą 29% jakość siatki, 18% zmienność F0, 13% moc harmoniczna, 8% ciągłość F0, 24% dynamika obwiedni i poziomu, 8% zgodność nośnej. Nieregularne skoki F0 w nieruchomej obwiedni i dominacja tonu obniżają wynik. Rzeczywista mowa w testach zawierała mniej ramek dźwięcznych niż model syntetyczny; zwiększono wagę dynamiki obwiedni i zmniejszono wagę nośnej, żeby przerwy i głoski bezdźwięczne nie działały jak niezależne dowody braku mowy. Wynik opada wolniej, niż rośnie. To heurystyka, nie skalibrowane prawdopodobieństwo.

### Stany i filtr

- **ACQUIRING:** brak wystarczających dowodów. Wyjście bazowe.
- **LOCKED:** jednoznaczna i potwierdzona nośna. Krótkie wahania tłumi martwa strefa 1,3 Hz i wygładzanie bliskich aktualizacji. Dla utrzymania stanu obowiązuje histereza.
- **HOLD:** chwilowo słabsze dowody; wyjście korzysta z ostatniej wiarygodnej nośnej, jeśli nadal jest w zakresie.
- **FALLBACK:** brak użytecznej rozdzielczości/pełnego wycinka albo utrata blokady po czasie HOLD. Powrót do estymacji bazowej z możliwością ponownego zebrania dowodów.

Filtr mowy ma stany **Unknown**, **Accepted**, **Rejected**. Unknown (np. brak nowych danych lub niewystarczający czas obserwacji) przepuszcza detekcję. Początkowa decyzja używa zadanego progu; po decyzji granice przełączania różnią się o 10 pkt proc. Warunek odrzucenia musi trwać 650 ms, akceptacji 400 ms. Odrzucenie oznacza wyłącznie pominięcie w opublikowanych wynikach; ten sam track nadal przyjmuje dane i może wrócić po potwierdzeniu mowy.

## Ustawienia

W **Detekcja SSB → Klasyfikacja → Analiza harmoniczna (HCE)**:

| Parametr | Domyślnie | Zakres / krok |
|---|---:|---|
| Analiza harmoniczna | ON | ON/OFF |
| Korekcja częstotliwości nośnej | ON | ON/OFF |
| Zakres poszukiwania | ±500 Hz | ±100–1000 / 50 Hz |
| Minimalne F0 | 65 Hz | 50–120 / 5 Hz |
| Maksymalne F0 | 450 Hz | 250–600 / 10 Hz |
| Minimalna liczba harmonicznych | 5 | 3–12 / 1 |
| Okno akumulacji | 3 s | 1–8 / 0,5 s; min. 2 s przy 2 Hz i 1,5 s przy 3 Hz |
| Minimalna wiarygodność | 70% | 40–95 / 5 pkt proc. |
| Podtrzymanie korekty | 5 s | 1–10 / 1 s |
| Dolna granica mowy | 300 Hz | 100–600 / 50 Hz |
| Górna granica mowy | 2900 Hz | 2000–3500 / 100 Hz |
| Minimalny SNR piku | 6 dB | 3–20 / 1 dB |
| Bazowa tolerancja dopasowania | 15 Hz | 5–40 / 1 Hz |
| Minimalna obserwacja | 1500 ms | 500–3000 / 100 ms; nie dłużej niż okno |
| Minimalna zmienność F0 | 25 Hz | 5–80 / 5 Hz |
| Częstotliwość analizy | 10 Hz | 2–30 / 1 Hz; ograniczona przez źródło, czas okna i takt wejścia detektora (do 25 Hz dla SDRconnect) |

W **Detekcja SSB → Klasyfikacja → Dodatkowe filtry**: filtr mowy jest domyślnie **OFF**; próg **60%**, zakres 0–100%, co 5 pkt proc. Wyłączenie korekty zostawia analizę mowy i jej filtr. Wyłączenie HCE dezaktywuje obie funkcje. Zapis używa istniejącego pliku `sdr-spectrum.json`, a brak sekcji w starszym pliku oznacza domyślne HCE. Niepoprawne wartości HCE są normalizowane osobno. Reset HCE nie resetuje starych opcji detekcji ani radia.

Detekcja zawiera nośną standardową i wybraną przed rastrem, źródło oraz estymatę, stan, pewność i przyczynę HCE, gdy analizowano sygnał. Nie wymaga to włączenia wykresu. Zmienna środowiskowa `FTX1_HCE_TRACE=1` ustawiona przed startem aplikacji włącza wpisy `SSB HCE:` w strumieniu .NET Trace (np. w debuggerze), najwyżej raz na 10 s. Wpis podaje liczbę wybranych wyników HCE względem detekcji bazowych, odrzuconych przez filtr mowy oraz przyczyny wyboru standardowej nośnej. Szczegółową diagnostykę można odczytać z istniejącej podpowiedzi kandydata i wyeksportować w zrzucie analizy. Obejmuje stan i przyczynę, źródło i oba tempa próbkowania, FFT, F0/alternatywy/rozrzut, nośne i korektę, RMS, energię, pokrycie, czas, liczbę obserwacji, pewność i decyzję filtra. Nie rysuje nowego wykresu.

## Weryfikacja

```powershell
dotnet run --project Tests/ComplexFftChecks -c Release
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-only
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-benchmark
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-soak
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-wav a.wav b.wav
```

Ostatnia komenda przyjmuje lokalne pliki mono WAV PCM16. Program przepuszcza głos przez zespolony filtr SSB 300–2800 Hz, stroi znaną nośną poza środkiem binu, a następnie wykonuje właściwą FFT. Nie testuje analogowego toru RF ani istniejącego klasyfikatora w tym replayu. Sprawdzenie całego workera używa niezależnego syntetycznego wejścia akwizycji i danych FFT dla HCE.

### Wyniki dokładności

| Syntetyczny scenariusz, USB i LSB | Pierwsze LOCKED | Maks. błąd z ramek LOCKED |
|---|---:|---:|
| Czysty głos | 1,86 s | 0,04 Hz |
| Niski głos, fragmentami brak kolejnych harmonicznych | 5,61 s | 0,02 Hz |
| Wysoki głos, QSB i selektywny fading | 1,86 s | 0,20 Hz |
| Zmienna obwiednia, AWGN, silny ton | 1,86 s | 0,02 Hz |
| Sąsiednia emisja SSB | 1,86 s | 0,04 Hz |
| Za mała rozdzielczość, bardzo silny szum | bez LOCKED | bez korekty |
| Grzebień ze stałym F0, szum, CW, FT8/FT4/RTTY-podobne, impulsy, nakładanie dwóch grzebieni | bez LOCKED | bez korekty |

Błędy rzędu ułamka Hz dotyczą wygenerowanych sygnałów, nie są deklaracją dokładności on-air. W zestawie testowym [LibriSpeech test-clean](https://www.openslr.org/12) (12 innych nagrań niż użyte do pierwszego dostrojenia, 6 mówców, USB i LSB) **12/24 przebiegi** uzyskały LOCKED po 1,96–15,96 s. Dla 198 ramek LOCKED: MAE 0,82 Hz, mediana 0,57 Hz, P95 2,17 Hz, P99 2,74 Hz, maksimum 2,93 Hz. Nie było błędu powyżej 25 Hz w 198 ramkach LOCKED ani w 497 ramkach HOLD; 1989 ramek nie korzystało z korekty. W tej próbie klasyfikator miał 2228 ramek Accepted, 456 Unknown, 0 Rejected. Liczby opisują ramki rozpatrywane wewnątrz nagrań, nie statystycznie niezależne decyzje o emisjach. Zestaw: 1580-141083-{0011,0012}, 2300-131720-{0004,0005}, 3729-6852-{0035,0036}, 4970-29095-{0026,0027}, 672-122797-{0051,0052} i 8224-274381-{0009,0010}.

W próbach syntetycznych stacjonarny grzebień, CW, szum, skoki impulsowe oraz sygnały podobne do FT8/FT4/RTTY ostatecznie zostały odrzucone przez filtr. Nachodzące grzebienie mogą zostać ocenione jako mowa mimo braku wiarygodnej nośnej. Dodatkowo odtworzono cztery przykłady instrumentalne z [librosa](https://librosa.org/doc/main/generated/librosa.example.html). Pierwsza wersja myliła aliasy o ok. 145–168 Hz. W powtórce z testem aliasów niezależnym od zakresu trackera i wieloramkowym potwierdzeniem nie było błędu >25 Hz (674 LOCKED, 941 HOLD; maks. 5,72 Hz w LOCKED). **Filtr mowy nadal nie odróżnia wiarygodnie muzyki**: 4067 Accepted, 152 Unknown, 15 Rejected w tym zestawie. Wynik nie dowodzi braku błędnej korekcji na innych materiałach.

### Wydajność

Testy na Windows, .NET 10 Release, Ryzen 9 9950X3D. Surowe widmo: poniżej 0,06 ms średnio na track i ramkę w pomiarze DSP (bez kopiowania źródła i renderowania). Publikator obejmuje kopiowanie wejścia, kojarzenie tracków i akumulację; w wariancie zoom także transpozycję, CIC i FFT.

| Tracki | FFT: średnia / P50 / P95 / P99 / max (ms/cykl) | Zoom 1 MS/s: średnia / P50 / P95 / P99 / max |
|---:|---:|---:|
| 1 | 0,049 / 0,048 / 0,076 / 0,094 / 0,128 | 0,283 / 0,284 / 0,292 / 0,293 / 0,303 |
| 5 | 0,208 / 0,214 / 0,259 / 0,315 / 0,343 | 1,370 / 1,356 / 1,391 / 2,096 / 2,881 |
| 10 | 0,369 / 0,382 / 0,488 / 0,503 / 0,526 | 2,627 / 2,699 / 2,794 / 2,908 / 2,952 |
| 20 | 0,651 / 0,633 / 0,856 / 0,907 / 0,920 | 5,340 / 5,463 / 5,575 / 5,622 / 5,740 |
| 40 | 1,281 / 1,194 / 1,775 / 1,898 / 1,931 | 6,127 / 6,118 / 6,240 / 6,277 / 6,393 |

Skalowanie mierzone na powtarzalnym bodźcu FFT/IQ, z wyłączoną serializacją diagnostyki i korekcją wyjścia. Po rozgrzaniu nie odnotowano dodatkowych alokacji na wątku DSP/publikatora. Start/zmiana geometrii, zmiany publikowanej listy, diagnostyka i dotychczasowy worker alokują osobno. Przy 40 trackach koszt CPU przy 10 Hz wyniósł ok. 1,3% jednego rdzenia dla surowej FFT i 6,0% dla zoom 1 MS/s. W pomiarze 250 cykli (200 po rozgrzaniu) pominięto z powodu budżetu 0 z 10 000 obserwacji tracków bez zoomu, 2539 przy zoom 1 MS/s i 8805 przy 8 MS/s. Limit 6 ms jest miękki: kończy się rozpoczęty track i rotuje kolejność. Nie używa się starszych kolejek do nadrabiania. W praktyce brak świeżych okien oznacza niższą skuteczność i dłuższe zbieranie dowodów.

Dłuższy test 40 tracków: **6000 cykli FFT (10 min symulowanego czasu RF)** i **1600 cykli zoom 1 MS/s**. Zmierzono odpowiednio 0 B / 0 B po rozgrzaniu, średnio 1,582 / 6,154 ms na cykl, P99 2,182 / 6,282 ms. Liczniki pominięć obejmujące rozgrzewkę: 264 / 23 757 obserwacji poszczególnych tracków. To test odtwarzania na procesorze, nie wielominutowa praca na fizycznym SDR.

Porównanie całego workera na tym samym sztucznym wejściu (10 wykrytych emisji, 100 ramek w rytmie 25 Hz): **HCE OFF → ON**: średni czas bazowego przetwarzania 3,230 → 2,860 ms, P95 przyjęcia ramki 0,040 → 0,025 ms, 12 → 12 publikacji i 0 → 0 pominiętych ramek bazowych. CPU procesu 8,8% → 7,6% rdzenia, alokacje procesu 16,55 → 17,54 MB. Różnic czasu i CPU w tym krótkim pomiarze nie należy interpretować jako przyspieszenia klasyfikatora; nie obejmuje on fizycznego renderowania. W teście integracyjnym HCE uzyskiwał ok. 8,7 odczytu/s bez zwiększania częstotliwości aktualizacji bazowej.

### Granice walidacji i dalsze prace

- Nie mierzono pracy z fizycznym SDR, kalibracji oscylatora, FPS/stutteru z grą 3D ani wpływu długiej sesji RF. Testy źródła i layoutu są programowe. Odchyłka oscylatora dodaje się do błędu RF.
- Syntetyczne emisje cyfrowe aproksymują modulację FSK, nie zastępują nagrań z realnego eteru. Nagrania LibriSpeech są lektorskie; nie reprezentują wszystkich języków, tempa, torów nadawczych, wielodrogowości ani zakłóceń.
- Lokalna FFT może nie rozdzielić harmonicznych przy bardzo szybkich zmianach F0, szerokim blendzie sygnałów, silnym sąsiedzie lub przy brzegu strumienia. Stały albo wąsko zmienny F0 celowo preferuje fallback. Różne położenia szczytów o tej samej wiarygodności pozostają nierozstrzygnięte. Dominujące grzebienie o wspólnym okresie mogą być w zasadzie nierozróżnialne z pojedynczego kanału.
- Następne użyteczne kroki to kwalifikacja na oznaczonych sesjach IQ, ocena ROC filtra mowy, profilowanie podczas renderowania na docelowych konfiguracjach i ewentualna współdzielona kanalizacja IQ przy wielu trackach. Progu nie należy interpretować jako statystycznego prawdopodobieństwa.

### Regresja

Release zbudował się bez błędów i ostrzeżeń. Przeszły ukierunkowane testy FFT, HCE i jego workera, kontrolki i zapis ustawień w headless UI, znaczniki panoramy, wygładzanie wodospadu SDRconnect i log FPGA. Skrypt pełnej regresji wykonał 120 zestawów z wynikiem PASS; 2 przypadki były już oznaczone XFAIL, 32 zestawy pominięto, a 6 zgłosiło błąd. Brakujące linki źródłowe w projekcie kontroli UDP uzupełniono i uruchomiono go osobno: nowe kontrole wejścia HCE przeszły, ale istniejąca asercja mapy intensywności nadal nie przeszła, także na niezmienionym `HEAD`. Na `HEAD` odtworzono również błąd testu czasowo-częstotliwościowej detekcji szumu szerokopasmowego oraz błędy wywołań refleksyjnych `ssb-detections`, `sdr-timing` i `ssb-stream`. Test TX waterfall nie przeszedł w pełnym przebiegu, lecz przeszedł w osobnej powtórce zarówno na aktualnym kodzie, jak i na `HEAD`. Nie zmieniano kryteriów tych testów.

## Audyt integracji — 2026-12-24

### Odtwarzanie mowy i pomiar błędu

Replay Release odtwarza z zegarem 25 Hz nagraną ludzką mowę z [LibriSpeech dev-clean](https://www.openslr.org/12/), modulowaną cyfrowo jako USB i LSB (300–2800 Hz, znana nośna **14 200 036,35 Hz**). Dane PCM IQ przechodzą przez ten sam generator FFT co w SDRconnect, standardowy detektor i HCE, aż do opublikowanej migawki. Dla UDP worker otrzymuje biny bajtowe, nie IQ. To pomiar software-in-the-loop, nie odbiór antenowy ani test fizycznego SDR.

Złączone wypowiedzi: `2086-149214-{0001,0004,0000}` i `1673-143396-{0014,0000,0015}`, z 200 ms ciszy po każdym pliku. Domyślne progi HCE, czułość detektora 50, wykres wyłączony. Każdy wariant: 3408 próbek publikacji w łącznym czasie ok. 136 s (dwie osoby × dwa tryby). Udział HCE liczony względem całego czasu odtwarzania, razem z chwilami bez detekcji; MAE liczony tylko tam, gdzie istniała detekcja. Wyniki przed rastrem:

| Wejście | HCE przez LOCKED + HOLD | MAE w czasie detekcji: standard → wybrana | MAE, gdy wybrano HCE: standard → HCE |
|---|---:|---:|---:|
| SDRconnect 500 kS/s, surowe FFT 32768 | 554/3408 (16,3%) | 98,28 → 84,56 Hz | 82,47 → 1,19 Hz |
| SDRconnect 1 MS/s, lokalne FFT z IQ | 1675/3408 (49,1%) | 101,14 → 55,96 Hz | 89,96 → 1,41 Hz |
| SDRconnect 192 kS/s, długie okno zastąpione lokalnym FFT | 971/3408 (28,5%) | 101,45 → 74,84 Hz | 90,87 → 1,37 Hz |
| Biny UDP 192 kS/s, FFT 32768 bez IQ | 0/3408 (0%) | 101,45 → 101,45 Hz | — |

Dodatkowa próba UDP dla głosu 2086 przy 500 kS/s (okno 65,5 ms): HCE wybrano przez 15,2% czasu dla USB i 6,0% dla LSB. Gdy wybrano HCE, MAE spadł odpowiednio z 36,35 do 1,03 Hz i ze 121,35 do 0,99 Hz. Brak blokady przy 192 kS/s nie oznacza zatem, że ścieżka UDP jest niezdolna do LOCKED.

Kontrola A/B dla głosu 2086 przy 192 kS/s: surowe FFT 32768 (171 ms, 5,86 Hz/bin) nie uzyskało żadnej blokady w żadnej wstędze; lokalne FFT z tego samego IQ (64 ms, 15,63 Hz/bin) dało 34,5% USB i 36,9% LSB wybranego HCE. Dłuższe okno częściej rozmywało harmoniczne ruchomego F0: surowe FFT częściej zgłaszało brak czytelnych harmonicznych (USB: 453 próbek wobec 117). W dodatkowym, 23,76-sekundowym nagraniu (LibriSpeech `1272-128104-{0000,0001,0002}`) żaden z przebiegów workera nie zablokował nośnej. Nie zmieniano progów liczby harmonicznych, SNR, względnego poziomu, rozrzutu F0 ani pewności.

Rozdzielczość i poprawne RF są warunkami koniecznymi, ale nie wystarczają do LOCKED. Stale powtarzane lub nakładające się okna nie zwiększają liczby niezależnych obserwacji. Brak danych, odrzucenie słabych ramek, niewystarczająca zmienność F0 i konkurencyjne grzebienie wyjaśniają pozostawanie w ACQUIRING; poza użytecznym pasmem, przy niewystarczającej rozdzielczości lub po upływie HOLD detektor wraca do standardu. Dodatkowo odrzucane są okna starsze niż 500 ms na podstawie **czasu przechwycenia**, nie samego przyjścia ramki widma.

Reprodukcja po połączeniu wypowiedzi do plików mono PCM16:

```powershell
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-worker-wav raw speaker2086.wav speaker1673.wav
# Tak samo dla: zoom (1 MS/s), long (192 kS/s z IQ), udp (192 kS/s, bez IQ), udp-short (500 kS/s, bez IQ).
dotnet run --project Tests/ConnectionTimeoutChecks -c Release -- --hce-presentation-only
dotnet run --project Tests/ConnectionTimeoutChecks -c Release -- --panorama-ssb-benchmark-only
```

### Renderowanie

W trzech naprzemiennych przebiegach Release/headless (200 odświeżeń każdy) nie przebudowano geometrii znaczników ani razu — zarówno na niezmienionym HEAD, jak i z naprzemiennym wyborem standard/HCE przy niezmienionych częstotliwościach po rastrze. P95 odstępu renderowania: 0,921–0,949 ms na HEAD i 0,951–1,003 ms po zmianie. Testy wodospadu przeszły w obu wersjach: zmiany nakładek nie ponawiają rasteryzacji tej samej historii, a koszt przekazania nowych wierszy w UI pozostawał na poziomie około 4–6 µs (3840×64 i 7680×64). Pomiar nie obejmuje fizycznego SDR ani natywnego renderowania monitora.

### Regresja po audycie

Kompilacja aplikacji Release: 0 błędów i 0 ostrzeżeń. Przeszły ukierunkowane testy HCE, przełączania źródła i rastra, publikacji, współbieżności workera, akwizycji, podpowiedzi i renderowania. Pełny przebieg: 121 zestawów PASS, 5 FAIL, 31 SKIP, 0 TIMEOUT; w zestawie SSB dodatkowo 2 oczekiwane XFAIL. Wszystkie pięć niezaliczonych zestawów odtworzono także na niezmienionym HEAD: akceptacja szumu przez detektor czasowo-częstotliwościowy, mapa intensywności FPGA i trzy wywołania refleksyjne ze złą liczbą parametrów (`ssb-detections`, `sdr-timing`, `ssb-stream`).


## Optymalizacja na IQ z anteny — 2026-12-24

### Dane i metoda

Przechwycono trzy strumienie z bufora IQ działającego FTX1Control, bez przestrajania odbiornika i bez blokowania procesu. RSPdxR2 z SDRconnect Headless, środek 7 100 000 Hz, 500 000 próbek zespolonych/s, przeplatane I/Q w little-endian PCM16 (`.cs16`). W każdej sesji zachowano jeden ciągły segment; nie wykryto brakujących próbek. Pliki nie są częścią repozytorium i pozostają w `bin/HCE-IQ-2026-12-24`.

| Plik | Próbki I/Q | Rola |
|---|---:|---|
| `115430961-7100000-500000-1.cs16` | 90 136 552 | Wybór wariantu; 180,27 s |
| `115944954-7100000-500000-1.cs16` | 60 126 952 | Niezależny późniejszy odbiór; 120,25 s |
| `120417229-7100000-500000-1.cs16` | 50 098 744 | Trzecia próba, dwa estymatory zasilane podczas odbioru; przeanalizowano pierwsze 96,44 s |

Na pierwszym materiale wystąpiło 4731 słabych, 4907 średnich i 3272 silniejszych próbek detekcji wg odczytów SNR poniżej 6 dB, 6–10 dB i od 10 dB (roboczy wskaźnik detektora, nie pomiar skalibrowany w RF). Obecne są także trwałe wąskie linie, np. przy 7 068 185 Hz i 7 037 653 Hz: około 34 i 33 dB nad medianą tła w dolnym kwintylu przekrojów FFT. Nie przypisano im ręcznie rodzaju emisji.

Benchmark liczy standardowe detekcje raz (Edge & Shape, czułość 50, zegar sygnałowy i krok 40 ms) i podaje tę samą listę oraz ten sam materiał IQ wszystkim wariantom. FFT bazowe powstaje jednym wspólnym generatorem. Do powtarzalnego replayu wyłączono miękki budżet czasu ściennego, żeby obciążenie komputera nie zmieniało materiału dostarczanego poszczególnym wariantom; tryb na żywo zachowuje limit 6 ms. Są to próbki **detekcja × czas**, nie odsetek unikalnych QSO, a `LOCKED` oznacza świeżą estymatę, bez doliczania `HOLD`. Próba na żywo używała bezpośrednio próbek zapisywanych przez działający odbiornik, równolegle do istniejącego UI, bez podmiany biblioteki ani zmiany ustawień użytkownika.

```powershell
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-iq nagranie.cs16 lsb 7100000 500000
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-modulate glos.wav proba.cs16 usb 500000 36.35
dotnet run --project Tests/SsbSignalDetectorChecks -c Release -- --hce-iq proba.cs16 usb 14200000 500000 14200036.35
```

Dla prób kontrolowanych dodaj do modulacji `--gaps` (240 ms ciszy co 2,4 s), `--qsb` (płynny spadek amplitudy do 20%), `--burst` (80 ms zakłócenia co 3,1 s) lub `--stress` (wszystkie trzy). Nośna referencyjna jest ustawiona cyfrowo; nagrania z anteny nie mają referencji, więc poniżej nie przypisuje się im MAE ani liczby trafnych blokad.

### Hipotezy i eksperymenty

W pierwszym odbiorze bazowym mediana dominacji najlepszej hipotezy wyniosła **0,192** (p10/p90: 0,026/0,453; próg 0,34). Mediana zgodności to **0,452** (0,258/0,813; próg nowej blokady 0,72). Mediana odstępu od konkurencyjnego maksimum wyniosła **179 Hz** (74–356 Hz pomiędzy p10 a p90). W 1652/4391 świeżych dopasowaniach z F0 i konkurentem odstęp mieścił się do 12 Hz od niezerowej wielokrotności bieżącego F0. To wskazówka struktury aliasowej, **nie etykieta błędnej nośnej**. Na zapisie kontrolnym mediana dominacji/zgodności była jeszcze niższa: 0,132/0,379.

Pierwszy zapis z anteny: wariant bazowy wybierał HCE w 247/12910 próbek (41 w `LOCKED`). Przy zmianie jednego parametru wybrano HCE odpowiednio: cztery/sześć harmonicznych 710/157; poziom 12/18 dB 247/247; akumulacja 2/5 s 291/0; lokalne okno ok. 48/80 ms 323/455; zmienność F0 18/32 Hz 247/247; dominacja 0,25 342; zgodność 0,62 247. Ważenie zgodności w czasie zwiększyło średnią zgodność z 0,510 do 0,532, redukcja wagi jednej słabej sprzecznej obserwacji między wspierającymi do 0,517, a połączenie do 0,538. Żadne z tych trzech rozwiązań nie zwiększyło liczby wybranych wyników na tym zapisie. Wzmocnienie głosu obserwacji proporcjonalnie do jakości i energii zmniejszyło ją z 247 do 237. Warianty łączone i rozkłady wypisuje benchmark.

Ramki bez dopasowanego grzebienia nie dokładają masy konkurencyjnym hipotezom ani do mianownika zgodności. Przerwa nadal starzeje dowody w oknie i odbiera bieżące potwierdzenie; nietrafiony, ale zaakceptowany grzebień może natomiast głosować przeciw hipotezie. Próba z samymi przerwami nie wykazała, by to one samodzielnie tłumaczyły niski wynik (bazowy udział dla tych samych czterech klipów wzrósł z 13,3% bez modyfikacji do 37,1% z przerwami). Przy QSB udział bazowy wyniósł 19,6%, przy krótkich zakłóceniach 18,2%. Krótkie FFT dało w tych trzech próbach odpowiednio 53,2%, 46,2% i 39,8%, bez błędów ponad 25 Hz. Nie znakowano pojedynczych głosek bezdźwięcznych w materiale antenowym.

### Wariant do porównania w aplikacji

Krótsze lokalne okno jest **optymalizacją wejścia**, nie zmianą progów. Przy rozdzielczości spełniającej dolną granicę F0 można użyć okna około 48 ms (przy 500 kS/s: 47,10 ms) zamiast surowego 65,54 ms. Opcjonalny zoom działa przy maksymalnie ośmiu aktywnych detekcjach; gdy surowe FFT wymaga zoomu z dotychczasowych powodów, zachowujemy dotychczasową ścieżkę. Zachowano regułę niezależności okien, limit czasu, wszystkie warunki blokady i publikację bez sprzężenia zwrotnego.

| Zbiór | Baza → krótsze okno: użycie HCE | Baza → krótsze okno: próbki LOCKED | MAE całej wybranej nośnej | MAE tylko użytych estymat HCE |
|---|---:|---:|---:|---:|
| 18 klipów referencyjnych, USB/LSB | 1505 → 3344 / 8032 (18,7% → 41,6%) | 230 → 472 | 69,87 → 51,74 Hz | 1,21 → 0,94 Hz |
| 6 klipów z przerwami, QSB i zakłóceniami łącznie | 712 → 2033 / 3771 (18,9% → 53,9%) | 66 → 194 | 82,40 → 49,28 Hz | 1,65 → 0,70 Hz |
| Antena, pierwszy zapis | 247 → 323 / 12910 (1,9% → 2,5%) | 41 → 21 | — | — |
| Antena, niezależny drugi zapis | 0 → 121 / 7310 (0% → 1,7%) | 0 → 3 | — | — |
| Trzeci odbiór, test równoległy w czasie rzeczywistym | 0 → 0 / 5701 | 0 → 0 | — | — |

Na klipach referencyjnych i we wszystkich próbach zakłóceniowych wybrany HCE nie przekroczył 25 Hz błędu. Dotychczasowe negatywne testy stałych i oktawowych grzebieni, tonów, szumu, sygnałów cyfrowych i nakładających się grzebieni nadal działają jako zabezpieczenie. Na antenie wzrost pokrycia wynikał w dużej części z `HOLD`, a nie z powtarzalnego wzrostu świeżej blokady. Dlatego wariant jest **opcjonalny**: przed uruchomieniem nowego buildu ustaw `FTX1_HCE_SHORT_WINDOW=1`. Żaden wariant nie zmienia panoramy HAM ani renderera znaczników.

Koszt p95 analizy jednej detekcji na dwóch zapisach antenowych wzrósł z 0,073/0,067 ms do 0,144/0,112 ms. Test procesora dla ośmiu detekcji przy 500 kS/s dał p95 ok. 1,07 ms na cykl (limit 6 ms), bez pominięć. Przy dziewięciu detekcjach opcjonalny zoom się wyłącza (p95 ok. 0,38 ms). W równoległym pomiarze antenowym zanotowano 3 pominięte analizy bazowe i 0 w wariancie krótkim.
## Eksperyment RF: stała nośna a ruchome aliasy (24.12.2026)

Wariant A to dotychczasowe FFT i głosowanie. B: ustaw tylko `FTX1_HCE_RF_TRACK=1` przed startem procesu. B ma pierwszeństwo przed osobnym eksperymentem krótkiego FFT. Wariant A można wymusić przez `FTX1_HCE_V1=1`. Wariant łączony jest dostępny w replay jako `short-rf`.

Już A śledzi wiele możliwych częstotliwości. Jednak po 3 s głos ma wagę exp(-1,6) ≈ 0,20 i jest dodatkowo dzielony przez liczbę aliasów. B utrzymuje równą pamięć czasową w tym samym oknie i normalizuje jakość między grzebieniami, nie między ich kopiami. Każda kopia głosuje na siatce co 2 Hz z szerokością parametru 5 Hz. Przesunięcie środka wyszukiwania nie przemieszcza historii RF. Dopuszczamy odchylenie 11 Hz, ale wymagamy co najmniej sześciu najlepszych dopasowań o jakości ≥0,52 w granicach 6 Hz. Dla par (RF,F0) sprawdzamy wariancję RF ≤49 Hz² oraz czy przesunięcia o k·F0 mają istotnie większą wariancję. Dodatkowe veto odrzuca ≥80% F0 zgodnych z wielokrotnościami wspólnego odstępu 40–106 Hz (tolerancja 6 Hz). To zabezpieczenie m.in. przed skokami 118/177/236 Hz przy stałym grzebieniu. Pozostaje test aliasu fazowego. Dominacja/zgodność 0,20/0,55; ponowne potwierdzenie w 0,13–0,8 s może przetrwać niespójną ramkę. HOLD nadal 5 s. Wstępny wariant bez sześciu ścisłych potwierdzeń błędnie wybrał przesunięcia ok. 129 i 228 Hz i został odrzucony.

### Odtwarzanie

Z katalogu głównego, PowerShell, Python 3.9+ z NumPy. Materiały lokalne nie trafiają do Git. Do generowania użyto 9 plików speaker*.wav (mono PCM16 16 kHz), każdorazowo w kolejności leksykograficznej. Tło 1 i 2 różni się, mówcy są ci sami. Test radio: kompresja tanh, filtr 300–2850 Hz, druga droga 0,85 ms o amplitudzie 0,78 i zmianie fazy 0,37 Hz, sąsiad 3100 Hz o amplitudzie 1,25, bezpośrednia składowa 10/16/22 dB ponad RMS tła w kanale przed dodaniem sąsiada i odbicia. Znane RF 14 305 036,35 Hz w układzie współrzędnych replay. To kontrolowana domieszka do rzeczywistego IQ, nie emisja o znanej nośnej odebrana z anteny.

```powershell
$t = 'Tests/SsbSignalDetectorChecks'
$b = 'bin/HceRfAB'
$a = 'bin/HCE-IQ-2026-12-24'
dotnet build $t -c Release -o "$b/run"
$dll = "$b/run/SsbSignalDetectorChecks.dll"
New-Item -ItemType Directory -Force "$b/validation"
python "$t/hce_radio.py" "$a/115430961-7100000-500000-1.cs16" "$b/speech" $b
python "$t/hce_radio.py" "$a/115944954-7100000-500000-1.cs16" "$b/speech" "$b/validation"
foreach ($family in 'reference','stress','radio') {
    python "$t/hce_ab.py" $dll $b $family --logs "$b/logs"
}
python "$t/hce_ab.py" $dll "$b/validation" radio --logs "$b/logs2"
python "$t/hce_ab.py" $dll $a air --logs "$b/logs"
```

Wiersze rf: wariant, ID, sekundy IQ, środek, reprezentant grzebienia RF, F0, jakość, lider i druga hipoteza przed HOLD. F0=0 oznacza brak grzebienia. Inne kopie to reprezentant + k·F0. Wiersze lock: wariant, ID, sekundy publikacji, wybrane RF, F0. Epizod zaczyna się przy nowej blokadzie po braku ważnego wyniku; HOLD→LOCKED nie jest nowym epizodem. Nowe ID to nowa akwizycja, niekoniecznie nowy korespondent. Mediana od pierwszej detekcji dotyczy tylko ścieżek z blokadą. Pokrycie = (LOCKED+HOLD)/publikacje detekcji, udział HOLD = HOLD/(LOCKED+HOLD). Błędy bezwzględne przed rastrem ważone czasem użycia, także w HOLD. Replay 25 Hz bez limitu czasu CPU.

| Zbiór A→B | Epizody | Publikacje LOCKED | Mediana do pierwszej [s] | HOLD [%] | Pokrycie [%] | P95 błędu [Hz] |
|---|---:|---:|---:|---:|---:|---:|
| 18 referencji | 10→18 | 230→1378 | 10,02→3,20 | 84,7→75,8 | 18,74→71,02 | 2,47→3,60 |
| 6 QSB/przerwy/impulsy | 3→5 | 66→467 | 22,12→2,80 | 90,7→84,0 | 18,88→77,46 | 2,60→2,54 |
| 18 radio, tło 1 | 4→13 | 66→465 | 5,36→3,40 | 86,4→81,6 | 6,79→35,24 | 1,33→4,50 |
| 18 radio, tło 2 | 2→15 | 30→351 | 5,56→3,52 | 87,2→86,2 | 3,50→37,90 | 0,67→2,28 |
| 3 pełne zapisy antenowe | 2→6 | 41→20 | 42,90→2,92 | 83,4→96,0 | 0,94→1,89 | brak wzorca |

Na tle 1 same niższe progi dały 10 epizodów i 23,65% pokrycia, nowa akumulacja z dawnymi progami 12 i 29,07%. Na 60 próbach znanych: 10 280 okien, 5493 z grzebieniem, 2745 z kopią najlepszego grzebienia w ±11 Hz wzorca (test modulo F0, nie dowód poprawnej ekstrakcji). W tej ostatniej grupie lider w ±20 Hz: 2121→2369. Brak grzebienia obejmuje również ciszę i odrzucenia przed dopasowaniem. Zmiana wyboru nie naprawia ekstrakcji.

Pierwszy zapis, ID 12: 32,91/33,11/34,79 s, F0 110,30/111,64/162,91 Hz, kopie RF 7 076 513,37/516,64/518,96 Hz, lider A 7 076 407,26/406,92/519,89 Hz. B zablokował 7 076 521,04 Hz w 35,76 s. Drugi zapis, ID 23: w 27/30 okien przed blokadą B lider A już był w ±15 Hz od 7 168 735,87 Hz, lecz A nie uzyskał LOCKED. Są więc zarówno przegrane głosowania, jak i niepotwierdzone stabilne hipotezy. Nie znamy rzeczywistej nośnej tych stacji. Obie bazowe blokady antenowe były poza 7,0–7,2 MHz, B miał trzy w tym zakresie. Nie przypisujemy wszystkich detekcji mowie SSB.
