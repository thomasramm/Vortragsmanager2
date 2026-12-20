using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

internal static class PlanningHistory
{
    internal const string EntityType = "PlanningEdit";
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS PlanningHistory(
            ActionId TEXT PRIMARY KEY NOT NULL,
            ActivityId INTEGER NOT NULL UNIQUE,
            Payload TEXT NOT NULL,
            RevertedBy TEXT
        );
        CREATE TABLE IF NOT EXISTS PlanningHistoryScope(
            Scope TEXT PRIMARY KEY NOT NULL,
            ActionId TEXT NOT NULL
        );
        """;

    internal static PlanningState Capture(SqliteConnection db, SqliteTransaction tx, IEnumerable<int> weeks,
        IEnumerable<PersonWeek>? absences = null, IEnumerable<PersonWeek>? cancellations = null) =>
        new(weeks.Distinct().Order().Select(week => ReadWeek(db, tx, week)).ToArray(),
            ReadCounts(db, tx, absences ?? [], absence: true), ReadCounts(db, tx, cancellations ?? [], absence: false));

    internal static PlanningState Capture(SqliteConnection db, SqliteTransaction tx, PlanningState scope) =>
        Capture(db, tx, scope.Weeks.Select(week => week.Week), scope.Absences.Select(row => row.Key), scope.Cancellations.Select(row => row.Key));

    internal static void Record(SqliteConnection db, SqliteTransaction tx, PlanningState before, PlanningActivity activity)
    {
        var after = Capture(db, tx, before);
        if (Same(before, after)) return;
        AppendLocal(db, tx, new(before, after, activity));
    }

    private static void AppendLocal(SqliteConnection db, SqliteTransaction tx, PlanningEdit edit)
    {
        var id = Guid.NewGuid().ToString("D");
        var dependencies = ScopeKeys(edit)
            .Select(key => ExecuteScalar(db, tx, "SELECT ActionId FROM PlanningHistoryScope WHERE Scope=$scope;", ("$scope", key)) as string)
            .OfType<string>().Distinct().ToArray();
        edit = edit with { DependsOn = dependencies.Length == 0 ? null : dependencies };
        var payload = JsonSerializer.Serialize(edit);
        Persist(db, tx, id, edit, payload, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        ManagementService.AppendChange(db, tx, EntityType, id, "Upsert", payload);
    }

    internal static UndoPreview Preview(SqliteConnection db, SqliteTransaction tx, string id)
    {
        var original = ReadUndoable(db, tx, id);
        var current = Capture(db, tx, original.After);
        var reason = Same(current, original.After)
            ? RestoreConflict(db, tx, current, original.Before)
            : "Die betroffenen Termine wurden seit dieser Änderung verändert. Die App würde neuere Einträge überschreiben.";
        return new(id, original.Activity.Label, Describe(db, tx, current), Describe(db, tx, original.Before), reason);
    }

    internal static void Undo(SqliteConnection db, SqliteTransaction tx, string id)
    {
        var original = ReadUndoable(db, tx, id);
        var current = Capture(db, tx, original.After);
        if (!Same(current, original.After))
            throw new InvalidOperationException("Die betroffenen Termine wurden inzwischen geändert. Der aktuelle Stand wurde beibehalten.");
        if (RestoreConflict(db, tx, current, original.Before) is { } conflict)
            throw new InvalidOperationException(conflict);
        Apply(db, tx, current, original.Before);
        var label = "Rückgängig gemacht: " + original.Activity.Label;
        AppendLocal(db, tx, new(current, original.Before, original.Activity with { Label = label }, id));
    }

    internal static string? ApplyIncoming(SqliteConnection db, SqliteTransaction tx, JsonElement payload, SyncWireChange change)
    {
        if (ExecuteScalar(db, tx, "SELECT 1 FROM PlanningHistory WHERE ActionId=$id;", ("$id", change.EntityId)) is not null)
            return null;
        var edit = payload.Deserialize<PlanningEdit>() ?? throw new InvalidDataException("Der Planungsstand fehlt.");
        Validate(edit);
        var current = Capture(db, tx, edit.Before);
        if (edit.RevertsId is { } originalId)
        {
            using var original = Command(db, tx, "SELECT Payload,RevertedBy FROM PlanningHistory WHERE ActionId=$id;", ("$id", originalId));
            using var reader = original.ExecuteReader();
            if (!reader.Read()) return Conflict("Die ursprüngliche Änderung ist auf diesem Gerät nicht übernommen worden.");
            var saved = JsonSerializer.Deserialize<PlanningEdit>(reader.GetString(0))
                ?? throw new InvalidDataException("Die ursprüngliche Planung fehlt.");
            if (!Same(saved.After, edit.Before) || !Same(saved.Before, edit.After) || saved.RevertsId is not null)
                throw new InvalidDataException("Die Wiederherstellung passt nicht zur ursprünglichen Änderung.");
            if (!reader.IsDBNull(1))
                return Same(current, edit.After) ? null : Conflict("Die Änderung wurde bereits rückgängig gemacht und der Stand danach geändert.");
        }

        var alreadyApplied = Same(current, edit.After);
        if (!Same(current, edit.Before, ignoreBookingTimestamp: edit.RevertsId is null) && !alreadyApplied)
            return Conflict("Die betroffenen Termine wurden auf diesem Gerät inzwischen bearbeitet.");
        if (!alreadyApplied)
        {
            if (RestoreConflict(db, tx, current, edit.After) is { } reason) return Conflict(reason);
            Apply(db, tx, current, edit.After);
        }

        Persist(db, tx, change.EntityId, edit, payload.GetRawText(), change.CreatedUtc);
        return null;

        string Conflict(string reason) => JsonSerializer.Serialize(new { Reason = reason, Current = Describe(db, tx, current) });
    }

    private static PlanningEdit ReadUndoable(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var command = Command(db, tx, "SELECT Payload FROM PlanningHistory WHERE ActionId=$id AND RevertedBy IS NULL;", ("$id", id));
        if (command.ExecuteScalar() is not string payload)
            throw new InvalidOperationException("Diese Änderung ist bereits rückgängig gemacht oder nicht mehr vorhanden.");
        var edit = JsonSerializer.Deserialize<PlanningEdit>(payload) ?? throw new InvalidDataException("Der Planungsstand fehlt.");
        if (edit.RevertsId is not null) throw new InvalidOperationException("Dieser Eintrag ist eine bereits ausgeführte Wiederherstellung.");
        return edit;
    }

    private static void Persist(SqliteConnection db, SqliteTransaction tx, string id, PlanningEdit edit, string payload, string created)
    {
        var activity = edit.Activity;
        var date = DateTimeOffset.TryParse(created, out var saved) ? saved.ToLocalTime().ToString("O") : DateTimeOffset.Now.ToString("O");
        var activityId = ExecuteScalar(db, tx, """
            INSERT INTO Activity(Id,Datum,VersammlungId,RednerId,VortragId,KalenderDatum,Type,Objekt,Kommentar,Mails)
            SELECT COALESCE(MAX(Id),0)+1,$date,$congregation,$speaker,$talk,$week,$type,$label,'','' FROM Activity;
            SELECT Id FROM Activity WHERE rowid=last_insert_rowid();
            """, ("$date", date), ("$congregation", activity.CongregationId), ("$speaker", activity.SpeakerId),
            ("$talk", activity.TalkId), ("$week", activity.Week), ("$type", activity.Type), ("$label", activity.Label));
        Execute(db, tx, "INSERT INTO PlanningHistory(ActionId,ActivityId,Payload) VALUES($id,$row,$payload);",
            ("$id", id), ("$row", activityId), ("$payload", payload));
        foreach (var key in ScopeKeys(edit))
            Execute(db, tx, """
                INSERT INTO PlanningHistoryScope(Scope,ActionId) VALUES($scope,$id)
                ON CONFLICT(Scope) DO UPDATE SET ActionId=excluded.ActionId;
                """, ("$scope", key), ("$id", id));
        if (edit.RevertsId is not null)
            Execute(db, tx, "UPDATE PlanningHistory SET RevertedBy=$id WHERE ActionId=$original;",
                ("$id", id), ("$original", edit.RevertsId));
    }

    private static IEnumerable<string> ScopeKeys(PlanningEdit edit) =>
        edit.Before.Weeks.Select(week => $"Week:{week.Week}")
            .Concat(edit.Before.Absences.Select(row => $"SpeakerWeek:{row.Key.Week}:{row.Key.SpeakerId}"))
            .Concat(edit.Before.Weeks.Concat(edit.After.Weeks).SelectMany(week => week.Invitations
                .Where(row => row.Status == 1 && row.SpeakerId is not null)
                .Select(row => $"SpeakerWeek:{week.Week}:{row.SpeakerId}"))).Distinct();

    private static void Validate(PlanningEdit edit)
    {
        if (edit.Before?.Weeks is null || edit.After?.Weeks is null || edit.Before.Absences is null || edit.After.Absences is null
            || edit.Before.Cancellations is null || edit.After.Cancellations is null || string.IsNullOrWhiteSpace(edit.Activity?.Label)
            || edit.Before.Weeks.Concat(edit.After.Weeks).Any(week => week is null || !ValidWeek(week.Week)
                || week.Invitations is null || week.Invitations.Any(row => row is null)
                || week.Events is null || week.Events.Any(row => row is null))
            || edit.Before.Absences.Concat(edit.After.Absences).Concat(edit.Before.Cancellations).Concat(edit.After.Cancellations)
                .Any(row => row is null || row.Key is null || row.Count is < 0 or > 10_000 || !ValidWeek(row.Key.Week))
            || !SameKeys(edit.Before.Weeks.Select(week => week.Week), edit.After.Weeks.Select(week => week.Week))
            || !SameKeys(edit.Before.Absences.Select(row => row.Key), edit.After.Absences.Select(row => row.Key))
            || !SameKeys(edit.Before.Cancellations.Select(row => row.Key), edit.After.Cancellations.Select(row => row.Key))
            || Same(edit.Before, edit.After))
            throw new InvalidDataException("Die Änderung enthält keinen gültigen Planungsstand.");

        static bool SameKeys<T>(IEnumerable<T> first, IEnumerable<T> second) =>
            first.SequenceEqual(second) && first.Distinct().Count() == first.Count();
        static bool ValidWeek(int week) => week / 100 is > 1 and < 9999 && week % 100 is >= 1 and <= 53;
    }

    private static bool Same(PlanningState first, PlanningState second, bool ignoreBookingTimestamp = false) =>
        first.Weeks.Length == second.Weeks.Length && first.Weeks.Zip(second.Weeks).All(pair => SameWeek(pair.First, pair.Second, ignoreBookingTimestamp))
        && first.Absences.SequenceEqual(second.Absences) && first.Cancellations.SequenceEqual(second.Cancellations);

    private static bool SameWeek(OwnWeek first, OwnWeek second, bool ignoreBookingTimestamp) =>
        first.Week == second.Week && first.Events.SequenceEqual(second.Events)
        && (ignoreBookingTimestamp
            ? first.Invitations.Select(row => row with { LastAction = null }).SequenceEqual(second.Invitations.Select(row => row with { LastAction = null }))
            : first.Invitations.SequenceEqual(second.Invitations));

    private static OwnWeek ReadWeek(SqliteConnection db, SqliteTransaction tx, int week) =>
        new(week, Read(db, tx, """
                SELECT IdAltester,IdVortrag,IdConregation,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet
                FROM Invitation WHERE Datum=$week ORDER BY 1,2,3,4,5,6,7;
                """, row => new BookingState(Int(row, 0), Int(row, 1), Int(row, 2), Int(row, 3), Text(row, 4), Text(row, 5), Int(row, 6)), week),
            Read(db, tx, """
                SELECT Typ,Name,Thema,VORTRAGENDER,IdVortrag FROM Events WHERE Datum=$week ORDER BY 1,2,3,4,5;
                """, row => new EventState(Int(row, 0), Text(row, 1), Text(row, 2), Text(row, 3), Int(row, 4)), week));

    private static T[] Read<T>(SqliteConnection db, SqliteTransaction tx, string sql, Func<SqliteDataReader, T> convert, int week)
    {
        using var command = Command(db, tx, sql, ("$week", week));
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(convert(reader));
        return rows.ToArray();
    }

    private static PersonWeekCount[] ReadCounts(SqliteConnection db, SqliteTransaction tx, IEnumerable<PersonWeek> keys, bool absence) =>
        keys.Distinct().OrderBy(key => key.Week).ThenBy(key => key.SpeakerId).Select(key =>
            new PersonWeekCount(key, Convert.ToInt32(ExecuteScalar(db, tx, absence
                ? "SELECT COUNT(*) FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week;"
                : "SELECT COUNT(*) FROM Cancelation WHERE IdSpeaker=$speaker AND Datum=$week AND IdLastStatus=1;",
                ("$speaker", key.SpeakerId), ("$week", key.Week))))).ToArray();

    private static void Apply(SqliteConnection db, SqliteTransaction tx, PlanningState current, PlanningState target)
    {
        // Leave unchanged records alone, including open legacy invitations in the same week.
        foreach (var (before, after) in current.Weeks.Zip(target.Weeks))
        {
            if (!before.Invitations.SequenceEqual(after.Invitations))
            {
                Execute(db, tx, "DELETE FROM Invitation WHERE Datum=$week;", ("$week", before.Week));
                foreach (var row in after.Invitations)
                    Execute(db, tx, """
                        INSERT INTO Invitation(IdAltester,IdVortrag,IdConregation,Datum,Status,LetzteAktion,Kommentar,ErinnerungsmailGesendet)
                        VALUES($speaker,$talk,$congregation,$week,$status,$date,$comment,$reminder);
                        """, ("$speaker", row.SpeakerId), ("$talk", row.TalkId), ("$congregation", row.CongregationId), ("$week", after.Week),
                        ("$status", row.Status), ("$date", row.LastAction), ("$comment", row.Comment), ("$reminder", row.Reminder));
            }
            if (!before.Events.SequenceEqual(after.Events))
            {
                Execute(db, tx, "DELETE FROM Events WHERE Datum=$week;", ("$week", before.Week));
                foreach (var row in after.Events)
                    Execute(db, tx, "INSERT INTO Events(Typ,Name,Thema,VORTRAGENDER,Datum,IdVortrag) VALUES($type,$name,$topic,$speaker,$week,$talk);",
                        ("$type", row.Type), ("$name", row.Name), ("$topic", row.Topic), ("$speaker", row.Speaker), ("$week", after.Week), ("$talk", row.TalkId));
            }
        }

        RestoreCounts(current.Absences, target.Absences,
            "DELETE FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week;",
            "INSERT INTO Abwesenheiten(PersonId,Datum) VALUES($speaker,$week);");
        RestoreCounts(current.Cancellations, target.Cancellations,
            "DELETE FROM Cancelation WHERE IdSpeaker=$speaker AND Datum=$week AND IdLastStatus=1;",
            "INSERT INTO Cancelation(IdSpeaker,Datum,IdLastStatus) VALUES($speaker,$week,1);");

        void RestoreCounts(PersonWeekCount[] before, PersonWeekCount[] after, string remove, string insert)
        {
            foreach (var (old, next) in before.Zip(after))
            {
                if (old.Count == next.Count) continue;
                if (old.Count > 0) Execute(db, tx, remove, ("$speaker", next.Key.SpeakerId), ("$week", next.Key.Week));
                for (var index = 0; index < next.Count; index++)
                    Execute(db, tx, insert, ("$speaker", next.Key.SpeakerId), ("$week", next.Key.Week));
            }
        }
    }

    private static string? RestoreConflict(SqliteConnection db, SqliteTransaction tx, PlanningState current, PlanningState target)
    {
        foreach (var (before, after) in current.Weeks.Zip(target.Weeks))
        {
            foreach (var booking in after.Invitations.Except(before.Invitations))
            {
                if (booking.CongregationId is int congregation && ExecuteScalar(db, tx, "SELECT 1 FROM Conregation WHERE Id=$id;", ("$id", congregation)) is null)
                    return $"Eine benötigte Versammlung fehlt ({FormatWeek(db, tx, after.Week)}).";
                if (booking.TalkId is int talk && TalkMissing(talk)) return $"Vortrag {talk} ist nicht mehr verfügbar.";
                if (booking.SpeakerId is not int speaker) continue;
                if (SpeakerMissing(speaker)) return "Ein benötigter Redner ist nicht mehr vorhanden.";
                if (booking.Status == 1 && ExecuteScalar(db, tx, """
                    SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week
                    UNION ALL SELECT 1 FROM Abwesenheiten WHERE PersonId=$speaker AND Datum=$week
                    UNION ALL SELECT 1 FROM Aufgaben_Kalender ak JOIN Aufgaben a ON a.Id IN (ak.VorsitzId,ak.LeserId)
                        WHERE ak.Datum=$week AND a.SpeakerId=$speaker LIMIT 1;
                    """, ("$speaker", speaker), ("$week", after.Week)) is not null)
                    return $"Der Redner ist am {FormatWeek(db, tx, after.Week)} abwesend, auswärts gebucht oder für eine Aufgabe eingeteilt.";
            }
            foreach (var entry in after.Events.Except(before.Events))
                if (entry.TalkId is int talk && TalkMissing(talk)) return $"Vortrag {talk} ist nicht mehr verfügbar.";
        }

        foreach (var (before, after) in current.Absences.Zip(target.Absences))
        {
            if (after.Count <= before.Count) continue;
            if (SpeakerMissing(after.Key.SpeakerId)) return "Der Redner ist nicht mehr vorhanden.";
            if (ExecuteScalar(db, tx, """
                SELECT 1 FROM Invitation WHERE IdAltester=$speaker AND Datum=$week AND Status=1
                UNION ALL SELECT 1 FROM Outside WHERE IdSpeaker=$speaker AND Datum=$week
                UNION ALL SELECT 1 FROM Aufgaben_Kalender ak JOIN Aufgaben a ON a.Id IN (ak.VorsitzId,ak.LeserId)
                    WHERE ak.Datum=$week AND a.SpeakerId=$speaker LIMIT 1;
                """, ("$speaker", after.Key.SpeakerId), ("$week", after.Key.Week)) is not null)
                return $"Der Redner ist am {FormatWeek(db, tx, after.Key.Week)} bereits eingeplant.";
        }
        return null;

        bool SpeakerMissing(int id) => ExecuteScalar(db, tx, "SELECT 1 FROM Speaker WHERE Id=$id;", ("$id", id)) is null;
        bool TalkMissing(int id) => ExecuteScalar(db, tx, "SELECT 1 FROM Talks WHERE Nummer=$id;", ("$id", id)) is null;
    }

    private static string Describe(SqliteConnection db, SqliteTransaction tx, PlanningState state)
    {
        var lines = new List<string>();
        foreach (var week in state.Weeks)
        {
            var date = FormatWeek(db, tx, week.Week);
            var contents = week.Invitations.Select(row =>
            {
                var talk = row.TalkId is int number
                    ? $" · Vortrag {number} {ExecuteScalar(db, tx, "SELECT Thema FROM Talks WHERE Nummer=$id;", ("$id", number))}".TrimEnd()
                    : "";
                return $"{SpeakerName(db, tx, row.SpeakerId)}{talk}"
                    + (string.IsNullOrWhiteSpace(row.Comment) ? "" : $" · {row.Comment}")
                    + (row.Reminder == 1 ? " · Erinnerung protokolliert" : "");
            }).Concat(week.Events.Select(row => string.Join(" · ", new[] { row.Name ?? "Ereignis", row.Topic, row.Speaker }
                .Where(value => !string.IsNullOrWhiteSpace(value))))).ToArray();
            lines.Add($"{date} · {(contents.Length == 0 ? "Belegung frei" : string.Join("; ", contents))}");
        }
        foreach (var absence in state.Absences)
            lines.Add($"{FormatWeek(db, tx, absence.Key.Week)} · {SpeakerName(db, tx, absence.Key.SpeakerId)} · "
                + (absence.Count > 0 ? "Abwesend" : "Keine Abwesenheit eingetragen"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatWeek(SqliteConnection db, SqliteTransaction tx, int week)
    {
        if (week / 100 is <= 1 or >= 9999 || week % 100 is < 1 or > 53) return $"KW {week}";
        var value = ExecuteScalar(db, tx, "SELECT Wert FROM Parameter WHERE Name='Wochentag' LIMIT 1;");
        var day = int.TryParse(value?.ToString(), out var parsed) && parsed is >= 0 and <= 6 ? parsed : 0;
        return DashboardService.GetMeetingDate(week, day).ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"));
    }

    private static string SpeakerName(SqliteConnection db, SqliteTransaction tx, int? id) =>
        id is null ? "Redner unbekannt" : ExecuteScalar(db, tx, "SELECT Name FROM Speaker WHERE Id=$id;", ("$id", id)) as string ?? $"Redner {id}";

    private static int? Int(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetInt32(index);
    private static string? Text(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetValue(index).ToString();
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static object? ExecuteScalar(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, tx, sql, parameters);
        return command.ExecuteScalar();
    }
}

internal sealed record PlanningEdit(PlanningState Before, PlanningState After, PlanningActivity Activity, string? RevertsId = null, string[]? DependsOn = null);
internal sealed record PlanningState(OwnWeek[] Weeks, PersonWeekCount[] Absences, PersonWeekCount[] Cancellations);
internal sealed record PersonWeek(int SpeakerId, int Week);
internal sealed record PersonWeekCount(PersonWeek Key, int Count);
internal sealed record OwnWeek(int Week, BookingState[] Invitations, EventState[] Events);
internal sealed record BookingState(int? SpeakerId, int? TalkId, int? CongregationId, int? Status, string? LastAction, string? Comment, int? Reminder);
internal sealed record EventState(int? Type, string? Name, string? Topic, string? Speaker, int? TalkId);
internal sealed record PlanningActivity(int Type, string Label, int? Week, int? SpeakerId = null, int? TalkId = null, int? CongregationId = null);
internal sealed record UndoPreview(string ActionId, string Label, string Current, string Restored, string? Conflict);
