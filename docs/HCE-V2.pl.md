# HCE V2 — estymacja nośnej SSB w bezwzględnych współrzędnych RF

25.12.2026 • porównanie A/B • **domyślnie HCE V2**, poprzednia wersja V1 jest w wynikach oznaczona jako P.

Na trzech nagraniach antenowych wykorzystanie nośnej wzrosło z 0,943% do 3,618% czasu zaakceptowanych detekcji (3,84×, poniżej celu 5×). Liczba nowych analiz kończących się LOCKED wzrosła z 16 do 92 (5,75×), a liczba śladów z blokadą z 2 do 9. To nie jest sam efekt HOLD. Nie znamy jednak prawdziwej RF tych stacji. Na 116 plikach IQ ze znaną RF uzyskano 57,875% zamiast 9,922% i ani jednego epizodu z błędem >20 Hz. P jest precyzyjniejszy na swoim znacznie węższym zbiorze akceptacji. Zmiana domyślnego wariantu nie oznacza potwierdzenia dokładności wszystkich blokad antenowych.

## Uruchomienie w FTX1Control

Zwykły start aplikacji bez flag wybiera **V2**. Aby uruchomić poprzednią wersję **V1 (P)**, ustaw na czas startu `FTX1_HCE_V1=1`. Dla porównania zachowaj te same ustawienia i źródło SDR. HCE musi być włączone, a do **użycia** wyniku musi być włączona korekta nośnej. Sama flaga nie zmienia tych opcji. Zakończyć poprzedni proces przez „Zakończ aplikację” w zasobniku (samo ukrycie okna nie wystarczy). W nowej sesji PowerShell z katalogu projektu:

```powershell
$env:FTX1_HCE_V1 = '1'
try {
    Start-Process -FilePath (Resolve-Path '.\bin\Release\FTX1Control.exe').Path
} finally {
    Remove-Item Env:FTX1_HCE_V1
}
```

Wariant jest wybierany raz na proces. Pierwszeństwo przy wartości `1`: `FTX1_HCE_V1` → `FTX1_HCE_V2` (zgodność ze starszymi skryptami) → `FTX1_HCE_RF_TRACK` → `FTX1_HCE_SHORT_WINDOW`. Powrót do V2: zakończyć proces i uruchomić normalnie ten sam EXE bez flag. Nie ma drugiej instalacji, zapisu profilu ani migracji ustawień. Benchmarki nie wymagają uruchamiania radia.

**Punkt startowy:** promień 500 Hz; pasmo 300–2900 Hz; F0 65–450 Hz; 5 harmonicznych nominalnie; SNR pików 6 dB; tolerancja dopasowania 15 Hz; minimum 1500 ms obserwacji, rozrzut F0 25 Hz, próg pewności RF 70, 10 analiz/s, HOLD 5 s. Nie wydłużać HOLD dla poprawienia statystyk. `WindowSeconds` pozostaje parametrem dawnej ścieżki, w tym mowy; 12 s pamięci RF i ostatnie 2 s V2 nie są nowymi opcjami UI. Raster 500 Hz jest parametrem oceny, a nie warunkiem HCE.

## 1. Audyt: gdzie ginie informacja

Punkty odniesienia: [architektura](SSB-Harmonic-Carrier.pl.md), [ekstrakcja](HCE-Extraction.pl.md), [audio](HCE-Audio-results.pl.md), [audyt RF/audio](HCE-RF-Audio-audit.pl.md). Sprawdzono pobranie danych SDR, zegar workera, dopasowanie śladu, ekstrakcję, decyzję, publikację i ścieżkę audio. HCE nie naprawi braku zaakceptowanej detekcji: w poprzednim audycie aż 245/610 przypadków nie miało wejścia detektora. Nie obniżano czułości ani progów detekcji, aby zmienić ten mianownik.

- **P już głosuje w RF.** Problemem nie jest samo użycie offsetu. W krótkiej, zanikającej pamięci (ok. 3 s) zostaje niewiele dobrych obserwacji. Rozdzielanie wagi pomiędzy aliasy osłabia głosy o małym F0. Wybór kilku najlepszych dopasowań nie odtwarza informacji odciętej wcześniej.
- **Ruchoma maska.** Nominalnie szeroki wycinek dodatkowo ogranicza pasmo detekcji z marginesem 90 Hz. Zmieniają się widoczne harmoniczne, wybielanie i ranking F0. W zachowanych danych ekstraktora C dla przesunięć +137/−171 Hz potwierdzono 150/29 świeżych blokad przy ruchomych granicach i 71/71 przy stałych. To test wrażliwości, nie dowód, że szersze zawsze znaczy lepsze.
- **Kaskada warunków P.** Wymagania obejmują m.in. ≥4 obserwacje rozpięte na ≥1,5 s, rozrzut F0 25 Hz i po składaniu oktaw 17,5 Hz, zgodność fazową aliasów ≤0,72, przewagę ≥0,34, konsensus ≥0,72, ciągłość 60%, świeże wsparcie i ponowne potwierdzenie. Kilka kryteriów odrzuca te same trudne fragmenty. Dla pierwszego IQ mediany przewagi i konsensusu wyniosły ok. 0,192 i 0,452. Zliczenie archiwalnych wierszy audytu potwierdziło 260 odrzuceń wśród 269 obiecujących okien; „obiecujące” nie oznacza poprawnej RF.
- **Odtworzony punkt odniesienia** (`115430961-7100000-500000-1.cs16`, 12 910 publikacji): P 247 użyć, w tym 41 publikacji LOCKED (1,91% / 0,32%); minimum 4 harmoniczne 710/88; okno 5 s bez innych zmian 0 użyć; krótsze okno FFT 323/21. V2 na tym samym pliku 507/110. W dwóch pozostałych nagraniach P 0/0, V2 140/38 i 301/85.
- **Wnioski z poprzednich prób.** Wariant Stationary oddzielił nieruchomą RF od ruchu F0, lecz na antenie zwiększał głównie HOLD. Łagodniejsze wybieranie pików nie rozwiązywało aliasów. C poprawiał ranking grzebienia, ale sam wynik jednej ramki nie wystarczał. Nie zastąpiono go droższym modelem ani osobnym głosowaniem audio z tych samych danych. W archiwalnej prostej regule 63/187 przypadków blind miało błąd >20 Hz, w tym 26 zgodnych z F0 z WAV. Nie przyjęto więc najlepszego chwilowego wyniku jako korekty.

