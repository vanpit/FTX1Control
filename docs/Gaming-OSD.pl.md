# Gaming OSD

W **Ustawienia → OSD → Gaming OSD** wybierz **Wyłączony** (domyślnie), **Auto** lub **Zawsze**.
Opcja wybiera sposób prezentacji, a nie stałą widoczność. Dotychczasowe ustawienia wywołania,
skróty, przypinanie i czas pokazywania nadal obowiązują. Gaming korzysta z monitora głównego,
tak jak klasyczne OSD. Nie zmienia aktywnego źródła SDR, odbiornika ani konfiguracji audio.

W trybach **Auto** i **Zawsze** możesz zmienić **Schemat kolorystyczny**.
**Classic Neon** zachowuje dotychczasowy wygląd i jest domyślny także po aktualizacji.
W **Neon Glass** suwaki regulują tylko krycie tła (10–100%, co 5 punktów procentowych).
Domyślnie szkło ma 30% krycia w spoczynku i 80% podczas obsługi radia. Po dwóch sekundach
bezczynności tło płynnie wraca do spoczynku, również po przypięciu HUD-u. Ustaw jednakowe
wartości, aby wyłączyć tę zmianę. Podczas TX obowiązuje minimum 85%, a przy alarmie
co najmniej 95%. Zmiany działają od razu i nie wpływają na jasność wodospadów ani poświatę.

Suwak **Intensywność poświaty** (0–100%, domyślnie 35%) działa od razu i zapamiętuje
ustawienie. Poświata każdego panelu ma kolor jego obramowania, także w trybie kompaktowym.
Przy 0% efekt i jego cień są wyłączone, a bufory zwolnione.

- Pinezka po prawej stronie panoramy, kliknięcie częstotliwości lub **Ctrl+Alt+P** przypina
  i odpina oba panele. Skrót działa w tle i rozwija także ukryty lub kompaktowy HUD.
  Limonkowa pinezka oznacza, że regulacje i TX nie schowają paneli. Odpięcie uruchamia
  normalny czas widoczności. **Esc** chowa panele strojenia bez zmiany przypięcia.
  Po ponownym wywołaniu przypięte panele nadal nie wygasają automatycznie. Aktywny TX
  zachowuje własne wskazania. Kółko zmienia jasność wodospadu.
- Przytrzymaj **Ctrl+Alt+Shift** i obróć enkoder, aby przejść do następnego lub poprzedniego
  pasma w kolejności selektora. Obowiązuje dzielnik strojenia, bez przyspieszenia:
  przy dzielniku 4 cztery impulsy zmieniają pasmo o jedną pozycję. Po zwolnieniu
  klawiszy wraca zwykłe strojenie. W ustawieniach klawiatury można zmienić „Zmiana pasma”
  i „Przypnij/odepnij OSD”. Jeśli kombinacja była zajęta, nowa funkcja pozostaje bez przypisania.
- Kliknięcie pasma stosuje dotychczasowe ustawienia pasma. Kliknięcie znacznika SSB stroi radio,
  prawy przycisk na panoramie uruchamia RX2 dla SDRconnect. Przypięte częstotliwości mają
  limonkowy znacznik: lewy przycisk wybiera, prawy usuwa. Skrót przypinania częstotliwości
  wyświetla klawiaturę ekranową w dolnym panelu, bez przejmowania klawiatury gry.
  Kliknij pole znaku obok częstotliwości, aby pisać także z fizycznej klawiatury.
  Obie klawiatury edytują ten sam tekst (do 16 znaków A–Z, 0–9 i /).
  **Enter** lub ✓ zapisuje, **Esc** lub × anuluje samą edycję. Fokus wraca do gry,
  chyba że przełączono się do innej aplikacji. Podczas edycji Auto i zegary ukrywania
  są wstrzymane, a przypięcie HUD-u pozostaje bez zmian.
- Cyjanowa ramka to zakres dolnego wykresu RF, nie szerokość filtra. Przy krawędzi pasma
  zakres przesuwa się do środka. Panorama nie dorabia próbek poza pokryciem źródła.
  Podczas TX, gdy źródło wstrzymuje odbiór, wykresy RF zachowują ostatni obraz RX.
- Regulacja i nadawanie bez strojenia używają tylko dolnego panelu. TUNE sygnalizuje wysłanie
  przez aplikację żądania AC103 i związany z nim TX. Jeśli TX nie nastąpi, wskazanie
  wygasa po 3 s. To nie jest potwierdzenie sukcesu ATU ani wykrywanie strojenia z panelu radia.
