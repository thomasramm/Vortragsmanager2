---
title: Datenschutz
description: Datenverarbeitung in Vortragsmanager DeLuxe 2.
permalink: /datenschutz/
---

Diese Informationen gelten für die App Vortragsmanager DeLuxe 2. Fragen zum Datenschutz kannst du an Thomas Ramm richten. [vortragsmanager@thomas-ramm.de](mailto:vortragsmanager@thomas-ramm.de)

## Planung auf deinem Gerät

Die App speichert deine Planung in einer lokalen SQLite-Datenbank. Je nach Eingabe oder Import enthält sie Namen, Kontaktdaten, Fotos, Versammlungszuordnungen, Vortrags- und Abwesenheitstermine, Notizen sowie Inhalte aus E-Mail-Entwürfen und der Aktivitätshistorie. Die App verwendet diese Daten für die Vortragsplanung und die von dir gewählten Funktionen.

## Übertragung und Weitergabe

- Beim optionalen Geräteabgleich überträgt die App die Datenbank oder Änderungen direkt an das gekoppelte Gerät im privaten Netzwerk. Die Verbindung wird über einen Verbindungscode eingerichtet und die Übertragung ist verschlüsselt.
- Wenn du Sicherungen oder Listen exportierst, speichert die App die Daten am gewählten Ziel. E-Mail-Entwürfe können Empfängeradressen, Betreff und Nachrichtentext enthalten. Du kannst den Entwurf in die Zwischenablage kopieren und in deinem E-Mail-Programm weiterverwenden.
- Für den Abruf des öffentlichen Vortragskatalogs und des Changelogs greift die App auf GitHub zu. Die Anfragen enthalten keine Inhalte deiner Planungsdatenbank. Beim Abruf erhält GitHub technisch bedingt die IP-Adresse der Verbindung. [Datenschutzerklärung von GitHub](https://docs.github.com/de/site-policy/privacy-policies/github-general-privacy-statement)

## Daten löschen

Unter **Verwaltung → Programmeinstellungen → Datenbank löschen** kannst du deine lokale Planungsdatenbank entfernen. Exportierte Dateien und Kopien auf anderen Geräten kannst du am jeweiligen Speicherort löschen.
