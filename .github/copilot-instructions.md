# Komunikacja CAT

Dla implementowanych komend CAT, które obsługują Auto Information (AI), preferuj synchronizację stanu przez AI zamiast cyklicznego pollingu.

# Zasady pracy z Git

- Domyślną gałęzią roboczą jest `main`. Nie twórz nowych gałęzi ani worktree bez wyraźnego polecenia użytkownika.
- Przed rozpoczęciem każdego zadania sprawdź aktywną gałąź, HEAD, stan worktree i zgodność ze zdalnym repozytorium. W przypadku nieoczekiwanej gałęzi, rozbieżności lub niezacommitowanych zmian poinformuj użytkownika przed rozpoczęciem modyfikacji.
- Drobne funkcjonalności, poprawki błędów oraz zmiany interfejsu i ustawień implementuj bezpośrednio na `main`.
- Twórz niewielkie, logiczne i łatwe do wycofania commity. W razie konieczności wycofania opublikowanego commitu preferuj `git revert`.
- Nie wykonuj force push, destrukcyjnego resetowania ani usuwania niescalonych zmian bez zgody użytkownika.
- Jeśli użytkownik wyraźnie zleci utworzenie osobnej gałęzi, po zaakceptowaniu funkcjonalności scal ją do `main`, zweryfikuj scalenie, usuń bezpiecznie scaloną gałąź i powróć na `main`.
- Istniejące wcześniej niezgodności testów nie są automatycznie regresjami wprowadzonymi przez aktualne zadanie. Identyfikuj je, raportuj i odróżniaj od nowych regresji.
- W raporcie końcowym zawsze podawaj aktywną gałąź, HEAD i stan worktree.

# Kompilacja aplikacji

- Przed każdą kompilacją ustal aktualną gałąź Git. Dotyczy to również dodatkowych worktree.
- Jedynym centralnym katalogiem wynikowym aplikacji jest `C:\Users\piotr\Documents\VSCodeWorkspace\FTX1Control\bin`, niezależnie od położenia worktree.
- Dla `main` używaj odpowiednio `bin\Debug` albo `bin\Release`; dla innych gałęzi używaj `bin\<nazwa-gałęzi>\Debug` albo `bin\<nazwa-gałęzi>\Release`, zastępując ukośniki w nazwie gałęzi myślnikami.
- Uruchamiaj `FTX1Control.exe` tylko z katalogu odpowiadającego aktualnej gałęzi i konfiguracji. Nie nadpisuj buildu innej gałęzi ani nie twórz alternatywnych katalogów kompilacji, w tym `build`, `build-temp`, `artifacts`, `out` ani `release-test`.
- Nie kieruj wyników testów regresyjnych do katalogów wynikowych aplikacji. Pliki pośrednie `obj` pozostają odizolowane pomiędzy projektami i worktree.
- Nie zmieniaj dotychczasowego sposobu publikowania oficjalnych wydań. Nie dodawaj katalogu `bin` ani jego zawartości do kontroli wersji.
- Nazwy gałęzi, które po zastąpieniu ukośników myślnikami wskazują ten sam katalog, są niedozwolone jednocześnie; podobnie gałęzie `Debug` i `Release`, których katalogi kolidowałyby z `main`.
- Znacznik `.ftx1-branch` w katalogu wyniku chroni przed nadpisaniem buildu także po usunięciu lub zmianie nazwy gałęzi. Nie usuwaj go ani nie przejmuj nieoznaczonego, niepustego katalogu bez ustalenia jego pochodzenia i zgody użytkownika.
