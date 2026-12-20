using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class DashboardService
{
    internal async Task<IReadOnlyList<ExportSheet>> GetExportSheetsAsync(ExportKind kind, int year)
    {
        var status = await database.GetStatusAsync();
        if (status.DatabasePath is null || !status.HasDatabase)
            throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run<IReadOnlyList<ExportSheet>>(() =>
        {
            using var db = OpenExportDatabase(status.DatabasePath);
            var own = ReadParameter(db, "MeineVersammlung", -1);
            var day = ReadParameter(db, "Wochentag", 0);
            var today = GetWeekKey(DateTime.Today);
            return kind switch
            {
                ExportKind.Speakers => new[] { MakeSpeakerSheet(db, own, year) },
                ExportKind.Contacts => new[] { MakeSheet("Kontaktliste", ReadExportRows(db, """
                    SELECT i.Datum,c.Name,s.Name,i.IdVortrag,t.Thema,s.Telefon,s.Mobil,s.Mail,s.JwMail,
                        c.Koordinator,c.KoordinatorTelefon,c.KoordinatorMobil,c.KoordinatorMail,c.KoordinatorJw
                    FROM Invitation i LEFT JOIN Speaker s ON s.Id=i.IdAltester
                    LEFT JOIN Conregation c ON c.Id=COALESCE(s.IdConregation,i.IdConregation)
                    LEFT JOIN Talks t ON t.Nummer=i.IdVortrag
                    WHERE i.Status=1 AND i.Datum BETWEEN $from AND $to ORDER BY i.Datum,s.Name;
                    """, ["Datum","Versammlung","Redner","Nr.","Vortrag","Telefon","Mobil","Mail","JW Mail",
                        "Koordinator","Koordinator Telefon","Koordinator Mobil","Koordinator Mail","Koordinator JW"],
                    ("$from", GetWeekKey(new DateTime(year, 1, 1))), ("$to", GetWeekKey(new DateTime(year, 12, 31))))
                    .Where((row,index) => index == 0 || ExportDate(row[0], day)?.Year == year)
                    .Select((row,index) => index == 0 ? row : SetExportDate(row, 0, day)).ToArray()) },
                ExportKind.Talks => new[] { MakeSheet("Vorträge", ReadExportRows(db, """
                    SELECT t.Nummer,t.Thema,
                        (SELECT COUNT(DISTINCT s.Id) FROM Speaker_Vortrag st JOIN Speaker s ON s.Id=st.IdSpeaker
                         WHERE st.IdTalk=t.Nummer AND s.IdConregation=$own),
                        (SELECT COUNT(DISTINCT s.Id) FROM Speaker_Vortrag st JOIN Speaker s ON s.Id=st.IdSpeaker
                         JOIN Conregation c ON c.Id=s.IdConregation
                         WHERE st.IdTalk=t.Nummer AND c.Kreis=(SELECT Kreis FROM Conregation WHERE Id=$own)),
                        (SELECT MAX(i.Datum) FROM Invitation i WHERE i.IdVortrag=t.Nummer AND i.Status=1 AND i.Datum<$today)
                    FROM Talks t WHERE t.Nummer>0 ORDER BY t.Nummer;
                    """, ["Nummer","Thema","Redner eigene Versammlung","Redner eigener Kreis","Zuletzt bei uns gehalten"], ("$own", own), ("$today", today))
                    .Select((row,index) => index == 0 ? row : SetExportDate(row, 4, day)).ToArray()) },
                ExportKind.Data => new ExportSheet[] {
                    MakeSheet("Redner", ReadExportRows(db, """
                        SELECT c.Kreis,c.Name,s.Name,CASE WHEN COALESCE(s.Altester,0)=0 THEN 'X' ELSE '' END,
                            CASE WHEN COALESCE(s.Aktiv,1)<>0 THEN 'X' ELSE '' END,CASE WHEN COALESCE(s.Einladen,1)<>0 THEN 'X' ELSE '' END,
                            (SELECT MAX(i.Datum) FROM Invitation i WHERE i.IdAltester=s.Id AND i.Status=1 AND i.Datum<$today),
                            (SELECT group_concat(Nr, ', ') FROM (SELECT DISTINCT IdTalk AS Nr FROM Speaker_Vortrag WHERE IdSpeaker=s.Id ORDER BY IdTalk)),
                            s.Mail,s.JwMail,s.Telefon,s.Mobil,s.InfoPrivate,s.InfoPublic
                        FROM Speaker s LEFT JOIN Conregation c ON c.Id=s.IdConregation WHERE COALESCE(s.Name,'')<>'' AND c.Name<>'Unbekannt' ORDER BY c.Name,s.Name;
                        """, ["Kreis","Versammlung","Name","DAG","Aktiv","Einladen","Datum letzte Einladung","Vorträge",
                              "Mail","JwPub","Telefon","Mobil","Kommentar Privat","Kommentar Öffentlich"], ("$today", today))
                        .Select((row,index) => index == 0 ? row : SetExportDate(row, 6, day)).ToArray()),
                    MakeSheet("Koordinatoren", ReadExportCongregations(db, year)) },
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        });
    }

    private static ExportSheet MakeSpeakerSheet(SqliteConnection db, int own, int year)
    {
        var details = ReadExportRows(db, """
            SELECT c.Name,c.Kreis,c.Anschrift1,c.Anschrift2,c.Anreise,c.Zoom,c.Telefon,
                c.Koordinator,c.KoordinatorTelefon,c.KoordinatorMobil,c.KoordinatorMail,c.KoordinatorJw
            FROM Conregation c WHERE c.Id=$own;
            """, [], ("$own", own)).FirstOrDefault();
        var venue = details is null ? [] : new[] { details[1].Length > 0 ? $"{details[0]} ({details[1]})" : details[0] }
            .Concat(details[2..7]).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        var coordinator = details is null ? [] : details[7..].Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        var rows = new List<string[]> { new[] { "Versammlungsdaten", "", "Koordinatordaten" } };
        for (var index = 0; index < Math.Max(venue.Length, coordinator.Length); index++)
            rows.Add([venue.ElementAtOrDefault(index) ?? "", "", coordinator.ElementAtOrDefault(index) ?? ""]);
        rows.Add([]);
        var meetingHeading = rows.Count;
        rows.Add(["Zusammenkunftszeiten"]);
        var meetingTimes = ReadExportRows(db, """
            SELECT Jahr,Tag,Zeit FROM Conregation_Zusammenkunftszeiten
            WHERE IdConregation=$own AND Jahr<=$year ORDER BY Jahr DESC;
            """, [], ("$own", own), ("$year", year + 1));
        foreach (var meetingYear in new[] { year, year + 1 })
        {
            var time = meetingTimes.FirstOrDefault(row => int.TryParse(row[0], out var storedYear) && storedYear <= meetingYear);
            var day = time is not null && int.TryParse(time[1], out var storedDay) && storedDay is >= 0 and <= 6
                ? GermanCulture.DateTimeFormat.GetDayName((DayOfWeek)storedDay) : "";
            rows.Add([$"{meetingYear}: {string.Join(" ", new[] { day, time?[2] }.Where(value => !string.IsNullOrWhiteSpace(value)))}"]);
        }

        rows.Add([]);
        var speakerHeading = rows.Count;
        rows.Add(["Redner", "Telefonnummer", "Vorträge"]);
        var speakers = ReadExportRows(db, """
            SELECT s.Name,s.Telefon,s.Mobil,s.InfoPublic,
                (SELECT group_concat(Nr, ', ') FROM (SELECT DISTINCT IdTalk AS Nr FROM Speaker_Vortrag WHERE IdSpeaker=s.Id AND IdTalk>0 ORDER BY IdTalk)),
                COALESCE(s.Altester,0)
            FROM Speaker s WHERE s.IdConregation=$own AND COALESCE(s.Aktiv,1)<>0 AND s.Name<>'Unbekannt' ORDER BY s.Name;
            """, [], ("$own", own));
        foreach (var speaker in speakers)
        {
            var name = speaker[0] + (speaker[5] == "0" ? " #" : "");
            if (speaker[3].Length > 0) name += "\n" + speaker[3];
            var phones = string.Join("\n", new[] { speaker[1], speaker[2] }.Where(text => text.Length > 0).Distinct());
            rows.Add([name, phones, speaker[4]]);
        }
        rows.Add([]);
        if (speakers.Any(speaker => speaker[5] == "0")) rows.Add(["# Dienstamtgehilfe"]);
        rows.Add([$"Stand: {DateTime.Today.ToString("d. MMMM yyyy", GermanCulture)}"]);
        return new ExportSheet("Redner", rows, [33, 25, 33], new(meetingHeading, speakerHeading, speakers.Count));
    }


    private static IReadOnlyList<string[]> ReadExportCongregations(SqliteConnection db, int year)
    {
        var rows = ReadExportRows(db, """
            SELECT c.Kreis,c.Name,c.Anschrift1,c.Anschrift2,c.Anreise,
                (SELECT (CASE z.Tag WHEN 0 THEN 'Sonntag' WHEN 1 THEN 'Montag' WHEN 2 THEN 'Dienstag'
                    WHEN 3 THEN 'Mittwoch' WHEN 4 THEN 'Donnerstag' WHEN 5 THEN 'Freitag' WHEN 6 THEN 'Samstag' END)||' '||z.Zeit
                    FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=c.Id AND z.Jahr<=$year ORDER BY z.Jahr DESC LIMIT 1),
                c.Telefon,c.Zoom,c.Entfernung,c.Koordinator,c.KoordinatorTelefon,c.KoordinatorMobil,c.KoordinatorMail,c.KoordinatorJw
            FROM Conregation c WHERE c.Name<>'Unbekannt' ORDER BY c.Kreis,c.Name;
            """, ["Kreis","Versammlung","Strasse","Plz Ort","Anreise","Zeit","Telefon Saal","Zoom","Entfernung",
                  "Koordinator","Telefon","Mobil","Mail","JwPub"], ("$year", year));
        // Der Import im bisherigen Programm liest die Koordinatoren ab Zeile 3.
        rows.Insert(0, ["Versammlung","","","","","","","","","Koordinator","","","",""]);
        return rows;
    }


    internal async Task<(string Congregation, PosterWeek[] Weeks)> GetPosterWeeksAsync(DateTime start, int count)
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase || status.DatabasePath is null)
            throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() =>
        {
            using var db = OpenExportDatabase(status.DatabasePath);
            var day = ReadParameter(db, "Wochentag", 0);
            var first = GetMeetingDate(GetWeekKey(start), day) < start.Date ? start.AddDays(7) : start;
            var own = ReadParameter(db, "MeineVersammlung", -1);
            var congregation = ReadExportRows(db, "SELECT Name FROM Conregation WHERE Id=$own;", [], ("$own", own)).FirstOrDefault()?[0] ?? "";
            var weeks = Enumerable.Range(0, count).Select(index =>
            {
                var week = GetWeekKey(first.AddDays(index * 7));
                var incoming = ReadExportRows(db, """
                    SELECT COALESCE(CAST(i.IdVortrag AS TEXT)||' · ','')||COALESCE(t.Thema,''),s.Name,c.Name
                    FROM Invitation i LEFT JOIN Speaker s ON s.Id=i.IdAltester LEFT JOIN Conregation c ON c.Id=s.IdConregation
                    LEFT JOIN Talks t ON t.Nummer=i.IdVortrag WHERE i.Datum=$week AND i.Status=1
                    UNION ALL
                    SELECT COALESCE(e.Name,'Ereignis')||COALESCE(' · '||NULLIF(t.Thema,''),''),e.Vortragender,e.Thema
                    FROM Events e LEFT JOIN Talks t ON t.Nummer=e.IdVortrag WHERE e.Datum=$week;
                    """, [], ("$week", week));
                var away = ReadExportRows(db, """
                    SELECT s.Name,c.Name,o.IdTalk FROM Outside o LEFT JOIN Speaker s ON s.Id=o.IdSpeaker
                    LEFT JOIN Conregation c ON c.Id=o.IdConregation WHERE o.Datum=$week AND COALESCE(o.Reason,0)=0 ORDER BY s.Name,c.Name;
                    """, [], ("$week", week));
                return new PosterWeek(week, GetMeetingDate(week, day), incoming, away);
            }).ToArray();
            return (congregation, weeks);
        });
    }

    private static SqliteConnection OpenExportDatabase(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static List<string[]> ReadExportRows(SqliteConnection db, string sql, string[] headings, params (string Name, int Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<string[]>();
        if (headings.Length > 0) rows.Add(headings);
        while (reader.Read()) rows.Add(Enumerable.Range(0, reader.FieldCount)
            .Select(index => reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "").ToArray());
        return rows;
    }

    private static ExportSheet MakeSheet(string name, IReadOnlyList<string[]> rows) =>
        new(name, rows, rows[0].Select((heading,index) => Math.Clamp(rows.Max(row => row[index].Length) + 2, Math.Min(heading.Length + 2, 70), 70)).ToArray());

    private static DateTime? ExportDate(string value, int day) =>
        int.TryParse(value, out var week) && week / 100 is > 1 and < 9999 && week % 100 is >= 1 and <= 53 ? GetMeetingDate(week, day) : null;

    private static string[] SetExportDate(string[] row, int column, int day)
    {
        row[column] = ExportDate(row[column], day)?.ToString("dd.MM.yyyy", GermanCulture) ?? "";
        return row;
    }
}

internal enum ExportKind { Poster, Speakers, Contacts, Talks, Data }
internal sealed record PosterWeek(int Key, DateTime Date, IReadOnlyList<string[]> Incoming, IReadOnlyList<string[]> Away);
