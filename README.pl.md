# FTX-1 CAT Control

[English](README.md)

FTX-1 CAT Control to komputerowy panel sterowania transceiverem Yaesu FTX-1.
Korzysta z szeregowego połączenia CAT, aby wyświetlać stan radia i zapewniać
wygodny dostęp do często używanych funkcji.

Projekt jest przeznaczony do współpracy z projektami wyświetlacza FPGA HDMI,
BlackPillEncoder i wtyczki Stream Deck. Znakomita większość funkcji jest
dostępna za pomocą tych rozszerzeń, które uzupełniają komputerowy panel
sterowania.

Aplikacja obsługuje dane widma z SDRUno FTX1SpectrumBridge albo SDRconnect
Headless. Sterowanie radiem może również współpracować z SDRuno przez OmniRig.

> **Prace w toku:** Projekt jest aktywnie rozwijany. Funkcje i sposób działania
> mogą się zmieniać.

## Autostart Windows

W **Ustawienia → Ogólne** wybierz **Uruchamiaj automatycznie z systemem Windows**, aby
uruchamiać tę aplikację przy logowaniu bieżącego użytkownika. Opcja jest
domyślnie wyłączona i zapisywana w kluczu Run tego użytkownika. Po przeniesieniu
pliku programu wyłącz ją i włącz ponownie z nowej lokalizacji.
Checkbox odzwierciedla wpis Run, ale nie osobne wyłączenie w aplikacjach
startowych Windows; w takim przypadku włącz wpis ponownie w ustawieniach Windows.

## Serwer OmniRig

Eksperymentalny serwer OmniRig jest nieukończony i **nie działa**.
Rejestracja COM i automatyczne przywracanie są wyłączone, ponieważ mechanizm
odzyskiwania nie jest niezawodny. Nie używaj tej gałęzi jako zamiennika OmniRig.

Zainstalowany OmniRig podaje wersję produktu 1.0.0.0 i wersję pliku 1.20.0.285:
ProgID `OmniRig.OmniRigX`, CLSID
`{0839E8C6-ED30-4950-8087-966F970F0CAE}` i LIBID
`{4FE359C5-A58F-459D-BE95-CA559FB4F270}`. Publiczne DISPID i maski parametrów
opisano w `OMNIRIG_COMPATIBILITY.md`.

Arbitraż poleceń radiowych i rezerwacje częstotliwości obsługuje jeden,
niezależny od protokołu serwis aplikacji. Obecnie jego jedynym klientem jest
OmniRig; Hamlib, lokalne API i sterowanie z GUI nie uczestniczą w arbitrażu.
Ustawienia arbitrażu znajdują się w osobnej zakładce **Arbitraż** i pliku
`%LOCALAPPDATA%\FTX1Control\arbitration.json`. Przy pierwszym uruchomieniu po
aktualizacji poprzednie wartości są kopiowane ze starej konfiguracji OmniRig
tylko wtedy, gdy niezależny plik jeszcze nie istnieje. Późniejsze zmiany nie
są nadpisywane przez migrację. Diagnostyka klientów wskazuje protokół i
konkretnego klienta.

## Badawcza akwizycja danych SSB

Sekcja ustawień **Akwizycja danych** udostępnia odrębny, długotrwały rejestrator
badań SSB. Zapisuje oryginalne ramki FFT, dzienniki analizy, zdarzenia
automatyczne, oznaczenia operatora i manifesty sesji w wybranym przez użytkownika
katalogu. Opcjonalne OSD akwizycji pozostaje po lewej stronie OSD strojenia i
nie zastępuje istniejącej listy detekcji ani ręcznego 15-sekundowego rekordera
widma. Przy braku danych SDR ramka znika i powraca po wznowieniu odbioru;
nie przerywa to aktywnej rejestracji. Format akwizycji i ograniczenia odtwarzania opisano w
`docs/SSB-Acquisition.md`.

## Tymczasowa diagnostyka SDR

Aby zbadać czas przetwarzania RF, uruchom aplikację z PowerShella ze zmienną
`FTX1_SDR_DIAGNOSTICS` wskazującą nowy katalog z prawem zapisu. Przy włączonej
integracji SDR pierwsza narysowana bitmapa RF zapisuje `frame.ftxs`,
`history-spectrum.bin` i `snapshot.json`; `timing.log` jest aktualizowany raz
na sekundę, także podczas zatrzymania renderowania. Ustaw częstotliwość radia
przed otwarciem OSD strojenia, aby zapisać właściwą ramkę. Pliki zawierają
odebrane widmo i częstotliwości.

Rasteryzacja wodospadów i kopiowanie do bitmap działają na dwóch niezależnych,
stałych workerach CPU: panoramy pasma i OSD strojenia. Każdy ma pojedynczy slot
zlecenia oraz gotowej prezentacji. Nowsze prezentacje zastępują starsze, ale
zatwierdzone linie historii pozostają wejściem wygładzania czasowego. UI przejmuje
własność bitmapy; wraca ona do ponownego użycia dopiero po zastąpieniu. Worker
panoramy przygotowuje też resampling i normalizację spektrum. UI tworzy jedną
geometrię Avalonia, która wymaga tego wątku, i rysuje gotowe obrazy oraz nakładki.
Zmiany samej myszy, VFO lub znaczników korzystają z cache rastra. Hook myszy
Windows ma osobny wątek z pętlą komunikatów, niezmienne snapshoty hit-testów
i scalane powiadomienia hover; nigdy nie czeka na UI.

Ten sam `timing.log` zawiera teraz `RasterMs`, `BitmapCopyMs`, `AllocatedBytes`
(zarządzane alokacje workera), `PresentationDelayMs` i `UiPresentMs` każdego
renderera, a także `UiDrawMs` panoramy/strojenia, `MouseUiDelayMs` oraz maksimum
`MouseHookMaxMs` z danej sekundy. Są to czasy etapów programowych, nie fizyczne
opóźnienie kursora lub monitora; sama diagnostyka ma dodatkowy narzut.
Na monitorze 7680 x 2160 należy sprawdzić rzeczywiste DPI (górna panorama zajmuje
połowę szerokości obszaru roboczego). Porównuj tę samą historię, źródło SDR,
ustawienia i geometrię okien, również przy ruchu nad znacznikami SSB/RX2.
Rzeczywiste opóźnienie wejścia i obciążenie SDR wymagają sesji pulpitu oraz
danych radia/SDR. Test `--waterfall-rendering-only` udostępnia jawnie syntetyczne
pomiary CPU dla szerokości 3840/7680 pikseli, a nie wyniki sprzętowe.

Sekwencja wyświetlona oznacza ramkę przekazaną do `DrawImage`, a nie moment
fizycznego wyświetlenia na ekranie. Plugin tworzy `TimestampUs` na podstawie
zegara systemowego i okna FFT; nie jest to czas wysłania datagramu i nie można
go bezpośrednio porównywać z licznikami Stopwatch. Usuń zmienną środowiskową,
aby wyłączyć tę tymczasową diagnostykę przy następnym uruchomieniu.

## Ustawienia i diagnostyka detektora SSB

Strona ustawień SDR rozdziela konfigurację SSB na zakładki **Klasyfikacja**,
**Diagnostyka** oraz **Rejestracja i analiza**. Zakładka klasyfikacji grupuje
ogólne ustawienia, przygotowanie widma, podstawową krawędź i kształt,
emisje przylegające, czułość eksperymentalną, selekcję, śledzenie, analizę
czasowo-częstotliwościową i strojenie w niezależnych sekcjach rozwijanych.
Algorytmy i klucze zapisanych konfiguracji pozostały bez zmian.

Zakładka diagnostyki udostępnia wszystkie dotychczasowe warstwy. Presety zmieniają
wyłącznie widoczność warstw i nie zmieniają parametrów detektora ani historii.
Mechanizm natywnego, pasywnego okna tooltipa pozostał zachowany.

Osobne presety czułości i analizy czasowo-częstotliwościowej dostarczają nazwane
punkty startowe. Są rozpoznawane z bieżących wartości; niepasujące ustawienia
pokazują Własny i nie są automatycznie stosowane przy uruchamianiu.

Zakładka rejestracji i analizy zawiera nagrywanie widma RF, zamrażanie i wznawianie
diagnostyki oraz eksport migawki. Szczegóły modułów i procedury diagnostyczne
opisuje [docs/SSB-Detector.pl.md](docs/SSB-Detector.pl.md).

## Zrzut ekranu

![Panel FTX-1 CAT Control](screenshots/ftx1-control-20261203.png)

## Funkcje

- Menu ikony w zasobniku zawiera polecenie „Wyłącz FTX-1”: po wyłączeniu
  radia aplikacja pozostaje uruchomiona i oczekuje na ponowne połączenie.
  Automatyczne ponawianie zależy od ustawienia automatycznego łączenia.
- Alert „TUNER OFF” dla potwierdzonego SPA-1 korzysta z początkowego odczytu
  `AC;` i ustawień anten `EX030701/02/04`, a następnie z ramek Auto
  Information, bez okresowego odpytywania. Zmiana anteny lub typu tunera
  wyzwala pojedynczy odczyt `AC;`, aby nie użyć stanu poprzedniego kontekstu.
  Strojenie i ATAS nie są interpretowane jako wyłączony tuner. Kanały LCD,
  TRX i OSD oraz priorytet LCD można ustawić niezależnie; domyślnie wszystkie
  kanały są włączone, a priorytet jest wysoki.
