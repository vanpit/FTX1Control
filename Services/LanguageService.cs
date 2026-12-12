using Avalonia;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security;

namespace FTX1Control.Services;

public static class LanguageService
{
    private static readonly string PreferencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "language.txt");

    private static readonly (string Key, string Polish, string English)[] UiStrings =
    {
        ("WindowTitle", "FTX-1 | Sterowanie CAT", "FTX-1 | CAT Control"),
        ("HeaderTitle", "Panel sterowania", "Control panel"),
        ("AlwaysOnTop", "Zawsze na wierzchu", "Always on top"),
        ("CloseAfterPowerOff", "Zamknij po wyłączeniu FTX-1", "Close after powering off FTX-1"),
        ("LocalApiSettings", "Lokalne API WebSocket", "Local WebSocket API"),
        ("EnableLocalApi", "Włącz serwer lokalnego API", "Enable local API server"),
        ("LocalApiPort", "Port nasłuchiwania", "Listening port"),
        ("SaveLocalApiSettings", "Zapisz ustawienia API", "Save API settings"),
        ("LocalApiStatus", "Status serwera", "Server status"),
        ("LocalApiClients", "Połączeni klienci", "Connected clients"),
        ("LocalApiAddress", "Adres WebSocket", "WebSocket address"),
        ("PowerOffRadio", "Wyłącz FTX-1", "Power off FTX-1"),
        ("HfPowerWarningLimit", "Limit ostrzegawczy mocy KF (DATA-U)", "HF power warning limit (DATA-U)"),
        ("HfPowerOverLimit", "PONAD LIMIT", "OVER LIMIT"),
        ("SwrAlarmSettings", "Alarmy", "Alarms"),
        ("SwrAlarmTimeout", "Czas podtrzymania alarmu (sekundy, 5–30)", "Alarm hold time (seconds, 5–30)"),
        ("CallsignDisplaySettings", "Wyświetlacz znaku i częstotliwości", "Callsign and frequency display"),
        ("DisableCallsignDisplay", "Wyłącz port wyświetlacza", "Disable display port"),
        ("ExternalSpectrumEnabled", "Wyświetlaj widmo audio na LCD", "Show audio spectrum on LCD"),
        ("HdmiBottomPanel", "Dolny panel HDMI", "HDMI bottom panel"),
        ("HdmiBottomPanelMode", "Tryb wyświetlania", "Display mode"),
        ("HdmiModeAudioSpectrum", "Widmo audio z filtrami", "Audio spectrum with filters"),
        ("HdmiModeSdrWaterfall", "Wodospad SDR", "SDR waterfall"),
        ("HdmiWaterfallWidth", "Szerokość wodospadu RF", "RF waterfall width"),
        ("HdmiWaterfallFullRange", "Pełny zakres SDR", "Full SDR range"),
        ("HdmiWaterfallRate", "Częstotliwość aktualizacji wodospadu (linie/s)", "Waterfall update rate (lines/s)"),
        ("EncoderTuningSettings", "Precyzja strojenia enkoderem", "Encoder tuning precision"),
        ("EncoderResolutionDivider", "Dzielnik enkodera (1–1000)", "Encoder divider (1–1000)"),
        ("TuningEncoderDivider", "Dzielnik strojenia enkodera (1–1000)", "Tuning encoder divider (1–1000)"),
        ("EncoderAutoCenter", "Centrowanie enkodera po bezczynności", "Center encoder after inactivity"),
        ("EncoderIdleTimeout", "Czas bezczynności (ms)", "Idle time (ms)"),
        ("DisableEncoderTuningForDataU", "Wyłącz zmianę częstotliwości enkoderem dla DATA-U", "Disable encoder frequency changes for DATA-U"),
        ("EncoderOsdEnabled", "Pokazuj OSD enkodera", "Show encoder OSD"),
        ("TuningSpectrumEnabled", "Pokazuj widmo zawsze podczas zmiany częstotliwości", "Always show spectrum when frequency changes"),
        ("SpectrumGain", "Wzmocnienie widma", "Spectrum gain"),
        ("ManualSpectrumGain", "Wzmocnienie ręczne (0–30 dB)", "Manual gain (0–30 dB)"),
        ("AutoSpectrumMaxGain", "Maksymalne wzmocnienie Auto (0–30 dB)", "Auto maximum gain (0–30 dB)"),
        ("RestoreDefault", "Domyślne", "Default"),
        ("TuningAudioInputDevice", "Urządzenie wejściowe audio", "Audio input device"),
        ("TuningOsdDuration", "Czas wyświetlania ramki strojenia (1–60 s)", "Tuning frame display time (1–60 s)"),
        ("TransmitOsdSection", "Nadawanie", "Transmit"),
        ("TransmitOsdEnabled", "Wyświetlaj ramkę OSD podczas nadawania", "Show OSD frame during transmission"),
        ("TransmitOsdPostTx", "Czas wyświetlania po zakończeniu nadawania (0–5000 ms)", "Display time after transmission ends (0–5000 ms)"),
        ("TransmitPeakHold", "Czas podtrzymania szczytowej mocy (0–5000 ms)", "Transmit peak hold time (0–5000 ms)"),
        ("TransmitTimerEnabled", "Wyświetlaj licznik czasu nadawania", "Show transmit time counter"),
        ("TransmitHiSwrBorderEnabled", "Sygnalizuj programowy alarm SWR czerwonym obramowaniem", "Show software SWR alarm with a red border"),
        ("RfWaterfallSettings", "Wodospad RF", "RF waterfall"),
        ("SsbDetectionEnabled", "Wykrywanie transmisji SSB", "Detect SSB transmissions"),
        ("SsbAdjacentEmissionSection", "Detekcja przylegających emisji (eksperymentalna)", "Adjacent emission detection (experimental)"),
        ("SsbAdjacentEmissionDetectionEnabled", "Włącz kontekstową detekcję przylegających emisji", "Enable contextual adjacent emission detection"),
        ("SsbExperimentalSensitivitySection", "Eksperymentalna czułość detekcji", "Experimental detection sensitivity"),
        ("SsbExperimentalSensitivityEnabled", "Włącz eksperymentalną regulację czułości", "Enable experimental sensitivity tuning"),
        ("SsbTemporalSection", "Eksperymentalna analiza czasowo-częstotliwościowa", "Experimental time-frequency analysis"),
        ("SsbTemporalMode", "Tryb analizy czasowej", "Temporal analysis mode"),
        ("SsbTemporalDisabled", "Wyłączona", "Disabled"),
        ("SsbTemporalDiagnosticsOnly", "Tylko diagnostyka", "Diagnostics only"),
        ("SsbTemporalAdditionalDetections", "Diagnostyka i dodatkowe detekcje", "Diagnostics and additional detections"),
        ("SsbTemporalHistory", "Długość historii (s)", "History length (s)"),
        ("SsbTemporalWindow", "Długość podokna (ms)", "Window length (ms)"),
        ("SsbTemporalOverlap", "Nakładanie podokien (%)", "Window overlap (%)"),
        ("SsbTemporalSampleRate", "Częstotliwość próbkowania historii (Hz)", "History sampling rate (Hz)"),
        ("SsbTemporalAggregation", "Agregacja widma podokna", "Subwindow spectrum aggregation"),
        ("SsbTemporalResolution", "Rozdzielczość widma analizy czasowej", "Temporal spectrum resolution"),
        ("SsbTemporalResolutionNative", "Natywna rozdzielczość FFT", "Native FFT resolution"),
        ("SsbTemporalFrequencyTolerance", "Tolerancja grupowania częstotliwości (Hz)", "Frequency grouping tolerance (Hz)"),
        ("SsbTemporalConfirmations", "Minimalna liczba niezależnych potwierdzeń", "Minimum independent confirmations"),
        ("SsbTemporalConfidence", "Minimalna pewność czasowa", "Minimum temporal confidence"),
        ("SsbTemporalHint", "Wymagane są rzeczywiste próbki; nakładające się okna nie są liczone jako niezależne. Pewność jest oceną heurystyczną, nie prawdopodobieństwem.", "Uses only received samples; overlapping windows do not count as independent evidence. Confidence is a heuristic score, not a probability."),
        ("SsbTemporalRestoreDefaults", "Przywróć domyślne wartości analizy czasowej", "Restore temporal analysis defaults"),
        ("SsbLevelExponent", "Wykładnik oceny poziomu sygnału", "Signal level score exponent"),
        ("SsbLevelExponentHint", "Wartość 1,00 zachowuje dotychczasową ocenę. Niższa wartość ogranicza wpływ słabego poziomu na MatchScore; nie zmienia pozostałych składników ani OnsetScore.", "1.00 preserves the existing score. Lower values reduce the impact of weak signal level on MatchScore; other components and OnsetScore are unchanged."),
        ("SsbMinimumMatchScore", "Minimalny próg dopasowania", "Minimum match threshold"),
        ("SsbMinimumMatchScoreHint", "Poniżej 0,18 próg maleje liniowo od 0,18 przy czułości 40 do ustawionej wartości przy 100. Próg kontekstowy zmienia się o tę samą różnicę względem wartości bazowej 0,22. Niskie progi mogą zwiększyć liczbę fałszywych detekcji.", "Below 0.18 the threshold decreases linearly from 0.18 at sensitivity 40 to the configured value at 100. The contextual threshold changes by the same amount from its 0.22 baseline. Low thresholds may increase false detections."),
        ("SsbEffectiveMatchScoreThreshold", "Aktualny efektywny próg MatchScore", "Current effective MatchScore threshold"),
        ("SsbBasicEffectiveMatchScoreThreshold", "Kandydat podstawowy", "Basic candidate"),
        ("SsbContextualEffectiveMatchScoreThreshold", "Kandydat kontekstowy", "Contextual candidate"),
        ("SsbExperimentalSensitivityRestoreDefaults", "Przywróć domyślne wartości czułości eksperymentalnej", "Restore experimental sensitivity defaults"),
        ("SsbSensitivityDiagnosticCurves", "Składowe funkcji oceny", "Score components"),
        ("SsbDetectionSensitivity", "Czułość detekcji SSB", "SSB detection sensitivity"),
        ("SsbDetectionSensitivityHint", "Większa czułość łagodzi progi krawędzi, SNR, asymetrii, przecieku i dopasowania; nie zmienia wzmocnienia odbiornika.", "Higher sensitivity relaxes edge, SNR, asymmetry, leakage and match thresholds; it does not change receiver gain."),
        ("SsbAggregation", "Agregacja widma w czasie", "Spectrum time aggregation"),
        ("SsbMedian", "Mediana", "Median"),
        ("SsbMeanPower", "Średnia mocy liniowej", "Mean linear power"),
        ("SsbHistorySeconds", "Historia widma (s)", "Spectrum history (s)"),
        ("SsbHoldSeconds", "Podtrzymanie detekcji (s)", "Detection hold (s)"),
        ("SsbDiagnosticsEnabled", "Wykres diagnostyczny SSB", "SSB diagnostic graph"),
        ("SsbEdgeAlgorithmHint", "Wykrywa krawędź pasma i ocenia kształt widma; zmiany klasyfikacji obowiązują przy następnej analizie.", "Detects a band edge and evaluates spectral shape; classification changes apply on the next analysis."),
        ("SsbNominalMinimumWidth", "Minimalna szerokość nominalna (Hz)", "Minimum nominal bandwidth (Hz)"),
        ("SsbNominalMinimumWidthHint", "Dolna granica zakresu szerokości pasma testowanego przy każdej krawędzi.", "Lower bound of the bandwidth range tested for each edge."),
        ("SsbNominalMaximumWidth", "Maksymalna szerokość nominalna (Hz)", "Maximum nominal bandwidth (Hz)"),
        ("SsbNominalMaximumWidthHint", "Górna granica zakresu; słabszy przeciek poza pasmem nie musi poszerzać głównego obszaru.", "Upper bound; weaker leakage outside the passband need not expand the main region."),
        ("SsbSmoothingWidth", "Wygładzanie widma (Hz)", "Spectrum smoothing (Hz)"),
        ("SsbSmoothingWidthHint", "Większa wartość tłumi wąskie piki, ale może rozmyć blisko położone krawędzie.", "Higher values suppress narrow peaks but can blur nearby edges."),
        ("SsbEdgeProminence", "Minimalna wyrazistość krawędzi (dB)", "Minimum edge prominence (dB)"),
        ("SsbEdgeProminenceHint", "Minimalny wzrost energii przy początku pasma; rzeczywisty próg zależy także od czułości.", "Minimum energy rise at the band start; the effective threshold also depends on sensitivity."),
        ("SsbRequiredAsymmetry", "Wymagana asymetria (dB)", "Required asymmetry (dB)"),
        ("SsbRequiredAsymmetryHint", "Wymagana przewaga kontrastu krawędzi nad lustrzanym kontrastem; rzeczywisty próg zależy od czułości. Zero wyłącza kryterium asymetrii i jego wpływ na dopasowanie.", "Required edge-contrast advantage over the mirrored contrast; the effective threshold depends on sensitivity. Zero disables asymmetry checks and their contribution to the match score."),
        ("SsbLeakageTolerance", "Tolerancja przecieku (%)", "Leakage tolerance (%)"),
        ("SsbLeakageToleranceHint", "Większa tolerancja łagodzi karę za przeciek względem pasma głównego: 0% jest najbardziej restrykcyjne, 100% nie karze ilorazu do 1. Przeciek większy od pasma głównego nadal może być karany; próg zależy od czułości, a energia przed krawędzią jest oceniana osobno.", "Higher tolerance reduces the leakage penalty relative to the main band: 0% is most restrictive, 100% does not penalize ratios up to 1. Greater leakage can still be penalized; the threshold depends on sensitivity, and pre-edge energy is assessed separately."),
        ("SsbCarrierOffset", "Offset krawędź–nośna (Hz)", "Edge-to-carrier offset (Hz)"),
        ("SsbCarrierOffsetHint", "Odstęp krawędzi pasma od hipotetycznej wytłumionej nośnej; zmieniaj zgodnie z filtrem audio nadajnika.", "Offset from band edge to the hypothetical suppressed carrier; tune to the transmitter audio filter."),
        ("SsbFrequencyRaster", "Raster częstotliwości SSB", "SSB Frequency Grid"),
        ("SsbFrequencyRasterHint", "Zaokrągla wyświetlaną i strojoną częstotliwość nośnej; nie zmienia kroku wyszukiwania DSP 100 Hz.", "Rounds the displayed and tuning carrier frequency; it does not change the 100 Hz DSP search step."),
        ("SsbSuppressionEnabled", "Eliminacja blisko położonych detekcji", "Suppress nearby detections"),
        ("SsbDirectionalTrackingEnabled", "Kierunkowa stabilizacja nośnej SSB", "Directional SSB carrier stabilization"),
        ("SsbDirectionalTrackingStrength", "Siła stabilizacji kierunkowej", "Directional Tracking Strength"),
        ("SsbMinimumSeparation", "Minimalna separacja detekcji SSB (Hz)", "Minimum SSB detection separation (Hz)"),
        ("SsbMinimumSeparationAuto", "Automatycznie", "Auto"),
        ("SsbMinimumSeparationHint", "Automatycznie używa minimalnej szerokości nominalnej. Większy odstęp może ukryć sąsiednie stacje; mniejszy może pozostawić duplikaty. Odstęp ma znaczenie tylko przy włączonym tłumieniu.", "Auto uses the minimum nominal bandwidth. A larger separation can hide neighboring stations; a smaller one can leave duplicates. Separation applies only when suppression is enabled."),
        ("SsbDiagnosticView", "Wielkość na wykresie", "Diagnostic plot"),
        ("SsbDiagnosticSpectrum", "Widmo wygładzone", "Smoothed spectrum"),
        ("SsbDiagnosticGradient", "Gradient energii", "Energy gradient"),
        ("SsbDiagnosticMatch", "Współczynnik dopasowania", "Match score"),
        ("SsbRestoreDefaults", "Przywróć domyślne parametry detektora", "Restore detector defaults"),
        ("SsbRecord", "Zapisz 15 sekund widma RF", "Record 15 seconds of RF spectrum"),
        ("SsbDiagnosticsTitle", "Diagnostyka detektora SSB", "SSB detector diagnostics"),
        ("SsbDiagnosticCurves", "Krzywe", "Curves"),
        ("SsbDiagnosticCandidates", "Kandydaci i ślady", "Candidates and tracks"),
        ("SsbDiagnosticExtras", "Dodatkowe informacje", "Additional information"),
        ("SsbLayerLiveFft", "Bieżące widmo FFT", "Live FFT spectrum"),
        ("SsbLayerAggregated", "Widmo zagregowane", "Aggregated spectrum"),
        ("SsbLayerSmoothed", "Widmo wygładzone", "Smoothed spectrum"),
        ("SsbLayerMatchScore", "Funkcja oceny dopasowania", "Match score"),
        ("SsbLayerLeakage", "Kara za energię poza pasmem", "Out-of-band energy penalty"),
        ("SsbLayerEdgeScore", "Ocena krawędzi emisji", "Emission edge score"),
        ("SsbLayerAccepted", "Zaakceptowane detekcje", "Accepted detections"),
        ("SsbLayerBeforeSelection", "Kandydaci przed selekcją", "Candidates before selection"),
        ("SsbLayerClassificationRejected", "Odrzuceni przez klasyfikację", "Classification rejected"),
        ("SsbLayerNmsRejected", "Odrzuceni przez NMS", "NMS rejected"),
        ("SsbLayerStabilizationBlocked", "Zablokowani przez stabilizację", "Stabilization blocked"),
        ("SsbLayerTracks", "Aktualne pozycje śladów", "Current track positions"),
        ("SsbLayerRegions", "Obszary analizy emisji", "Emission analysis regions"),
        ("SsbLayerTooltip", "Tooltip diagnostyczny", "Diagnostic tooltip"),
        ("SsbLayerLegend", "Legenda wykresu", "Plot legend"),
        ("SsbLayerNoiseFloor", "Lokalny poziom tła szumowego", "Local noise floor"),
        ("SsbLayerEnergyRegions", "Obszary podwyższonej energii", "Elevated energy regions"),
        ("SsbLayerNoiseRelativeEdgeContrast", "Kontrast początku względem tła", "Noise-relative edge contrast"),
        ("SsbLayerContextualMatchScore", "Kontekstowa funkcja oceny dopasowania", "Contextual match score"),
        ("SsbLayerContextualCandidates", "Kandydaci kontekstowego przebiegu", "Contextual pass candidates"),
        ("SsbLayerContextualAccepted", "Zaakceptowane detekcje kontekstowe", "Accepted contextual detections"),
        ("SsbLayerLevelScore", "LevelScore", "LevelScore"),
        ("SsbLayerEffectiveLevelScore", "EffectiveLevelScore", "EffectiveLevelScore"),
        ("SsbLayerShapeConfidence", "Shape Confidence", "Shape Confidence"),
        ("SsbLayerOnsetScore", "OnsetScore", "OnsetScore"),
        ("SsbLayerOccupiedScore", "OccupiedScore", "OccupiedScore"),
        ("SsbLayerAsymmetryScore", "AsymmetryScore", "AsymmetryScore"),
        ("SsbLayerTrendScore", "TrendScore", "TrendScore"),
        ("SsbLayerReturnScore", "ReturnScore", "ReturnScore"),
        ("SsbLayerBaselineMatchScore", "Bazowy MatchScore", "Baseline MatchScore"),
        ("SsbLayerTemporalScore", "Temporal Score", "Temporal Score"),
        ("SsbLayerTemporalPeakScore", "Temporal Peak Score", "Temporal Peak Score"),
        ("SsbLayerTemporalConfidence", "Temporal Confidence", "Temporal Confidence"),
        ("SsbLayerTemporalFrequencyStability", "Stabilność częstotliwości", "Temporal frequency stability"),
        ("SsbLayerTemporalMatchScore", "Temporal MatchScore", "Temporal MatchScore"),
        ("SsbLayerTemporalConfirmations", "Niezależne potwierdzenia", "Independent confirmations"),
        ("SsbLayerTemporalCandidates", "Potencjalni kandydaci czasowi", "Potential temporal candidates"),
        ("SsbLayerTemporalRejected", "Odrzuceni kandydaci czasowi", "Rejected temporal candidates"),
        ("SsbLayerTemporalAccepted", "Zaakceptowani kandydaci czasowi", "Accepted temporal candidates"),
        ("SsbLayerTemporalDetections", "Detekcje wyłącznie czasowe", "Temporal-only detections"),
        ("SsbFreeze", "Zamroź diagnostykę", "Freeze diagnostics"),
        ("SsbResume", "Wznów diagnostykę", "Resume diagnostics"),
        ("SsbExport", "Eksportuj migawkę", "Export snapshot"),
        ("RfPassbandHighlightIntensity", "Intensywność wyróżnienia pasma demodulacji", "Demodulation passband highlight intensity"),
        ("RfPassbandBoundaryLines", "Pokazuj linie graniczne pasma demodulacji", "Show demodulation passband boundary lines"),
        ("RfPassbandColorScheme", "Schemat kolorystyczny pola demodulowanego", "Demodulation passband color scheme"),
        ("EncoderOverrideTimeoutTitle", "Czas tymczasowego przypisania enkodera", "Encoder temporary assignment timeout"),
        ("EncoderOverrideTimeoutLabel", "Czas (sekundy)", "Time (seconds)"),
        ("EncoderOverrideTimeoutHint", "Liczone od aktywacji funkcji lub ostatniego obrotu enkodera obsłużonego przez tymczasowe przypisanie.", "Counted from activation or the last encoder turn handled by the temporary assignment."),
        ("EncoderShiftStep", "Szybkie (Hz)", "Fast (Hz)"),
        ("EncoderNormalStep", "Normalne (Hz)", "Normal (Hz)"),
        ("EncoderAltStep", "Precyzyjne (Hz)", "Fine (Hz)"),
        ("EncoderControlStep", "Wolne (Hz)", "Slow (Hz)"),
        ("EncoderModifiersTitle", "Modyfikatory enkodera", "Encoder modifiers"),
        ("EncoderModifiersHint", "Kliknij pole, przytrzymaj modyfikatory i kliknij Przypisz.", "Click a field, hold the modifiers and click Assign."),
        ("AssignEncoderModifier", "Przypisz", "Assign"),
        ("ClearEncoderModifier", "Wyczyść", "Clear"),
        ("SaveEncoderTuningSettings", "Zapisz precyzję", "Save precision"),
        ("CallsignColors", "Kolory wyświetlacza LCD", "LCD display colors"),
        ("CallsignPrefixColor", "Prefix", "Prefix"),
        ("CallsignDigitsColor", "Okręg", "District"),
        ("CallsignSuffixColor", "Sufiks", "Suffix"),
        ("FrequencyColor", "Kolor częstotliwości", "Frequency color"),
        ("TuneColor", "Pasmo", "Band"),
        ("TuneFrequencyColor", "Częstotliwość pasma", "Band frequency"),
        ("Log4OmSettings", "Integracja Log4OM 2", "Log4OM 2 integration"),
        ("Log4OmSending", "Wysyłanie", "Sending"),
        ("Log4OmReceiving", "Odbieranie", "Receiving"),
        ("Log4OmReceiveEnabled", "Włącz odbieranie ADIF", "Enable ADIF receiving"),
        ("Log4OmReceivePort", "Port UDP (localhost)", "UDP port (localhost)"),
        ("Log4OmDisplayTimeout", "Czas wyświetlania (sekundy, 1–86400)", "Display timeout (seconds, 1–86400)"),
        ("Log4OmHost", "Host", "Host"),
        ("Log4OmPort", "Port", "Port"),
        ("SaveLog4OmSettings", "Zapisz", "Save"),
        ("CatLogFolder", "Folder logów CAT", "CAT log folder"),
        ("CatLogFolderUnset", "Brak folderu — zapis wyłączony", "No folder — file logging disabled"),
        ("ChooseCatLogFolder", "Wybierz folder", "Choose folder"),
        ("DisableCatLogFile", "Wyłącz zapis", "Disable file logging"),
        ("SettingsButton", "Ustawienia", "Settings"),
        ("SettingsWindowTitle", "FTX1Control – Ustawienia", "FTX1Control – Settings"),
        ("CloseSettingsWindow", "Zamknij", "Close"),
        ("SettingsSectionGeneral", "Preferencje aplikacji", "Application preferences"),
        ("SettingsCategoryGeneral", "Ogólne", "General"),
        ("SettingsCategoryGeneralDescription", "Preferencje działania i zachowania aplikacji.", "Application behavior and general preferences."),
        ("SettingsCategoryRadio", "Radio i CAT", "Radio and CAT"),
        ("SettingsCategoryRadioDescription", "Alarmy, limity ostrzegawcze i ustawienia obsługi radia.", "Alarms, warning limits and radio operation settings."),
        ("SettingsCategoryAlerts", "Alerty", "Alerts"),
        ("SettingsCategoryAlertsDescription", "Miejsca prezentacji i priorytety alertów operatorskich.", "Operator alert destinations and priorities."),
        ("AlertLcd", "LCD", "LCD"),
        ("AlertTrx", "Strona TRX", "TRX page"),
        ("AlertOsd", "OSD TX", "TX OSD"),
        ("AlertPriority", "Priorytet LCD", "LCD priority"),
        ("AlertNormal", "Normalny", "Normal"),
        ("AlertHigh", "Wysoki", "High"),
        ("AlertDynamic", "Dynamiczny", "Dynamic"),
        ("AlertRestoreDefaults", "Przywróć ustawienia domyślne", "Restore defaults"),
        ("AlertSettingsError", "Błąd ustawień alertów:", "Alert settings error:"),
        ("AcknowledgeSubLcdWarning", "Potwierdź TRX ON SUB", "Acknowledge TRX ON SUB"),
        ("SettingsCategoryEncoder", "Enkoder", "Encoder"),
        ("SettingsCategoryEncoderDescription", "Dzielniki, kroki strojenia i precyzja obsługi enkodera.", "Dividers, tuning steps and encoder precision."),
        ("SettingsCategoryKeyboard", "Skróty klawiszowe", "Keyboard shortcuts"),
        ("SettingsCategoryKeyboardDescription", "Przypisania modyfikatorów i skrótów sterujących.", "Modifier and control shortcut assignments."),
        ("SettingsCategoryOsd", "OSD", "OSD"),
        ("SettingsCategoryOsdDescription", "Ramki i informacje wyświetlane na pulpicie.", "On-screen frames and information."),
        ("SettingsCategorySdr", "Integracja z SDR", "SDR integration"),
        ("SettingsCategorySdrDescription", "Konfiguracja mostka SDR i diagnostyka wodospadu RF.", "SDR bridge configuration and RF waterfall diagnostics."),
        ("SettingsCategoryAudio", "Widmo audio", "Audio spectrum"),
        ("SettingsCategoryAudioDescription", "Urządzenie wejściowe, kanał i skalowanie widma FFT.", "Input device, channel and FFT spectrum scaling."),
        ("SettingsCategoryFpga", "Wyświetlacz FPGA", "FPGA display"),
        ("SettingsCategoryFpgaDescription", "Port, komunikacja i kolory zewnętrznego wyświetlacza.", "Port, communication and external display colors."),
        ("SettingsCategoryApi", "Stream Deck i API", "Stream Deck and API"),
        ("SettingsCategoryApiDescription", "Lokalne API WebSocket i status połączeń.", "Local WebSocket API and connection status."),
        ("SettingsCategoryLog4Om", "Log4OM 2", "Log4OM 2"),
        ("SettingsCategoryLog4OmDescription", "Wysyłanie danych oraz odbieranie ADIF przez UDP.", "Data sending and ADIF reception over UDP."),
        ("SettingsCategoryDiagnostics", "Diagnostyka", "Diagnostics"),
        ("SettingsCategoryDiagnosticsDescription", "Folder i stan zapisów diagnostycznych CAT.", "CAT diagnostic log folder and status."),
        ("AudioChannelLeft", "Lewy (L)", "Left (L)"),
        ("AudioChannelRight", "Prawy (R)", "Right (R)"),
        ("ConnectionTitle", "POŁĄCZENIE", "CONNECTION"),
        ("SerialPortLabel", "PORT SZEREGOWY", "SERIAL PORT"),
        ("BaudRateLabel", "PRĘDKOŚĆ ŁĄCZA", "BAUD RATE"),
        ("SMeterTitle", "S-METR", "S-METER"),
        ("IncreaseDLevelTip", "Zwiększ D-LEVEL o 0,5 dB", "Increase D-LEVEL by 0.5 dB"),
        ("DecreaseDLevelTip", "Zmniejsz D-LEVEL o 0,5 dB", "Decrease D-LEVEL by 0.5 dB"),
        ("IncreaseNbTip", "Zwiększ poziom NB", "Increase NB level"),
        ("DecreaseNbTip", "Zmniejsz poziom NB", "Decrease NB level"),
        ("IncreaseDnrTip", "Zwiększ poziom DNR", "Increase DNR level"),
        ("DecreaseDnrTip", "Zmniejsz poziom DNR", "Decrease DNR level"),
        ("NoiseWarningLabel", "DIGIMODE z NB / DNR", "DIGIMODE with NB / DNR"),
        ("HfPowerWarningLabel", "LIMIT MOCY KF", "HF POWER LIMIT"),
        ("CloseNoiseWarning", "Zamknij", "Close"),
        ("TransmitPowerTitle", "MOC NADAWANIA", "TRANSMIT POWER"),
        ("AmateurBand", "PASMO", "BAND"),
        ("SettingsTitle", "USTAWIENIA", "SETTINGS"),
        ("TuningSpeedLabel", "STROJENIE", "DIAL SPEED"),
        ("TuningSpeedTip", "FN: Normalne 0, Wolne 1, Szybkie 2", "FN: Normal 0, Slow 1, Fast 2"),
        ("FuncKnobUnknown", "Nieznana", "Unknown"),
        ("FuncKnobTip", "Gdy funkcja jest nieznana, radio nie podało jej kodu. Wybierz funkcję, aby ją ustawić.", "When the function is unknown, the radio did not provide its code. Select a function to set it."),
        ("TransmitMetersTitle", "MIERNIKI NADAWANIA", "TRANSMIT METERS"),
        ("ActiveDuringTx", "Aktywne podczas TX", "Active during TX"),
        ("PowerOutputEstimate", "PO - MOC WYJŚCIOWA (SZAC.)", "PO - OUTPUT POWER (EST.)"),
        ("SwrEstimate", "SWR (SZAC.)", "SWR (EST.)"),
        ("MeterSelection", "WYBÓR MIERNIKA", "METER SELECTION"),
        ("PinnedFrequencies", "PRZYPIĘTE CZĘSTOTLIWOŚCI", "PINNED FREQUENCIES"),
        ("EnterFrequency", "WPISZ CZĘSTOTLIWOŚĆ", "ENTER FREQUENCY"),
        ("CloseFrequencyEditor", "Anuluj zmianę częstotliwości", "Cancel frequency change"),
        ("PinFrequency", "Przypnij\nczęst.", "Pin\nfreq."),
        ("CallSignPlaceholder", "Znak", "Callsign"),
        ("PinFrequencyTip", "Przypnij bieżącą częstotliwość", "Pin the current frequency"),
        ("AddCallSign", "+ Znak", "+ Callsign"),
        ("PinnedCallSignRules", "Znak: maksymalnie 16 znaków A–Z, 0–9 lub /.", "Callsign: up to 16 characters, A–Z, 0–9 or /."),
        ("MuteMainVolumeTip", "Wycisz lub przywróć głośność MAIN VFO", "Mute or restore MAIN VFO volume"),
        ("MuteSubVolumeTip", "Wycisz lub przywróć głośność SUB VFO", "Mute or restore SUB VFO volume"),
        ("CatStatus", "STATUS CAT", "CAT STATUS")
    };

    private static readonly (string Polish, string English)[] StatusTranslations =
    {
        ("Trwa 15-sekundowy zapis widma.", "Recording spectrum for 15 seconds."),
        ("Nie można zapisać widma: integracja SDR jest wyłączona.", "Unable to record spectrum: SDR integration is disabled."),
        ("Nie można zapisać widma: zapis jest już aktywny.", "Unable to record spectrum: a recording is already active."),
        ("Nie można zapisać widma: odbiornik SDR jest niedostępny.", "Unable to record spectrum: the SDR receiver is unavailable."),
        ("Nie można zapisać widma: ", "Unable to record spectrum: "),
        ("Brak okna ustawień.", "The settings window is unavailable."),
        ("Zapis pliku nie jest obsługiwany.", "Saving files is not supported."),
        ("Wybrany plik nie ma lokalnej ścieżki.", "The selected file has no local path."),
        ("Nie zapisano widma: brak ramek SDR.", "Spectrum not recorded: no SDR frames."),
        ("Przekroczono limit pamięci zapisu widma.", "Spectrum recording memory limit exceeded."),
        ("Zapisano ramki widma: ", "Spectrum frames saved: "),
        ("NIEPOŁĄCZONY", "NOT CONNECTED"),
        ("ŁĄCZENIE", "CONNECTING"),
        ("POŁĄCZONY", "CONNECTED"),
        ("BŁĄD POŁĄCZENIA", "CONNECTION ERROR"),
        ("Łączenie...", "Connecting..."),
        ("Rozłączanie...", "Disconnecting..."),
        ("Rozłącz", "Disconnect"),
        ("Połącz", "Connect"),
        ("Serwer wyłączony", "Server disabled"),
        ("Uruchamianie serwera", "Starting server"),
        ("Serwer uruchomiony", "Server running"),
        ("Błąd serwera", "Server error"),
        ("Nie można odczytać ustawień lokalnego API: ", "Unable to read local API settings: "),
        ("Nie można zapisać ustawień lokalnego API: ", "Unable to save local API settings: "),
        ("Podaj poprawny port lokalnego API od 1 do 65535.", "Enter a valid local API port from 1 to 65535."),
        ("Nie można uruchomić lokalnego API: ", "Unable to start local API: "),
        ("AUTO-PRZEWIJANIE: WŁ.", "AUTO-SCROLL: ON"),
        ("AUTO-PRZEWIJANIE: WYŁ.", "AUTO-SCROLL: OFF"),
        ("TX - NADAWANIE", "TX - TRANSMITTING"),
        ("RX - ODBIÓR", "RX - RECEIVING"),
        ("Wybierz port COM i połącz się z radiem FTX-1.", "Select a COM port and connect to the FTX-1 radio."),
        ("Połączenie z portem szeregowym zostało zamknięte.", "The serial port connection has been closed."),
        ("Skanowanie portów CAT jest dostępne tylko w systemie Windows.", "CAT port scanning is only available on Windows."),
        ("Nie wykryto portu CAT Silicon Labs typu Enhanced ani Standard.", "No Silicon Labs Enhanced or Standard CAT port was detected."),
        ("Wybierz wykryty port COM Silicon Labs.", "Select a detected Silicon Labs COM port."),
        ("Nie udało się zeskanować portów COM: ", "Failed to scan COM ports: "),
        ("Nie udało się zapisać ustawień połączenia: ", "Failed to save connection settings: "),
        ("Nie można utworzyć pliku logu CAT: ", "Unable to create the CAT log file: "),
        ("Nie można odczytać ustawienia folderu logów CAT: ", "Unable to read the CAT log folder setting: "),
        ("Nie można zapisać ustawienia folderu logów CAT: ", "Unable to save the CAT log folder setting: "),
        ("Nie można odczytać limitu ostrzegawczego mocy KF: ", "Unable to read the HF power warning limit: "),
        ("Nie można zapisać limitu ostrzegawczego mocy KF: ", "Unable to save the HF power warning limit: "),
        ("Nie można odczytać ustawień alarmu SWR: ", "Unable to read SWR alarm settings: "),
        ("Nie można zapisać ustawień alarmu SWR: ", "Unable to save SWR alarm settings: "),
        ("Nie można odczytać ustawień strojenia enkodera: ", "Unable to read encoder tuning settings: "),
        ("Nie można zapisać ustawień strojenia enkodera: ", "Unable to save encoder tuning settings: "),
        ("Nie można zapisać ustawienia OSD enkodera: ", "Unable to save the encoder OSD setting: "),
        ("Podaj kroki strojenia od 1 do 100000 Hz.", "Enter tuning steps from 1 to 100000 Hz."),
        ("Wybierz co najmniej jeden modyfikator.", "Select at least one modifier."),
        ("Ta kombinacja jest już przypisana do innej funkcji.", "This combination is already assigned to another function."),
        ("Ta kombinacja jest używana przez skrót wyświetlania OSD.", "This combination is used by the OSD display shortcut."),
        ("Ta kombinacja jest już przypisana do funkcji enkodera.", "This combination is already assigned to an encoder function."),
        ("Skrót OSD kolidował z przypisaniem enkodera i został wyłączony.", "The OSD shortcut conflicted with an encoder assignment and was disabled."),
        ("Skrót przypinania kolidował z przypisaniem enkodera i został wyłączony.", "The pin shortcut conflicted with an encoder assignment and was disabled."),
        ("Skrót anulowania ramek kolidował z innym przypisaniem i został wyłączony.", "The frame-cancel shortcut conflicted with another assignment and was disabled."),
        ("Nie można zapisać skrótu OSD: ", "Unable to save the OSD shortcut: "),
        ("Nie można zapisać skrótu anulowania ramek: ", "Unable to save the frame-cancel shortcut: "),
        ("Nie można odczytać ustawień portu wyświetlacza: ", "Unable to read display port settings: "),
        ("Nie można zapisać ustawień portu wyświetlacza: ", "Unable to save display port settings: "),
        ("Nie można odczytać listy portów wyświetlacza: ", "Unable to list display ports: "),
        ("Błąd portu wyświetlacza: ", "Display port error: "),
        ("Port wyświetlacza jest niedostępny: ", "Display port is unavailable: "),
        ("Nieprawidłowa odpowiedź identyfikacyjna terminala.", "Invalid terminal identification response."),
        ("Nieprawidłowa suma kontrolna odpowiedzi identyfikacyjnej terminala.", "Invalid checksum in terminal identification response."),
        ("Nieprawidłowy identyfikator terminala: ", "Incorrect terminal device ID: "),
        ("oczekiwano TANG-HDMI-RADIO-TERM.", "expected TANG-HDMI-RADIO-TERM."),
        ("Brak odpowiedzi na zapytanie o identyfikator terminala.", "No response to the terminal ID request."),
        ("Znak wyświetlacza musi mieć od 1 do 16 znaków: A-Z, 0-9, / lub -.", "Display callsign must contain 1 to 16 characters: A-Z, 0-9, / or -."),
        ("Nie można odczytać ustawienia zamykania po wyłączeniu FTX-1: ", "Unable to read the close-after-power-off setting: "),
        ("Nie można zapisać ustawienia zamykania po wyłączeniu FTX-1: ", "Unable to save the close-after-power-off setting: "),
        ("Nie można odczytać ustawień Log4OM 2: ", "Unable to read Log4OM 2 settings: "),
        ("Nie można zapisać ustawień Log4OM 2: ", "Unable to save Log4OM 2 settings: "),
        ("Błąd odbiornika Log4OM 2: ", "Log4OM 2 receiver error: "),
        ("Podaj poprawny port odbierania UDP od 1 do 65535.", "Enter a valid UDP receive port from 1 to 65535."),
        ("Podaj czas wyświetlania Log4OM 2 od 1 do 86400 sekund.", "Enter a Log4OM 2 display timeout from 1 to 86400 seconds."),
        ("Podaj poprawny host i port od 1 do 65535 albo pozostaw oba pola puste.", "Enter a valid host and port from 1 to 65535, or leave both fields empty."),
        ("Nie można wybrać folderu logów CAT: ", "Unable to choose the CAT log folder: "),
        ("Wybierz folder logów CAT", "Choose a CAT log folder"),
        ("Wybór folderu nie jest obsługiwany.", "Folder selection is not supported."),
        ("Wybrany folder nie ma lokalnej ścieżki.", "The selected folder has no local path."),
        ("Folder musi mieć pełną ścieżkę.", "The folder must have an absolute path."),
        ("Nie można zapisać logu CAT; dalsze wpisy nie będą zapisywane: ", "Unable to write the CAT log; further entries will not be saved: "),
        ("Port został zamknięty, ale nie udało się wyłączyć Auto Information: ", "The port was closed, but Auto Information could not be disabled: "),
        ("Próba połączenia z ", "Connecting to "),
        ("Ponawianie połączenia (", "Retrying connection ("),
        ("Połączono z ", "Connected to "),
        ("Połączono, ale nie udało się odczytać AVG/PEAK: ", "Connected, but failed to read AVG/PEAK: "),
        ("Nie udało się odczytać AVG/PEAK: ", "Failed to read AVG/PEAK: "),
        ("Nie udało się odczytać funkcji pokrętła FUNC: ", "Failed to read FUNC knob function: "),
        ("Radio odrzuciło odczyt CAT SF0; bieżąca funkcja FUNC jest nieznana.", "The radio rejected CAT SF0 read; the current FUNC function is unknown."),
        ("Nie udało się odczytać szybkości strojenia: ", "Failed to read tuning speed: "),
        ("Nie udało się ustawić szybkości strojenia: ", "Failed to set tuning speed: "),
        ("Nie udało się odczytać mocy SPA-1: ", "Failed to read SPA-1 power: "),
        ("Nie udało się odczytać niektórych limitów mocy: ", "Some power limits could not be read: "),
        ("Nie udało się połączyć: ", "Failed to connect: "),
        ("Nieprawidłowy identyfikator radia: ", "Incorrect radio identification: "),
        ("Oczekiwano ID0840.", "Expected ID0840."),
        ("Utracono połączenie z radiem: ", "Lost connection to the radio: "),
        ("Nie udało się prawidłowo rozłączyć: ", "Failed to disconnect cleanly: "),
        ("Nie udało się wyłączyć FTX-1: ", "Failed to power off FTX-1: "),
        ("Wysłano polecenie wyłączenia FTX-1.", "Sent the FTX-1 power-off command."),
        ("Brak odpowiedzi CAT. Rozłącz i połącz urządzenie ponownie.", "No CAT response. Disconnect and reconnect the device."),
        ("Błąd zamykania portu: ", "Port shutdown error: "),
        ("Nie udało się ustawić D-LEVEL: ", "Failed to set D-LEVEL: "),
        ("Nie udało się odczytać D-LEVEL: ", "Failed to read D-LEVEL: "),
        ("Nie udało się ustawić poziomu NB: ", "Failed to set NB level: "),
        ("Nie udało się ustawić poziomu DNR: ", "Failed to set DNR level: "),
        ("Nie udało się odczytać poziomu NB: ", "Failed to read NB level: "),
        ("Nie udało się odczytać poziomu DNR: ", "Failed to read DNR level: "),
        ("Błąd monitorowania potwierdzeń CAT: ", "Error monitoring CAT confirmations: "),
        ("Błąd odbioru Auto Information CAT: ", "Error receiving CAT Auto Information: "),
        ("Błąd danych Auto Information CAT: ", "Invalid CAT Auto Information data: "),
        ("Nieobsługiwany kod CAT MD0: ", "Unsupported CAT MD0 code: "),
        ("Nieobsługiwany kod CAT MD1: ", "Unsupported CAT MD1 code: "),
        ("Nieoczekiwana ramka CAT częstotliwości: ", "Unexpected CAT frequency frame: "),
        ("Nieoczekiwana ramka CAT ustawień mierników: ", "Unexpected CAT meter settings frame: "),
        ("Nie udało się w pełni ustawić częstotliwości i modulacji ", "Failed to fully set frequency and modulation for "),
        ("Nie udało się ustawić częstotliwości: radio nie jest połączone.", "Failed to set frequency: the radio is not connected."),
        ("Nie udało się ustawić częstotliwości ", "Failed to set frequency for "),
        ("Radio ustawiło częstotliwość ", "The radio set frequency for "),
        (" zamiast żądanej ", " instead of the requested "),
        ("Nie udało się odczytać mocy RF: ", "Failed to read RF power: "),
        ("Radio ustawiło ", "The radio set "),
        (" W zamiast żądanych ", " W instead of the requested "),
        ("Nie udało się potwierdzić mocy RF: ", "Failed to confirm RF power: "),
        ("Nie udało się ustawić głośności ", "Failed to set volume for "),
        ("Nie udało się potwierdzić trybu AVG/PEAK: ", "Failed to confirm AVG/PEAK mode: "),
        ("Wysłano AC103; — żądanie strojenia anteny.", "Sent AC103; antenna tuning requested."),
        ("Nie udało się uruchomić strojenia anteny: ", "Failed to start antenna tuning: "),
        ("Wysłano MS", "Sent MS"),
        ("Nieobsługiwana odpowiedź CAT mocy SPA-1: ", "Unsupported CAT SPA-1 power response: "),
        ("Nieoczekiwana odpowiedź: ", "Unexpected response: "),
        ("Przekroczono czas oczekiwania na odpowiedź CAT dla ", "Timed out waiting for a CAT response to "),
        ("Radio odrzuciło polecenie CAT ", "The radio rejected CAT command "),
        ("Nieoczekiwana ramka CAT ", "Unexpected CAT frame "),
        ("Nie znaleziono folderu Dokumenty.", "The Documents folder was not found.")
    };

    public static bool IsEnglish { get; private set; }

    internal static string TemporalRejectionLabel(string reason) => (IsEnglish, reason) switch
    {
        (false, "MissingData") => "brak danych",
        (false, "InsufficientSnr") => "zbyt niski SNR",
        (false, "Bandwidth") => "szerokość",
        (false, "OccupiedFraction") => "zajętość",
        (false, "EffectiveBandwidth") => "zajęte pasmo",
        (false, "EdgeContrast") => "kontrast krawędzi",
        (false, "Shape") => "kształt",
        (false, "Leakage") => "przeciek",
        (false, "Asymmetry") => "asymetria",
        (false, "DuplicateWindowObservation") => "duplikat podokna",
        (false, "WindowObservationLimit") => "limit obserwacji",
        (false, "EvidenceGroupLimit") => "limit grup",
        (false, "EvidenceGroupEvicted") => "zastąpiona grupa",
        (_, "MissingData") => "missing data",
        (_, "InsufficientSnr") => "insufficient SNR",
        (_, "Bandwidth") => "bandwidth",
        (_, "OccupiedFraction") => "occupancy",
        (_, "EffectiveBandwidth") => "occupied bandwidth",
        (_, "EdgeContrast") => "edge contrast",
        (_, "Shape") => "shape",
        (_, "Leakage") => "leakage",
        (_, "Asymmetry") => "asymmetry",
        (_, "DuplicateWindowObservation") => "duplicate window",
        (_, "WindowObservationLimit") => "observation limit",
        (_, "EvidenceGroupLimit") => "group limit",
        (_, "EvidenceGroupEvicted") => "group displaced",
        _ => reason
    };

    public static int LoadPreferredLanguageIndex()
    {
        try
        {
            return File.Exists(PreferencePath)
                && string.Equals(File.ReadAllText(PreferencePath).Trim(), "en", StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to read the language preference: {exception}");
            return 0;
        }
    }

    public static void SetLanguage(int languageIndex, bool savePreference)
    {
        IsEnglish = languageIndex == 1;
        if (Application.Current is { } application)
        {
            foreach (var (key, polish, english) in UiStrings)
            {
                application.Resources[key] = IsEnglish ? english : polish;
            }
        }

        if (savePreference)
        {
            SavePreferredLanguage();
        }
    }

    public static string TranslateStatus(string value)
    {
        if (!IsEnglish || string.IsNullOrEmpty(value))
        {
            return value;
        }

        var translated = value;
        foreach (var (polish, english) in StatusTranslations)
        {
            if (string.Equals(value, polish, StringComparison.Ordinal))
            {
                translated = english;
                break;
            }

            if (value.StartsWith(polish, StringComparison.Ordinal))
            {
                translated = english + value.Substring(polish.Length);
                break;
            }
        }

        foreach (var (polish, english) in StatusTranslations)
        {
            translated = translated.Replace(polish, english, StringComparison.Ordinal);
        }

        return translated
            .Replace("Auto Information jest włączone.", "Auto Information is enabled.", StringComparison.Ordinal)
            .Replace(" Ponawianie...", " Retrying...", StringComparison.Ordinal)
            .Replace(" W zamiast żądanych ", " W instead of the requested ", StringComparison.Ordinal);
    }

    private static void SavePreferredLanguage()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PreferencePath)!);
            File.WriteAllText(PreferencePath, IsEnglish ? "en" : "pl");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save the language preference: {exception}");
        }
    }
}