## 2. Tor sygnału i matematyka

```
zaakceptowana detekcja + baza przed rastrem + wstęga
  → stały lokalny wycinek FFT/IQ → grzebień → rodzina hipotez RF
  → mapa dowodów śladu → kandydat, konkurent, rozrzut i testy aliasów
  → potwierdzenie / śledzenie / powrót do bazy → dotychczasowy raster
```

Nie ma skanowania pasma, nowych stacji, dodatkowego odpytywania SDR ani sprzężenia zwrotnego do trackera. Edge & Shape, Temporal-Frequency, filtry wąskopasmowy i stałej energii, fuzja i stabilizacja pozostają przed HCE. Nie zmieniono wyboru nośnej bliższej wstędze. Stara analiza nadal dostarcza pewność mowy i decyzję filtra, niezależnie od nowej decyzji RF. HCE Audio i markery nie stają się drugim źródłem głosów.

### Obserwacja

Dla znaku s = +1 (USB) lub −1 (LSB) i kotwicy r₀ równej pierwszej bazie śladu przyjmujemy x = s·(RF − r₀). Zęby spełniają xₙ ≈ xᶜ + n·F0. Przesunięcie bazy w następnej ramce nie przesuwa historii. Nominalny wycinek w osi x to [low − R, high + R], domyślnie [−200, 3400] Hz, dla LSB w RF [−3400, 200]. Ochrona przed sąsiadem: stała maska z pierwszej detekcji z marginesem ekstraktora; przy bardzo wąskiej detekcji (<1 kHz) pozostaje szeroki wycinek. Centrum lokalnego zoomu również nie podąża za każdym krokiem bazy. Braku próbek nie uzupełniamy zerami.

W replay 32 768 próbek przy 500 kS/s daje 65,536 ms i 15,26 Hz/bin. Dokładność podbinowa wynika z dopasowania wielu zębów, nie z rozdzielczości mapy. Pozostają dostępne istniejące FFT IQ i lokalny zoom z decymacją CIC i oknem Hann. Dla mocy stosujemy projekcję C: usuwanie lokalnej obwiedni, ranking okresowości co 2 Hz (wektoryzacja obliczeń Goertzela), fazę, iteracyjne dopasowanie po centroidach z ograniczeniem wpływu pojedynczego maksimum. Liczą się rozpiętość (≥600 Hz), pokrycie, parzyste i nieparzyste zęby, energia oraz jakość względem przypadkowego dopasowania. Minimalny poziom 15 dB i ograniczenie tonalności 0,85 chronią przed słabym tłem i jedną linią. Dla natywnego widma bajtowego UDP lub zbyt gęstego wycinka dla projekcji (limit 512 binów) używany jest fitter pików. Zbyt zgrubne widmo API nie daje precyzyjnej korekty.

Jedna ramka wnosi **jeden** najlepszy grzebień i wszystkie dopuszczalne przesunięcia o k·F0. Drugie i trzecie F0 są diagnostyczne. Nie sumujemy wielokrotnie tego samego widma przez niezależne traktowanie ekstraktorów. Minimum ekstrakcji to max(3, minimum nominalne − 2); w C warunek dwóch zębów każdej parzystości wymusza co najmniej cztery. Dwa zęby nie wystarczają do rozstrzygania numeracji. Ponowiony znacznik lub odstęp krótszy od niezależnego okna z tolerancją 2 ms nie dodaje dowodu. To ogranicza nakładanie próbek, nie usuwa korelacji między sylabami.

### Mapa i konkurencja

Mapa co 2 Hz obejmuje ±2R względem r₀, aby pomieścić ruch bazy. Szukamy w ±R od **bieżącej** bazy z 4 Hz zapasu na siatkę. Po regresji odrzucamy wyjście dalej niż R + 3 Hz, w strefie brzegowej ograniczamy korektę do R. Dla R = 500 Hz mapa ma 1001 elementów. Nie ma priora rastra ani dostępu do wzorca.

```
w = Q · √E · clamp((liczba_zębów − minimum + 3)/4, 0,15, 1)
xₖ = offset + k·F0
h = 2 · clamp(4 + 0,45·σ, 5, 8) Hz
M(x) += w · w_pasma(xₖ) · max(0, 1 − ((x − xₖ)/h)²)
```

