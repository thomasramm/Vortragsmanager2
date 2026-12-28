---
title: Anhang – Datenbankdesign
description: Tabellen und Beziehungen der SQLite-Datenbank von Vortragsmanager DeLuxe 2.
permalink: /anhang/datenbankdesign/
---

Vortragsmanager DeLuxe 2 speichert die Planung in einer lokalen SQLite-Datenbank. Beim Import aus Version 1.3 erstellt die App eine Kopie und ergänzt unter anderem Tabellen für den Geräteabgleich und das Rückgängigmachen von Planungsänderungen.

Die Diagramme verwenden die tatsächlichen Tabellennamen. Ein Pfeil führt vom referenzierten Datensatz zu der Tabelle, die auf ihn verweist. Nicht für alle Tabellen sind Fremdschlüssel definiert. Die Beziehungen ergeben sich teilweise erst durch die entpsrechenden Abfragen im Code.

## Stammdaten und Vortragsplanung

![Diagramm der Versammlungen, Redner, Vortragsthemen und Planungsdaten]({{ '/assets/datenbank/stammdaten-und-planung.svg' | relative_url }})

[Grafik in voller Größe öffnen]({{ '/assets/datenbank/stammdaten-und-planung.svg' | relative_url }})

Eine Versammlung hat Redner und kann für jedes Jahr eigene Zusammenkunftszeiten hinterlegen. `Speaker_Vortrag` verbindet Redner mit ihren Vortragsthemen und speichert das Lied und das Ersatzlied.

Die Einladungen im eigenen Plan stehen in `Invitation`. `Outside` enthält Auswärtstermine mit der Zielversammlung und kann ältere Abwesenheitseinträge enthalten. Ereignisse wie ein Kongress oder eine Dienstwoche stehen in `Events` und können ein Vortragsthema referenzieren. Das Feld `Datum` bezeichnet in diesen Planungstabellen die Woche als Zahl aus Jahr und Wochennummer.

## Redneranfragen

![Diagramm der Redneranfragen mit angefragten Wochen, Rednern und Vortragsthemen]({{ '/assets/datenbank/redneranfragen.svg' | relative_url }})

[Grafik in voller Größe öffnen]({{ '/assets/datenbank/redneranfragen.svg' | relative_url }})

`Inquiry` enthält die Anfrage an eine Versammlung. `Inquiry_Dates` speichert die vorgeschlagenen Wochen, `Inquiry_SpeakerTalk` die vorgeschlagenen Redner und Vorträge. In `InquiryOption` kann die App die zulässigen Kombinationen aus Woche, Redner und Vortrag einzeln speichern. Die SQLite-View `OpenInquiryOptions` liefert die Vorschläge für offene Anfragen und berücksichtigt dabei auch importierte Anfragen ohne Einträge in `InquiryOption`.

## Abwesenheiten, Vorsitz und Leser

![Diagramm der Abwesenheiten, Absagen und Einteilungen für Vorsitz und Leser]({{ '/assets/datenbank/abwesenheiten-und-aufgaben.svg' | relative_url }})

[Grafik in voller Größe öffnen]({{ '/assets/datenbank/abwesenheiten-und-aufgaben.svg' | relative_url }})

`Abwesenheiten` speichert, in welchen Wochen ein Redner nicht verfügbar ist. `Cancelation` hält Absagen zu Redneranfragen fest. Die Personen für Vorsitz und Leser stehen in `Aufgaben` und können mit einem Redner verknüpft sein. `Aufgaben_Kalender` verweist je Woche auf die eingeteilten Personen.

## Historie und Synchronisation

![Diagramm der Aktivitäten, gespeicherten Planungsänderungen und des Geräteabgleichs]({{ '/assets/datenbank/historie-und-synchronisation.svg' | relative_url }})

[Grafik in voller Größe öffnen]({{ '/assets/datenbank/historie-und-synchronisation.svg' | relative_url }})

`Activity` protokolliert Vorgänge und Mailtexte. Für rückgängig machbare Änderungen speichert `PlanningHistory` zusätzlich den Planungsstand. `PlanningHistoryScope` ordnet der betroffenen Planung die jüngste dafür gespeicherte Aktion zu.

Beim Geräteabgleich halten `SyncChange` die Änderungen und `SyncPeerCursor` den Empfangsstand pro Gerät und Herkunft fest. `SyncEntityIdentity` ordnet lokalen Datensätzen Synchronisationskennungen zu. `SyncConflict` speichert die beiden Stände einer kollidierenden Änderung. `SyncInquiryMap` verknüpft Synchronisationskennungen mit den lokalen IDs von Redneranfragen.

## Weitere Tabellen

- `Parameter` speichert Planungsparameter wie die eigene Versammlung und den Zusammenkunftstag.
- `AppMetadata` enthält unter anderem die Kennungen des Datenbestands und des Geräts. Die Datenbankversion steht in der Tabelle `Parameter` unter dem Namen `Version`.
- `ImportHistory` protokolliert Datenbankimporte und Wiederherstellungen. `Templates` enthält die Mailvorlagen.
