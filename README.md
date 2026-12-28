# Vortragsmanager DeLuxe 2.0

Vortragsmanager DeLuxe hilft Vortragskoordinatoren, öffentliche Vorträge für ihre Versammlung zu planen. Version 2.0 ist der Nachfolger der bisherigen Anwendung. Sie ist für Windows, Android und iOS ausgelegt. 

## Funktionen

- **Mein Plan** zeigt den Jahreskalender mit Vorträgen, offenen Anfragen, Sonderereignissen und freien Terminen.
- **Redner suchen und anfragen** schlägt passende Redner und Themen für ausgewählte Termine vor. Die Suche berücksichtigt unter anderem die Verfügbarkeit und bisherige Einladungen. Aus der Auswahl entsteht ein bearbeitbarer Mailentwurf.
- **Auswärts** zeigt verfügbare eigene Redner und verwaltet deren Auswärtstermine, Zusagen und Absagen.
- **Verwaltung** bündelt Versammlungen, Redner, Vortragszuordnungen, Abwesenheiten, Mailvorlagen und die Aktivitätshistorie. Unterstützte Planungsänderungen lassen sich nach einer Vorschau rückgängig machen.
- **Vorsitz und Leser** lässt sich bei Bedarf einschalten und unterstützt manuelle Einteilungen sowie Vorschläge.
- **Listen ausgeben** bietet unter anderem den Jahresplan als PDF oder Excel-Datei, einen Aushang sowie Kontakt- und Rednerlisten.

## Mindestanforderungen

- **Windows** ab Windows 10, Version 1809 (Build 17763). Die Windows-Version enthält die **.NET 10 Runtime**. Du musst sie nicht separat installieren.
- **Android** ab Android 5.0 (API-Level 21)
- **iPhone und iPad** ab iOS 15 bzw. iPadOS 15

Icu habe die App unter **Windows 11** und **Android 16** sowie auf einem **iPad Air 2 aus dem Jahr 2014 (iPadOS 15)** getestet.

## Installation

**iPhone und iPad**

[Über TestFlight an der Beta von Vortragsmanager DeLuxe 2.0 teilnehmen](https://testflight.apple.com/join/XWGmX7Dp)

**Windows**

Du kannst das Programm über den Microsoft Store herunterladen.
Den Microsoft Store öffnen und nach Vortragsmanager suchen, oder folgenden Link benutzen:

<a href="//www.microsoft.com/store/apps/9P4KDZMNR8DF?cid=storebadge&ocid=badge">
<img src="https://developer.microsoft.com/store/badges/images/German_get-it-from-MS.png" style="width: 284px; height: 104px;"/>
</a>

## Handbuch

Ein Ausfühliches Handbuch, in dem alle Funktionen erklärt werden findst du hier:
zum [Handbuch](https://thomasramm.github.io/Vortragsmanager2/)

[![Handbuch Vortragsmanager](https://img.shields.io/badge/Handbuch-Vortragsmanager-blue?style=for-the-badge)](https://thomasramm.github.io/Vortragsmanager2/)


## Erste Schritte

Beim ersten Start stehen vier Möglichkeiten zur Auswahl.

| Einstieg | Wann er passt |
| --- | --- |
| **Datenbank importieren** | Du hast bereits eine SQLite-Datenbank aus Vortragsmanager DeLuxe für Windows oder eine Sicherung aus der MAUI-App. Die ausgewählte Datei wird geprüft und lokal übernommen. |
| **Neue Planung anlegen** | Du beginnst mit einer leeren Planung. Gib den Namen deiner Versammlung sowie Tag und Uhrzeit der Zusammenkunft an. Der Vortragskatalog ist bereits enthalten. |
| **Datenbank im WLAN empfangen** | Du nutzt die MAUI-App schon auf einem anderen Gerät und möchtest dessen Datenbank übernehmen. |
| **Demo starten** | Du möchtest die App mit Beispielrednern, Einladungen, Ereignissen, Abwesenheiten und absichtlichen Planungskonflikten ausprobieren. Nach dem Test kannst du die Demo-Datenbank löschen und zur Startauswahl zurückkehren. |

Für den Umstieg von der WPF-Version wird das Datenbankformat **34** benötigt. Bei einer älteren Datei öffne und speichere sie zuerst in der aktuellsten Version des alten Vortragsmanager. Den Pfad zur bisher verwendeten Datei findest du in der Titelleiste der alten App. Deine Originaldatei bleibt beim Import unverändert.

## Sicherung und Geräteabgleich

Jedes Gerät arbeitet mit einer eigenen lokalen SQLite-Datenbank. Unter **Verwaltung → Programmeinstellungen** kannst du eine Sicherungsdatei exportieren oder wieder importieren.

Der optionale Geräteabgleich verbindet zwei geöffnete Apps direkt im selben privaten Netzwerk. Bei der Verbindung gibst du die IP-Adresse und den Verbindungscode des anderen Geräts ein. Nach der ersten Datenübernahme tauschen die Geräte Änderungen am gemeinsamen Datenbestand aus. Widersprüchliche Änderungen zeigt die App zur Klärung an.

## Kontakt und Lizenz

Fragen und Verbesserungsvorschläge sind per E-Mail willkommen. [vortragsmanager@thomas-ramm.de](mailto:vortragsmanager@thomas-ramm.de)

Die Lizenzdatei liegt im Repository. [LICENSE](LICENSE)