Q i E oznaczają jakość oraz udział energii grzebienia. Wyjście skrajnych zębów poza pasmo **danej hipotezy** zmniejsza wagę liniowo, do minimum 0,35. Jądra jednego grzebienia są rozłączne przy domyślnych F0: jedna ramka nie może zwielokrotnić głosu w danym binie. Nie dzielimy wagi przez liczbę aliasów. Mapa jest sumą dowodów, a nie unormowanym rozkładem prawdopodobieństwa.

Zanik exp(−Δt/12 s) i odejmowanie reszty po 12 s ograniczają pamięć. Bufor kołowy ma 12·tempo + 4 miejsca. Dla maksimum porównujemy konkurenta oddalonego o ≥20 Hz. Przewaga = 1 − M₂/M₁. Dla każdej obserwacji wybieramy najbliższy alias. Konsensus to udział wag z resztą ≤11 Hz. Korekta podbinowa jest średnią ważoną reszt z ograniczeniem wpływu powyżej 4 Hz; σ obejmuje rozrzut reszt i niepewność grzebieni. To miara rozproszenia, nie skalibrowany przedział ufności.

### Decyzja i czas życia

1. **ACQUIRING / CANDIDATE.** Bez użytecznej blokady wyjściem pozostaje baza. Kandydat widoczny w diagnostyce nie jest decyzją strojenia.
2. **Pozyskanie.** Co najmniej 7 zgodnych obserwacji (reszta ≤7 Hz, jakość ≥0,50, domyślnie ≥4 zęby) na odcinku ≥1,5 s, w tym ≥2 w ostatnich 2 s. Co najmniej 30% musi mieć E ≥0,45. Jeśli w ≥20% z nich silna linia (>15% mocy wycinka wraz z sąsiednimi binami) leży w odległości <30 Hz od rozwiązania, odrzucamy je zamiast promować kolejny alias. Taka linia może udawać zerowy ząb dla dowolnego F0.
3. **Niejednoznaczność.** Wymagamy ≥5 grup F0 oddalonych o ≥3 Hz, stabilnej RF w porównaniu z hipotezami ±F0, małej zgodności ze wspólnym okresem aliasów (≤0,72) i rozrzutu po złożeniu oktaw ≥0,48 progu F0. Przewaga ≥0,20, konsensus ≥0,42, σ ≤8 Hz. Wynik pewności RF łączy liczbę mocnych ramek, konsensus, przewagę i σ; nie jest prawdopodobieństwem mowy.
4. **LOCKED.** Bieżący grzebień ≥4 zęby i reszta ≤8 Hz. Co najmniej dwa potwierdzenia w granicach 7 Hz w czasie 0,13–1,5 s, a przy konsensusie <0,60 trzy. Utrzymanie w granicach 10 Hz: 5 mocnych ramek, jedna niedawna, przewaga 0,10, konsensus 0,30, próg pewności niższy o 5, aktualna reszta ≤11 Hz i ≥3 zęby. Wygładzanie 0,75 starej + 0,25 nowej RF. Nie odnawiamy blokady samą historią.
5. **HOLD / FALLBACK.** Przerwa w mowie nie przedłuża terminu ważności. Po upływie HOLD lub wyjściu poza promień wraca baza. Trzy mocne sprzeczności (>20 Hz, odstępy ≤1 s) czyszczą blokadę. To nie jest natychmiastowy identyfikator korespondenta. Zmiana tożsamości detekcji, wstęgi, geometrii, źródła lub epoki strumienia, utrata śladu, brak pokrycia albo luka analiz >max(0,75 s; 2,5/tempo) zapobiegają kontynuacji starej mapy. Budżet i wygaszanie na zegarze sygnałowym pozostają w istniejącym torze.

## 3. Protokół i materiał

A/B bez budżetu: jeden przebieg podstawowego detektora replay (Edge & Shape, standardowa czułość 50), te same zaakceptowane detekcje, baza, wstęga, zegar sygnałowy i widmo. Sprawdzana równość ciągów (czas publikacji, baza, koniec FFT). To **nie** jest pełne odtworzenie indywidualnego profilu fuzji Edge/TF operatora. W plikach z wzorcem dotychczasowe przypisanie detekcji do testowanej stacji wymaga bazy w ±550 Hz od wzorca; referencja nie trafia do ekstraktora, mapy ani decyzji. Nie mierzymy czułości wykrycia stacji ani wszystkich możliwych błędów detektora.

Mianownik to suma czasu istnienia kwalifikujących się detekcji (publikacje co 40 ms, ślady równoległe liczone osobno), również bez blokady. Nie jest to długość plików. Świeża analiza LOCKED = nowy dodatni czas końca FFT w stanie LOCKED; nie każda publikacja tego stanu jest osobnym pomiarem. Epizod to nieprzerwany ciąg LOCKED/HOLD do powrotu do bazy lub końca śladu. Pierwsza blokada jest liczona od powstania śladu, tylko dla śladów z blokadą. Długości na końcu nagrania są ucięte. Kolejne publikacje są skorelowane; nie należy traktować ich jak niezależnych prób statystycznych.