- Lista detekcji i sterowanie rejestratorem pozostają w klasycznym OSD. Zmiana wyglądu
  nie wysyła poleceń radiowych ani polecenia zatrzymania nagrania.

## Pełny ekran

Auto porównuje widoczny prostokąt pierwszoplanowego okna (DWM, awaryjnie GetWindowRect)
z fizycznymi granicami ekranu głównego. Uwzględnia tolerancję DPI, pomija okna własne,
ukryte, zminimalizowane, powłokę i pomocnicze nakładki. Zmiana pierwszego planu wywołuje
kontrolę; co 350 ms sprawdzana jest również zmiana rozmiaru bez zmiany fokusu. Nowy stan
musi utrzymać się przez 280 ms. Zmaksymalizowane okno z widocznym paskiem zadań nie pokrywa ekranu.

HUD to dwa zwykłe okna Windows bez aktywacji. **Exclusive fullscreen** lub ograniczenia
kompozycji w grze mogą uniemożliwić ich wyświetlenie. W takim przypadku użyj trybu
pełnoekranowego bez ramek. Nie ma integracji z procesem gry, DirectX ani Vulkanem.

## Weryfikacja

Uruchom w katalogu projektu:

```powershell
dotnet run --project Tests/ConnectionTimeoutChecks -c Release -- --gaming-osd-only
dotnet run --project Tests/ConnectionTimeoutChecks -c Release -- --gaming-osd-native-only
```

Pierwszy wariant renderuje kontrolki przez Skia na danych testowych do katalogu
FTX1Control-Gaming w TEMP (można ustawić FTX_GAMING_PREVIEWS). Na wspólnych podglądach
odstęp między panelami jest skrócony. Drugi korzysta z natywnych okien i izolowanego modelu.
Testy nie włączają nadajnika. Do sprawdzenia na stanowisku pozostają zachowanie konkretnej gry,
Alt+Tab i zmiany DPI na monitorach, praca z rzeczywistym enkoderem i Stream Deck, RX2,
pokrycie pasma, ponowne połączenie z radiem/SDR oraz płynność przy obciążeniu GPU.

## Pliki i punkty integracji

Nowe pliki:

- [EncoderOsdService.Gaming.cs](../Services/EncoderOsdService.Gaming.cs) — wybór prezentacji, migracja stanu, terminy i współdzielone źródła RF/audio.
- [GamingFullscreen.cs](../Services/GamingFullscreen.cs) — wykrywanie pełnego ekranu Windows.
- [GamingHud.cs](../Views/GamingHud.cs) — dwa okna, układ, animacje, regiony, interakcje i synchronizacja widoków.
- [GamingArt.cs](../Views/GamingArt.cs) — geometria, paleta, mierniki i wartości DSP.
- [GamingPinPad.cs](../Views/GamingPinPad.cs) — klawiatura ekranowa i opcjonalna edycja znaku po kliknięciu pola.
- [GamingOsdChecks.cs](../Tests/ConnectionTimeoutChecks/GamingOsdChecks.cs) — scenariusze natywne, symulacja i zrzuty.
- [Gaming-OSD.pl.md](./Gaming-OSD.pl.md) — niniejsza instrukcja.

Zmodyfikowane pliki:

- [EncoderOsdService.cs](../Services/EncoderOsdService.cs) — trasowanie zdarzeń enkodera, skrótów, widoczności, TX, alertów, audio i wodospadów.
- [EncoderTuningSettingsStore.cs](../Services/EncoderTuningSettingsStore.cs), [MainViewModel.cs](../ViewModels/MainViewModel.cs),
  [LanguageService.cs](../Services/LanguageService.cs), [OsdSettingsView.axaml](../Views/OsdSettingsView.axaml) — ustawienie, zapis,
  tłumaczenia, sygnał żądania ANT TUNE, udostępnienie zakresu WIDTH i czasu override.
- [EncoderOsdWindow.axaml.cs](../Views/EncoderOsdWindow.axaml.cs) — udostępnienie istniejącego formatera modulacji.
- [PinFrequencyOsdWindow.axaml.cs](../Views/PinFrequencyOsdWindow.axaml.cs) — przenoszenie wpisanego znaku przy zmianie trybu.
- [HamBandPanoramaWindow.cs](../Views/HamBandPanoramaWindow.cs), [SpectrumControl.cs](../Views/SpectrumControl.cs) — opcjonalny zakres,
  styl i prezentacja podpowiedzi dla współdzielonych kontrolek; ustawienia domyślne pozostają klasyczne.
- [Program.cs](../Tests/ConnectionTimeoutChecks/Program.cs) — punkty uruchomienia testów oraz scenariusz przełączania w trakcie akwizycji.