- Połączenie z radiem przez wykryty port szeregowy Silicon Labs, z możliwością
  wyboru prędkości transmisji i podglądem stanu CAT na żywo. Zapisywanie
  dziennika do pliku jest opcjonalne; nowy plik powstaje dopiero przy zapisie
  pierwszej ramki CAT, kiedy sprawdzane są również uprawnienia do zapisu.
  Operacje CAT są wykonywane kolejno; po przekroczeniu czasu oczekiwania
  zapytanie synchronizacyjne ID poprzedza kolejne zapytanie lub polecenie zmiany
  stanu. Zmiana częstotliwości korzysta z pasującego potwierdzenia Auto
  Information, a w jego braku z opóźnionego odczytu częstotliwości. Duplikaty
  są pomijane tylko przy ważnym, potwierdzonym stanie radia.
  OmniRig dodatkowo tłumi echo ostatnio opublikowanej wartości, gdy nowszy
  zapis częstotliwości oczekuje na potwierdzenie.
  Samo otwarcie portu CAT nie oznacza gotowości radia: przed inicjalizacją
  aplikacja oczekuje na identyfikację FTX-1 oraz niezerowe częstotliwości MAIN
  i SUB, ponawiając odczyt w odstępach bez zamykania odpowiadającego portu.
  Oczekiwanie można anulować. Nieprawidłowa początkowa odpowiedź mocy SPA-1
  nie jest interpretowana jako moc; aplikacja ponawia odczyt najwyżej trzy razy
  i usuwa błąd odczytu po otrzymaniu prawidłowych danych mocy. W szczególności
  `PC19.6;` nie jest odczytem SPA-1 `PC2`; [implementacja FTX-1 w Hamlib](https://github.com/Hamlib/Hamlib/blob/f7a5c8783f6048ab698cf0daf797538cda42ec43/rigs/yaesu/ftx1/ftx1_audio.c)
  opisuje `PC1` jako format głowicy Field.
  Po włączeniu Auto Information inicjalizacja odczekuje
  co najmniej 5 ms przed pierwszym zapytaniem: testy fizycznego FTX-1 wykazały,
  że bezpośrednio następujące polecenia mogą zaginąć na obu portach. Podczas TX ALC, PO i SWR są odpytywane kolejno
  RM4/RM5/RM6, z przerwą 500 ms po każdym cyklu; niezamówione odczyty tych
  mierników są pomijane. Pojedyncze przekroczenie
  czasu nie rozłącza radia: po trzech kolejnych próbowane jest diagnostyczne
  zapytanie ID, a rozłączenie wymaga zamknięcia portu lub powtarzających się
  przekroczeń czasu przy pięciu sekundach ciszy CAT. Kolejka operacji CAT jest
  ograniczona do 64 oczekujących żądań; nadmiarowe żądania kończą się błędem.
  Kliknij czerwony komunikat błędu stanu, aby go zamknąć.
- Diagnostyka CAT korzysta z asynchronicznego mechanizmu zapisu z ograniczonym
  buforowaniem, niezależnego od panelu stanu CAT. Ostatnie 60 sekund jest
  również przechowywane w ograniczonym buforze pamięci, a błędy komunikacji
  automatycznie tworzą raporty incydentów obejmujące działania naprawcze.
  Ciągłe dzienniki JSONL są włączane tylko po wybraniu folderu w ustawieniach;
  rotacja następuje przy 20 MB, a łączny limit danych diagnostycznych wynosi
  200 MB. Raporty incydentów są zapisywane w folderze `Incidents` w wybranym
  katalogu lub w `%LOCALAPPDATA%\FTX1Control\Logs\Incidents`, gdy wybrany
  katalog jest niedostępny. Wpisy JSONL pomijają pola null; wybrany folder
  dziennika jest zapisany w metadanych sesji, a nie powtarzany przy każdym
  zdarzeniu.
- Tymczasową diagnostykę mierników można włączyć przed uruchomieniem
  aplikacji, ustawiając zmienną środowiskową `FTX1_CAT_METER_DIAGNOSTICS=1`.
  Po wybraniu folderu logów CAT dziennik JSONL zawiera ramki z czasem,
  niezmienione fragmenty tekstu odebrane z portu (`meter.rx_chunk`)
  oraz pozostałe zdarzenia `meter.*`: stan RX/TX, wynik parsowania, przyczynę
  pominięcia i wartości przekazane do modelu. Bez tej zmiennej dodatkowe
  zdarzenia mierników nie są zapisywane. Diagnostyka nie wysyła żądań CAT.
- Monitorowanie częstotliwości i trybów VFO MAIN i SUB, siły odbieranego
  sygnału oraz stanu nadawania i odbioru.
- Po połączeniu kliknij częstotliwość dowolnego VFO, aby wprowadzić dziewięć
  cyfr w MHz; Enter uzupełnia pozostałe pozycje zerami, a Escape lub X
  anuluje zmianę. Aplikacja odczytuje częstotliwość i zgłasza niezgodność lub
  błąd CAT. Zmiany częstotliwości oczekują na potwierdzenie; w kolejce może
  znaleźć się najwyżej jedna, ostatnia zmiana. Niezgodność lub błąd CAT
  powoduje odrzucenie oczekującej zmiany.
- Uniwersalny kontroler obrotowy zbudowany z STM32 Black Pill i enkodera
  C38S6G5-600B-G24N (lub kompatybilnego) stroi bieżące VFO TRX. Kontroler musi
  identyfikować się jako VID `1209`, PID `0002` i używać profilu CUSTOM.
  Domyślny krok strojenia wynosi 500 Hz na przeskalowany krok enkodera.
  Przytrzymaj Alt dla 3000 Hz, Ctrl dla 100 Hz lub Ctrl+Alt dla 10 Hz.
  Shift+Ctrl reguluje głośność SUB, a Shift+Alt głośność MAIN o 5 jednostek
  na przeskalowany krok (zakres 0–255).
  W ustawieniach kliknij pole modyfikatora, przytrzymaj wybraną kombinację
  Shift, Ctrl, Alt i/lub Windows i kliknij **Przypisz**. Każda przypisana
  funkcja wymaga innej, niepustej kombinacji; **Wyczyść** usuwa przypisanie
  funkcji. Normalne strojenie zawsze odbywa się bez modyfikatora.
  Nieprzypisane kombinacje oraz kombinacje z dodatkowym klawiszem innym niż
  modyfikator nie powodują strojenia ani zmiany głośności.
  Wszystkie cztery kroki częstotliwości można ustawić w zakresie od 1 do
  100 000 Hz; zmiany są stosowane po zapisaniu ustawień.
  Obrót enkodera wyrównuje częstotliwość poza siatką do następnej
  wielokrotności bieżącego kroku w kierunku obrotu; wyrównanie liczy się jako
  pierwszy krok. Sama zmiana kroku lub funkcji strojenia nie zmienia
  częstotliwości. W systemie Windows działa to również, gdy aplikacja nie jest
  aktywna, i nie przechwytuje wejścia klawiatury. Kontroler można podłączyć lub
  podłączyć ponownie w dowolnej chwili; należy używać jego profilu CUSTOM.
  Ustawienia zawierają podstawowy dzielnik enkodera i dzielnik strojenia
  (1–1000, domyślnie 100). Strojenie normalne, szybkie, wolne i precyzyjne,
  NOTCH oraz CONTOUR używają dzielnika strojenia; wszystkie pozostałe funkcje
  enkodera, w tym WIDTH i SHIFT, używają dzielnika podstawowego. Dotyczy to
  również tymczasowych przypisań enkodera. Aplikacja jednorazowo skaluje surowe
  impulsy dla aktywnej funkcji, nie zmieniając konfiguracji urządzenia. Zmiany
  działają natychmiast; zmiana dzielnika strojenia wpływa także na NOTCH i CONTOUR.
  Opcjonalne centrowanie po bezczynności (domyślnie włączone, 500 ms;
  zakres 100–2000 ms) odrzuca niedokończony krok bez zmiany wartości radia.
  Przy włączonym centrowaniu pojedyncze impulsy oddzielone przerwami dłuższymi
  od timeoutu nie sumują się do kroku.
  Gdy enkoder jest gotowy w profilu CUSTOM, wyśrodkowana stopka pokazuje
  `ENCODER:` i bieżącą funkcję, aktualizowaną przy zmianie klawiszy
  modyfikujących.
  W systemie Windows obrót enkodera pokazuje aktywną funkcję przez dwie sekundy
  w nieinteraktywnej nakładce nad paskiem zadań głównego monitora, zawsze na
  wierzchu. Zmiana modyfikatorów aktualizuje nazwę funkcji, gdy nakładka jest
  widoczna, bez ponownego uruchamiania czasu wyświetlania. Nakładka uwzględnia
  tymczasowe przypisania z lokalnego API i można ją wyłączyć w ustawieniach;
  nie wysyła ona zapytań CAT.
  Kierunek ustala firmware. Aplikacja odczytuje przy połączeniu ustawienia
  przyspieszenia CUSTOM i stosuje jego mnożnik od 600 RPM według prędkości
  raportu. Raport może łączyć wiele próbek firmware, dlatego w pobliżu progu
  przyspieszenie może różnić się od przeliczania każdej próbki w urządzeniu;
  po zmianie ustawień przyspieszenia należy ponownie podłączyć enkoder. Profil
  MEDIA pozostaje bez zmian. Strojenie jest
  blokowane podczas nadawania, w trybie pamięci oraz gdy ostrzeżenie TRX
  blokuje VFO. W ustawieniach można również wyłączyć zmianę częstotliwości
  enkoderem dla trybów DATA-U.
- Regulacja mocy nadawania, D-LEVEL, ogranicznika zakłóceń impulsowych (NB),
  cyfrowej redukcji szumów (DNR), funkcji przypisanej do pokrętła FUNC oraz
  szybkości strojenia radia. VFO TRX jest blokowane i wyświetla ostrzeżenie,
  gdy wybrano DATA-U i włączono NB lub DNR; ostrzeżenie można zamknąć do czasu
  zmiany TRX, jego trybu albo poziomów NB/DNR. Jeśli radio odrzuci odczyt FUNC
  (`SF0;`), bieżąca funkcja jest oznaczona jako nieznana, a odrzucenie
  zgłaszane w stanie CAT; żadne ustawienie FUNC nie jest wysyłane.
- Podgląd mierników nadawania: szacowanej mocy wyjściowej, SWR i ALC; wybór
  pomiaru AVG lub PEAK oraz uruchamianie strojenia anteny na obsługiwanych
  częstotliwościach.
- Wybór mierników radia MAIN i SUB, regulacja lub wyciszanie dźwięku każdego
  VFO oraz przypinanie częstotliwości wraz z trybami do szybkiego przywołania.
  Każde VFO przechowuje do pięciu przypięć; dodanie kolejnego zastępuje
  najstarsze. Kliknij przypięcie prawym przyciskiem, aby je usunąć.
- Powiązanie znaków wywoławczych z przypiętymi częstotliwościami i wysyłanie
  znaku do Log4OM 2 przez interfejs zdalnego sterowania. Kliknij dolną część
  przypięcia, aby edytować znak: Enter lub opuszczenie pola zapisuje go,
  Escape anuluje zmianę, a pusta wartość usuwa znak bez usuwania przypięcia.
  Znak może zawierać do 16 liter ASCII, cyfr lub `/`; litery są zamieniane na
  wielkie.
  **Ctrl + AltGr** otwiera OSD przypinania aktywnego VFO. Wpisz znak i naciśnij
  Enter, aby zapisać częstotliwość i emisję z chwili otwarcia; Esc anuluje.
  Duplikaty i limit pięciu przypięć działają tak samo jak w oknie głównym.
  Skrót można zmienić w **Ustawienia → Skróty klawiszowe**.
  Dodatkowy skrót zamykania ramek OSD jest opcjonalny i domyślnie nieprzypisany.
  Osobny, domyślnie nieprzypisany skrót usuwa przypięcie odpowiadające
  częstotliwości bieżącego VFO bez zmiany strojenia radia.
  W polu znaku litery są od razu zamieniane na wielkie, a niedozwolone znaki
  usuwane, tak jak w oknie głównym.
  Skróty OSD obsługują modyfikatory, prawy Alt (AltGr), A–Z, 0–9, F1–F12 oraz
  klawisze `- = [ ] ; ' \ , . /` (układ polski programisty/US): kliknij pole
  skrótu, naciśnij kombinację i wybierz **Przypisz**. Prawy Alt jest traktowany
  jako AltGr także w układach bez osobnego AltGr.
- Konfiguracja ostrzeżenia o mocy nadawania na HF w trybie DATA-U, przełączanie
  między językiem angielskim i polskim, utrzymywanie okna na wierzchu i
  wyłączanie radia z aplikacji. Gdy ustawiona moc na HF przekracza limit
  ostrzeżenia, VFO TRX jest rozmywane i blokowane przez ostrzeżenie, które
  można zamknąć; pojawia się ono ponownie po zmianie mocy, limitu, VFO TRX lub
  warunku ostrzeżenia. Jeśli ostrzeżenie NB/DNR jest również aktywne, jest
  wyświetlane jako pierwsze.
- Sterowanie potwierdzonymi ustawieniami mocy nadawania przez lokalne API
  WebSocket dostępne wyłącznie na interfejsie loopback. Włączenie i port można
  skonfigurować w **Ustawienia → Lokalne API WebSocket**; domyślny adres to
  `ws://127.0.0.1:18765/radio`. Elgato Stream Deck może sterować aplikacją za
  pośrednictwem kompatybilnego klienta korzystającego z tego API.

Widmo strojenia jest zawsze wyświetlane podczas strojenia enkoderem. Może się
również pojawiać przy zmianie aktywnej częstotliwości TRX z innego źródła;
ta funkcja jest domyślnie włączona i można ją wyłączyć w **Ustawienia → OSD**
bez wyłączania OSD enkodera lub skrótów.
Krótkie naciśnięcie skonfigurowanego skrótu otwiera OSD strojenia po jego
zwolnieniu; przytrzymanie otwiera je po krótkiej chwili i utrzymuje widoczne
do zwolnienia skrótu, po którym obowiązuje normalny czas wyświetlania.
Skrót z literą, cyfrą lub klawiszem funkcyjnym otwiera ramkę po naciśnięciu
tego klawisza.
Ikona przypinaczki w prawym dolnym rogu panelu detekcji SSB wyłącza
automatyczne ukrywanie OSD strojenia wraz z panelami bocznymi. Ponowne
kliknięcie przywraca normalne odliczanie; Escape nadal zamyka OSD.
Przypięcie jest domyślnie wyłączone i obowiązuje tylko w bieżącej sesji.
Ramka strojenia pokazuje S-metr wyświetlanego VFO TRX na podstawie odczytów
okna głównego. Podczas nadawania lub przy braku danych wskazuje —; aktualizacje
miernika nie otwierają ramki ani nie przedłużają czasu jej wyświetlania.
Podczas nadawania kompaktowa ramka OSD pokazuje nadawcze VFO, PO, peak hold,
ustawioną moc, SWR i ALC na podstawie tych samych odczytów co okno główne.
Nie wysyła dodatkowych zapytań CAT. Ostatnie odczyty pozostają widoczne po TX
(domyślnie 1500 ms); domyślny czas peak hold wynosi 1000 ms. Oba czasy,
ramkę TX i jej licznik można skonfigurować w **Ustawienia → OSD**. Ostrzeżenia
SWR i opcjonalne czerwone obramowanie wynikają z progów programowych, a nie
potwierdzonego alertu HI-SWR zgłoszonego przez radio.
Ramki OSD pojawiają się i znikają natychmiast, bez animacji; przezroczystość
tła pozostaje bez zmian. Jedna ramka regulacji może być wyświetlana nad ramką
strojenia; obie wygasają niezależnie. Po zniknięciu strojenia ramka regulacji
wraca na swoją standardową pozycję bez przedłużania czasu wyświetlania.
Odświeżenia treści nie otwierają ponownie okna ani nie
przedłużają timeoutu. Początkowa ramka strojenia zawiera wodospad RF tylko wtedy,
gdy dostępne są już aktualne, wiarygodne dane SDR pokrywające wybrany zakres,
bez oczekiwania na nowe dane lub stabilizację pokrycia.
Widoczny waterfall RF i widmo audio tworzą jeden zaokrąglony panel z prostym
stykiem; samo widmo audio zachowuje zaokrąglenie wszystkich czterech rogów.
Waterfall ukrywa się automatycznie, gdy aktualne widmo SDR nie obejmuje całego
wybranego zakresu RF, i wraca po odzyskaniu zgodności; krótkie rozbieżności
strojenia podczas wyświetlania ramki są ignorowane przez opóźnienie około 200 ms.
Dane SDR nadal są buforowane.
Opcja **Ustawienia → OSD → Pokazuj panoramę pasma HAM** włącza dodatkową,
domyślnie wyłączoną ramkę przy górnej krawędzi ekranu, widoczną razem z OSD
strojenia. Widmo i wodospad korzystają ze wspólnego strumienia SDR i pokazują
wyłącznie część wspólną pasma amatorskiego IARU Region 1 i odebranego zakresu
FFT. Znacznik śledzi potwierdzone przez radio aktywne VFO odbiorcze i znika poza tym zakresem. Przy
braku aktualnych danych ramka jest ukrywana; po TX panorama czeka na
nową ramkę RX. Granice pasm są orientacyjne i nie potwierdzają lokalnych
uprawnień do nadawania.
Przy włączonej detekcji SSB zaakceptowane detekcje w panoramie są oznaczone
pomarańczowymi, klikalnymi znacznikami częstotliwości. Kliknięcie przestraja
sterowane VFO dokładnie na częstotliwość detekcji, bez zmiany trybu i zaokrąglania
do kroku enkodera. Prawy przycisk pozostaje dostępny dla RX2 w SDRconnect.
W **Ustawienia → Integracja z SDR → Detekcja i analiza emisji SSB → Klasyfikacja
→ Ustawienia ogólne** można ustawić opóźnienie publikacji wyników detekcji SSB
od 0 do 10 s (domyślnie 4 s). Detektor, filtry i akwizycja danych pracują od
razu; w okresie przygotowania wyniki nie są udostępniane do strojenia, znaczników
ani listy detekcji. Odliczanie rozpoczyna się od pierwszej ramki FFT i jest
ponawiane po wznowieniu analizy.
Dla SDRuno szybkości obu wodospadów można niezależnie ustawić w **Ustawienia → OSD**
(1–40 linii/s, domyślnie 20 dla panoramy i 40 dla strojenia). Linia agreguje
maksimum odebranych ramek FFT. Rzeczywista szybkość nie przekroczy częstotliwości
ramek SDR: FTX1SpectrumBridge domyślnie wysyła 25 klatek/s, a jego interfejs
oferuje do 30 klatek/s. Zmiany działają bez czyszczenia historii i nie wpływają
na widmo, detektor, odbiór UDP ani wodospad FPGA.
W USB/LSB półprzezroczysta zielona nakładka wskazuje pasmo odbioru względem
centralnej linii strojenia, według tego samego modelu WIDTH/SHIFT co widmo audio.
Śledzi zmiany filtrów w radiu i jest przycinana do widocznego zakresu RF.
Jej intensywność można zmieniać w **Ustawienia → OSD** od 0% (wyłączona) do
100%, co 5%; domyślnie wynosi 15% i jest zapamiętywana.
Aktualizacje SDR nie zmieniają wysokości małej ramki regulacji (116 DIP).
Opcje połączenia SDR, wodospadu i diagnostyki znajdują się na osobnej stronie
**Ustawienia → Integracja z SDR → SDRUno FTX1SpectrumBridge**.
Oszczędzanie zasobów SDR domyślnie wstrzymuje akwizycję po rozłączeniu CAT,
po ustawianym opóźnieniu 0–300 sekund (domyślnie 30 sekund). Przy starcie bez
CAT źródło SDR pozostaje wstrzymane; po połączeniu zostaje wznowione.
Domyślnie aplikacja zwalnia własne połączenie SDRconnect oraz zarządzany proces
headless, nie zamykając procesów obcych ani zdalnych. Proces bez okna
pozwalającego na zamknięcie wymaga zakończenia wymuszonego. Wyłączenie tej
opcji pozostawia zarządzany proces uruchomiony, ale rozłącza klienta aplikacji.
Niezależny RX2 może zachować odbiór IQ przy zatrzymanym FFT i prezentacji widma.
Proces SDRuno nie jest zamykany. Terminal FPGA pozostaje podłączony, ale jego
ekran jest czyszczony do czasu ponownego połączenia CAT.
Alternatywnym, wzajemnie wykluczającym się źródłem jest **SDRconnect Headless**
w **Ustawienia → Integracja z SDR**. Domyślna ścieżka to
`C:\Program Files\SDRplay\SDRconnect\SDRconnect_headless.exe`, a adres
WebSocket to `127.0.0.1:5454`. Aplikacja może uruchomić usługę i ponownie się
połączyć, wybrać fizyczny odbiornik RSP oraz uruchomić odbiór i widmo. Przy
kilku fizycznych odbiornikach nie wybiera jednego losowo. Stan gotowości
odzwierciedla odbiór aktualnych, prawidłowych danych, nie samo połączenie.

FFT z danych IQ ma rozmiar 8192, 16384 lub 32768 binów (domyślnie 32768)
oraz niezależny limit 15, 25, 30, 40, 50 (domyślnie) lub 60 FPS. Ograniczony
bufor umożliwia obliczenie wielu okien z jednego pakietu IQ; każde okno
przesuwa się o nowe próbki. FPS jest wartością docelową, bez gwarancji i bez
powielania ramek. Gdy IQ jest niedostępne, używane jest 512-binowe widmo API.
Przy 32768 binach rozdzielczość wynosi nominalnie około 7,6 Hz/bin dla
250 kS/s i 61 Hz/bin dla 2 MS/s. Metadane częstotliwości i próbkowania
pochodzą z właściwości SDRconnect, a kalibracja bezwzględnego poziomu i
klasyfikacja rzeczywistych emisji SSB wymagają niezależnej weryfikacji.
Presety używają 1 MS/s dla 80, 20 i 15 m, 500 kS/s dla 40 m oraz 2 MS/s dla
10 m. Są to nominalne szybkości próbkowania IQ. Automatyczne okno strojenia
rezerwuje po 10% nominalnego zakresu na każdej krawędzi i wykorzystuje środkowe
80% do decyzji o przesunięciu odbiornika. Nie zmienia to jasności wodospadu.
SDRconnect Headless 1.0.4 na testowanym RSPdxR2 po żądaniu 4 MS/s nadal
raportował 2 MS/s, dlatego preset 10 m pozostaje przy potwierdzonych 2 MS/s.

Niezależny odsłuch RX2 jest dostępny wyłącznie w trybie SDRconnect. Kliknięcie
prawym przyciskiem widma lub wodospadu górnej panoramy stroi RX2; kolejne
kliknięcia przestrajają ten sam odbiornik i nie zmieniają VFO FTX-1, CAT,
OmniRig ani częstotliwości centralnej SDR. RX2 współdzieli istniejący strumień
IQ, korzysta z domyślnego trybu LSB/USB aktywnego pasma HAM i filtra SSB 2,7 kHz — nie
tworzy drugiej sesji SDRconnect. Wyjście audio (w tym domyślne urządzenie
systemowe) oraz głośność są zapisywane niezależnie. Niedostępne zapisane
urządzenie pozostaje wybrane i dźwięk nie jest przekierowywany. RX2 wycisza się
poza użytecznym zakresem IQ, podczas TX i przy braku danych SDRconnect; wybrana
częstotliwość pozostaje zachowana do zatrzymania sesji lub zmiany pasma/źródła.
Ustawienia integracji pokazują i sterują również właściwościami demodulatora
SDRconnect `audio_mute` i `audio_volume_percent`. Stan jest odczytywany po
połączeniu; wartości wybrane w FTX1Control są zapisywane i przywracane po
uruchomieniu odbiornika lub ponownym połączeniu. Zmiany mogą dotyczyć innych
klientów SDRconnect i nie sterują dźwiękiem RX2. Suwak głośności mapuje
0–100% na wartości SDRconnect 0–50, z krokiem 2%.
Można wybrać osobne presety anten dla KF poniżej 50 MHz, 6 m (50–54 MHz)
oraz VHF/UHF od 54 MHz, według częstotliwości odbioru. Lista anten jest
odczytywana z SDRconnect, a gdy jest niedostępna, dostępne są A, B i C.
Domyślne „—” nie zmienia anteny. Niedostępny zapisany wybór pozostaje
zachowany i jest zgłaszany zamiast automatycznie zastępowany.
Częstotliwość VFO SDRconnect oraz demodulator USB/LSB podążają za FTX-1 MAIN,
niezależnie od odbiorczego VFO używanego do wyznaczania środka widma. Pozostałe
tryby MAIN nie mają mapowania do SDRconnect i są zgłaszane w dzienniku Trace.

SDRconnect ma osobne prędkości obu wodospadów 1–60 linii/s oraz automatyczną
kalibrację opartą na 20. percentylu szumu, wygładzaną przez około 7 sekund.
Adaptacja jest wstrzymywana podczas TX i braku danych, a po zmianie pasma,
próbkowania lub FFT inicjowana ponownie. Dostępne są korekcja jasności w dB,
zakres dynamiczny (domyślnie 60 dB), gamma i przywracanie domyślnych wartości.
Przy wyłączonej automatyce stały poziom odniesienia szumu wynosi −120 dB.
Oba wodospady i FPGA używają wspólnej kalibracji, a zapisane wcześniej linie
nie zmieniają kolorów. Surowe FFT dla detektora, diagnostyki i nagrań nie są
modyfikowane. Ustawienia i zachowanie wodospadów SDRuno pozostają niezależne.

Diagnostyka pokazuje urządzenie, zakres, rozdzielczość, aktualność i odrzucone
ramki, szum i poziom czerni, tempo IQ, FFT, publikacji i obu wodospadów, czas
FFT i renderowania, pominięte okna oraz szacowane opóźnienia bufora i UI.
Szacowane opóźnienie IQ–FFT nie obejmuje opóźnień odbiornika i serwera.
Opcjonalna ramka wyboru pasma w **Ustawienia → OSD** oferuje 80, 40, 20, 15
i 10 m. Po potwierdzeniu częstotliwości ustawia LSB dla 80/40 m oraz USB dla
20/15/10 m na odbiorczym VFO.
Opcjonalne, domyślnie wyłączone wykrywanie transmisji SSB dodaje na wodospadzie
przerywane bursztynowe znaczniki hipotetycznych nośnych. W tej samej sekcji można
ustawić czułość, agregację czasową (medianę, P70/P75/P80/P90 lub średnią mocy
liniowej), historię (0,5–5 s) oraz podtrzymanie (1–15 s). Domyślne wartości to
P75, 3 s i 5 s. Zmiany zachowują zgromadzone widmo; parametry klasyfikacji
obowiązują od następnej analizy, a offset i raster aktualizują wyniki natychmiast.
Detektor działa w USB/LSB także przy ukrytym OSD, ale jest wstrzymywany podczas
nadawania. Jego historia jest zachowywana w granicach limitu czasu danych SDR,
ale detekcje i SSB SEEK pozostają niedostępne do zakończenia nowej analizy RX.
Po dłuższej przerwie następna ramka RX resetuje detektor. SSB SEEK może następnie
przestroić radio na wykryty cel. Wyniki są eksperymentalne,
mogą zawierać pominięcia i fałszywe detekcje oraz wymagają sprawdzenia na
rzeczywistych transmisjach. Wskazania zależą również od zgodności skali RF SDR.

**Detekcja przylegających emisji (eksperymentalna)** jest domyślnie wyłączona.
Po włączeniu ponownie wykorzystuje zagregowane i wygładzone widmo oraz lokalne
tło szumowe, aby znaleźć nietypowo szerokie obszary podwyższonej energii przy
wiarygodnych detekcjach podstawowego przebiegu. Dodaje tylko kandydatów
kontekstowych i nie zastępuje ani nie rozluźnia klasyfikacji podstawowej.
Kontrast względem szumu, zmiany lokalnego nachylenia, zajętość pasma, kształt,
przeciek i asymetria muszą spełnić dodatkowe kryteria przed wejściem w istniejące
etapy separacji i stabilizacji. Detekcje kontekstowe oznacza turkusowa, pusta
graficzna ramka znacznika. Niepodległe warstwy diagnostyczne mogą pokazywać tło
szumowe, obszary energii, kontrast względem szumu i wynik kontekstowy; domyślnie
są wyłączone.

Detektor **Krawędź i kształt** wygładza
zagregowane widmo (domyślnie 200 Hz), wyszukuje narastające krawędzie na rastrze
nośnej 100 Hz, korzystając ze skal gradientu 100/200/400 Hz, i ocenia trend
energii w początkowej, środkowej i dalszej części pasma, zajętość, asymetrię
krawędzi oraz miękkie kary za przecieki. Sprawdza nominalne szerokości 2500–3500
Hz. Nośna jest szacowana jako krawędź minus skonfigurowany offset dla USB lub
plus dla LSB; domyślny offset to 0 Hz. Wynik nośnej można wyświetlać i stroić
na rastrze 50, 100, 200, 500 lub 1000 Hz (domyślnie 100 Hz), niezależnie od
rozdzielczości DSP. Parametry można zmieniać bez restartu lub przywrócić domyślne.
Tłumienie bliskich detekcji jest domyślnie włączone; minimalny odstęp można
ustawić na Automatycznie (domyślnie, równe minimalnej szerokości nominalnej)
albo 1000, 1500, 2000, 2500 lub 3000 Hz. Większy odstęp może ukryć sąsiednie
stacje, a mniejszy pozostawić duplikaty. Sam gradient nie wystarcza do akceptacji;
kryteria kształtu pomagają odrzucać CW i widma symetryczne. Heurystyczny wynik nie jest
prawdopodobieństwem, a sąsiednie/nakładające się stacje oraz szerokie przecieki
mogą pozostać niejednoznaczne. Symetryczne widmo może mimo to zostać błędnie
zaklasyfikowane jako SSB; jest to znane i zaakceptowane ograniczenie.

**Stabilizacja nośnej SSB** oferuje cztery tryby: **Wyłączona**, **Edge & Shape**
(domyślny), **Temporalny** i **Oba algorytmy**. Stare ustawienie jest migrowane
do Edge & Shape, jeśli było włączone, albo do trybu Wyłączona, jeśli było wyłączone.
Dla zgodności stary przełącznik jest zapisywany jako włączony tylko dla Edge & Shape
i Oba algorytmy. Kontrolki stabilizacji są nieaktywne w trybie Wyłączona.

Kierunkowa stabilizacja **Edge & Shape** (aktywna także w trybie Oba algorytmy) ogranicza przesuwanie
istniejącego znacznika w głąb pasma: w tym kierunku wymaga wyraźnie lepszego
dopasowania lub utraty wiarygodności starej krawędzi oraz kolejnych zgodnych
analiz rozłożonych w czasie względem długości historii. Nie zmienia wykrywania
nowych transmisji.
Taka sama logika kierunkowa i adaptacja energetyczna działa niezależnie dla nośnych
temporalnych w trybach Temporalny i Oba algorytmy, przed fuzją AND/OR. Siła,
adaptacja energetyczna i jej próg są wspólne dla obu algorytmów.
W fuzji AND opcja nośnej „Bliższa do wstęgi” wybiera wyższą częstotliwość dla
USB, a niższą dla LSB, przed korektą nośnej i zaokrągleniem do rastra.
**Siła stabilizacji kierunkowej** (0–100, krok 5, domyślnie 50) określa
minimalną liczbę zgodnych analiz: 0 wyłącza histerezę kierunkową, 5–35
wymaga 2 analiz, 40–60: 3, 65–85: 4, a 90–100: 5. Przy wiarygodnej starej
krawędzi wymagany dodatkowy margines dopasowania rośnie liniowo od 0 do 0,16
na skali wyniku 0–1. Gdy stara krawędź przestaje spełniać kryteria, możliwa
jest korekta bez tej przewagi wyniku. Dla sił większych od zera potwierdzenia
muszą też obejmować co najmniej połowę długości historii widma. Zmiana siły
kasuje oczekujące potwierdzenia, ale zachowuje historię i istniejące ślady.

Siła 0 jest równoważna wyłączeniu stabilizacji kierunkowej i nie dodaje osobnej
blokady aktualizacji `SameTransmission`. Przy aktywnej stabilizacji energia
w zapamiętanym paśmie oznacza tylko aktywność, a nie potwierdzenie poprawności
starej krawędzi. Jeśli dane RF obejmują starą krawędź, ale nie spełnia ona
aktualnych kryteriów, detektor potwierdza jej utratę przez 1,5 s. Wybrany,
poprawnie sklasyfikowany kandydat może wtedy przenieść ślad niezależnie od
kierunku, gdy jego pasmo pokrywa co najmniej 35% węższego pasma, a krawędź leży
w odległości nie większej niż maksimum minimalnej separacji i trzykrotności
wygładzania. Relokację potwierdza pięć kolejnych analiz obejmujących co najmniej
1 s. Przy stale dostępnym kandydacie relokacja następuje najpóźniej 2,5 s od
pierwszej analizy wskazującej nieprawidłowość starej krawędzi (dodatkowo może
upłynąć czas wygaszania historii widma po zmianie sygnału RF). Bez powiązanego
kandydata błędny ślad pozostaje do upływu zarówno 1,5 s potwierdzania utraty,
jak i ustawionego czasu podtrzymania od ostatniej wiarygodnej aktywności.
Aktywność przy niewiarygodnej krawędzi nie przedłuża tego czasu. Nowe detekcje przechodzą zwykłe potwierdzanie
i NMS. Relokacja jednorazowo pomija zwykłe wygładzanie
częstotliwości 0,15; zwykłe śledzenie nadal je zachowuje. Brak danych RF dla
starej pozycji jest raportowany jako niedostępność danych, a nie dowód błędu
krawędzi.

Tolerancja przecieku 0% jest najbardziej restrykcyjna; przy 100% ilorazy do 1
nie są karane, a większy przeciek nadal może być karany. Próg akceptacji zależy
również od czułości. Asymetria 0 wyłącza jej progi i udział w wyniku dopasowania.

**Eksperymentalna czułość detekcji** jest domyślnie wyłączona i można ją
włączyć niezależnie w ustawieniach SDR. Wykładnik oceny poziomu (0,25–1,00,
krok 0,05; domyślnie 1,00) zmienia wyłącznie mnożnik LevelScore:
`EffectiveLevelScore = LevelScore^LevelExponent`. Wartość 1 zachowuje dokładnie
dotychczasową ścieżkę oceny; niższe wartości ograniczają karę za słaby poziom
zarówno w ocenie podstawowej, jak i kontekstowej. Minimalny próg MatchScore
kandydata podstawowego (0,05–0,22, krok 0,01; domyślnie 0,18) określa próg
przy maksymalnej czułości. Dla wartości poniżej 0,18 próg podstawowy zachowuje
dotychczasową zależność od 0,22 do 0,18 przy czułości 40, a następnie liniowo
zmierza do ustawionej wartości przy 100. Dla wartości co najmniej 0,18 jest
maksimum ustawienia i dotychczasowego progu. Próg kontekstowy to 0,22 plus
zmiana progu podstawowego względem dotychczasowego; oba progi są widoczne w
ustawieniach. Bardzo niskie progi mogą zwiększyć liczbę fałszywych detekcji.
Zapamiętane wartości suwaków nie wpływają na detektor, gdy checkbox funkcji jest
wyłączony. Zmiany działają na żywo i są zapisywane w nagraniach FFT oraz
migawkach do replay. Osobny przycisk przywraca wartości: wyłączona funkcja, 1,00
i 0,18. Parametry nie zmieniają wymagań SNR, szerokości pasma, krawędzi,
przecieku, NMS ani stabilizacji.

**Eliminacja ciągłych emisji wąskopasmowych (eksperymentalna)** jest domyślnie
wyłączona i działa bez restartu. Wyszukuje lokalnie wyraźne wąskie maksima
obecne w co najmniej 90% około trzysekundowej historii FFT, dopuszcza zmianę
położenia o jeden bin i interpoluje obszar maski wyłącznie na wejściu obu analiz
SSB. W ustawieniach można regulować minimalną wyrazistość piku (domyślnie 6 dB),
wymaganą obecność (90%) i czas podtrzymania maski po zaniku (1 s). Okno historii
obejmuje do 3,25 s, aby tolerować nieregularne odstępy analiz;
potwierdzenie wymaga co najmniej 10 próbek obejmujących co najmniej 2,75 s.
Maska jest zerowana po przestrojeniu lub zmianie geometrii FFT. Filtr nie usuwa
całych ciągłych emisji szerokopasmowych.
Przy odstępie binów powyżej 50 Hz filtr nie działa.
Częstotliwość, szacowana szerokość, obecność i granice maski są widoczne w
ustawieniach i diagnostyce. Dokładność szerokości ogranicza rozdzielczość FFT;
silne stacjonarne składowe mowy lub bliskie sygnały mogą zostać błędnie
rozpoznane, a interpolacja nie odtworzy zasłoniętej mowy. Oryginalne FFT,
wodospad, audio, dane FPGA i zapisywane klatki pozostają bez zmian.

Osobna, domyślnie wyłączona eksperymentalna opcja odrzuca podstawowe detekcje
o prawie stałej energii: po zebraniu co najmniej 15 próbek obejmujących 4 s
zakres energii w paśmie detekcji musi być mniejszy niż 2 dB w ostatnich 5 s.
Domyślny algorytm min–maks zachowuje dotychczasowe kryterium; można też wybrać
zakres percentylowy P10–P90 albo odporne odchylenie medianowe (1,4826 × MAD).
Próg rozrzutu i minimalny czas obserwacji są regulowane, odpowiednio domyślnie
2 dB i 4 s. Początkowo brak wystarczających danych nie blokuje detekcji. Opcja
może odrzucić jednostajną mowę lub emisję nakładającą się na zakłócenie i nie
filtruje dodatkowych detekcji analizy czasowej.

**Eksperymentalna analiza czasowo-częstotliwościowa** jest osobnym,
domyślnie wyłączonym trybem z opcjami samej diagnostyki lub dodatkowych
detekcji. Przechowuje do 10 sekund odebranych danych FFT, próbuje je z
częstotliwością do 20 ramek/s i analizuje nakładające się podokna wyłącznie na
rzeczywistych ramkach; braków nie uzupełnia sztucznymi próbkami. Domyślne
ustawienia to 5 sekund historii, okno 500 ms, nakładanie 50%, agregacja P75,
tolerancja grupowania 200 Hz, trzy niezależne potwierdzenia i minimalna pewność
0,65. Nakładające się okna nie są liczone jako niezależne potwierdzenia.
Rozdzielczość przebiegu czasowego może być natywna, około 50 Hz lub około
100 Hz (domyślnie); dane o niższej rozdzielczości nie są sztucznie zwiększane.
Podstawowy detektor i jego śledzenie pozostają bez zmian.
Niemożliwa kombinacja parametrów czasowych jest sygnalizowana w ustawieniach,
a analiza czasowa pozostaje wstrzymana do jej poprawienia; zapisane wartości
nie są zmieniane.

Temporal Score jest 75. percentylem wyników MatchScore z okien. Temporal
Confidence to heurystyczne połączenie niezależnej powtarzalności (40%),
stabilności częstotliwości (20%), zagregowanego Shape Confidence (20%),
zgodności szerokości (10%) i SNR (10%); nie jest prawdopodobieństwem.
Temporal MatchScore wynosi
`0.65 * Temporal Score + 0.35 * Temporal Confidence`. Kandydat musi spełnić
progi liczby potwierdzeń i pewności; Temporal MatchScore nie jest progiem
akceptacji. Dodatkowe detekcje nigdy nie zastępują podstawowych; sprawdzane
jest nakładanie pasm oraz, jeśli włączono, minimalna separacja. Globalna blokada
ponad ośmiu grup została usunięta. Syntetyczny test zakłócenia szerokopasmowego
ujawnia teraz fałszywe detekcje; syntetyczna grupa tonów cyfrowych również
wytworzyła grupy czasowe przy rozdzielczości 100 Hz i minimalnej pewności 0,40.
Dodatkowe detekcje czasowe wymagają ostrożności do czasu rozwiązania tych
ograniczeń.
Dowody wygasają wraz z historią, więc znacznik wyłącznie czasowy może pozostać
widoczny do czasu określonej długości historii po ustaniu sygnału. Heurystykę
sprawdzono na syntetycznych emisjach USB/LSB, słabych i przerywanych sygnałach,
nierównych poziomem sąsiadujących i częściowo nakładających się emisjach,
przecieku, zakłóceniach szerokopasmowych, szumie, CW i impulsach; do wniosków
o pracy na antenie potrzebne są jeszcze rzeczywiste nagrania SDR. Nagrania FFT
i ich odtwarzanie zachowują ustawienia oraz dowody analizy czasowej.
Aby odtworzyć starsze nagranie z jawnymi ustawieniami analizy czasowej bez
zmiany nagrania, użyj `dotnet run --project Tests\SsbSignalDetectorChecks -- --temporal-replay recording.json temporal-options.json`;
drugi plik zawiera obiekt JSON `SsbTemporalOptions`. Statystyki obejmują
częstotliwości wejścia i historii, pominięte okna oraz pierwszą niespełnioną
przyczynę odrzucenia. Liczniki dowodów są zerowane przy nieciągłości strumienia
lub zmianie ustawień wpływających na te dowody. Eksport zachowuje do 256 ostatnich odrzuconych częstotliwości
oraz wszystkie częstotliwości niestanowiące maksimów w ostatnim przeanalizowanym
oknie, a nie pełną historię. Akumulacja jest
ograniczona do 256 zakwalifikowanych obserwacji na okno i 2048 aktywnych grup;
po osiągnięciu limitu tylko niepotwierdzone grupy mogą zostać zastąpione
obserwacjami o wyższej ocenie kształtu. Jeden worker jest właścicielem obu
detektorów i wykonuje obliczenia poza krótką blokadą publikacji migawek i
odbioru FFT. Detektor podstawowy
korzysta z najnowszej ramki, a analiza czasowa z osobnej kolejki 128 ramek;
przy przeciążeniu odrzucana jest najstarsza. Bufory wejściowe są kopiowane,
a czasy odbioru zachowywane. Jeśli ustawienia zmienią się podczas przetwarzania,
wynik jest odrzucany, a stany obu detektorów przywracane przed zastosowaniem
nowej konfiguracji. Diagnostyka pokazuje zapełnienie, utracone ramki,
nieaktualne wyniki, czasy analizy i oczekiwania. Rozdzielczość natywna nadal
może przeciążyć worker; testy należy rozpocząć od 100 Hz.
Warstwy metryk czasowych pokazują krótkie kreski przy częstotliwościach
zgrupowanych kandydatów, bez interpolacji przez brakujące dane. Powtarzające
się częstotliwości są uśredniane wyłącznie na wykresie. Potwierdzenia mają
skalę 0–10 z obcięciem do 1; tooltip pokazuje ich rzeczywistą liczbę.

Opcja **Wykres diagnostyczny SSB** pokazuje między wodospadem RF i widmem audio
wykres wyrównany do skali częstotliwości. Można wybrać wygładzone widmo RF,
gradient krawędzi lub końcowy współczynnik dopasowania. Zielone, czerwone i
bursztynowe oznaczenia wskazują maksima zaakceptowane, odrzucone przez DSP i
wyeliminowane przez separację;
przerywane granice pokazują oszacowane główne pasma transmisji. Wykres nie zmienia
detekcji, a wynik nie jest skalibrowanym prawdopodobieństwem.

Sekcja **Diagnostyka detektora SSB** udostępnia niezależne warstwy FFT (szare),
agregacji czasowej (jasnoniebieskie), wygładzania (niebieskie), dopasowania,
mnożnika kary za przeciek (pomarańczowe) i oceny krawędzi (fioletowe).
Są to dane istniejących obliczeń, nie nowy detektor. Widma mają skalę
−140…−40 dBFS z obcięciem prezentacji; składowe oceny mają skalę 0…1.
Mnożnik przecieku równy 1 oznacza brak kary. Nowe warstwy są domyślnie
wyłączone, a dotychczasowy wykres, punkty i granice pozostają dostępne.
Ustawienia warstw są zapisywane i działają także po zamrożeniu.
Dotychczasowy wybór widma lub gradientu pozostawia tę bazową krzywą i skalę
punktów; checkbox funkcji dopasowania niezależnie pokazuje rzeczywisty wynik
końcowy, również przy wybranym widmie lub gradiencie.
Dodatkowe, niezależne i domyślnie wyłączone krzywe pokazują LevelScore,
EffectiveLevelScore, znormalizowane Shape Confidence, OnsetScore,
OccupiedScore, AsymmetryScore, TrendScore, ReturnScore i bazowy MatchScore.
Dotychczasowa krzywa MatchScore nadal przedstawia rzeczywisty wynik
wykorzystywany przez klasyfikator. Tooltipy pokazują wynik bazowy i rzeczywisty,
wykładnik, efektywny próg, różnicę wyników oraz wszystkie niespełnione kryteria.
Kandydaci kontekstowi zachowują własne składowe i efektywny próg kontekstowy.

Żółte punkty oznaczają lokalne maksima przed selekcją, czerwone — odrzucenie
przez rzeczywiste progi klasyfikacji, pomarańczowe — konflikt nakładania pasm,
minimalnej separacji lub śladów, niebieskie — wstrzymanie aktualizacji śladu
(w tym oczekiwanie na potwierdzenie nowego śladu). Zielone punkty zachowują
znaczenie zaakceptowanych maksimów z dotychczasowego wykresu; po włączeniu
warstwy stabilizacji niebieski punkt odróżnia maksimum od zaakceptowanej
aktualizacji. Puste romby pokazują estymowane pozycje utrzymywanych śladów,
nie zaokrąglone częstotliwości strojenia. Tooltip podaje końcowy status,
składowe, pomiary i progi, konflikt oraz stan powiązanego śladu. Nazwy techniczne
i kody powodów odpowiadają polom eksportu. Algorytm nie mierzy osobnej
prominencji lokalnego maksimum funkcji dopasowania: dostępne są kontrast
krawędzi i gradient oraz ich faktyczne progi.

Opcjonalne obszary pod kursorem pokazują dokładne przedziały USB/LSB:
główne pasmo (zielone), ogon, pasmo przeciwne i obszar przed krawędzią
(czerwone), kontrast krawędzi, lustrzany kontrast i gradienty dla 100/200/400 Hz
(żółte). Biała linia oznacza estymowaną wytłumioną nośną przed korektą i rastrem.
Tooltip i Regions działają niezależnie po najechaniu, także po zamrożeniu.
Aktualizacje na żywo odświeżają kandydata pod nieruchomym kursorem bez ponownego
otwierania tooltipu. Całe OSD strojenia pozostaje click-through, bez aktywacji
okna ani przejmowania fokusu klawiatury. Odczyt kursora działa tylko przy widocznym
wykresie z włączoną warstwą Tooltip lub Regions. Tooltip jest osobnym pasywnym
oknem, bez serwisu tooltipów Avalonia ani PopupRoot; długą diagnostykę układa
w kolumnach dopasowanych do ekranu. Ograniczony bufor cyklu życia jest zapisywany
do `%LOCALAPPDATA%\FTX1Control\Logs\ssb-tooltip-*.log` tylko przy wyjątku.
Natywny test regresyjny cyklu życia OSD i tooltipu można uruchomić na Windows
bez radia (deterministyczne współrzędne kursora, rzeczywiste okna natywne):

```powershell
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --ssb-tooltip-native-only
```

**Zamroź diagnostykę** utrzymuje jeden przebieg, jego osie i osobny podgląd
wodospadu z historii FFT wykorzystanej w tym przebiegu. Nie zatrzymuje
normalnego wodospadu RF, detektora, SDR, strojenia ani automatyki.
**Wznów diagnostykę** wraca do aktualnych danych. **Eksportuj migawkę**
zapisuje aktualnie prezentowany (również zamrożony) przebieg jako JSON v1:
surową ramkę z metadanymi, oryginalną i wyrównaną historię FFT, ważność binów,
widma pośrednie, krzywą oceny, kandydatów, składowe, progi, zakresy i powody,
pełne parametry detektora, stan śladów, potwierdzeń i zegarów przed/po przebiegu,
znaczniki czasu, viewport oraz wersję aplikacji. Brak pokrycia może dać
`"NaN"` w tablicach widma — nie jest zastępowany sztucznym poziomem.
Eksport i zbieranie nowych danych wymagają włączenia wykresu diagnostycznego.
Odtworzenie pojedynczego przebiegu i porównanie decyzji oraz stanu końcowego:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --replay-snapshot <migawka.json>
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --diagnostics-only
```

Przycisk **Zapisz 15 sekund widma RF** zapisuje w JSON surowe ramki SDR i ich
metadane, w tym czasy odbioru i źródła, mapowanie RF, stan TX, częstotliwość i
emisję radia oraz parametry detektora dla każdej ramki. Zapis obejmuje również
TX i niewiarygodne ramki; działa niezależnie od OSD i zgłasza błędy lub
przekroczenie limitu pamięci. Plik zawiera częstotliwości pracy i potencjalnie
wrażliwe dane aktywności, dlatego należy go udostępniać świadomie. Odtwarzanie
bez radia i SDR:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -c Release -- --replay <plik.json>
```

Odtwarzanie pomija TX i resetuje detektor przy nieciągłościach. Testy syntetyczne
i zapisane dane nie potwierdzają skuteczności na rzeczywistych transmisjach ani
kalibracji skali częstotliwości SDR.

## Terminal LCD HDMI

Aplikacja współpracuje z projektem terminala LCD HDMI opartym na płytce FPGA
**Tang Nano 20K**. Skonfiguruj port szeregowy terminala w **Ustawienia →
Wyświetlacz znaku i częstotliwości**, aby wyświetlać na nim wybraną przypiętą
częstotliwość i znak wywoławczy nadawczego VFO.
Wybierz dla wyświetlacza prędkość 115200 baud (domyślną, dla zgodności z
istniejącym oprogramowaniem układowym) albo 3000000 baud.
Połączenie jest sprawdzane zapytaniem identyfikacyjnym co 30 sekund, a stan
wyświetlacza jest wtedy ponawiany. Po błędzie port jest zwalniany i ponownie
otwierany aż do odzyskania komunikacji; chwilowa zmiana listy innych portów COM
nie zamyka sprawnego połączenia. HDMI włącza się po połączeniu z FPGA, niezależnie
od połączenia z radiem. Przy rozłączonym FTX-1 terminal pokazuje logo;
w **Ustawienia → Wyświetlacz FPGA → Automatyczne wygaszanie LCD (min)** można
ustawić wyłączenie HDMI po 0–60 minutach bez połączenia z radiem (0 oznacza
ciągle włączony ekran). Ponowne połączenie z radiem natychmiast włącza HDMI
i przywraca normalne dane. HDMI jest również wyłączane przy zamykaniu aplikacji.
Komenda nie wymaga potwierdzenia, więc starsze firmware, które ją ignoruje,
pozostaje zgodne.
Podczas zamykania worker portu wysyła dotychczasową komendę czyszczenia i HDMI
OFF, a UI asynchronicznie czeka na niego maksymalnie pięć sekund. Interfejs nie
czeka blokująco na sterownik, a zamykanie nie uruchamia nowego połączenia COM.
Zdarzenia połączenia i błędy terminala są zapisywane w
`%LOCALAPPDATA%\FTX1Control\Logs\FPGA`. W razie zablokowania operacji
sterownika aplikacja zgłasza błąd; jeśli problem nie ustępuje, uruchom ją ponownie.
Dodatkowy dziennik problemów LCD `%LOCALAPPDATA%\FTX1Control\Logs\FPGA_LCD.log`
jest zachowywany między uruchomieniami i obejmuje połączenia, ponowienia,
timeouty, błędy wejścia/wyjścia, identyfikacji i walidacji, zmiany HDMI oraz
odliczanie wygaszania. Powtarzające się zdarzenia są podsumowywane co 30 sekund;
udane okresowe odświeżenia HDMI nie są logowane. Rotacja następuje przy 5 MiB i
zachowuje trzy poprzednie pliki.
Przy 3000000 baud opcja **Wyświetlaj widmo audio na LCD** włącza sekcję widma
FPGA. Jest ona domyślnie wyłączona i używa wejścia audio wybranego dla OSD
enkodera; oba wyświetlacze współdzielą przechwytywanie dźwięku i analizę FFT.
Widmo jest wysyłane tylko podczas odbioru. Oprogramowanie FPGA musi obsługiwać
protokół widma COBS/CRC16; pasmo przenoszenia, notch, contour i etykiety filtrów
są synchronizowane ze stanem CAT wybranego nadawczego VFO. Przy 115200 baud
opcja jest niedostępna i pakiety widma nie są wysyłane. Jeśli nie
skonfigurowano wejścia audio lub jest ono niedostępne, znak, częstotliwość,
alerty i pozostałe funkcje wyświetlacza nadal działają.
Przy 3000000 baud podczas nadawania każdy z trybów dolnego panelu jest
tymczasowo zastępowany symulowanym wodospadem w stylu Matrix z przewijanym napisem
`PTT ON - TX IN PROGRESS`, również bez danych SDR. Po powrocie do RX wraca
wybrany widok i jego normalne źródło danych, bez zmiany ustawień.
W **Ustawienia → Wyświetlacz FPGA → Panel statusu** włącz panel i wybierz
**S-METER** w jednej z list pól (w razie potrzeby zwiększ liczbę pól).
Wskazanie dotyczy VFO wybranego w ramce strojenia i pokazuje najwyższy odczyt
z ostatnich dwóch sekund; podczas nadawania lub braku danych pokazuje `--`.
Wartości powyżej S9 używają zapisu `+10DB`,
ponieważ czcionka FPGA nie obsługuje małych liter. Panel wymaga 3000000 baud.
W tych samych ustawieniach można wybrać osobne kolory początkowych liter,
cyfr i końcowych liter znaku wywoławczego oraz kolor tekstu częstotliwości.
Kolory są zapisywane i przywracane po ponownym połączeniu.
Przy zamykaniu aplikacji zawartość wyświetlacza jest czyszczona, a HDMI wyłączane.
Gdy nie jest wyświetlany znak wywoławczy ani komunikat Log4OM, terminal
pokazuje bieżące pasmo amatorskie (na przykład `40M` lub `70CM`) i
częstotliwość TRX (na przykład `7.100 000 MHz`). Poza znanym pasmem pokazuje
`--`; niedostępna częstotliwość jest wyświetlana jako `-- MHz`. Kolory tekstu
pasma i częstotliwości konfiguruje się osobno. Oznaczenia pasm korzystają z
oryginalnego protokołu terminala. Przy zamykaniu aplikacji wyświetlacz jest
czyszczony, a logo i tło pozostają widoczne. Przy 3000000 baud czyszczone są
także panel statusu, widmo audio oraz wodospad RF ze skalą i markerami.
W tym trybie używane jest polecenie `CLEAR_ALL`. Wersja firmware nie jest
wykrywana, dlatego 3000000 baud wymaga firmware obsługującego `CLEAR_ALL`;
przy 115200 baud zachowane jest dotychczasowe polecenie kasowania.
Alarmy SWR pokazują na wyświetlaczu `HI-SWR`: ciągły pomarańczowy (`#FFA500`)
przy `1.5 < SWR <= 2.5` oraz migający jasnoczerwony (`#FF4040`) powyżej
`2.5`. Po powrocie SWR do `1.5` lub mniej alert pozostaje widoczny przez czas
ustawiony w ustawieniach (5–30 sekund, domyślnie 15).
W trybie DATA-U wyświetlany jest również ciągły pomarańczowy komunikat
`DATA-U TX Power`, gdy moc nadawania przekracza ustawiony limit HF, oraz
` Digi NB DNR`, gdy włączony jest NB lub DNR. Alerty te znikają natychmiast
po ustaniu ich przyczyn.
Jeśli przy pierwszym połączeniu CAT po uruchomieniu aplikacji TRX jest na SUB,
panel SUB wyświetla ostrzeżenie `TRX ON SUB`, podobnie jak wyświetlacz HDMI.
Można je zamknąć przyciskiem albo przełączyć TRX na MAIN. Ostrzeżenie nie
pojawia się ponownie przy późniejszym przełączeniu na SUB w tej samej sesji.
Gdy integracja SDR jest włączona, po trzech sekundach bez prawidłowych danych
SDR pojawia się pomarańczowy `NO SDR DATA`, również jeśli od uruchomienia nie
otrzymano jeszcze danych. Alert znika po wznowieniu odbioru lub wyłączeniu
integracji.

Gdy radio jest połączone przez CAT, potwierdzona częstotliwość VFO TRX poza
pasami IARU Regionu 1 wyświetla pomarańczowy alert `OUT OF HAM BAND` na stronie
TRX i LCD. Alert automatycznie znika po powrocie do pasma; nie blokuje strojenia
ani nadawania. Oba miejsca można niezależnie wyłączyć w **Ustawienia → Alerty**.

W **Ustawienia → Alerty** można niezależnie wybrać obsługiwane miejsca
prezentacji i priorytety LCD. Czerwone alerty wyprzedzają pomarańczowe, a przy
tym samym priorytecie zachowana jest dotychczasowa kolejność. Priorytet HI-SWR
pozostaje dynamiczny. Wyłączenie alertu w OSD TX ukrywa ostrzeżenie i opcjonalne
czerwone obramowanie, ale nie telemetrię SWR. Przy prezentacji TRX ON SUB tylko
na LCD ostrzeżenie można potwierdzić przyciskiem w głównym oknie.
Dodanie ustawień alertu `OUT OF HAM BAND` zachowuje pozostałe preferencje ze
starszych plików `alerts.json`.

## Integracja z Log4OM 2

W **Ustawienia → Integracja Log4OM 2** sekcja wysyłania służy do konfiguracji
hosta i portu zdalnego sterowania Log4OM. W sekcji odbierania można włączyć
nasłuchiwanie ADIF UDP na localhost (domyślny port **2242**); skonfiguruj
Log4OM 2 tak, aby wysyłał komunikaty ADIF UDP na `127.0.0.1` na tym samym
porcie. Kliknij **Zapisz**, aby zastosować zmiany. Terminal wyświetla pola ADIF
`CALL` i `BAND MODE` w skonfigurowanych kolorach. Każdy komunikat ADIF jest
usuwany po ustawionym czasie wyświetlania (domyślnie 10 sekund); nowy
komunikat rozpoczyna odliczanie od nowa. Wybrany przypięty znak na nadawczym
VFO ma pierwszeństwo i nie ma limitu czasu; komunikaty ADIF otrzymane podczas
jego wyświetlania są ignorowane. Zapisanie nowego limitu czasu stosuje go do
aktualnie wyświetlanego komunikatu, licząc od chwili jego nadejścia.
Powiadomienie informuje o każdym poprawnym otrzymanym komunikacie, nawet gdy
przypięty znak uniemożliwia jego wyświetlenie na terminalu.

W **Ustawienia → Klawiatura** można przypisać domyślnie pusty skrót do
wysłania wybranego przypiętego znaku z nadawczego VFO do Log4OM 2. Skrót
najpierw sprawdza odpowiedź interfejsu zdalnego sterowania i nie zapisuje QSO.

Odbiorniki UDP Log4OM ADIF i SDR ponawiają próbę po błędzie gniazda co trzy
sekundy. Polecenia zdalnego sterowania Log4OM nie są odtwarzane.

## Pierwsze kroki

Aplikacja jest zbudowana przy użyciu Avalonia i .NET 10. Wykrywanie portów CAT
wymaga obecnie systemu Windows.

1. Zainstaluj .NET 10 SDK i odpowiedni sterownik portu szeregowego USB
   Silicon Labs.
2. Podłącz FTX-1 do komputera i włącz radio.
3. W katalogu repozytorium uruchom:

   ```sh
   dotnet build FTX1Control.csproj -c Release
   ./bin/Release/FTX1Control.exe
   ```

   Na `main` jest jeden [katalog produkcyjny i proces kompilacji](AGENTS.md).
   Eksperymenty uruchamia się flagami tej samej aplikacji, bez osobnego buildu.

4. W **Ustawienia → Radio** wybierz automatyczne łączenie i preferowany port CAT
   Enhanced albo Standard. Domyślne są automatyczne łączenie i Enhanced;
   brak preferowanego portu jest sygnalizowany, bez automatycznej zmiany typu.
   Automatyczne łączenie oczekuje na preferowany port i ponawia połączenie po
   utracie komunikacji. Jeżeli wykryto kilka pasujących portów, wybierz port
   ręcznie. Ręczne rozłączenie wstrzymuje próby do następnego ręcznego
   połączenia albo ponownego włączenia automatycznego łączenia.
   Port nadal można wybrać ręcznie. Wybierz odpowiednią prędkość transmisji, a
   następnie wybierz **Połącz**. Język można zmienić na angielski na górnym
   pasku.

Wyświetlane wartości mocy wyjściowej i SWR są szacunkowe; gdy wymagane są
dokładne pomiary, korzystaj ze wskazań radia i odpowiednich zewnętrznych
przyrządów.

## Testy regresyjne

W systemie Windows uruchom automatyczną regresję z PowerShell:

```powershell
.\Run-Regression.ps1
```

Skrypt buduje dziewięć projektów po jednym razie i uruchamia ich scenariusze
domyślne oraz bezpieczne selektory headless bez ponownej kompilacji.
Zależności przywraca tylko, gdy brakuje plików assets lub pakietów. Każda
kompilacja i zestaw mają limit czasu (domyślnie 300 i 180 sekund); można go
zmienić przez `-BuildTimeoutSeconds` i `-TestTimeoutSeconds`. Podsumowanie
podaje czasy oraz statusy PASS, FAIL, XFAIL, XPASS, SKIP i TIMEOUT; FAIL, XPASS
lub TIMEOUT daje niezerowy kod zakończenia. Polecenie
`.\Run-Regression.ps1 -SelfTest` sprawdza watchdog i usuwanie procesów.
`LocalApiTestClient` jest klientem ręcznym, a nie zestawem regresyjnym.

Sprzęt fizyczny, natywne UI, potencjalnie współdzielone procesy SDRconnect i
sondy COM wymagające izolowanej rejestracji są raportowane jako SKIP. Osobnej
weryfikacji wymagają CAT/AI FTX-1, reconnect, PTT i mierniki, rzeczywista
akwizycja SDR i audio RX2 oraz wyświetlacz FPGA. Natywne okna, zasobnik, OSD i
globalne skróty klawiaturowe wymagają interaktywnego pulpitu. Testy automatyczne
nie mogą inicjować nadawania RF. Sondy COM opisano w
[OMNIRIG_COMPATIBILITY.md](OMNIRIG_COMPATIBILITY.md); nie należy ich przymusowo
kończyć, aby mogły usunąć własne rejestracje.

Scenariusze ponownego łączenia z radiem można uruchomić osobno:

```powershell
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --radio-reconnect-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --radio-silent-loss-only
```

Zestaw SSB podaje liczby PASS, FAIL, XFAIL i XPASS. Testy `symmetric USB` i
`symmetric LSB` zachowują wymaganie odrzucenia symetrycznego widma, ale są
oznaczone XFAIL ze względu na opisane, zaakceptowane błędne klasyfikacje.
Oczekiwana jest wyłącznie porażka tej konkretnej asercji klasyfikacji; inne
wyjątki są oznaczane FAIL. XPASS daje niezerowy kod zakończenia i wymaga
przeglądu statusu testu. `--edge-only` obejmuje przypadek USB, a
`--symmetry-only` oba przypadki i test krawędzi.

Znane błędy produktu zaobserwowane w regresji z 2026-12-14 pozostają **FAIL**,
nie XFAIL:

- `--temporal-only`: zakłócenie szerokopasmowe może generować zaakceptowane
  czasowe detekcje SSB.
- `--encoder-modifiers-only`: przycisk „Domyślne” dla SSB SEEK nie usuwa
  istniejącego przypisania; obejściem jest przycisk „Wyczyść”.

Testy analizatora czasowego i rzeczywistego, headless renderowania wykresu
Avalonia można uruchomić poleceniami:

```powershell
dotnet run --project .\Tests\SsbSignalDetectorChecks\SsbSignalDetectorChecks.csproj -- --temporal-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --encoder-modifiers-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --ssb-chart-only
dotnet run --project .\Tests\ConnectionTimeoutChecks\ConnectionTimeoutChecks.csproj -- --sdr-settings-only
```

## Lokalne API WebSocket

Lokalne API uruchamia się domyślnie wraz z aplikacją i nasłuchuje wyłącznie na
`127.0.0.1`. Nie udostępnia dowolnych poleceń CAT. Klienci wykonują
wersjonowane uzgodnienie połączenia w JSON, otrzymują bieżący potwierdzony stan
radia i mogą ustawiać moc nadawania za pomocą `tx.power.set`; zmiany są
następnie rozsyłane do wszystkich połączonych klientów. Kontrole pasma, trybu,
konfiguracji i limitu mocy są takie same jak w interfejsie aplikacji. API
raportuje ustawioną moc nadawania RF oddzielnie od bieżącego wskazania
miernika wyjściowego PO.
Jeżeli port nasłuchu jest niedostępny, serwer ponawia próbę do wyłączenia
lub zmiany konfiguracji.

Pełną, normatywną specyfikację protokołu zawiera [docs/protocol.md](docs/protocol.md).
Niezależne od radia testy integracyjne WebSocket można uruchomić poleceniem:

```sh
dotnet run --project Tests/LocalApiChecks/LocalApiChecks.csproj
```

Do ręcznych testów podczas działania FTX1Control można uruchomić dołączonego
klienta konsolowego:

```sh
dotnet run --project Tests/LocalApiTestClient/LocalApiTestClient.csproj
```

Wyświetla on uzgodnienie połączenia i pełny stan, a następnie przyjmuje
polecenia `power <watts>`, `state`, `ping` i `quit`. Domyślny adres można
zmienić, przekazując URI jako pierwszy argument. Klient konsolowy automatycznie
wysyła komunikaty heartbeat.