| Zbiór | Pliki / z detekcją | Publikacje | P użycie | V2 użycie | Pliki z LOCKED P → V2 |
|---|---:|---:|---:|---:|---:|
| train | 26 / 26 | 14 127 | 14,646% | 77,214% | 11 → 26 |
| validation | 16 / 14 | 4 321 | 10,021% | 54,293% | 4 → 12 |
| holdout historyczny | 8 / 8 | 2 289 | 7,165% | 48,493% | 1 → 7 |
| extra | 18 / 18 | 7 214 | 6,044% | 63,529% | 4 → 16 |
| blind historyczny | 24 / 15 | 4 128 | 0% | 9,569% | 0 → 5 |
| v2test — nowi mówcy | 24 / 23 | 7 560 | 10,992% | 47,606% | 6 → 20 |
| antena, bez wzorca | 3 / 3 | 26 200 | 0,943% | 3,618% | 1 → 3 |

- Istniejące pliki `bin/HceRfAB` obejmują m.in. mowę LibriSpeech dev-clean (strojenie: 1272, 1673, 1988, 2035, 2086; pozostali m.in. 2277, 777, 7976, 84), warianty zakłócone i przerwy. W `bin/HceAudit/blind` jest 12 innych mówców test-clean, 6/10/16 dB. Po analizie błędu pilota **blind nie jest już testem niezależnym**.
- Po wyborze reguł przygotowano `bin/HceAudit/v2test` z lokalnego test-clean: 61, 121, 908, 237, 1089, 1221, 1188, 1284, 2830, 1995, 4077, 3570 (6 głosów męskich i 6 żeńskich), po 16 s USB i LSB. Pasmo 300–2850 Hz, kompresja tanh, kopia opóźniona o 0,73 ms ×0,65 z przesunięciem 0,43 Hz, QSB 0,3–1, sąsiad 3050 Hz ×0,95, nastawy 12/16/22 dB względem tła, przesunięcia +241,8; −237,9; +103,3; −156,1; +45,7; −84,2 Hz względem punktów w paśmie. Niezależni są mówcy, nie odbiornik, zakłócenia ani model kanału. Poziomy nie są pomiarem chwilowego SNR po zanikach.
- Trzy oryginalne nagrania `bin/HCE-IQ-2026-12-24`: LSB, środek 7,1 MHz, 500 kS/s. Użyte także do oceny wariantów. Częstotliwości kanałów ani rastra nie uznano za prawdę.

## 4. Wyniki A/B

### Dostępność

| Materiał | Wariant | LOCKED | HOLD | Razem | Świeże LOCKED / analizy | Ślady z blokadą | Epizody | Mediana: do pierwszej / długość / ponownie [s] |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| Antena | P | 0,156% | 0,786% | 0,943% | 16 / 10 482 | 2/103 (1,94%) | 2 | 42,90 / 4,94 / — |
| Antena | V2 | 0,889% | 2,729% | 3,618% | 92 / 10 482 | 9/103 (8,74%) | 9 | 2,84 / 2,96 / — |
| Znana RF, łącznie | P | 1,393% | 8,529% | 9,922% | 222 / 15 878 | 26/174 (14,94%) | 26 | 7,36 / 6,26 / — |
| Znana RF, łącznie | V2 | 16,635% | 41,240% | 57,875% | 2658 / 15 878 | 99/174 (56,90%) | 101 | 3,32 / 7,88 / 2,80 |
| Tylko v2test | P | 1,984% | 9,008% | 10,992% | 59 / 3029 | 6/49 (12,24%) | 6 | 5,96 / 5,40 / — |
| Tylko v2test | V2 | 13,360% | 34,246% | 47,606% | 412 / 3029 | 24/49 (48,98%) | 24 | 3,24 / 5,02 / — |

„—” oznacza brak ponownego pozyskania w tym samym śladzie, nie 0 s. Dwa przypadki V2 nie wystarczają do oceny typowego ponownego pozyskania. Zmieniła się populacja z blokadą, więc różnica median czasu do pierwszej nie jest porównaniem tych samych udanych śladów.

**Fragmenty mowy (LOCKED + HOLD):** w znanej mowie z aktywnym F0 według autokorelacji oryginalnego WAV P 526 + 1552, V2 6112 + 5916 na 20 218 publikacji; w samym v2test P 141 + 332, V2 959 + 991 na 3869. Na antenie dla 10 wybranych fragmentów oznaczonych jako mowa w poprzednim audycie (dopasowanie ±61 ms i ±550 Hz) P 0 + 0, V2 91 + 103 na 619 (31,34%). Są to pomocnicze etykiety, nie pełna transkrypcja, niezależny odsłuch wszystkich śladów ani wzorzec RF.

### Błąd bezwzględny przed rastrem — znana RF

Wszystkie wartości błędu w Hz. W ostatniej kolumnie odsetki kolejno dla progów **>5 / >10 / >20 / >50 / >100 Hz**. „Wynik” obejmuje fallback. Wiersze stanów obejmują wyłącznie użycie HCE.

