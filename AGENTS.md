# FTX1Control — kompilacja aplikacji

- Pracuj w istniejącym katalogu projektu na `main`, bez dodatkowego worktree.
- Po każdej implementacji zbuduj aplikację z katalogu głównego: `dotnet build FTX1Control.csproj -c Release`. Nie podawaj `-o`, `OutDir`, `OutputPath` ani flag regresji dla aplikacji.
- Jedyna produkcyjna ścieżka EXE: `C:\Users\piotr\Documents\VSCodeWorkspace\FTX1Control\bin\Release\FTX1Control.exe`. Sprawdź zgodność z uruchamianym plikiem. Jeśli aplikacja działała, zamknij ją przed buildem i po sukcesie uruchom ponownie z tej ścieżki. Jeśli była zamknięta, pozostaw zamkniętą.
- Eksperymenty włączaj w tej samej aplikacji ustawieniami lub flagami uruchomieniowymi. Nie buduj osobnych kopii aplikacji. Osobne programy testowe, benchmarki, raporty i nagrania mogą mieć własne katalogi. Zachowuj dotychczasowe dane badawcze.
