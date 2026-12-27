# NetzkinoView

Natives Plugin für Jellyfin 12.4.0 mit .NET 10. Streaming ist nicht integriert. Manuelle Downloads sind standardmäßig deaktiviert.

## NetzkinoView 0.9.1

Der Hinweis „Kein Cover“ verschwindet in der Übersicht und in den Filmdetails, sobald das Bild geladen ist. Bei fehlenden oder fehlerhaften Bildern bleibt er sichtbar.

**Merkliste & Abos** ist eine gemeinsame Liste für Administratoren. Trage eine IMDb-ID wie `tt0100762` oder einen IMDb-Titellink ein. Mit **Download abonnieren** legst du direkt ein einmaliges Abo an. Das geht auch in den Filmdetails. Für eine unverbindliche Auswahl kannst du Favoriten verwenden. Bestehende Merkeinträge ohne Abo bleiben beim Upgrade unverändert.

Beim Eintragen und Öffnen der Liste zeigt das Plugin lokale Titel sofort an. Fehlt der Titel, fragt Jellyfin mit der IMDb-ID seine aktiven Film-Metadatenanbieter ab. Das funktioniert auch bei deaktiviertem IMDb-Datensatzimport. Bei exakt passender ID speichert das Plugin Titel und Jahr zusammen mit dem Listeneintrag. Ohne Treffer bleibt die ID sichtbar und beim nächsten Öffnen startet ein neuer Versuch.

Mit aktivierter IMDb-Funktion ergänzt der IMDb-Abgleich Originaltitel, Erscheinungsjahr, Bewertung und Stimmen, soweit verfügbar. Der Standardtermin ist 05:00 Uhr Serverzeit. Mit **Einstellungen → IMDb aktualisieren** kannst du den Abgleich vorziehen.

Ein Abo setzt eine gültige Zielbibliothek und deine Bestätigung der Speicherberechtigung voraus. Nach einem vollständigen erfolgreichen Katalogabgleich prüft das Plugin aktuelle Angebote, Berechtigung und Ziel. Mehrdeutige Katalogtreffer, Bibliothekstreffer per IMDb-ID oder Titel und Jahr sowie vorhandene Aufträge verhindern einen zusätzlichen automatischen Download. Ein Teilabgleich oder lokaler Import startet keine Abos.

Beim Einreihen wird das Abo wieder zu einem gemerkten Film. Einen fehlgeschlagenen Auftrag kannst du in **Downloads** fortsetzen. **Abo entfernen** löscht den Eintrag und lässt eingereihte Aufträge unverändert. Vor der Migration von Schema 7 auf 8 sichert das Plugin die Datenbank als `netzkinoview-v7.backup.db`.

**Beliebt** kombiniert IMDb-Bewertung und Stimmenzahl. Die Sortierung und der Filter **Beliebt ab** verwenden den Wert `(Bewertung × Stimmen + 6,0 × 10.000) / (Stimmen + 10.000)`. Der Ausgangswert 6,0 und 10.000 Vergleichsstimmen sind lokale Gewichtungen. Bei 10.000 Stimmen zählt die tatsächliche Bewertung zur Hälfte. Fehlende Werte stehen bei der Sortierung am Ende und fallen beim Mindestwert heraus.

**Scanabstand in Minuten** begrenzt NetzkinoView-Anfragen je Zielordner. Die erste Anfrage erfolgt sofort. Innerhalb der nächsten 30 Minuten sammelt das Plugin weitere Dateien und prüft zunächst, ob Jellyfin sie schon kennt. Sind mehrere Filme offen, meldet es den gemeinsamen Zielordner einmal. 0 erlaubt sofortige Anfragen. Der Zeitpunkt bleibt über Neustarts erhalten. Jellyfins eigene Zeitpläne und die Dateisystemüberwachung laufen unabhängig davon.

