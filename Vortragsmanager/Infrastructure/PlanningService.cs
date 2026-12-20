using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed class PlanningService(LegacyDatabaseImporter database)
{
    public async Task<IReadOnlyList<SpeakerChoice>> GetSpeakersAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT s.Id, s.Name, c.Name FROM Speaker s LEFT JOIN Conregation c ON c.Id=s.IdConregation WHERE COALESCE(s.Aktiv,1)<>0 AND COALESCE(s.Einladen,1)<>0 ORDER BY s.Name;";
            using var reader = command.ExecuteReader();
            var values = new List<SpeakerChoice>();
            while (reader.Read())
            {
                var name = reader.IsDBNull(1) ? "Unbekannter Redner" : reader.GetString(1);
                var congregation = reader.IsDBNull(2) ? "" : reader.GetString(2);
                values.Add(new SpeakerChoice(reader.GetInt32(0), string.IsNullOrWhiteSpace(congregation) ? name : $"{name} · {congregation}"));
            }
            return (IReadOnlyList<SpeakerChoice>)values;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<CongregationChoice>> GetCongregationsAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name,COALESCE(Koordinator,''),COALESCE(KoordinatorMail,''),COALESCE(KoordinatorJw,'') FROM Conregation ORDER BY Name;";
            using var reader = command.ExecuteReader();
            var values = new List<CongregationChoice>();
            while (reader.Read()) values.Add(new CongregationChoice(reader.GetInt32(0), reader.IsDBNull(1) ? "Unbekannte Versammlung" : reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            return (IReadOnlyList<CongregationChoice>)values;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<SpeakerChoice>> GetSpeakersAsync(int congregationId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name FROM Speaker WHERE IdConregation=$congregation AND COALESCE(Aktiv,1)<>0 ORDER BY Name;";
            command.Parameters.AddWithValue("$congregation", congregationId);
            using var reader = command.ExecuteReader();
            var values = new List<SpeakerChoice>();
            while (reader.Read()) values.Add(new SpeakerChoice(reader.GetInt32(0), reader.IsDBNull(1) ? "Unbekannter Redner" : reader.GetString(1)));
            return (IReadOnlyList<SpeakerChoice>)values;
        }, cancellationToken);
    }

    public async Task MoveAssignmentAsync(PlanAssignment assignment, int targetWeek, bool swap, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => MoveAssignment(status.DatabasePath, assignment, targetWeek, swap, cancellationToken), cancellationToken);
    }

    public async Task<string> CreateReminderMailAsync(PlanAssignment assignment, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() => ReadReminderMail(status.DatabasePath, assignment, cancellationToken), cancellationToken);
    }

    public async Task MarkReminderSentAsync(PlanAssignment assignment, string mailText, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => SaveReminderSent(status.DatabasePath, assignment, mailText, cancellationToken), cancellationToken);
    }

    public async Task SaveEventAsync(PlanCalendarEntry? previous, int weekKey, int type, string name, string topic, string speakerName, int? talkId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => SaveEvent(status.DatabasePath, previous, weekKey, type, name, topic, speakerName, talkId, cancellationToken), cancellationToken);
    }

    public async Task DeleteEventAsync(PlanCalendarEntry entry, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => SaveEvent(status.DatabasePath, entry, entry.WeekKey, 0, "", "", "", null, cancellationToken, delete: true), cancellationToken);
    }

    public async Task<SpeakerChoice?> GetSpeakerAsync(int speakerId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return null;
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT s.Id,s.Name,c.Name FROM Speaker s LEFT JOIN Conregation c ON c.Id=s.IdConregation WHERE s.Id=$id;";
            command.Parameters.AddWithValue("$id", speakerId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            var name = reader.IsDBNull(1) ? "Unbekannter Redner" : reader.GetString(1);
            var congregation = reader.IsDBNull(2) ? "" : reader.GetString(2);
            return new SpeakerChoice(speakerId, string.IsNullOrWhiteSpace(congregation) ? name : $"{name} · {congregation}");
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TalkChoice>> GetTalksAsync(int speakerId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT t.Nummer, t.Thema FROM Talks t JOIN Speaker_Vortrag sv ON sv.IdTalk=t.Nummer WHERE sv.IdSpeaker=$speaker AND {TalkCatalogService.ActiveSql} ORDER BY t.Nummer;";
            command.Parameters.AddWithValue("$speaker", speakerId);
            using var reader = command.ExecuteReader();
            var values = new List<TalkChoice>();
            while (reader.Read()) values.Add(new TalkChoice(reader.GetInt32(0), reader.IsDBNull(1) ? "" : reader.GetString(1)));
            return (IReadOnlyList<TalkChoice>)values;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<TalkChoice>> GetAllTalksAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath); using var command = connection.CreateCommand();
            command.CommandText = $"SELECT t.Nummer,t.Thema FROM Talks t WHERE {TalkCatalogService.ActiveSql} ORDER BY t.Nummer;";
            using var reader = command.ExecuteReader(); var values = new List<TalkChoice>();
            while (reader.Read()) values.Add(new TalkChoice(reader.GetInt32(0), reader.IsDBNull(1) ? "" : reader.GetString(1)));
            return (IReadOnlyList<TalkChoice>)values;
        }, cancellationToken);
    }

    public async Task AssignAsync(int weekKey, int speakerId, int talkId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => SaveAssignment(status.DatabasePath, weekKey, speakerId, talkId, cancellationToken), cancellationToken);
    }

    public async Task<PlanAssignment?> GetAssignmentAsync(int weekKey, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return null;
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT IdAltester,IdVortrag,IdConregation FROM Invitation WHERE Datum=$week AND Status=1 LIMIT 1;";
            command.Parameters.AddWithValue("$week", weekKey);
            using var reader = command.ExecuteReader();
            return reader.Read() ? new PlanAssignment(weekKey, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
        }, cancellationToken);
    }

    public async Task UpdateAssignmentAsync(PlanAssignment previous, int speakerId, int talkId, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => ChangeAssignment(status.DatabasePath, previous, speakerId, talkId, false, cancellationToken), cancellationToken);
    }

    public async Task DeleteAssignmentAsync(PlanAssignment previous, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        await Task.Run(() => ChangeAssignment(status.DatabasePath, previous, previous.SpeakerId, previous.TalkId, true, cancellationToken), cancellationToken);
    }

    private static void MoveAssignment(string path, PlanAssignment assignment, int targetWeek, bool swap, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (targetWeek == assignment.WeekKey) return;
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();
        var source = ReadAssignment(connection, transaction, assignment.WeekKey) ?? throw new InvalidOperationException("Der Planeintrag wurde zwischenzeitlich geändert.");
        if (source.SpeakerId != assignment.SpeakerId || source.TalkId != assignment.TalkId)
            throw new InvalidOperationException("Der Planeintrag wurde zwischenzeitlich geändert.");
        var target = ReadAssignment(connection, transaction, targetWeek);
        using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction; pending.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week AND COALESCE(Status,0)<>1 LIMIT 1;"; pending.Parameters.AddWithValue("$week", targetWeek);
            if (pending.ExecuteScalar() is not null) throw new InvalidOperationException("Am Zieldatum liegt eine offene Redneranfrage. Diese Buchung kann nicht verschoben werden.");
        }
        if (target is not null && !swap) throw new InvalidOperationException("Für das Zieldatum ist bereits eine Buchung vorhanden.");
        if (swap && target is null) throw new InvalidOperationException("Am Zieldatum gibt es keine Buchung zum Tauschen.");
        EnsureNoEvent(connection, transaction, targetWeek);
        EnsureNoEvent(connection, transaction, assignment.WeekKey);

        var cancellations = new List<PersonWeek> { new(source.SpeakerId, source.WeekKey) };
        if (target is not null) cancellations.Add(new(target.SpeakerId, target.WeekKey));
        var before = PlanningHistory.Capture(connection, transaction, new[] { source.WeekKey, targetWeek }, cancellations: cancellations);
        DeleteWeekAssignment(connection, transaction, source);
        if (target is not null) DeleteWeekAssignment(connection, transaction, target);
        var movedSource = source with { WeekKey = targetWeek };
        InsertWeekAssignment(connection, transaction, movedSource);
        if (target is not null) InsertWeekAssignment(connection, transaction, target with { WeekKey = assignment.WeekKey });

        var note = target is null ? "Buchung verschoben" : "Buchungen getauscht";
        PlanningHistory.Record(connection, transaction, before, new(12, note, targetWeek, source.SpeakerId, source.TalkId, source.CongregationId));
        transaction.Commit();
    }

    private static PlanAssignment? ReadAssignment(SqliteConnection connection, SqliteTransaction transaction, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT IdAltester,IdVortrag,IdConregation FROM Invitation WHERE Datum=$week AND Status=1 LIMIT 1;";
        command.Parameters.AddWithValue("$week", week);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new PlanAssignment(week, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
    }

    private static void EnsureNoEvent(SqliteConnection connection, SqliteTransaction transaction, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM Events WHERE Datum=$week LIMIT 1;"; command.Parameters.AddWithValue("$week", week);
        if (command.ExecuteScalar() is not null) throw new InvalidOperationException("In einer der betroffenen Wochen ist ein Ereignis eingetragen. Es kann nicht mit einer Buchung verschoben oder getauscht werden.");
    }

    private static void DeleteWeekAssignment(SqliteConnection connection, SqliteTransaction transaction, PlanAssignment assignment)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND IdVortrag=$talk AND Status=1;";
            command.Parameters.AddWithValue("$week", assignment.WeekKey); command.Parameters.AddWithValue("$speaker", assignment.SpeakerId); command.Parameters.AddWithValue("$talk", assignment.TalkId);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Eine Buchung wurde zwischenzeitlich geändert.");
        }
        using var cancel = connection.CreateCommand(); cancel.Transaction = transaction;
        cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,1);";
        cancel.Parameters.AddWithValue("$week", assignment.WeekKey); cancel.Parameters.AddWithValue("$speaker", assignment.SpeakerId); cancel.ExecuteNonQuery();
    }

    private static void InsertWeekAssignment(SqliteConnection connection, SqliteTransaction transaction, PlanAssignment assignment)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,$status,$date,'',0);";
        command.Parameters.AddWithValue("$speaker", assignment.SpeakerId); command.Parameters.AddWithValue("$talk", assignment.TalkId); command.Parameters.AddWithValue("$congregation", assignment.CongregationId); command.Parameters.AddWithValue("$week", assignment.WeekKey); command.Parameters.AddWithValue("$status", 1); command.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); command.ExecuteNonQuery();
    }

    private static void AddActivity(SqliteConnection connection, SqliteTransaction transaction, PlanAssignment assignment, int type, string details, string mail)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails) SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,$type,$object,'',$mail FROM Activity;";
        command.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); command.Parameters.AddWithValue("$congregation", assignment.CongregationId); command.Parameters.AddWithValue("$speaker", assignment.SpeakerId); command.Parameters.AddWithValue("$talk", assignment.TalkId); command.Parameters.AddWithValue("$week", assignment.WeekKey); command.Parameters.AddWithValue("$type", type); command.Parameters.AddWithValue("$object", details); command.Parameters.AddWithValue("$mail", mail); command.ExecuteNonQuery();
    }

    private static string ReadReminderMail(string path, PlanAssignment assignment, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(s.Name,''),COALESCE(s.Mail,''),COALESCE(s.JwMail,''),COALESCE(c.Name,''),COALESCE(c.Kreis,0),
                   COALESCE(c.Koordinator,''),COALESCE(c.KoordinatorMail,''),COALESCE(c.KoordinatorJw,''),COALESCE(c.Telefon,''),COALESCE(c.Anreise,''),COALESCE(c.Zoom,''),
                   COALESCE(t.Nummer,0),COALESCE(t.Thema,''),COALESCE((SELECT Inhalt FROM Templates WHERE Id=8 LIMIT 1),''),COALESCE((SELECT Inhalt FROM Templates WHERE Id=100 LIMIT 1),'')
            FROM Invitation i JOIN Speaker s ON s.Id=i.IdAltester LEFT JOIN Conregation c ON c.Id=i.IdConregation
            LEFT JOIN Talks t ON t.Nummer=i.IdVortrag WHERE i.Datum=$week AND i.IdAltester=$speaker AND i.IdVortrag=$talk AND i.Status=1 LIMIT 1;
            """;
        command.Parameters.AddWithValue("$week", assignment.WeekKey); command.Parameters.AddWithValue("$speaker", assignment.SpeakerId); command.Parameters.AddWithValue("$talk", assignment.TalkId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Der Planeintrag wurde nicht gefunden.");
        var name = reader.GetString(0); var mail = string.IsNullOrWhiteSpace(reader.GetString(2)) ? reader.GetString(1) : reader.GetString(2);
        var congregation = reader.GetString(3); var coordinator = reader.GetString(5);
        var coordinatorMail = string.IsNullOrWhiteSpace(reader.GetString(7)) ? reader.GetString(6) : reader.GetString(7);
        if (string.IsNullOrWhiteSpace(mail) || mail == "unbekannt") { name = coordinator; mail = coordinatorMail; }
        if (string.IsNullOrWhiteSpace(mail)) mail = "unbekannt";
        var template = reader.GetString(13);
        template = MailTemplates.Resolve(8, template);
        var signature = reader.GetString(14);
        var date = GetMeetingDate(assignment.WeekKey, ReadMeetingDay(connection)).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
        return template.Replace("{MailEmpfänger}", mail).Replace("{MailName}", name).Replace("{Datum}", date)
            .Replace("{Redner}", reader.GetString(0)).Replace("{Vortrag}", $"{reader.GetInt32(11)} {reader.GetString(12)}")
            .Replace("{Signatur}", signature).Replace("{Versammlung}", congregation).Replace("{Kreis}", reader.GetInt32(4).ToString(System.Globalization.CultureInfo.GetCultureInfo("de-DE")))
            .Replace("{Koordinator Name}", coordinator).Replace("{Koordinator Mail}", coordinatorMail).Replace("{Versammlung Telefon}", reader.GetString(8))
            .Replace("{Versammlung Anreise}", reader.GetString(9)).Replace("{Versammlung Zoom}", reader.GetString(10));
    }

    private static int ReadMeetingDay(SqliteConnection connection)
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Wert FROM Parameter WHERE Name='Wochentag' LIMIT 1;";
        return int.TryParse(Convert.ToString(command.ExecuteScalar()), out var day) ? day : 0;
    }

    private static DateTime GetMeetingDate(int weekKey, int meetingDay)
    {
        var year = weekKey / 100; var week = weekKey % 100;
        var firstMonday = new DateTime(year, 1, 1); firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        return firstMonday.AddDays((week - 1) * 7 + (meetingDay == 0 ? 6 : meetingDay - 1));
    }

    private static void SaveReminderSent(string path, PlanAssignment assignment, string mailText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); using var connection = Open(path); using var transaction = connection.BeginTransaction();
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction; update.CommandText = "UPDATE Invitation SET ErinnerungsmailGesendet=1 WHERE Datum=$week AND IdAltester=$speaker AND IdVortrag=$talk AND Status=1;";
            update.Parameters.AddWithValue("$week", assignment.WeekKey); update.Parameters.AddWithValue("$speaker", assignment.SpeakerId); update.Parameters.AddWithValue("$talk", assignment.TalkId);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("Der Planeintrag wurde zwischenzeitlich geändert.");
        }
        var payload = JsonSerializer.Serialize(new { Week = assignment.WeekKey, SpeakerId = assignment.SpeakerId, TalkId = assignment.TalkId, CongregationId = assignment.CongregationId, Status = 1, ReminderSent = true, Activity = new { Type = 9, Mails = mailText } });
        AppendChange(connection, transaction, GetEntityId(connection, transaction, "Invitation", $"{assignment.WeekKey}:{assignment.SpeakerId}:{assignment.TalkId}"), "Upsert", payload);
        AddActivity(connection, transaction, assignment, 9, "Erinnerungsmail erstellt", mailText);
        transaction.Commit();
    }

    private static void SaveEvent(string path, PlanCalendarEntry? previous, int weekKey, int type, string name, string topic, string speakerName, int? talkId, CancellationToken token, bool delete = false)
    {
        token.ThrowIfCancellationRequested(); using var connection = Open(path); using var transaction = connection.BeginTransaction();
        var before = PlanningHistory.Capture(connection, transaction, new[] { previous?.WeekKey ?? weekKey, weekKey });
        if (previous is null && !delete)
        {
            using var check = connection.CreateCommand(); check.Transaction = transaction; check.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week UNION ALL SELECT 1 FROM Events WHERE Datum=$week LIMIT 1;"; check.Parameters.AddWithValue("$week", weekKey);
            if (check.ExecuteScalar() is not null) throw new InvalidOperationException("Für diese Woche ist bereits eine Buchung oder ein Ereignis vorhanden.");
        }
        if (previous is not null)
        {
            using var remove = connection.CreateCommand(); remove.Transaction = transaction;
            remove.CommandText = "DELETE FROM Events WHERE Datum=$week AND Typ=$type AND Name=$name AND Thema=$topic AND VORTRAGENDER=$speaker AND (IdVortrag=$talk OR (IdVortrag IS NULL AND $talk IS NULL));";
            remove.Parameters.AddWithValue("$week", previous.WeekKey); remove.Parameters.AddWithValue("$type", previous.EventType ?? 0); remove.Parameters.AddWithValue("$name", previous.EventName ?? ""); remove.Parameters.AddWithValue("$topic", previous.EventTopic ?? ""); remove.Parameters.AddWithValue("$speaker", previous.EventSpeaker ?? ""); remove.Parameters.AddWithValue("$talk", previous.TalkId is null ? DBNull.Value : previous.TalkId.Value);
            if (remove.ExecuteNonQuery() == 0) throw new InvalidOperationException("Das Ereignis wurde zwischenzeitlich geändert.");
        }
        var activityType = delete ? 13 : previous is null ? 14 : 15;
        if (!delete)
        {
            using var insert = connection.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Events(Typ,Name,Thema,VORTRAGENDER,Datum,IdVortrag) VALUES($type,$name,$topic,$speaker,$week,$talk);";
            insert.Parameters.AddWithValue("$type", type); insert.Parameters.AddWithValue("$name", name); insert.Parameters.AddWithValue("$topic", topic); insert.Parameters.AddWithValue("$speaker", speakerName); insert.Parameters.AddWithValue("$week", weekKey); insert.Parameters.AddWithValue("$talk", talkId is null ? DBNull.Value : talkId.Value); insert.ExecuteNonQuery();
        }
        var label = delete ? "Ereignis gelöscht" : previous is null ? "Ereignis angelegt" : "Ereignis geändert";
        PlanningHistory.Record(connection, transaction, before, new(activityType, label + ": " + (delete ? previous?.EventName : name), weekKey));
        transaction.Commit();
    }


    private static void ChangeAssignment(string path, PlanAssignment previous, int speakerId, int talkId, bool delete, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();
        var before = PlanningHistory.Capture(connection, transaction, new[] { previous.WeekKey },
            cancellations: new[] { new PersonWeek(previous.SpeakerId, previous.WeekKey) });
        int oldCongregation;
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT IdConregation FROM Invitation WHERE Datum=$week AND IdAltester=$oldSpeaker AND IdVortrag=$oldTalk AND Status=1 LIMIT 1;";
            check.Parameters.AddWithValue("$week", previous.WeekKey); check.Parameters.AddWithValue("$oldSpeaker", previous.SpeakerId); check.Parameters.AddWithValue("$oldTalk", previous.TalkId);
            oldCongregation = Convert.ToInt32(check.ExecuteScalar() ?? throw new InvalidOperationException("Der Planeintrag wurde zwischenzeitlich geändert."));
        }
        int newCongregation = oldCongregation;
        if (!delete)
        {
            using var getSpeaker = connection.CreateCommand(); getSpeaker.Transaction = transaction;
            getSpeaker.CommandText = "SELECT IdConregation FROM Speaker WHERE Id=$speaker;"; getSpeaker.Parameters.AddWithValue("$speaker", speakerId);
            newCongregation = Convert.ToInt32(getSpeaker.ExecuteScalar() ?? throw new InvalidOperationException("Der Redner wurde nicht gefunden."));
            using var conflict = connection.CreateCommand(); conflict.Transaction = transaction;
            conflict.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week AND Status=1 AND NOT (IdAltester=$oldSpeaker AND IdVortrag=$oldTalk) LIMIT 1;";
            conflict.Parameters.AddWithValue("$week", previous.WeekKey); conflict.Parameters.AddWithValue("$oldSpeaker", previous.SpeakerId); conflict.Parameters.AddWithValue("$oldTalk", previous.TalkId);
            if (conflict.ExecuteScalar() is not null) throw new InvalidOperationException("Für diese Woche gibt es inzwischen einen weiteren Planeintrag.");
        }
        using (var remove = connection.CreateCommand())
        {
            remove.Transaction = transaction;
            remove.CommandText = "DELETE FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND IdVortrag=$talk AND Status=1;";
            remove.Parameters.AddWithValue("$week", previous.WeekKey); remove.Parameters.AddWithValue("$speaker", previous.SpeakerId); remove.Parameters.AddWithValue("$talk", previous.TalkId);
            if (remove.ExecuteNonQuery() != 1) throw new InvalidOperationException("Der Planeintrag wurde zwischenzeitlich geändert.");
        }
        if (delete)
        {
            using var cancel = connection.CreateCommand(); cancel.Transaction = transaction;
            cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,1);";
            cancel.Parameters.AddWithValue("$week", previous.WeekKey); cancel.Parameters.AddWithValue("$speaker", previous.SpeakerId); cancel.ExecuteNonQuery();
        }
        else
        {
            using var cancel = connection.CreateCommand(); cancel.Transaction = transaction;
            cancel.CommandText = "INSERT INTO Cancelation(Datum,IdSpeaker,IdLastStatus) VALUES($week,$speaker,1);";
            cancel.Parameters.AddWithValue("$week", previous.WeekKey); cancel.Parameters.AddWithValue("$speaker", previous.SpeakerId); cancel.ExecuteNonQuery();
            using var insert = connection.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,1,$date,'',0);";
            insert.Parameters.AddWithValue("$speaker", speakerId); insert.Parameters.AddWithValue("$talk", talkId); insert.Parameters.AddWithValue("$congregation", newCongregation); insert.Parameters.AddWithValue("$week", previous.WeekKey); insert.Parameters.AddWithValue("$date", DateTime.Now.ToString("O")); insert.ExecuteNonQuery();
        }
        PlanningHistory.Record(connection, transaction, before, new(delete ? 11 : 10,
            delete ? "Buchung gelöscht" : "Buchung geändert", previous.WeekKey,
            delete ? previous.SpeakerId : speakerId, delete ? previous.TalkId : talkId, delete ? oldCongregation : newCongregation));
        transaction.Commit();
    }

    private static void AppendChange(SqliteConnection connection, SqliteTransaction transaction, string entityId, string operation, string payload)
    {
        using var journal = connection.CreateCommand(); journal.Transaction = transaction;
        var sequence = long.Parse(GetMetadata(connection, transaction, "NextSyncSequence") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        journal.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$device,$sequence,'Invitation',$entityId,$operation,$payload,$created); UPDATE AppMetadata SET Value=CAST($sequence+1 AS TEXT) WHERE [Key]='NextSyncSequence';";
        journal.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); journal.Parameters.AddWithValue("$device", GetMetadata(connection, transaction, "DeviceId")); journal.Parameters.AddWithValue("$sequence", sequence); journal.Parameters.AddWithValue("$entityId", entityId); journal.Parameters.AddWithValue("$operation", operation); journal.Parameters.AddWithValue("$payload", payload); journal.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O")); journal.ExecuteNonQuery();
    }

    private static void SaveAssignment(string path, int week, int speakerId, int talkId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();
        var before = PlanningHistory.Capture(connection, transaction, new[] { week });
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week UNION ALL SELECT 1 FROM Events WHERE Datum=$week LIMIT 1;";
            check.Parameters.AddWithValue("$week", week);
            if (check.ExecuteScalar() is not null) throw new InvalidOperationException("Für diese Woche ist bereits ein Eintrag oder eine Anfrage vorhanden.");
        }
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM Invitation WHERE Datum=$week AND IdAltester=$speaker AND Status=1 UNION ALL SELECT 1 FROM Outside WHERE Datum=$week AND IdSpeaker=$speaker UNION ALL SELECT 1 FROM Abwesenheiten WHERE Datum=$week AND PersonId=$speaker LIMIT 1;";
            check.Parameters.AddWithValue("$week", week);
            check.Parameters.AddWithValue("$speaker", speakerId);
            if (check.ExecuteScalar() is not null) throw new InvalidOperationException("Dieser Redner ist in der gewählten Woche bereits verplant oder abwesend.");
        }

        int congregationId;
        using (var speaker = connection.CreateCommand())
        {
            speaker.Transaction = transaction;
            speaker.CommandText = "SELECT IdConregation FROM Speaker WHERE Id=$speaker;";
            speaker.Parameters.AddWithValue("$speaker", speakerId);
            congregationId = Convert.ToInt32(speaker.ExecuteScalar() ?? throw new InvalidOperationException("Der Redner wurde nicht gefunden."));
        }
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet) VALUES($speaker,$talk,$congregation,$week,1,$date,'',0);";
            insert.Parameters.AddWithValue("$speaker", speakerId);
            insert.Parameters.AddWithValue("$talk", talkId);
            insert.Parameters.AddWithValue("$congregation", congregationId);
            insert.Parameters.AddWithValue("$week", week);
            insert.Parameters.AddWithValue("$date", DateTime.Now.ToString("O"));
            insert.ExecuteNonQuery();
        }

        PlanningHistory.Record(connection, transaction, before, new(8, "Buchung eingetragen", week, speakerId, talkId, congregationId));
        transaction.Commit();
    }

    private static string GetEntityId(SqliteConnection connection, SqliteTransaction transaction, string type, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EntityId FROM SyncEntityIdentity WHERE EntityType=$type AND EntityKey=$key;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$key", key);
        var existing = command.ExecuteScalar() as string;
        if (existing is not null) return existing;
        var dataset = GetMetadata(connection, transaction, "DatasetId") ?? "unknown";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{dataset}|{type}|{key}"));
        var id = new Guid(bytes.AsSpan(0, 16)).ToString("D");
        command.CommandText = "INSERT INTO SyncEntityIdentity(EntityType,EntityKey,EntityId) VALUES($type,$key,$id);";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return id;
    }

    private static string? GetMetadata(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Value FROM AppMetadata WHERE [Key]=$key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }
}

public sealed record SpeakerChoice(int Id, string DisplayName);
public sealed record TalkChoice(int Id, string Title)
{
    public string DisplayLabel => $"{Id} · {Title}";
}
public sealed record PlanAssignment(int WeekKey, int SpeakerId, int TalkId, int CongregationId);
