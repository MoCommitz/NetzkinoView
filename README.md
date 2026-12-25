# NetzkinoView

Natives Plugin für Jellyfin 12.4.0 mit .NET 10. Diese Version enthält keine Streaming- oder Downloadfunktion.

## Automatische Katalogpflege ab 0.3.0

Über **Jetzt aktualisieren** kann ein leerer Katalog direkt aus der Netzkino-API aufgebaut werden. Ein lokaler JSON-Import bleibt optional. Der Standardtrigger unter **Dashboard → Geplante Aufgaben → NetzkinoView – Katalog aktualisieren** ist täglich um 04:00 Uhr Serverzeit. Dort lässt sich der Zeitplan ändern oder der Trigger entfernen. Beim Serverstart selbst erfolgt kein Katalogabruf.

Ein Abgleich liest 18 bekannte Kategorien von api.netzkino.de.simplecache.net. Der Status zeigt den letzten vollständigen Erfolg, Fortschritt, Fehler und Zähler. Die Filter „Zuletzt neu“ und „Zuletzt geändert“ beziehen sich auf den letzten übernommenen vollständigen oder teilweisen API-Lauf. Nach zwei vollständigen Läufen ohne Sichtung wird ein Film als vermisst markiert. Er bleibt im Katalog. Die Listen können nur den von ihnen erfassten Teil des Angebots abbilden.

Bei Fehlern einzelner Kategorien werden gültige Listen übernommen. Bestehende Kategoriezuordnungen bleiben in diesem Fall erhalten. Jellyfin erhält bei Teilfehlern einen Aufgabenfehler, damit der unvollständige Lauf erkennbar bleibt. Bei Abbruch oder Gesamtausfall bleibt der Filmbestand unverändert. Ein weiterer Start während eines Abgleichs verwendet denselben Lauf. Ein lokaler Import ist währenddessen gesperrt.

Beim Upgrade von Datenbankschema 1 entsteht vor der Migration im Plugin-Datenverzeichnis die Sicherung `netzkinoview-v1.backup.db`. Genügend freien Platz für Datenbankkopie und Transaktion einplanen. Vor einem Downgrade den Dienst stoppen und die zur alten Version passende Sicherung wiederherstellen.

## Filmübersicht ab 0.2.0

Die Plugin-Seite zeigt 24 Filme pro Seite. Eine Karte öffnet die Details. Die Suche findet Titel, Regie, Besetzung und IMDb-IDs unabhängig von Großschreibung und Akzenten. Sortierung nach Titel, Jahr, Lizenzende oder erstem Import. Filter für Genre, Jahresbereich, genaue FSK, Angebot, DRM und Lizenz lassen sich kombinieren. Die Warnfrist und das Lizenzland stehen unter „Import und Einstellungen“. Ein bestehender Katalog aus 0.1.0 bleibt ohne Neuimport nutzbar.

Die Suche läuft lokal. Für sichtbare Cover ruft der Server JPEG-Dateien von d3owf1x34yi7gd.cloudfront.net oder pmd.bilder.netzkino.de ab. Weiterleitungen sind gesperrt. Bei fehlendem Internetzugriff bleibt die Textansicht verfügbar. Die Lizenzanzeige prüft Zeitraum und activeCountries, keine weitergehenden Rechte.

## Installation über Jellyfin Web

1. Im Dashboard als Administrator die Plugin-Repositories öffnen und ein neues Repository hinzufügen.
2. Als Namen **NetzkinoView** und als Repository-URL die folgende Adresse eintragen.

   ```text
   https://raw.githubusercontent.com/MoCommitz/NetzkinoView/main/manifest.json
   ```

3. Speichern, den Plugin-Katalog neu laden und **NetzkinoView** installieren.
4. Jellyfin neu starten. Bei Home Assistant die Jellyfin-App neu starten.
5. In den Plugin-Einstellungen Land und Warnfrist festlegen und **Jetzt aktualisieren** oder eine lokale `netzkino.json` auswählen.

Das Repository für spätere Updates eingetragen lassen. Im [Release-Verzeichnis](https://github.com/MoCommitz/NetzkinoView/releases) stehen die Pakete auch einzeln bereit. Der erste Build wurde lokal getestet. Die Installation in der Home Assistant Community App ist noch nicht bestätigt.

## Import und Datenhaltung

Erwartet wird ein UTF-8-JSON-Array mit positiven Film-IDs und Titeln, maximal 32 MiB. Ein Proxy kann kleinere Grenzen setzen. Der Browser überträgt den Katalog an den eigenen Jellyfin-Server. Das Plugin speichert auch die Rohdaten in `netzkinoview.db` unter Plugin.DataFolderPath. Ein erneuter Import aktualisiert vorhandene IDs und behält fehlende Filme. Die Lizenzstatistik ist keine Zusage der tatsächlichen Verfügbarkeit.

Zur Deinstallation das Plugin über die Verwaltung entfernen und den Server neu starten. Die Datenbank vorher bei gestopptem Server sichern.

## Entwicklung

Mit .NET-10-SDK und PowerShell 7 im Projektordner ausführen.

```powershell
dotnet restore NetzkinoView.slnx
./tools/build.ps1
```

Das Skript baut das Release, führt die Tests mit synthetischen Daten aus und schreibt das ZIP unter `artifacts/`. Der optionale Schalter `-WithLocalSnapshot` setzt den ursprünglichen, nicht veröffentlichten Datensatz voraus.

Optional prüft `node tests/ui.cjs` die eingebettete Oberfläche mit Playwright und lokalem Chrome bei 360 und 1280 Pixeln Breite. Die Jellyfin-API und die Bilddaten sind dabei simuliert.

Der Build schließt Netztests aus. Separater Live-Test nach einem Release-Build mit temporärer SQLite-Datenbank und höchstens 100 Sekunden für den Abgleich

```powershell
$env:NETZKINO_LIVE = '1'
dotnet test tests/Tests.csproj -c Release --no-build --filter Category=Live
```

## Neue Version veröffentlichen

Projektversion erhöhen, bauen und testen. Den Quellstand mit dem passenden Tag (z. B. `v0.1.1`) veröffentlichen und das unveränderte ZIP als GitHub-Release-Asset anhängen. Anschließend `./tools/update-manifest.ps1 -Version 0.1.1 -Changes 'Änderungen der Version'` ausführen. Das Skript prüft den öffentlichen Download gegen das lokale Paket. Die aktualisierte manifest.json prüfen, committen und nach main pushen. GUID beibehalten, Ziel-ABI bei geändertem Jellyfin-Ziel anpassen und alte Releases für frühere Serverversionen erhalten.