| Tor | N | MAE | Mediana | P90 | P95 | P99 | Maks. | Powyżej progów [%] |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| Baza | 39 639 | 140,360 | 142,661 | 225,062 | 241,800 | 284,200 | 436,350 | 99,682 / 98,900 / 96,698 / 86,367 / 77,787 |
| P wynik | 39 639 | 127,926 | 138,800 | 222,700 | 241,800 | 284,200 | 436,350 | 89,760 / 88,978 / 87,106 / 78,463 / 71,392 |
| V2 wynik | 39 639 | 71,754 | 3,184 | 219,200 | 236,350 | 284,200 | 436,350 | 43,440 / 42,072 / 41,941 / 40,294 / 38,154 |
| P LOCKED | 552 | 1,007 | 0,794 | 1,906 | 2,276 | 2,864 | 2,924 | 0 / 0 / 0 / 0 / 0 |
| P HOLD | 3381 | 1,180 | 1,060 | 2,466 | 2,496 | 2,603 | 2,924 | 0 / 0 / 0 / 0 / 0 |
| P razem | 3933 | 1,156 | 0,940 | 2,466 | 2,496 | 2,780 | 2,924 | 0 / 0 / 0 / 0 / 0 |
| V2 LOCKED | 6594 | 1,571 | 1,230 | 3,420 | 4,320 | 5,740 | 8,136 | 2,593 / 0 / 0 / 0 / 0 |
| V2 HOLD | 16 347 | 1,599 | 1,270 | 3,481 | 4,362 | 5,384 | 7,473 | 2,227 / 0 / 0 / 0 / 0 |
| V2 razem | 22 941 | 1,591 | 1,259 | 3,478 | 4,362 | 5,401 | 8,136 | 2,332 / 0 / 0 / 0 / 0 |

**Osobno v2test**, podzbiór powyższego zestawienia:

| Tor | N | MAE | Mediana | P90 | P95 | P99 | Maks. | Powyżej progów [%] |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| P LOCKED | 150 | 1,069 | 1,265 | 1,568 | 1,846 | 2,276 | 2,276 | 0 / 0 / 0 / 0 / 0 |
| P HOLD | 681 | 1,067 | 0,940 | 1,568 | 1,568 | 2,276 | 2,276 | 0 / 0 / 0 / 0 / 0 |
| V2 LOCKED | 1010 | 1,520 | 1,008 | 3,444 | 4,501 | 7,120 | 8,136 | 4,554 / 0 / 0 / 0 / 0 |
| V2 HOLD | 2589 | 1,398 | 0,896 | 3,275 | 4,136 | 5,443 | 7,473 | 2,472 / 0 / 0 / 0 / 0 |

**Błędne blokady.** W wersji końcowej na znanej RF: 0/26 epizodów P i 0/101 V2 z choć jedną korektą błędną o >20 Hz. Dla obu 0 błędów zgodnych z wielokrotnością F0 w LOCKED i 0 w HOLD (tylko gdy dostępne F0 z WAV, błąd ≥0,5 F0 i odległość od wielokrotności ≤12 Hz). W pilocie był **jeden** błędny epizod: mówca 3575, 16 dB, USB, +180,48 Hz, dwie publikacje, konsensus 0,444. Izolowane ponowne dopasowanie po ok. sekundzie wystarczyło do potwierdzenia słabej hipotezy. Nie udowodniono, że był to alias F0. Trzecie potwierdzenie przy konsensusie <0,60 usunęło ten przypadek; dlatego powstał nowy zbiór testowy. Zero zaobserwowanych błędów nie oznacza zerowego ryzyka.

### Strojenie 500 Hz z uwzględnieniem wszystkich powrotów do bazy

Porównanie z zaokrąglonym **rzeczywistym** RF źródła, nie z najbliższym kanałem wobec bazy. Poprawione i zepsute to liczby publikacji względem bazy.

| Zbiór | Wariant | MAE przed rastrem [Hz] | Trafne po zaokrągleniu | Poprawione / zepsute |
|---|---|---:|---:|---:|
| Łącznie | baza | 140,360 | 34 266 / 39 639 (86,445%) | — |
| Łącznie | P | 127,926 | 34 451 / 39 639 (86,912%) | 185 / 0 |
| Łącznie | V2 | 71,754 | 35 469 / 39 639 (89,480%) | 1203 / 0 |
| v2test | baza | 173,579 | 4599 / 7560 | — |
| v2test | P | 152,396 | 4784 / 7560 | 185 / 0 |
| v2test | V2 | 94,771 | 5677 / 7560 | 1078 / 0 |

Duża część poprawy rastra pochodzi z v2test, celowo blisko granic komórek. **Eksperyment tylko offline:** dla CANDIDATE z przyczyną RivalTooClose, wsparciem ≥7 i dwiema czołowymi RF w tej samej komórce było 451 publikacji, dodatkowe 27 poprawionych decyzji i 0 zepsutych. To zgodność dwóch hipotez, nie całej masy mapy. Nie wdrożono ani osobnego wyboru rastra, ani przyciągania RF do niego.

### Co naprawdę widać na antenie

P: 41 LOCKED + 206 HOLD. V2: 233 + 715. Największy krok w obrębie ciągłego użycia wyniósł odpowiednio 0,82 i 0,44 Hz; 0 kroków >50 Hz zgodnych z wielokrotnością bieżącego F0 w tolerancji 12 Hz. Maksymalna różnica median połówek epizodu V2 wyniosła 0,86 Hz. Przykład powtarzalności między nagraniami: okolice 7 148 005,60 i 7 148 005,38 Hz. Nie daje to pewności tożsamości nadawcy ani bezwzględnej poprawności.

**Uwaga:** 323/948 publikacji V2 jest poza pasmem 40 m, w tym 317 w pobliżu 7 314 005 Hz; P również blokował się poza tym pasmem. Nie ma pewnego oznaczenia rodzaju wszystkich emisji. Stabilny wynik może być stabilnym zakłóceniem. Nie wolno zatem utożsamiać 3,84× z liczbą poprawnych dostrojeń do rozmów SSB.

