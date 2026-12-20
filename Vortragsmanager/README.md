# Vortragsmanager MAUI

Dieses Projekt ist der eigenständige Nachfolger der WPF-App. Es richtet sich derzeit an Windows und Android; die bestehende WPF-App bleibt unverändert.

## Daten und Import

Jedes Gerät erhält eine eigene lokale SQLite-Datenbank. Es wird nie eine SQLite-Datei als gemeinsame Netzwerkdatei geöffnet. Der Abgleich erfolgt direkt zwischen zwei gleichzeitig geöffneten Apps im selben privaten WLAN.

Der erste Einrichtungsschritt kopiert eine Datenbank der bisherigen App in den privaten App-Datenspeicher. Der Importer öffnet die ausgewählte Datei schreibgeschützt, prüft Integrität, Formatversion sowie erwartete Tabellen und Spalten und übernimmt sie über SQLite-Backup. Das Original wird nicht verändert. Unterstützt wird das aktuelle Altformat 34. Ältere Dateien müssen zuerst in der bisherigen App geöffnet und gespeichert werden. Die Datenbankstruktur entspricht weiterhin dem Schema aus Format 31; die Versionssprünge danach betreffen Inhaltsaktualisierungen.

Beim Import bleiben die bisherigen Fachdaten und die vorhandene Aktivitätshistorie erhalten. Zusätzliche Tabellen enthalten Gerätekennung, lokale Schema-Version, Importinformationen sowie Änderungs- und Konfliktprotokoll. Diese Synchronisationsdaten ersetzen nicht die fachliche Aktivitätshistorie.

## Veröffentlichung

Anleitungen für eine selbständige Windows-x64-Ausgabe und das signierte Android-APK stehen in [Veröffentlichung.md](docs/Veröffentlichung.md). Android-Signaturschlüssel werden nicht im Projekt gespeichert.

## Entwicklungsstand

Die App enthält den MAUI-Einstieg für Windows und Android, die lokale Datenbankeinrichtung und den Import aus dem aktuellen WPF-Format. Die Startübersicht zeigt die nächsten vier Wochen und bietet direkte Wege zu den drei Hauptaufgaben. „Mein Plan“ zeigt den Jahresplan und erlaubt, einen eigenen Redner samt zugeordnetem Vortrag für eine freie Woche einzutragen. Der Jahresplan lässt sich als PDF teilen. Die Excel-Datei enthält den Plan und eine Rednerliste der eigenen Versammlung. „Auswärts“ zeigt für einen Termin freie eigene Redner und erlaubt, eine Zusage oder Absage samt editierbaren und kopierbaren Mailtexten vorzubereiten. In „Verwaltung“ lassen sich Versammlungsdaten, Redner, Vortragszuordnungen und Abwesenheiten pflegen. Beim Entfernen eines Redners behalten seine Planeinträge das Vortragsthema und werden „Unbekannt“ zugeordnet. Änderungen werden protokolliert und mit Geräten abgeglichen, die dieselbe App-Version verwenden. Die letzten Aktivitäten und gespeicherten Mailtexte bleiben einsehbar. Buchungen und Aktivitätshistorie werden zusammen in einer SQLite-Transaktion gespeichert.

Unter „Abgleich“ kann ein Gerät einen direkten Dienst auf einer ausgewählten privaten IPv4-Adresse öffnen. Ein zufällig erzeugter Verbindungscode schützt den Handshake; der Änderungsdatenaustausch ist mit AES-GCM verschlüsselt. Der Code bleibt nur im Arbeitsspeicher. Beide Geräte müssen dieselbe Ausgangsdatei importiert haben; ihre SHA-256-Kennung wird vor jedem Austausch verglichen. Synchronisiert werden neu angelegte und bearbeitete eigene Planungen, bestätigte auswärtige Buchungen, Rednereinstellungen, Abwesenheiten sowie neu erstellte Redneranfragen. Die jeweiligen Aktivitäten werden mit übertragen. Kollisionen können auf der Konfliktseite lokal oder eingehend entschieden werden; diese Entscheidung wird protokolliert und an das zweite Gerät weitergegeben. Weitere Verwaltungsdaten sowie zusätzliche PDF-/Excel-Berichte sind noch offen.

Im Jahresplan lassen sich mehrere offene Sonntage auswählen. Für eine ausgewählte Versammlung schlägt die App passende Redner und Vorträge vor. Bei der Auswahl werden bisherige und kommende Einladungen, Absagen, offene Anfragen und die Verfügbarkeit an den gewählten Terminen berücksichtigt. Aus den gewählten Vorschlägen wird eine Anfrage mit dem importierten Mailtext erstellt; der Text ist vor dem Speichern bearbeitbar. Offene Antworten auf diese Anfragen lassen sich in den Jahresplan übernehmen oder absagen; auch diese Entscheidungen und die dazugehörigen Aktivitäten werden über das LAN-Änderungsjournal übertragen. Im Bereich „Auswärts“ kann außerdem ein ganzer Monat nach möglichen Terminen für einen eigenen Redner durchsucht werden; beim Vorbereiten der Zusage wird das konkrete Datum ausgewählt.