**Filmsuche** bietet Seitenwechsel oberhalb und unterhalb der Treffer. Unter **Filter** kannst du Sortierung und Filter ohne Suchtext im aktuellen Browser speichern und wieder laden. In **Einstellungen** kannst du numerischen Netzkino-Kategorien lokale Namen geben. Diese ändern keine Daten der Quelle.

**Bei hoher Serverlast** kannst du unter **Einstellungen** die Vorgabe **Schonbetrieb einstellen** wählen und speichern. Sie setzt einen parallelen Download und 20 Mbit/s pro Download. Das Limit greift ab dem nächsten Start oder Fortsetzen. 0 bedeutet unbegrenzt. Bestehende Limits werden aus KiB/s umgerechnet. Die Anzeige nutzt den letzten Messabschnitt mit mindestens einer Sekunde und rechnet Bytes pro Sekunde mit dem Faktor 8 / 1.000.000 in Mbit/s um.

## Übersicht

- **Filmsuche** behält Filter und Seite beim Tabwechsel. Die Kacheln zeigen den aktuellen Auftrag oder den letzten bekannten Eintrag aus dem angezeigten Verlauf. In den Filmdetails fragt „Dateigröße prüfen“ nur die HTTP-Kopfdaten ab. Ohne Größenangabe bleibt die Größe unbekannt.
- **Downloads** zeigt den freien Speicher im Ziel, laufende und fehlgeschlagene Aufträge sowie die letzten 25 abgeschlossenen oder abgebrochenen Aufträge.
- **Einstellungen** bündelt Downloadziel, Parallelität (1 bis 4, Standard 1), Limit pro Übertragung in Mbit/s (0 für unbegrenzt), Land, IMDb und lokalen Import. Das Limit greift ab dem nächsten Start oder Fortsetzen. Eine kleinere Parallelität lässt laufende Aufträge fertig werden.
- **Info** zeigt die installierte Version, den Projektlink und bis zu 100 Downloadereignisse. Pro Auftrag bleiben die letzten 40 Ereignisse gespeichert.

### Laufzeit und Dateivergleich ab 0.8.1

**Einstellungen → SHA-256-Dateivergleich aktivieren** ist standardmäßig auch nach dem Upgrade ausgeschaltet. Die frühere Option zum Überspringen des zweiten Durchlaufs entfällt. Ohne Vergleich berechnet das Plugin keinen SHA-256-Hash der Filmdaten und überspringt Schritt 4. Größe, Container, Bild und Ton werden weiterhin geprüft. Fehler bei unveränderter Dateigröße können unentdeckt bleiben. Die Einstellung gilt ab dem nächsten Start oder Fortsetzen eines Auftrags. Bei einer unterbrochenen Dateiablage vergleicht das Plugin nur bei aktivierter Option und vorhandenem Referenzwert. Andernfalls prüft es Größe und Medieninformationen.

**Downloads** zeigt den ersten Start, die aktive Gesamtdauer ohne Pausen und die Zeit im aktuellen Schritt. Die Restzeit gilt für den laufenden Übertragungs- oder Prüfvorgang. Sie basiert auf den letzten bis zu fünf vollständigen Prozentpunkten. Für die Medienprüfung liefert Jellyfin keine messbaren Zwischenschritte.

### Die sechs Schritte eines Auftrags

1. Freigabe, Ziel und Speicher prüfen.
2. Film herunterladen. Nur bei aktiviertem Vergleich berechnet das Plugin SHA-256 und bezieht beim Fortsetzen den vorhandenen Teil ein.
3. Container und Medieninformationen prüfen. Jellyfin liefert Auflösung und Videocodec. Während der Prüfung zeigt ein animierter Balken die laufende Arbeit an.
4. Nur bei aktiviertem Vergleich die gespeicherte Datei erneut lesen und SHA-256 vergleichen. Der Fortschritt basiert auf gelesenen Bytes. Bei einer Abweichung den Auftrag abbrechen und neu starten. Dieser Vergleich prüft die lokale Ablage. Eine unabhängige Prüfsumme des Anbieters liegt nicht vor.
5. Die geprüfte Datei in den Filmordner verschieben.
6. Den Ordner bei Jellyfin melden und die Aufnahme in die Bibliothek prüfen.