Najczęstsze przyczyny w 10 482 nowych analizach antenowych P: AmbiguousCarrier 5706, GatheringData 1973, InsufficientSignalLevel 951, InsufficientPitchVariation 936. V2: WeakSupport 3363, CentralTone 2673, RivalTooClose 1568, MovingAlias 1458, InsufficientSignalLevel 615, OutsideSearchRange 218, InsufficientHarmonics 201, NoCurrentSupport 91, ConflictingCarrier 2. To pierwsza niespełniona bramka, także podczas HOLD, nie liczba utraconych stacji. W znanym IQ V2 główne przeszkody to WeakSupport 4595, NoCurrentSupport 2560, InsufficientHarmonics 2435 i InsufficientSignalLevel 2224.

## 5. Co zmieniło wynik

Ablacje względem V2, poza dwiema liniami historycznymi. Kolumny to wykorzystanie LOCKED + HOLD oraz liczba świeżych analiz LOCKED, bez budżetu. Nie sumować przyrostów: zmiana rankingu zmienia też późniejsze podtrzymanie.

| Wariant | train % / świeże | antena % / świeże |
|---|---:|---:|
| P | 14,646 / 101 | 0,943 / 16 |
| Stationary | 64,748 / 698 | 1,889 / 8 |
| **V2** | **77,214 / 1278** | **3,618 / 92** |
| moving — ruchoma maska | 78,169 / 1344 | 3,580 / 89 |
| full — bez ograniczenia sąsiada | 70,001 / 1210 | 3,966 / 155 |
| pad150 — dodatkowe 150 Hz | 76,598 / 1291 | 2,630 / 85 |
| pad300 — dodatkowe 300 Hz | 75,600 / 1282 | 2,786 / 112 |
| low — od 150 Hz | 77,440 / 1279 | 4,057 / 107 |
| peaks — bez projekcji C | 65,824 / 926 | 0,794 / 17 |
| strict — minimum 5 bez częściowych | 77,207 / 1300 | 2,950 / 95 |
| equal — równe wagi grzebieni | 71,976 / 1196 | 3,397 / 91 |
| prior — preferencja bazy do 6% | 77,214 / 1278 | 3,618 / 92 |
| divide — podział przez liczbę aliasów | 76,917 / 1278 | 4,023 / 93 |
| noalias — bez dodatkowych testów F0 | 77,263 / 1285 | 3,618 / 110 |
| nohold — bez łagodniejszego utrzymania, HOLD nadal działa | 77,214 / 412 | 3,416 / 30 |
| pamięć 3 s | 66,638 / 870 | 3,095 / 61 |
| pamięć 6 s | 76,251 / 1258 | 3,229 / 92 |
| pamięć 18 s | 77,178 / 1278 | 3,664 / 95 |
| unguarded — bez ochrony przed linią centralną | 77,214 / 1278 | 24,454 / 1853 |

- Największe praktyczne znaczenie mają projekcja C, dłuższa akumulacja i łagodniejsze **odświeżanie** wiarygodnej blokady, nie dłuższy HOLD. Poprawa od 6 do 12 s jest mniejsza niż od 3 do 6 s; 18 s nie daje spójnego zysku. Nie wyizolowano każdej bramki pozyskania osobno ani nie odłączono wymogu świeżego dowodu.
- Stała maska zmniejsza zależność od geometrii, ale nie zawsze zwiększa dostępność. Pełne pasmo pogorszyło train. Dolna granica 150 Hz zasługuje na próbę na nowym materiale; bez wzorca antenowego nie wiadomo, ile dodatkowych trafień jest poprawnych. Częściowe obserwacje dały na antenie 9 zamiast 7 śladów, nie więcej świeżych potwierdzeń.
- Podział przez liczbę aliasów na antenie dał więcej czasu użycia, ale 8 zamiast 9 śladów i zaledwie jedno dodatkowe odświeżenie. Słaby liniowy prior nie poprawił wyników. Nie modelowano rozbieżności Edge/TF ani kierunku błędu stabilizacji na podstawie replay samego Edge. Nie ma podstaw do zmiany fuzji.
- Wyłączenie testów aliasów nie poprawiło łącznej dostępności na antenie. Usunięcie ochrony przed linią centralną dało pozornie znakomity wynik, ale w oznaczonej mowie nadal tylko 91 + 103 publikacje. Przybyły blokady na nieruchomych liniach, m.in. ok. 6 888 005 Hz. To powód odrzucenia wariantu, nie dowód na 26-krotną poprawę odbioru mowy.

## 6. Kontrole, PCM i wydajność

**Syntetyczne USB i LSB.** RF 14 200 036,35 Hz, przesunięcia 0 oraz ±25, ±50, ±100, ±150, ±200, ±250, ±300, ±400, ±500 Hz. Na każdą wstęgę P 17/19 (bez obu krańców), V2 19/19. Użycie 816 → 912 na 1235; maksymalny błąd V2 0,073 Hz w tym idealizowanym teście. Baza 780 trafień rastra, P naprawił 240, V2 336, oba zepsuły 0. Nie należy przenosić tej dokładności na mowę z anteny.

