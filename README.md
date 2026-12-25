# Nextcloud Uploader

> **Hinweis:** Dieses Programm wurde zu 100 % von [Claude Code](https://claude.com/claude-code)
> erstellt, dem KI-Programmierassistenten von Anthropic. Quellcode, Tests, Symbole und diese
> Anleitung stammen vollständig aus der KI; von Hand wurde nichts geschrieben.

![Screenshot der Oberfläche während eines Uploads](Screenshot.png)

Lädt Dateien und Ordner in einen wählbaren Nextcloud-Ordner hoch. Abgebrochene Uploads
werden fortgesetzt, auch nach einem Absturz oder Neustart des Rechners.
Läuft unter **Windows und Linux** (C#/.NET 10, Oberfläche mit Avalonia).

Es gibt zwei Programme:

| Programm | Datei | Wofür |
|---|---|---|
| **Grafische Oberfläche** | `NextcloudUploader.exe` / `NextcloudUploader` | normaler Gebrauch |
| Kommandozeile | `ncup.exe` / `ncup` | Skripte, Server ohne Bildschirm |

Beide nutzen dieselbe Anmeldung und dieselben Einstellungen.

## Die Oberfläche

* **Links: Zielordner.** Ordner in der Nextcloud durchsuchen (Doppelklick öffnet), Pfad direkt
  eintippen, neuen Ordner mit **＋** anlegen. Neu hinzugefügte Dateien werden in den gerade
  geöffneten Ordner hochgeladen. So lassen sich nacheinander Dateien für verschiedene Ordner einreihen.
* **Rechts: Dateien.** Mit „＋ Dateien …“ oder „＋ Ordner …“ auswählen oder einfach ins Fenster ziehen.
  Ordner werden samt Unterordnern übertragen. Jede Zeile zeigt den **Zielpfad**, einen eigenen
  Fortschrittsbalken, ein **✕** zum Entfernen und, solange die Datei noch nicht begonnen wurde, ein
  **Ordner-Symbol**, das ihr den gerade geöffneten Zielordner zuweist. Per Rechtsklick geht das auch
  für mehrere markierte Dateien.
* **Anordnung:** In den Einstellungen lassen sich Zielordner und Upload-Liste
  übereinander statt nebeneinander anordnen. Mit dem **Splitter** dazwischen lässt sich die
  Aufteilung verschieben. Anordnung und Aufteilung bleiben gespeichert.
* **Unten: Gesamtfortschritt** mit Geschwindigkeit und Restzeit. Den Fortschritt der einzelnen
  Dateien zeigt die Upload-Liste.
* **Statuszeile** am unteren Fensterrand: aktuelle Meldung, dazu Hinweise wie „Überschreiben aktiv“
  oder „Standby gesperrt“. Sie lässt sich in den Einstellungen ausblenden (unter GNOME sind
  Statuszeilen unüblich).
* **Einstellungen → Hochladen:**
  * *Vorhandene Dateien überschreiben* (sonst werden sie übersprungen; Dateien mit gleicher Größe
    und gleichem Zeitstempel gelten als schon hochgeladen und werden immer übersprungen).
  * *Standby verhindern, solange hochgeladen wird:* Der Rechner geht während eines Uploads nicht in
    den Standby, der Bildschirm darf sich trotzdem abschalten. Unter Windows über
    `SetThreadExecutionState`, unter Linux über eine systemd-logind-Sperre und unter GNOME
    zusätzlich über den Sitzungsmanager. Standardmäßig eingeschaltet.
* **Pausieren / Fortsetzen** jederzeit. Auch nach dem Beenden oder einem Absturz steht die Liste beim
  nächsten Start wieder da, und „Fortsetzen“ macht an derselben Stelle weiter.

### Tray bzw. Hintergrund

Gesteuert wird das in den Einstellungen unter „Beim Minimieren des Fensters“ und über die Option,
dass der Schließen-Knopf während eines Uploads das Fenster nur ausblendet.

* **Windows:** Beim Minimieren landet das Programm als Symbol im Infobereich.
  Ein Klick auf das Symbol holt das Fenster zurück. Das Kontextmenü bietet Anzeigen, Pausieren/Fortsetzen und Beenden.
  Das Symbol wird orange, solange ein Upload läuft, und der Tooltip zeigt den Fortschritt.
* **Linux mit Tray** (KDE, XFCE, Cinnamon, MATE, Ubuntu-GNOME mit AppIndicator): genauso.
* **GNOME ohne Tray** (Fedora, Debian, Arch …): GNOME hat von Haus aus keinen Infobereich.
  Das Programm erkennt das und bietet stattdessen **„Im Hintergrund weiterlaufen“** an:
  Das Fenster verschwindet, und eine Benachrichtigung meldet den Stand und am Ende „Upload abgeschlossen“.
  Zurück kommt das Fenster per **Klick auf die Benachrichtigung** oder durch **erneutes Starten** des
  Programms. Unter GNOME wird diese Möglichkeit auch angeboten, wenn ein Tray vorhanden ist.
  Wer unter GNOME ein Tray-Symbol möchte, installiert die Erweiterung
  „AppIndicator and KStatusNotifierItem Support“ (`gnome-shell-extension-appindicator`).
* Linux: In den Einstellungen legt **„Menüeintrag anlegen“** einen Eintrag in der Anwendungsübersicht an,
  mit Symbol.

Das Programm läuft immer nur einmal. Ein zweiter Start, z.B. durch Ziehen von Dateien auf die
`.exe`, übergibt die Dateien an das bereits offene Fenster.

## Was gegen das Hängenbleiben hilft

* **Teilstücke** (Nextcloud „Chunked Upload v2“, Standard 10 MB): Bei einem Abbruch gehen höchstens die Daten eines Teilstücks verloren.
* **Automatische Wiederholung** bei Netzwerk- und Serverfehlern, mit wachsender Pause.
* **Hänger-Erkennung:** Fließen 90 s lang keine Daten, wird das Teilstück neu gesendet.
* **Fortsetzen:** Beim nächsten Versuch fragt das Programm den Server, welche Teile schon da sind, und überspringt sie.
* **„Kurz vor Ende hängen“:** Am Ende setzt der Server die Teile zusammen. Bei großen Dateien dauert das
  oft länger, als ein Proxy wartet (HTTP 504). Das ist die typische Ursache für das Hängen in der
  Weboberfläche. Das Programm prüft dann, ob die Datei mit richtiger Größe und richtigem Zeitstempel angekommen ist.

## Erste Schritte

1. `NextcloudUploader` starten.
2. Adresse der Nextcloud eingeben und **„Im Browser anmelden“** klicken. Im Browser „Zugriff gewähren“.
   Nextcloud legt dabei ein eigenes App-Passwort an. Alternativ können Benutzername und
   App-Passwort von Hand eingegeben werden (Nextcloud → Einstellungen → Sicherheit).
3. Zielordner wählen, Dateien hinzufügen und **„Hochladen“** klicken.

Nextcloud hebt angefangene Uploads etwa 24 Stunden auf. Wird später fortgesetzt, beginnt die
betroffene Datei von vorn. Fortgesetzt wird nur, solange die lokale Datei unverändert ist.

## Kommandozeile (`ncup`)

```bash
ncup login https://cloud.example.org          # Anmeldung im Browser (oder --manual)
ncup upload ~/images/debian.iso --to /Freunde/Images
ncup upload datei.iso                          # Zielordner interaktiv wählen
ncup ls /Freunde                               # Ordner anzeigen
ncup pending                                   # angefangene Uploads
```

Optionen für `upload`: `-o/--overwrite`, `-c/--chunk-size <MB>`, `--retries <n>`, `--stall <sek>`,
`-w/--keep-awake` (Standby verhindern, solange hochgeladen wird).
Abgebrochen? Denselben Befehl noch einmal ausführen.

## Bauen

Voraussetzung ist das [.NET 10 SDK](https://dotnet.microsoft.com/download). Im Ordner `src`:

```bash
dotnet publish NcupGui -c Release -r win-x64   --self-contained -o ../publish/win-x64
dotnet publish NcupGui -c Release -r linux-x64 --self-contained -o ../publish/linux-x64
dotnet publish ncup    -c Release -r win-x64   -o ../publish/win-x64
dotnet publish ncup    -c Release -r linux-x64 -o ../publish/linux-x64
```

Heraus kommt jeweils eine einzelne Datei, die ohne installiertes .NET läuft
(ARM, z.B. Raspberry Pi: `-r linux-arm64`). Zum Ausprobieren reicht `dotnet run --project NcupGui`.

Projektaufbau:

| Ordner | Inhalt |
|---|---|
| `src/Ncup.Core` | Nextcloud-Zugriff (WebDAV, Login Flow v2), Upload mit Fortsetzen, Standby-Sperre, Einstellungen |
| `src/NcupGui` | Avalonia-Oberfläche, Tray, GNOME-Benachrichtigungen (D-Bus), Einzelinstanz |
| `src/ncup` | Kommandozeilenprogramm |

## Wo liegen die Daten?

* Windows: `%APPDATA%\NextcloudUploader\`
* Linux: `~/.config/NextcloudUploader/`

Dort liegen `config.json` (Server, Benutzer, App-Passwort und Einstellungen; unter Linux nur für den eigenen
Benutzer lesbar), `queue.json` (Warteschlange der Oberfläche) und `pending/` (Upload-IDs angefangener
Uploads). Das App-Passwort kann in Nextcloud jederzeit unter *Einstellungen → Sicherheit* widerrufen werden.
