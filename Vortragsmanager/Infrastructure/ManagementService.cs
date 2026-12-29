using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ManagementService(LegacyDatabaseImporter database)
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<IReadOnlyList<ManagedSpeaker>> GetOwnSpeakersAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var ownId = int.TryParse(Parameter(connection, "MeineVersammlung"), out var id) ? id : -1;
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Name FROM Speaker WHERE IdConregation=$id ORDER BY Name;";
            command.Parameters.AddWithValue("$id", ownId);
            using var reader = command.ExecuteReader();
            var result = new List<ManagedSpeaker>();
            while (reader.Read()) result.Add(new ManagedSpeaker(reader.GetInt32(0), reader.IsDBNull(1) ? "Redner" : reader.GetString(1)));
            return (IReadOnlyList<ManagedSpeaker>)result;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ManagedAbsence>> GetAbsenceScheduleAsync(int speakerId, DateTime from, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            var day = AbsenceMeetingDay(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT a.Datum,
                    EXISTS(SELECT 1 FROM Aufgaben_Kalender k JOIN Aufgaben p ON p.Id=k.VorsitzId
                        WHERE k.Datum=a.Datum AND p.SpeakerId=a.PersonId) AS ChairConflict,
                    EXISTS(SELECT 1 FROM Aufgaben_Kalender k JOIN Aufgaben p ON p.Id=k.LeserId
                        WHERE k.Datum=a.Datum AND p.SpeakerId=a.PersonId) AS ReaderConflict,
                    NULL AS Destination, NULL AS Talk, $meetingDay AS MeetingDay, 'Abwesenheit' AS Kind
                FROM Abwesenheiten a WHERE a.PersonId=$speaker
                UNION ALL
                SELECT i.Datum, 0, 0, NULL, i.IdVortrag, $meetingDay, 'Vortrag in eigener Versammlung'
                FROM Invitation i WHERE i.IdAltester=$speaker AND i.Status=1 AND i.Datum>=$firstWeek
                UNION ALL
                SELECT o.Datum, 0, 0, NULL, NULL, $meetingDay, 'Abwesenheit (Altbestand)'
                FROM Outside o WHERE o.IdSpeaker=$speaker AND o.Reason=1 AND o.Datum>=$firstWeek
                UNION ALL
                SELECT o.Datum, 0, 0, COALESCE(NULLIF(c.Name,''),'Unbekannte Versammlung'), o.IdTalk,
                    COALESCE((SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation
                                AND z.Jahr<=o.Datum/100 ORDER BY z.Jahr DESC LIMIT 1),
                             (SELECT z.Tag FROM Conregation_Zusammenkunftszeiten z WHERE z.IdConregation=o.IdConregation
                                ORDER BY z.Jahr LIMIT 1),0), 'Auswärtstermin'
                FROM Outside o LEFT JOIN Conregation c ON c.Id=o.IdConregation
                WHERE o.IdSpeaker=$speaker AND COALESCE(o.Reason,0)=0 AND o.Datum>=$firstWeek
                ORDER BY Datum, Destination;
                """;
            command.Parameters.AddWithValue("$speaker", speakerId);
            command.Parameters.AddWithValue("$meetingDay", (int)day);
            command.Parameters.AddWithValue("$firstWeek", GetWeekKey(from.Date < DateTime.Today ? from.Date : DateTime.Today));
            using var reader = command.ExecuteReader();
            var result = new List<ManagedAbsence>();
            while (reader.Read())
            {
                var week = reader.GetInt32(0);
                var dayOfWeek = reader.GetInt32(5);
                var meeting = MeetingDate(week, dayOfWeek is >= 0 and <= 6 ? dayOfWeek : 0);
                var kind = reader.GetString(6);
                var details = kind;
                if (!reader.IsDBNull(3)) details += $" · {reader.GetString(3)}";
                if (!reader.IsDBNull(4)) details += $" · Vortrag {reader.GetInt32(4)}";
                result.Add(new ManagedAbsence(week, $"{week / 100} · KW {week % 100:00} · {meeting:dd.MM.yyyy}",
                    reader.GetBoolean(1), reader.GetBoolean(2), details, kind == "Abwesenheit"));
            }
            return (IReadOnlyList<ManagedAbsence>)result;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<ActivityHistoryItem>> GetRecentActivitiesAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            return ReadRecentActivities(connection, null);
        }, cancellationToken);
    }

    private static IReadOnlyList<ActivityHistoryItem> ReadRecentActivities(SqliteConnection connection, SqliteTransaction? transaction,
        int? congregationId = null, bool isOwn = false, ActivityHistoryPage? page = null)
    {
        var filter = page is null ? "" : $"AND ({ActivityPeriodSql.Replace("{day}", ActivityLocalDaySql, StringComparison.Ordinal)}) = $period AND a.rowid<=$lastRow";
        using var command = RosterCommand(connection, transaction, $"""
            SELECT a.Datum,a.Type,a.KalenderDatum,a.Objekt,a.Kommentar,a.Mails,s.Name,c.Name,t.Thema,a.VortragId,
                CASE WHEN h.RevertedBy IS NULL AND json_extract(h.Payload,'$.RevertsId') IS NULL THEN h.ActionId END,
                h.RevertedBy IS NOT NULL
            FROM Activity a LEFT JOIN Speaker s ON s.Id=a.RednerId
            LEFT JOIN Conregation c ON c.Id=a.VersammlungId LEFT JOIN Talks t ON t.Nummer=a.VortragId
            LEFT JOIN PlanningHistory h ON h.ActivityId=a.Id
            WHERE ($id IS NULL OR a.VersammlungId=$id
                OR ((a.VersammlungId IS NULL OR $own) AND s.IdConregation=$id)) {filter}
            ORDER BY julianday(a.Datum) DESC,a.Id DESC,a.rowid DESC LIMIT $limit OFFSET $offset;
            """, ("$id", congregationId), ("$own", isOwn), ("$limit", page?.Limit ?? (congregationId.HasValue ? 8 : 50)),
            ("$offset", page?.Offset ?? 0));
        if (page is not null)
        {
            command.Parameters.AddWithValue("$period", (int)page.Group.Period);
            command.Parameters.AddWithValue("$lastRow", page.Group.LastRowId);
            BindActivityPeriodDates(command, page.Today);
        }
        using var reader = command.ExecuteReader();
        var list = new List<ActivityHistoryItem>();
        while (reader.Read())
        {
            var date = reader.IsDBNull(0) ? "" : DateTime.TryParse(reader.GetValue(0).ToString(), out var parsed) ? parsed.ToString("dd.MM.yyyy HH:mm", German) : reader.GetValue(0).ToString() ?? "";
            var type = reader.IsDBNull(1) ? -1 : reader.GetInt32(1);
            var week = reader.IsDBNull(2) ? "" : $"KW {reader.GetInt32(2) % 100:00}/{reader.GetInt32(2) / 100}";
            var details = new List<string>();
            if (!reader.IsDBNull(6)) details.Add(reader.GetString(6));
            if (!reader.IsDBNull(7)) details.Add(reader.GetString(7));
            if (!reader.IsDBNull(9)) details.Add($"Vortrag {reader.GetInt32(9)}{(reader.IsDBNull(8) ? "" : $" · {reader.GetString(8)}")}");
            if (!string.IsNullOrWhiteSpace(week)) details.Add(week);
            if (!reader.IsDBNull(3) && !string.IsNullOrWhiteSpace(reader.GetString(3))) details.Add(reader.GetString(3));
            if (!reader.IsDBNull(4) && !string.IsNullOrWhiteSpace(reader.GetString(4))) details.Add(reader.GetString(4));
            var mails = reader.IsDBNull(5) ? "" : reader.GetString(5);
            list.Add(new ActivityHistoryItem(ActivityTitle(type), date, string.Join(" · ", details), mails, type, reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetInt64(11) != 0));
        }
        return list;
    }

    public async Task<AbsenceSaveResult> AddAbsencesAsync(int speakerId, DateTime from, DateTime through, CancellationToken cancellationToken = default)
    {
        if (through.Date < from.Date) throw new ArgumentException("Das Bis-Datum darf nicht vor dem Von-Datum liegen.");
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() => AddAbsences(status.DatabasePath, speakerId, from.Date, through.Date, cancellationToken), cancellationToken);
    }

    public async Task<bool> RemoveAbsenceAsync(int speakerId, int week, CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() => RemoveAbsence(status.DatabasePath, speakerId, week, cancellationToken), cancellationToken);
    }

    private static DayOfWeek AbsenceMeetingDay(SqliteConnection connection) =>
        int.TryParse(Parameter(connection, "Wochentag"), out var day) && day is >= 0 and <= 6
            ? (DayOfWeek)day : DayOfWeek.Sunday;

    private static AbsenceSaveResult AddAbsences(string path, int speakerId, DateTime from, DateTime through, CancellationToken token)
    {
        using var connection = Open(path);
        var day = AbsenceMeetingDay(connection);
        var firstMeeting = from.AddDays(((int)day - (int)from.DayOfWeek + 7) % 7);
        using var transaction = connection.BeginTransaction();

        var added = new List<PersonWeekCount>();
        var alreadyRecorded = 0;
        var planned = new List<DateTime>();
        for (var meeting = firstMeeting; meeting <= through; meeting = meeting.AddDays(7))
        {
            var week = GetWeekKey(meeting);
            token.ThrowIfCancellationRequested();
            if (Exists(connection, transaction, "SELECT 1 FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week UNION ALL SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week AND Reason=1 LIMIT 1;", speakerId, week))
            {
                alreadyRecorded++;
                continue;
            }
            if (Exists(connection, transaction, "SELECT 1 FROM Invitation WHERE IdAltester=$speaker AND Datum=$week AND Status=1 UNION ALL SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week LIMIT 1;", speakerId, week))
            {
                planned.Add(meeting);
                continue;
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);";
                insert.Parameters.AddWithValue("$speaker", speakerId); insert.Parameters.AddWithValue("$week", week); insert.ExecuteNonQuery();
            }
            added.Add(new(new(speakerId, week), 0));
        }
        if (added.Count > 0)
            PlanningHistory.Record(connection, transaction, new([], added.OrderBy(row => row.Key.Week).ToArray(), []),
                new(10, added.Count == 1 ? "Abwesenheit eingetragen" : $"{added.Count} Abwesenheiten eingetragen",
                    added.Count == 1 ? added[0].Key.Week : null, speakerId));
        transaction.Commit();
        return new AbsenceSaveResult(added.Count, alreadyRecorded, planned);
    }


    private static bool RemoveAbsence(string path, int speakerId, int week, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var connection = Open(path);
        using var transaction = connection.BeginTransaction();
        var before = PlanningHistory.Capture(connection, transaction, [], absences: new[] { new PersonWeek(speakerId, week) });
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week;";
            delete.Parameters.AddWithValue("$speaker", speakerId); delete.Parameters.AddWithValue("$week", week);
            if (delete.ExecuteNonQuery() == 0) { transaction.Commit(); return false; }
        }
        PlanningHistory.Record(connection, transaction, before, new(10, "Abwesenheit entfernt", week, speakerId));
        transaction.Commit();
        return true;
    }


    internal static string StableEntityId(SqliteConnection connection, SqliteTransaction transaction, string entityType, string key)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EntityId FROM SyncEntityIdentity WHERE EntityType=$type AND EntityKey=$key;"; command.Parameters.AddWithValue("$type", entityType); command.Parameters.AddWithValue("$key", key);
        if (command.ExecuteScalar() is string existing) return existing;
        var dataset = Metadata(connection, transaction, "DatasetId") ?? "unknown";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{dataset}|{entityType}|{key}"));
        var entityId = new Guid(hash.AsSpan(0, 16)).ToString("D");
        command.CommandText = "INSERT INTO SyncEntityIdentity(EntityType,EntityKey,EntityId) VALUES($type,$key,$id);"; command.Parameters.AddWithValue("$id", entityId); command.ExecuteNonQuery();
        return entityId;
    }

    internal static void AppendChange(SqliteConnection connection, SqliteTransaction transaction, string entityType, string entityId, string operation, string payload)
    {
        var sequence = long.Parse(Metadata(connection, transaction, "NextSyncSequence") ?? "1", CultureInfo.InvariantCulture);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO SyncChange(ChangeId,OriginDeviceId,OriginSequence,EntityType,EntityId,Operation,PayloadJson,CreatedUtc) VALUES($id,$device,$seq,$type,$entity,$op,$payload,$created); UPDATE AppMetadata SET Value=$next WHERE [Key]='NextSyncSequence';";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D")); command.Parameters.AddWithValue("$device", Metadata(connection, transaction, "DeviceId") ?? ""); command.Parameters.AddWithValue("$seq", sequence);
        command.Parameters.AddWithValue("$type", entityType);
        command.Parameters.AddWithValue("$entity", entityId); command.Parameters.AddWithValue("$op", operation); command.Parameters.AddWithValue("$payload", payload); command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$next", (sequence + 1).ToString(CultureInfo.InvariantCulture)); command.ExecuteNonQuery();
    }

    private static bool Exists(SqliteConnection connection, SqliteTransaction transaction, string sql, int speaker, int week)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        command.Parameters.AddWithValue("$speaker", speaker); command.Parameters.AddWithValue("$week", week); return command.ExecuteScalar() is not null;
    }
    private static string? Metadata(SqliteConnection connection, SqliteTransaction transaction, string key)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT Value FROM AppMetadata WHERE [Key]=$key;"; command.Parameters.AddWithValue("$key", key); return command.ExecuteScalar() as string;
    }
    private static string Parameter(SqliteConnection connection, string name, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT Wert FROM Parameter WHERE Name=$name;"; command.Parameters.AddWithValue("$name", name); return command.ExecuteScalar()?.ToString() ?? "";
    }
    private static string ActivityTitle(int type) => type switch
    {
        0 => "Sonstige Aktivität",
        1 => "Mail erstellt",
        2 => "Externe Anfrage abgelehnt",
        3 => "Externe Anfrage bestätigt",
        4 => "Terminliste versendet",
        5 => "Redneranfrage bestätigt",
        6 => "Redneranfrage abgesagt",
        7 => "Redner angefragt",
        8 => "Redner eingetragen",
        9 => "Erinnerung erstellt",
        10 => "Rednerdaten geändert",
        11 => "Buchung gelöscht",
        12 => "Buchung verschoben",
        13 => "Ereignis gelöscht",
        14 => "Ereignis angelegt",
        15 => "Ereignis geändert",
        _ => "Aktivität"
    };
    private static int GetWeekKey(DateTime date)
    {
        var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); var year = monday.Year;
        var firstMonday = new DateTime(year, 1, 1); firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var week = (int)((monday - firstMonday).TotalDays / 7) + 1;
        if (monday.Month == 1 && week > 51) year--; else if (monday.Month == 12 && week == 1) year++;
        return year * 100 + week;
    }
    private static DateTime MeetingDate(int weekKey, int meetingDay)
    {
        var year = weekKey / 100; var week = weekKey % 100;
        var firstMonday = new DateTime(year, 1, 1); firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        return firstMonday.AddDays((week - 1) * 7 + (meetingDay == 0 ? 6 : meetingDay - 1));
    }
    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); connection.Open(); return connection;
    }
}

public sealed record ManagedSpeaker(int Id, string Name);
public sealed record RosterCongregation(int Id, string Name);
public sealed record ManagedAbsence(int WeekKey, string Label, bool HasChairConflict, bool HasReaderConflict, string Details, bool CanRemove)
{
    public bool HasConflict => HasChairConflict || HasReaderConflict;
    public string ConflictLabel => (HasChairConflict, HasReaderConflict) switch
    {
        (true, true) => "Konflikt mit Vorsitz und Leser",
        (true, false) => "Konflikt mit Vorsitz",
        (false, true) => "Konflikt mit Leser",
        _ => ""
    };
}
public sealed record AbsenceSaveResult(int Added, int AlreadyRecorded, IReadOnlyList<DateTime> SkippedMeetings);
public sealed record ActivityHistoryItem(string Title, string Date, string Details, string MailText, int Type = -1, string? UndoActionId = null, bool WasUndone = false)
{
    public bool HasMail => !string.IsNullOrWhiteSpace(MailText);
    public bool CanUndo => UndoActionId is not null;
    public string Icon => Type switch
    {
        1 => "ui_mail_light.png",
        2 => "ui_away_decline_light.png",
        3 => "ui_away_accept_light.png",
        4 => "ui_list_light.png",
        5 => "ui_calendar_accept_light.png",
        6 => "ui_calendar_delete_light.png",
        7 or 9 => "ui_inbox_light.png",
        8 or 14 => "ui_calendar_add_light.png",
        10 or 15 => "ui_calendar_edit_light.png",
        11 or 13 => "ui_delete_light.png",
        12 => "ui_move_light.png",
        _ => "ui_history_light.png"
    };
}