**Negatywne:** po 110 ramek na przypadek i wstęgę, V2 0 korekt na szumie, CW, pojedynczym tonie, wielotonie, stałym i oktawowym grzebieniu, symulacjach FT8/FT4/RTTY, impulsach, radarowym przemiataniu, nachodzących stałych grzebieniach i syntetycznych akordach (P na akordach 93 użycia na każdą wstęgę). To nie jest korpus prawdziwej muzyki ani pełne modulatory protokołów. Dwa ruchome głosy: V2 93 użycia na wstęgę, 0 odchyleń >20 Hz od pierwszej RF w tym układzie. Przeszły także przesterowanie, sąsiad i dryft 0,55 Hz/s. Kontrola sekwencji obejmuje duplikat, ciszę, zmianę RF o 54 Hz, ponowne pozyskanie, wygaśnięcie, przerwę danych, zmianę epoki, wstęgi, zanik detekcji i publikację z rastrem. Zmiana korespondenta jest modelowana; brak niezależnie oznaczonego rzeczywistego QSO ze zmianami na tym samym śladzie.

**Okno przy ruchomym F0**, 24 kS/s, 80 prób. Liczby LOCKED Hann / prostokąt: 1024 (42,7 ms) 58/36; 2048 (85,3 ms) 65/29; 4096 (170,7 ms) 43/0. Przy 4096 znaleziono 74/29 dopasowań. Zmniejszenie odstępu binów nie rekompensuje rozmycia ruchu F0 i przecieku. Nie zmieniono FFT całego SDR.

**PCM** (osobny replay, nie dodawać do IQ): blind, osiem wariantów filtracji, P 0, V2 13 154/30 336 w tym 2718 LOCKED, mediana 1,098 Hz, P95 4,302 Hz, maksimum 6,216 Hz. Antena P 176/1120 (15 LOCKED), V2 714/1120 (202 LOCKED), bez prawdy RF. Na materiale kontrolnym live oba 0/2328. To kontrola ekstrakcji, nie zmiana produkcyjnego HCE Audio.

**Worker z WAV 61**, V2, użycie / publikacje z detekcją USB i LSB: 192 kS/s 204/362 i 260/365; zoom 1 MS/s 271/368 i 261/369; symulowany UDP 500 kS/s 257/368 i 100/369. To różne ścieżki wejścia, nie pomiar sprzętu ani test interaktywnej płynności UI.

### Koszt lokalny Release

| Pomiar | P | V2 |
|---|---:|---:|
| DSP na przygotowanym widmie, 40 śladów, średnia / P95 / P99 [ms na ślad] | 0,027 / 0,042 / 0,047 | 0,072 / 0,078 / 0,098 |
| DSP średnio [ms na cykl 40 śladów] | 1,084 | 2,894 |
| CPU przy 10 Hz, procent jednego rdzenia | 1,1% | 2,9% |
| Alokacje pętli DSP po rozgrzaniu, 2800 analiz | 0 B | 0 B |
| Utworzenie śladu z referencją, bez późniejszych obiektów [B] | 86 036 | 108 480 |
| Publikacja 40 śladów, 192 kS/s, średnia / P95 / P99 [ms na cykl] | 1,067 / 1,451 / 1,780 | 2,959 / 3,108 / 3,193 |
| Alokacje publikacji, 200 cykli | 2 059 200 B | 2 059 200 B |
| Pominięcia 40 śladów: 192 kS/s / zoom 1 MS/s / zoom 8 MS/s | 0 / 1452 / 8657 | 0 / 2022 / 8536 |

Pominięcia obejmują rozgrzewkę (50 cykli) i odczyt diagnostyczny. Budżet ok. 6 ms jest miękki: kończy się rozpoczęta analiza. Dla 10 śladów zoom 1 MS/s V2 średnio 1,949 ms, P95 1,969 ms, 0 pominięć. Przy 40 i dużym zoomie koszt przygotowania IQ ogranicza oba warianty; nie podniesiono budżetu. Krótki test workera z 10 śladami nie zgubił bazowych ramek. CPU z licznika procesu jest przybliżony; to nie pomiar całej aplikacji na innym sprzęcie.

SIMD w rankingu C obniżyło koszt 40 śladów z 6,092 do 2,894 ms, pominięcia w publikacji 192 kS/s z 204 do 0. W 131 678 wierszach P/V2 przed i po optymalizacji wyniki poza czasem wykonania były identyczne. Osobny sekwencyjny replay antenowy z budżetem: po 6 pominięć i 10 476 analiz, P 0,943% / 16 świeżych, V2 3,637% / 93 świeże. Pominięcie zmienia historię; niewielka różnica względem przebiegu bez limitu nie jest zyskiem matematycznym. Wynik z budżetem zależy od obciążenia maszyny.

## 7. Diagnostyka i powtórzenie

Wynik diagnostyczny odróżnia bazę, kandydata, rywala, wyjście oraz stan. Podaje F0 i alternatywy, cechy dopasowania, niepewność, przewagę, konsensus, wiek potwierdzenia, przyczynę decyzji, liczniki i czas. Liczniki przyjętych/odrzuconych ramek dotyczą dopasowania grzebienia, a nie liczby LOCKED. W CSV testowym wiersz `row` ma pola:

```
row,variant,t,id,base,out,state,reason,candidate,rival,F0,harmonics,validFrames,evidence,dominance,consensus,spread,sigma,age,fftEnd,ms,budgetSkips,accepted,rejected,folded,phase
```

