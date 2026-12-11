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