### Wenn die Bibliotheksaufnahme aussteht

Nach 30 Sekunden ohne Bestätigung zeigt **Downloads** den Auftrag unterhalb der aktiven Downloads an. NetzkinoView prüft beim Start und in wachsenden Abständen bis zu 15 Minuten, ob Jellyfin die Datei am erwarteten Pfad kennt. Bei passender Größe und bestätigtem Bibliothekseintrag wechselt der Auftrag in den eingeklappten **Verlauf**. Für bereits abgelegte Dateien in Schritt 6 kannst du mit **Bibliotheksscan neu starten** den Bibliotheksstatus sofort prüfen. Die Anfrage zur Aktualisierung berücksichtigt den eingestellten Scanabstand. Das wiederholt weder Download noch Medienprüfung oder Hashvergleich. Bei ausbleibender Bestätigung prüfe den Dateipfad in Jellyfin.

## Downloadverwaltung

Unter **Einstellungen** wählst du die Zielbibliothek, aktivierst **Manuelle Downloads auf eigene Verantwortung aktivieren** und speicherst. Die Option gilt serverweit für alle Administratoren. Prüfe für jeden Film selbst, ob du ihn dauerhaft speichern darfst. Das Plugin prüft anhand des Katalogs auf ausdrücklich deaktiviertes DRM, ein kostenloses Angebot (AVOD), Land und Lizenzzeitraum. Diese Angaben belegen keine dauerhafte Speichererlaubnis. Beim Deaktivieren scheitern wartende Aufträge vor dem Start und laufende Übertragungen beim nächsten Fortschrittsabgleich.

In den Einstellungen kannst du eine lokale Jellyfin-Filmbibliothek als Ziel auswählen. Das erteilt keine Speicherberechtigung. Der übergeordnete Ordner muss beschreibbar sein und außerhalb der Bibliotheken liegen. Der Arbeitsordner und das Ziel müssen auf demselben Dateisystem liegen. Verwende nur vertrauenswürdige Ordner ohne symbolische Links. Das Plugin verlangt zusätzlich zur verbleibenden Dateigröße mindestens 512 MiB freien Speicher.

Für eine freigegebene Quelle lassen sich Aufträge einzeln über die Filmdetails starten und unter **Downloads** pausieren, fortsetzen oder abbrechen. Bei geänderter Objektkennung oder fehlender Range-Unterstützung bleibt eine unterbrochene Datei gesperrt. Abbrechen verwirft den temporären Teil. Ein bestehender Filmordner wird nie überschrieben. Nach einem Indexierungsfehler ist ein separater erneuter Scan möglich. Bei „Prüfung erforderlich“ zuerst Ziel und Arbeitsordner kontrollieren. Das Abschließen der Prüfung löscht keine Medien.

Vor der Migration von 0.5.0 sichert das Plugin die Katalogdatenbank als `netzkinoview-v4.backup.db`. Die Tests verwenden simulierte Antworten und lokale Testkonfigurationen. Optional kann `NETZKINOVIEW_FIXTURE` auf eine kleine selbst erstellte MP4-Testdatei verweisen.

## Seitenleiste und Bibliotheksabgleich ab 0.5.0

Im Web-Dashboard erscheint NetzkinoView in der linken Seitenleiste unter **Plugins**. Der bisherige Zugang über die Plugin-Einstellungen bleibt bestehen. Die Seite ist für Administratoren vorgesehen. Der Menüeintrag gehört zur Serververwaltung und erscheint deshalb nicht automatisch auf der Startseite oder in TV-Apps.

