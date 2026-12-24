# HCE: ekstrakcja informacji harmonicznej z IQ, 24.12.2026

**Decyzja:** C jest najlepszym kandydatem do dalszych prób. Nie zastępuje A w aplikacji.
B odrzucony (alias). Żaden wariant nie zwiększył liczby niezależnych akwizycji na antenie.

## Metoda

Wszystkie warianty używają tych samych detekcji, surowego FFT 32768 / 500 kS/s (65,536 ms),
akumulatora Stationary z poprzedniego eksperymentu, tego samego HOLD i progów LOCKED.
A oznacza bazową **ekstrakcję**, nie bazowe głosowanie. Warianty wybiera wyłącznie program testowy.
Replay sprawdza identyczność ID, czasu końca i długości okien. Wzorzec RF służy do przypisania
detekcji do testowanej stacji (standard w ±550 Hz) i oceny poza DSP. Żadna metoda ekstrakcji go nie zna.

- A: dotychczasowe piki, głosowanie par i regresja.
- B: miękkie wagi SNR, szerokości, wyrazistości i bliskości silnej linii. Bez ochrony energii
  wariant zablokował się na pojedynczym tonie LSB. Wymóg czterech pików po ≥1,5% energii
  usunął ten przypadek, lecz ograniczył odzysk mowy i nie zapobiegł innej błędnej blokadzie.
- C: bezpośrednia projekcja widma na grzebień kosinusowy, ranking Goertzela co 2 Hz i faza
  współczynnika zespolonego dla finalistów. Po optymalizacji rankingu sprawdzono zgodność
  wszystkich 21 677 okien i wyników publikacji z pełną projekcją.
- D: autokorelacja widma z wagami kolejnych opóźnień 1/0,55/0,35, potem estymacja fazy jak w C.
  C/D korzystają z lokalnego tła i obwiedni, ograniczają wagę silnego tonu, tolerują luki,
  sprawdzają zęby obu parzystości, pokrycie i nadwyżkę energii nad przypadkowym trafieniem.
  Pozycje zębów pochodzą ze środków ciężkości mocy, wpływ na regresję jest ograniczony.
  Wspólny ekstraktor nadal wyznacza cechy mowy i poziom sygnału, ale C/D nie używają jego pików.

## Lokalizacja strat: 60 historycznych prób, 10 280 okien

Etykieta dźwięczności i F0 jest **przybliżeniem**, nie ręczną anotacją. Użyto niezależnej
znormalizowanej autokorelacji oryginalnego WAV w przedziale czasu FFT z uwzględnieniem
wstawionych przerw. Minimum mocy 0,003 względem wariancji klipu, maksimum korelacji ≥0,58,
pierwsze lokalne maksimum ≥92% najlepszego, interpolacja paraboliczna. Możliwe pomyłki oktawowe.
Trafienie RF: odległość najbliższej kopii grzebienia od wzorca ≤11 Hz modulo F0.
Nie jest to dowód poprawnego F0 ani wyboru właściwego aliasu. Trafienie F0: ±3%, bez składania oktaw.

| Rozłączne kategorie A, w kolejności klasyfikacji | Okna |
|---|---:|
| Brak wiarygodnej etykiety dźwięcznej | 5076 |
| Top 1 RF i obecnie LOCKED w ±20 Hz | 834 |
| Top 1 RF bez takiej świeżej blokady (także akwizycja i HOLD) | 1605 |
| RF dopiero na miejscu 2–3 | 748 |
| Brak trafienia RF i niewystarczające piki w teście referencyjnym | 822 |
| Piki wystarczają, brak grzebienia | 366 |
| Są grzebienie, żaden nie ma poprawnego F0 | 608 |
| Poprawne F0 w top 3, błędna faza RF | 221 |

Test referencyjny wymaga ≥5 różnych zębów w ±15 Hz, rozpiętości ≥600 Hz i ≥18% energii.
Przy znanym RF i przeszukaniu 65–450 Hz co 0,5 Hz dopasowanie istnieje w 9713/10280 okien,
ale dla celowo błędnego RF +47 Hz również w 9686. To prawie niedyskryminujący test.
Przy ograniczeniu F0 do ±3% etykiety WAV (31 prób) zgodność jest w **4197/5204 (80,65%)**
okien dźwięcznych wobec 666/5204 (12,80%) dla +47 Hz. To potencjał dopasowania w tym teście,
nie osiągalna dokładność bez wzorca. 1007 okien nie spełnia testu, w tym 185 z geometrycznym
trafieniem RF w top 3. Z tego powodu rozłączna kategoria braku pików liczy 822, nie 1007.

## Podział i wyniki

Rozwój: 1272, 1673, 1988, 2035, 2086; tło 1, próby czyste i z przerwami/QSB, 5659 okien.
Walidacja: 2277, 777, 7976, 84; próby czyste i tło 2 oraz dodatkowo tło 3, 2647 okien,
w tym 1316 dźwięcznych, 6610 publikacji detekcji. Dwa klipy 84 z końca tła 2 mają tylko
0,24 s i zero detekcji; tło 3 obejmuje wszystkich czterech. Rozdzielono głosy docelowe
i tła, nie wszystkie głosy stacji sąsiedniej historycznych prób. Nowe tło 3 używa tylko
mówców walidacyjnych także u sąsiada. Te same wypowiedzi na różnych tłach nie są nowymi mówcami.
Zestaw extra służy wyłącznie odtworzeniu historycznego wyniku. Nie strojono na nim ekstrakcji.