`map,anchor,sign,t,base64` zawiera tablicę little-endian float64 co 2 Hz; tylko testy, bez kopiowania map w aplikacji. Przykład lokalny: `bin/HceV2Run/blind-1221-22-14345915.8-usb.1.png` — kotwica 14 346 200 Hz, wzorzec 14 345 915,8 Hz, ID 1. Na mapie należy patrzeć na trwałość maksimum w RF, nie na odległość od zera osi.

Z katalogu głównego, PowerShell, .NET 10 i Python z NumPy oraz zależnościami skryptów HCE (SciPy, soundfile, do wykresu matplotlib). Używać nowych katalogów wynikowych; zapis CSV nie nadpisuje poprzednich. Materiały binarne są lokalne. Przy braku `v2test` i obecności archiwum `bin/HceAudit/test-clean.tar.gz` oraz trzech oryginalnych IQ można je wytworzyć przez `python -B Tests/SsbSignalDetectorChecks/hce_blind.py --v2`. Nie uruchamiać generatora ponownie na istniejącym zbiorze. Przed interpretacją sprawdzić liczbę plików w grupach.

```powershell
$t = 'Tests/SsbSignalDetectorChecks'
dotnet build "$t/SsbSignalDetectorChecks.csproj" -c Release
$dll = "$t/bin/Release/net10.0/SsbSignalDetectorChecks.dll"
dotnet $dll --hce-only
dotnet $dll --hce-v2
dotnet $dll --hce-iq bin/HCE-IQ-2026-12-24/115430961-7100000-500000-1.cs16 lsb 7100000 500000

$r = 'bin/HceV2-' + (Get-Date -Format yyyyMMdd-HHmmss)
python -B "$t/hce_v2.py" $r train validation holdout extra blind v2test
python -B "$t/hce_v2.py" $r v2test --read
python -B "$t/hce_v2.py" $r air
python -B "$t/hce_v2.py" "$r-budget" air --budget
python -B "$t/hce_v2.py" "$r-ab" train air --ablate
python -B "$t/hce_v2.py" "$r-ab" air --ablate --read
python -B "$t/hce_v2.py" "$r-map" v2test --maps
python -B "$t/hce_v2.py" "$r-map" --plot "$r-map/v2test/blind-1221-22-14345915.8-usb.csv" 1
```

W tej samej sesji, bez ustawionych wcześniej flag eksperymentalnych:

```powershell
$env:FTX1_HCE_V1 = '1'
try {
    dotnet $dll --hce-only
    dotnet $dll --hce-benchmark
} finally { Remove-Item Env:FTX1_HCE_V1 }
dotnet $dll --hce-benchmark
foreach ($path in 'long','zoom','udp-short') {
    dotnet $dll --hce-worker-wav $path bin/HceAudit/v2test/61.wav
}
$env:HCE_V2_AB = 'P,V2'
try {
    Get-ChildItem bin/HceAudit/audio/*.txt | ForEach-Object { dotnet $dll --hce-pcm $_.FullName }
} finally { Remove-Item Env:HCE_V2_AB }
```

W drugim bloku zachować zmienną `$dll` z pierwszego lub ustawić ją ponownie. Dla aplikacji używać wyłącznie `dotnet build FTX1Control.csproj -c Release` po zamknięciu działającego procesu; po sukcesie przywrócić poprzedni stan uruchomienia. Wyniki tej sesji: `bin/HceV2Run` (m.in. `simd`, `all.txt`, `simd-air.txt`, `f-v2test.txt`, `f-train.txt`, `f-air.txt`, `perf-0.txt`, `perf-simd.txt`, `simd-budget.txt`).

**Regresja.** Release aplikacji: 0 błędów i 0 ostrzeżeń. Przeszły kontrole FFT oraz `--hce-only`, `--hce-v2`, `--combination-only`, `--edge-only`, `--narrowband-only`, `--stationary-only`, `--diagnostics-only`, `--confidence-only`, `--worker-concurrency-only`. `--stabilization-only` raz nie przeszedł przy równoległym obciążeniu, następnie 10/10 samodzielnie. `--temporal-only` nadal nie przechodzi: szerokopasmowe zakłócenie uzyskuje akceptację czasową. Ten sam błąd odtworzono na archiwalnym programie testowym z 24.12 (`bin/HceAudit/pcm`). Nie zmieniano TF. To wybrane kontrole, nie deklaracja przejścia całej regresji.

## 8. Decyzja i dalsze próby

Domyślnie działa V2; V1 pozostaje dostępna do porównań i jako opcja powrotu. V2 spełnia cele mediany i P95 na znanej RF, skraca czas oczekiwania wśród śladów z blokadą i poprawia wynik wraz z fallbackiem, lecz nie osiąga pięciokrotnego wykorzystania na antenie. Najsłabszy historyczny blind nadal ma tylko 5 plików z blokadą. Na następnym etapie zebrać niezależne IQ z kalibrowaną nośną, kilka odbiorników, znane zmiany korespondenta i oznaczone rodzaje zakłóceń; odtworzyć pełny profil fuzji operatora. Sprawdzić dolne pasmo 150 Hz i łagodniejszą ochronę linii na takim materiale, a nie na samym czasie HOLD. Osobno zbadać realną muzykę, stacje cyfrowe i obciążenie zoomu przy wielu śladach. Nie zmieniać klasyfikatora mowy na podstawie samych wyników RF.