Mit **Bibliothek abgleichen** startest du den ersten Abgleich. Der tägliche Standardtermin ist 04:30 Uhr Serverzeit. Den Trigger kannst du unter „Geplante Aufgaben“ anpassen. Nach Änderungen an der lokalen Bibliothek den Abgleich erneut starten oder den nächsten Lauf abwarten. Die Anzeige beruht auf dem Jellyfin-Index und überprüft keine Dateien auf dem Datenträger.

| Anzeige | Bedeutung |
|---|---|
| In Jellyfin | Mindestens ein lokaler Film hat dieselbe IMDb-Provider-ID. Unterschiedliche Schnittfassungen können dieselbe ID verwenden. |
| Titel + Jahr? | Ein lokaler Film passt nach Titel und Jahr. Mindestens eine IMDb-ID fehlt. |
| Mehrdeutig | Mehrere mögliche Treffer über Titel und Jahr. |
| Kein Treffer | Der Abgleich hat keine passende Zuordnung gefunden. |
| Ungeprüft | Noch kein Abgleich oder die Identitätsdaten des Katalogfilms haben sich geändert. |

Der Filter **Vorhandene ausblenden** blendet nur Treffer mit identischer IMDb-ID aus. Der Abgleich benötigt keinen IMDb-Datenabruf. Er liest serverweit lokale Filme aus Jellyfin und speichert nur das Ergebnis und die Trefferzahl pro Katalogfilm in der Plugin-Datenbank. Er verändert keine Medien oder Jellyfin-Metadaten. Vor der Migration von 0.4.0 wird eine Sicherung unter `netzkinoview-v3.backup.db` angelegt.

## IMDb ab 0.4.0

Die optionale Anreicherung ist standardmäßig aus. Vor der Aktivierung die [IMDb-Datensatzbeschreibung](https://developer.imdb.com/non-commercial-datasets/) und [Nutzungsbedingungen](https://help.imdb.com/article/imdb/general-information/can-i-use-imdb-data-in-my-software/G5JTRESSHJBBHTGX) für persönliche, nichtkommerzielle Nutzung prüfen. Keine IMDb-Daten im Pluginpaket oder Repository weitergeben.

1. Einen Katalog mit IMDb-IDs importieren oder über Netzkino aktualisieren.
2. Unter **Einstellungen** die IMDb-Option aktivieren und speichern.
3. **IMDb aktualisieren** starten. Der Status zählt unterschiedliche IDs mit Bewertung. Einträge mit derselben ID teilen sich ihre IMDb-Daten. Der Abruf lässt sich abbrechen.
4. Nach Stimmen oder Bewertung sortieren. Unter **Filter** eine Mindestbewertung und Mindestzahl an Stimmen wählen. Für unbekannte Bewertungen die Mindestwerte entfernen und „Ohne Bewertung“ auswählen.

Bei aktivierter Funktion ist die Standardsortierung nach Stimmen absteigend. Fehlende Werte stehen zuletzt. Die Details zeigen zusätzlich Originaltitel, Typ, Jahr und Laufzeit aus IMDb, soweit bekannt. Die Netzkino-Angaben bleiben unverändert.

Die separate Jellyfin-Aufgabe startet standardmäßig um 05:00 Uhr Serverzeit. Sie setzt einen Katalog mit IDs und, falls bereits ein API-Lauf vorliegt, dessen erfolgreichen Abschluss voraus. Bei einem Teilfehler kann der IMDb-Import manuell gestartet werden. Ein Durchlauf überträgt beide komprimierten Dateien vollständig und kann mehrere hundert MB verbrauchen. Nur passende Datensätze bleiben in SQLite. Deaktivieren stoppt weitere Abrufe und blendet die Werte aus. Die zuletzt gespeicherten Werte bleiben lokal erhalten.

Vor der Migration von Schema 2 legt das Plugin die Sicherung `netzkinoview-v2.backup.db` an. Beim Downgrade auf 0.3.0 die passende Sicherung bei gestopptem Server wiederherstellen.

Information courtesy of IMDb (https://www.imdb.com). Used with permission.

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