| Walidacja | RF top 1 / 3 wszystkie % | RF top 1 / 3 dźwięczne % | F0 top 1 / 3 dźwięczne % | RF i F0 top 1 dźwięczne % |
|---|---:|---:|---:|---:|
| A | 26,97 / 34,95 | 48,56 / 60,79 | 38,91 / 53,65 | 35,03 |
| B | 16,28 / 23,99 | 26,06 / 35,94 | 19,15 / 30,55 | 16,72 |
| C | 30,22 / 36,42 | 56,08 / 65,12 | 58,05 / 68,01 | 48,40 |
| D | 29,73 / 35,21 | 54,03 / 62,08 | 56,00 / 67,40 | 45,59 |

| Walidacja | Epizody / świeże okna LOCKED | Mediana do pierwszej [s] | LOCKED / HOLD % | MAE / P95 / maks. [Hz] | Błędne epizody |
|---|---:|---:|---:|---:|---:|
| A | 16 / 258 | 3,32 | 9,79 / 29,65 | 1,50 / 2,84 / 5,93 | 0 |
| B | 9 / 34 | 6,64 | 1,24 / 12,63 | 27,38 / 187,68 / 187,68 | 1 |
| C | 16 / 358 | 2,92 | 13,37 / 32,10 | 1,69 / 3,87 / 5,36 | 0 |
| D | 16 / 308 | 2,92 | 11,57 / 29,73 | 1,88 / 4,83 / 4,92 | 0 |

Epizod to nowa blokada po braku ważnego wyniku na ścieżce, bez HOLD→LOCKED.
Świeże okno to faktyczna analiza FFT zakończona LOCKED, nie liczba publikacji tego stanu.
Opóźnienie liczone od pojawienia się ścieżki tylko dla ścieżek z blokadą (A/B/C/D: 15/8/16/15 z 31).
Pokrycia mają wspólny mianownik publikacji detekcji. Błąd bezwzględny przed rastrem
dotyczy wyłącznie użycia HCE, także w HOLD. B: reference-84-lsb, 4,71 i 4,91 s,
ten sam błędny epizod +187,68 Hz, zgodny z przesunięciem o F0 w tolerancji 20 Hz.

Na samym dodatkowym tle 3 (915 okien) A→C: RF top 1 dźwięczne 43,08→50,33%,
świeże okna 54→80, epizody 5→5, maksymalny błąd 5,93→4,41 Hz.
Na zbiorze rozwojowym A→C: RF top 1 dźwięczne 48,74→57,08%, świeże okna 698→881,
epizody 26→36. Wzrost liczby epizodów nie powtórzył się w walidacji.

## Antena i koszt

Trzy pełne rejestracje RSPdxR2, 10 482 analizy, 26 200 publikacji, 103 ścieżki.
Brak wzorca RF/F0 i etykiet mowy; nie wyznaczamy trafności. C uzyskał 8 świeżych okien
w 7,0–7,2 MHz, ale 7 z nich pochodzi z drugiego nagrania, a 5 z okolicy 7,148 MHz.

| Wariant | Epizody / świeże okna / z nich w 40 m | Mediana [s] | LOCKED / HOLD % | CPU / p95 czasu cyklu 40 ścieżek [ms] |
|---|---:|---:|---:|---:|
| A | 6 / 8 / 4 | 2,92 | 0,076 / 1,813 | 1,875 / 2,179 |
| B | 4 / 7 / 7 | 3,70 | 0,065 / 0,977 | 3,125 / 3,668 |
| C | 3 / 8 / 8 | 2,36 | 0,073 / 1,065 | 4,479 / 4,775 |
| D | 2 / 3 / 2 | 21,78 | 0,034 / 0,752 | 3,490 / 3,919 |

Koszt zmierzony osobno na 300 cyklach po 80 rozgrzewkowych, 40 ścieżek z przygotowanymi
widmami głosu, bez I/O, logowania, FFT wejścia i renderowania. Zero alokacji na wątku DSP
i przekroczeń 6 ms w ostatnim pomiarze. To nie gwarancja na innym sprzęcie.

## Odtworzenie

Materiały z [poprzedniego etapu](SSB-Harmonic-Carrier.pl.md), program testowy Release, Python z NumPy.
Folder holdout/speech zawiera cztery wymienione pliki WAV mówców walidacyjnych.
Logi zawierają czas końca okna IQ, ID, koszt, trzy pary F0/RF z jakością, piki A i stan publikacji.

```powershell
$t = 'Tests/SsbSignalDetectorChecks'
$b = 'bin/HceRfAB'
dotnet build $t -c Release -o "$b/extract"
python "$t/hce_radio.py" bin/HCE-IQ-2026-12-24/120417229-7100000-500000-1.cs16 "$b/holdout/speech" "$b/holdout"
python "$t/hce_extract.py" $b ABCD
python "$t/hce_extract_report.py" $b ABCD train validation extra
python "$t/hce_extract_report.py" $b ABCD train
python "$t/hce_extract_report.py" $b ABCD validation holdout
python "$t/hce_extract_report.py" $b ABCD air
dotnet "$b/extract/SsbSignalDetectorChecks.dll" --hce-only
$env:HCE_EXTRACT = 'ABCD'
dotnet "$b/extract/SsbSignalDetectorChecks.dll" --hce-benchmark
Remove-Item Env:HCE_EXTRACT
```
