# ESP32 Monitor

Prosty monitor portu szeregowego dla Windows, przygotowany z myślą o osobach
nietechnicznych. Program nie wymaga instalacji — wystarczy uruchomić plik EXE.

## Użycie

1. Podłącz ESP32 do komputera przewodem USB.
2. Uruchom `ESP32 Monitor.exe`.
3. Wybierz port COM.
4. Pozostaw domyślną prędkość `115200` albo wybierz `9200`.
5. Kliknij **Połącz**.

## Zdalny podgląd podczas konsultacji

1. Połącz się z portem COM.
2. Kliknij **Udostępnij podgląd**.
3. Poinformuj serwis, że transmisja jest aktywna.
4. Po konsultacji kliknij **Zakończ udostępnianie**.

Zdalny podgląd wyłączy się automatycznie po 30 minutach. Można potem rozpocząć
nową sesję tym samym przyciskiem. Chwilowy brak internetu nie zatrzymuje
lokalnego monitora ani połączenia z urządzeniem — program zachowa oczekujące
dane w pamięci i będzie ponawiał próbę w tle. Kolejka ma ograniczony rozmiar;
po jej zapełnieniu program usuwa najstarsze dane i informuje o tym użytkownika.

Po kliknięciu **Udostępnij podgląd** zawartość odbierana z portu COM jest
przesyłana przez HTTPS do zewnętrznej usługi `ntfy.sh`. Dane są udostępniane
serwisowi prowadzącemu konsultację, ale może je odczytać każda osoba znająca
adres kanału. Kanał nie wymaga logowania ani tokenu dostępu. Nie należy włączać
zdalnego podglądu, jeżeli urządzenie może wysyłać hasła, tokeny lub inne dane
wrażliwe. Przed rozpoczęciem każdej sesji program wyświetla te informacje i
prosi użytkownika o potwierdzenie.

Adres kanału jest skonfigurowany przez administratora. Użytkownik nie musi
wprowadzać adresu serwera ani innych parametrów.

## Podgląd WWW

Zawartość pliku `serial-live-viewer.html` należy wkleić na podstronie:

<https://www.kingofthelock.pl/serial_monitor/>

Podstrona wyświetla przesyłane dane w postaci ciągłego terminala szeregowego.

Odebrane dane pojawią się w ciemnym oknie monitora. Aby wysłać polecenie do
ESP32, wpisz je w dolnym polu i naciśnij Enter lub kliknij **Wyślij**.

Lista portów COM odświeża się automatycznie. Jeśli program informuje, że port
jest zajęty, zamknij Arduino Serial Monitor lub inną aplikację korzystającą z
tego samego portu.

## Budowanie ze źródeł

W PowerShell uruchom:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

Gotowy program zostanie zapisany jako `dist\ESP32 Monitor.exe`.

Program korzysta z .NET Framework dostępnego standardowo w obsługiwanych
wersjach Windows i nie wymaga zewnętrznych bibliotek.
