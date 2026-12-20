using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed class MeetingDutyService(LegacyDatabaseImporter database, DashboardService dashboard)
{
    internal const string PersonEntity = "DutyPerson";
    internal const string WeekEntity = "DutyWeek";
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<DutyPeople> GetPeopleAsync()
    {
        if (!database.HasDatabase) return new(false, [], []);
        return await Task.Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            return new DutyPeople(true, ReadPeople(connection, transaction).Values.Where(person => person.Id != -1)
                .OrderBy(person => person.Name, StringComparer.Create(German, true)).ToArray(), ReadOwnSpeakers(connection, transaction));
        });
    }

    public async Task<IReadOnlyList<DutyWeek>> GetCalendarAsync(int year, int month)
    {
        var weeks = await dashboard.GetCalendarFromMonthAsync(year, month);
        if (weeks.Count == 0) return [];
        return await Task.Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var people = ReadPeople(connection, transaction);
            var assignments = ReadAssignments(connection, transaction, weeks[^1].WeekKey);
            var constraints = ReadConstraints(connection, transaction, weeks[0].WeekKey, weeks[^1].WeekKey);
            return (IReadOnlyList<DutyWeek>)weeks.Select(week =>
            {
                var current = assignments.GetValueOrDefault(week.WeekKey) ?? new DutyAssignment(week.WeekKey, null, null);
                var rules = constraints.GetValueOrDefault(week.WeekKey) ?? new WeekConstraints();
                var lastUse = LastAssignments(assignments.Values.Where(item => item.WeekKey < week.WeekKey));
                var plan = week.Entries.Select(entry => entry.Kind switch
                {
                    PlanCalendarEntryKind.Booking => entry.SpeakerName,
                    PlanCalendarEntryKind.Event => entry.EventName,
                    _ => null
                }).Where(label => !string.IsNullOrWhiteSpace(label));
                return new DutyWeek(week.WeekKey, week.MeetingDate, string.Join(Environment.NewLine, plan),
                    string.Join(", ", rules.AwayNames.Order(StringComparer.Create(German, true))), current,
                    Options(people, rules, true, current.ChairId, current.ReaderId, lastUse, week.MeetingDate),
                    Options(people, rules, false, current.ReaderId, current.ChairId, lastUse, week.MeetingDate),
                    rules.Allows(true), rules.Allows(false));
            }).ToArray();
        });
    }

    public async Task<PlanningGaps> GetUpcomingGapsAsync(DateTime today, bool includeDuties)
    {
        DateTime? talk = null, chair = null, reader = null;
        var throughYear = today.Year + 1;
        for (var year = today.Year; year <= throughYear; year++)
        {
            var calendar = await dashboard.GetCalendarFromMonthAsync(year, year == today.Year ? today.Month : 1);
            if (calendar.Count == 0) break;
            var assigned = includeDuties ? await GetAssignedNamesAsync(year) : null;
            foreach (var week in calendar.Where(week => week.MeetingDate.Date >= today.Date))
            {
                if (talk is null && week.Entries.All(entry => entry.Kind == PlanCalendarEntryKind.Request)) talk = week.MeetingDate;
                if (assigned is not null)
                {
                    var current = assigned.GetValueOrDefault(week.WeekKey);
                    var events = week.Entries.Where(entry => entry.EventType.HasValue).Select(entry => entry.EventType!.Value).ToHashSet();
                    if (chair is null && string.IsNullOrWhiteSpace(current?.Chair) && AllowsDuty(events, chair: true)) chair = week.MeetingDate;
                    if (reader is null && string.IsNullOrWhiteSpace(current?.Reader) && AllowsDuty(events, chair: false)) reader = week.MeetingDate;
                }
                if (talk.HasValue && (!includeDuties || (chair.HasValue && reader.HasValue)))
                    return new(talk, chair, reader, throughYear);
            }
        }
        return new(talk, chair, reader, throughYear);
    }

    public async Task<IReadOnlyDictionary<int, DutyNames>> GetAssignedNamesAsync(int year)
    {
        if (!database.HasDatabase) return new Dictionary<int, DutyNames>();
        return await Task.Run(() =>
        {
            using var connection = Open();
            using var command = Command(connection, null, """
                SELECT k.Datum,COALESCE(v.PersonName,''),COALESCE(l.PersonName,'')
                FROM Aufgaben_Kalender k
                LEFT JOIN Aufgaben v ON v.Id=k.VorsitzId LEFT JOIN Aufgaben l ON l.Id=k.LeserId
                WHERE k.Datum BETWEEN $from AND $to ORDER BY k.rowid;
                """, ("$from", (year - 1) * 100 + 52), ("$to", year * 100 + 99));
            using var reader = command.ExecuteReader();
            var result = new Dictionary<int, DutyNames>();
            while (reader.Read()) result[reader.GetInt32(0)] = new(reader.GetString(1), reader.GetString(2));
            return result;
        });
    }

    public async Task<DutyProposalResult> GenerateProposalAsync(int year, int month)
    {
        var weeks = await dashboard.GetCalendarFromMonthAsync(year, month);
        if (weeks.Count == 0) return new(0, 0);
        return await MutateAsync((connection, transaction) =>
        {
            var people = ReadPeople(connection, transaction);
            var assignments = ReadAssignments(connection, transaction, int.MaxValue);
            var lastUse = LastAssignments(assignments.Values);
            var constraints = ReadConstraints(connection, transaction, weeks[0].WeekKey, weeks[^1].WeekKey);
            foreach (var group in weeks.GroupBy(week => week.MeetingDate.Month))
            {
                var filled = 0;
                var open = 0;
                foreach (var week in group)
                {
                    var current = assignments.GetValueOrDefault(week.WeekKey) ?? new DutyAssignment(week.WeekKey, null, null);
                    var rules = constraints.GetValueOrDefault(week.WeekKey) ?? new WeekConstraints();
                    var chair = current.ChairId;
                    var reader = current.ReaderId;
                    if (chair is null && rules.Allows(true)) chair = Pick(true, reader);
                    if (reader is null && rules.Allows(false)) reader = Pick(false, chair);
                    var updated = current with { ChairId = chair, ReaderId = reader };
                    if (updated != current) SaveWeek(connection, transaction, updated);

                    int? Pick(bool forChair, int? other)
                    {
                        var otherPerson = other.HasValue ? people.GetValueOrDefault(other.Value) : null;
                        // The legacy generator uses the last assigned week plus frequency and reserves frequency 1 for manual choices.
                        var next = people.Values.Where(person => person.Id != -1 && person.Priority > 1 && IsAvailable(person, forChair, otherPerson, rules))
                            .OrderBy(person => lastUse.GetValueOrDefault(person.Id, -1) + person.Priority)
                            .ThenBy(person => person.Id)
                            .FirstOrDefault();
                        if (next is null)
                        {
                            open++;
                            return null;
                        }
                        filled++;
                        lastUse[next.Id] = week.WeekKey;
                        return next.Id;
                    }
                }
                if (filled > 0 || open > 0) return new DutyProposalResult(filled, open, group.Key);
            }
            return new DutyProposalResult(0, 0);
        });
    }

    private static Dictionary<int, int> LastAssignments(IEnumerable<DutyAssignment> assignments)
    {
        var lastUse = new Dictionary<int, int>();
        foreach (var item in assignments)
        {
            if (item.ChairId is int chair) lastUse[chair] = Math.Max(lastUse.GetValueOrDefault(chair), item.WeekKey);
            if (item.ReaderId is int reader) lastUse[reader] = Math.Max(lastUse.GetValueOrDefault(reader), item.WeekKey);
        }
        return lastUse;
    }

    public Task SavePeopleAsync(IReadOnlyList<DutyPersonEdit> edits, IReadOnlyList<DutyPerson> removals) =>
        MutateAsync((connection, transaction) =>
        {
            var people = ReadPeople(connection, transaction);
            var own = ReadOwnSpeakers(connection, transaction).Select(speaker => speaker.Id).ToHashSet();
            foreach (var removed in removals)
            {
                VerifyPerson(removed);
                DeletePerson(connection, transaction, removed.Id);
                people.Remove(removed.Id);
                RecordChange(connection, transaction, PersonEntity, removed.Id, "Delete", removed.Id);
            }

            foreach (var edit in edits)
            {
                var person = edit.Updated with { Name = edit.Updated.Name.Trim() };
                if (person.Name.Length == 0 || person.Priority is < 1 or > 5)
                    throw new InvalidOperationException("Gib für jede Person einen Namen und eine Häufigkeit von 1 bis 5 an.");
                if (person.SpeakerId is int speaker && speaker != edit.Before?.SpeakerId && !own.Contains(speaker))
                    throw new InvalidOperationException("Wähle für die Verknüpfung einen Redner aus deiner Versammlung.");

                if (edit.Before is { } before)
                {
                    VerifyPerson(before);
                    person = person with { Id = before.Id };
                    if (before == person) continue;
                }
                else
                {
                    int id;
                    do { id = Random.Shared.Next(1_000_000_000, 2_000_000_000); }
                    while (people.ContainsKey(id) || HasPersonTombstone(connection, transaction, id));
                    person = person with { Id = id };
                }
                WritePerson(connection, transaction, person);
                people[person.Id] = person;
                RecordChange(connection, transaction, PersonEntity, person.Id, "Upsert", person);
            }

            void VerifyPerson(DutyPerson original)
            {
                if (original.Id == -1 || people.GetValueOrDefault(original.Id) != original)
                    throw new InvalidOperationException("Eine Person wurde zwischenzeitlich geändert. Öffne die Personenliste erneut.");
            }
        });

    public Task SetAssignmentAsync(DutyAssignment expected, bool chair, int? personId) => MutateAsync((connection, transaction) =>
    {
        var current = ReadAssignments(connection, transaction, expected.WeekKey, expected.WeekKey).GetValueOrDefault(expected.WeekKey)
            ?? new(expected.WeekKey, null, null);
        if ((chair ? current.ChairId : current.ReaderId) != (chair ? expected.ChairId : expected.ReaderId))
            throw new InvalidOperationException("Diese Zuteilung wurde zwischenzeitlich geändert. Der Kalender wird neu geladen.");

        if (personId is int id)
        {
            var people = ReadPeople(connection, transaction);
            var rules = ReadConstraints(connection, transaction, current.WeekKey, current.WeekKey).GetValueOrDefault(current.WeekKey) ?? new WeekConstraints();
            var otherId = chair ? current.ReaderId : current.ChairId;
            var other = otherId.HasValue ? people.GetValueOrDefault(otherId.Value) : null;
            if (!people.TryGetValue(id, out var person) || !rules.Allows(chair) || !IsAvailable(person, chair, other, rules))
                throw new InvalidOperationException("Diese Person ist für den Termin nicht verfügbar.");
        }

        var updated = chair ? current with { ChairId = personId } : current with { ReaderId = personId };
        if (updated != current) SaveWeek(connection, transaction, updated);
    });

    private Task MutateAsync(Action<SqliteConnection, SqliteTransaction> action) => MutateAsync((connection, transaction) =>
    {
        action(connection, transaction);
        return true;
    });

    private async Task<T> MutateAsync<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        if (!database.HasDatabase) throw new InvalidOperationException("Es ist keine lokale Datenbank eingerichtet.");
        return await Task.Run(() =>
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            var result = action(connection, transaction);
            transaction.Commit();
            return result;
        });
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database.DatabasePath, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString());
        connection.Open();
        return connection;
    }

    private static Dictionary<int, DutyPerson> ReadPeople(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT Id,COALESCE(PersonName,''),COALESCE(IsVorsitz,0),COALESCE(IsLeser,0),SpeakerId,COALESCE(Rating,3)
            FROM Aufgaben WHERE Id IS NOT NULL ORDER BY rowid;
            """);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<int, DutyPerson>();
        while (reader.Read())
        {
            var id = reader.GetInt32(0);
            var linked = ReadInt(reader, 4);
            result[id] = new(id, reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                linked is < 0 ? null : linked, Math.Clamp(reader.GetInt32(5), 1, 5));
        }
        return result;
    }

    private static IReadOnlyList<DutySpeaker> ReadOwnSpeakers(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT Id,COALESCE(Name,'Redner') FROM Speaker
            WHERE IdConregation=(SELECT CAST(Wert AS INTEGER) FROM Parameter WHERE Name='MeineVersammlung' LIMIT 1)
            ORDER BY Name COLLATE NOCASE,Id;
            """);
        using var reader = command.ExecuteReader();
        var result = new List<DutySpeaker>();
        while (reader.Read()) result.Add(new(reader.GetInt32(0), reader.GetString(1)));
        return result;
    }

    private static Dictionary<int, DutyAssignment> ReadAssignments(SqliteConnection connection, SqliteTransaction transaction, int through, int from = 0)
    {
        using var command = Command(connection, transaction, """
            SELECT Datum,VorsitzId,LeserId FROM Aufgaben_Kalender WHERE Datum BETWEEN $from AND $through ORDER BY rowid;
            """, ("$from", from), ("$through", through));
        using var reader = command.ExecuteReader();
        var result = new Dictionary<int, DutyAssignment>();
        while (reader.Read())
        {
            var week = reader.GetInt32(0);
            result[week] = new(week, ReadInt(reader, 1), ReadInt(reader, 2));
        }
        return result;
    }

    private static Dictionary<int, WeekConstraints> ReadConstraints(SqliteConnection connection, SqliteTransaction transaction, int from, int through)
    {
        using var command = Command(connection, transaction, """
            SELECT Datum,IdAltester,NULL,NULL FROM Invitation WHERE Status=1 AND Datum BETWEEN $from AND $through
            UNION ALL
            SELECT o.Datum,o.IdSpeaker,CASE WHEN COALESCE(o.Reason,0)=0 THEN s.Name END,NULL
            FROM Outside o LEFT JOIN Speaker s ON s.Id=o.IdSpeaker WHERE o.Datum BETWEEN $from AND $through
            UNION ALL
            SELECT Datum,PersonId,NULL,NULL FROM Abwesenheiten WHERE Datum BETWEEN $from AND $through
            UNION ALL
            SELECT Datum,NULL,NULL,Typ FROM Events WHERE Datum BETWEEN $from AND $through;
            """, ("$from", from), ("$through", through));
        using var reader = command.ExecuteReader();
        var result = new Dictionary<int, WeekConstraints>();
        while (reader.Read())
        {
            var week = reader.GetInt32(0);
            if (!result.TryGetValue(week, out var constraints)) result[week] = constraints = new();
            if (ReadInt(reader, 1) is int speaker) constraints.Busy.Add(speaker);
            if (!reader.IsDBNull(2)) constraints.AwayNames.Add(reader.GetString(2));
            if (ReadInt(reader, 3) is int type) constraints.Events.Add(type);
        }
        return result;
    }

    private static IReadOnlyList<DutyChoice> Options(IReadOnlyDictionary<int, DutyPerson> people, WeekConstraints rules, bool chair,
        int? current, int? other, IReadOnlyDictionary<int, int> lastUse, DateTime meeting)
    {
        var result = new List<DutyChoice>();
        var otherPerson = other.HasValue ? people.GetValueOrDefault(other.Value) : null;
        var available = people.Values.Where(person => rules.Allows(chair) && IsAvailable(person, chair, otherPerson, rules))
            .OrderBy(person => person.Id == -1)
            .ThenByDescending(person => !lastUse.ContainsKey(person.Id))
            .ThenByDescending(person => PriorityScore(person, lastUse, meeting))
            .ThenBy(person => person.Name, StringComparer.Create(German, true)).ThenBy(person => person.Id);
        result.AddRange(available.Select(person => new DutyChoice(person.Id, person.Name)));
        if (current is int id && result.All(item => item.Id != id))
            result.Add(new(id, (people.GetValueOrDefault(id)?.Name ?? "Unbekannte Person") + " (nicht verfügbar)", IsUnavailable: true));
        result.Add(new(null, "Keine Zuteilung"));
        return result;
    }

    private static int PriorityScore(DutyPerson person, IReadOnlyDictionary<int, int> lastUse, DateTime meeting)
    {
        if (!lastUse.TryGetValue(person.Id, out var week) || week / 100 is < 1 or > 9998 || week % 100 is < 1 or > 53)
            return person.Priority;
        return Math.Max(1, (meeting - DashboardService.GetMeetingDate(week, (int)meeting.DayOfWeek)).Days) * person.Priority;
    }

    private static bool IsAvailable(DutyPerson person, bool chair, DutyPerson? other, WeekConstraints rules) =>
        (chair ? person.CanChair : person.CanRead) &&
        (person.Id == -1 || (person.Id != other?.Id && (person.SpeakerId is not int speaker
            || (!rules.Busy.Contains(speaker) && speaker != other?.SpeakerId))));

    private static bool AllowsDuty(IReadOnlySet<int> eventTypes, bool chair) =>
        !eventTypes.Contains(2) && !eventTypes.Contains(3) && (chair || !eventTypes.Contains(1));

    private sealed class WeekConstraints
    {
        public HashSet<int> Busy { get; } = [];
        public HashSet<string> AwayNames { get; } = [];
        public HashSet<int> Events { get; } = [];
        public bool Allows(bool chair) => AllowsDuty(Events, chair);
    }

    private static void WritePerson(SqliteConnection c, SqliteTransaction tx, DutyPerson person) =>
        Execute(c, tx, """
            UPDATE Aufgaben SET PersonName=$name,IsVorsitz=$chair,IsLeser=$reader,SpeakerId=$speaker,Rating=$priority WHERE Id=$id;
            INSERT INTO Aufgaben(Id,PersonName,IsVorsitz,IsLeser,SpeakerId,Rating)
            SELECT $id,$name,$chair,$reader,$speaker,$priority WHERE NOT EXISTS(SELECT 1 FROM Aufgaben WHERE Id=$id);
            """, ("$id", person.Id), ("$name", person.Name), ("$chair", person.CanChair), ("$reader", person.CanRead),
            ("$speaker", person.SpeakerId), ("$priority", person.Priority));

    private static void DeletePerson(SqliteConnection c, SqliteTransaction tx, int id) => Execute(c, tx, """
        UPDATE Aufgaben_Kalender SET VorsitzId=NULL WHERE VorsitzId=$id;
        UPDATE Aufgaben_Kalender SET LeserId=NULL WHERE LeserId=$id;
        DELETE FROM Aufgaben_Kalender WHERE VorsitzId IS NULL AND LeserId IS NULL;
        DELETE FROM Aufgaben WHERE Id=$id;
        """, ("$id", id));

    private static void SaveWeek(SqliteConnection connection, SqliteTransaction transaction, DutyAssignment assignment)
    {
        WriteWeek(connection, transaction, assignment);
        RecordChange(connection, transaction, WeekEntity, assignment.WeekKey, "Upsert", assignment);
    }

    private static void WriteWeek(SqliteConnection c, SqliteTransaction tx, DutyAssignment item) => Execute(c, tx, """
        DELETE FROM Aufgaben_Kalender WHERE Datum=$week;
        INSERT INTO Aufgaben_Kalender(Datum,VorsitzId,LeserId)
        SELECT $week,$chair,$reader WHERE $chair IS NOT NULL OR $reader IS NOT NULL;
        """, ("$week", item.WeekKey), ("$chair", item.ChairId), ("$reader", item.ReaderId));

    private static void RecordChange<T>(SqliteConnection c, SqliteTransaction tx, string kind, int key, string operation, T value) =>
        ManagementService.AppendChange(c, tx, kind, EntityId(c, tx, kind, key), operation, JsonSerializer.Serialize(value));

    private static string EntityId(SqliteConnection c, SqliteTransaction tx, string kind, int key) =>
        ManagementService.StableEntityId(c, tx, kind, key.ToString(CultureInfo.InvariantCulture));

    private static bool HasPersonTombstone(SqliteConnection c, SqliteTransaction tx, int id)
    {
        using var command = Command(c, tx, "SELECT 1 FROM SyncChange WHERE EntityType=$kind AND Operation='Delete' AND PayloadJson=$id LIMIT 1;",
            ("$kind", PersonEntity), ("$id", id.ToString(CultureInfo.InvariantCulture)));
        return command.ExecuteScalar() is not null;
    }

    internal static void ApplySync(SqliteConnection c, SqliteTransaction tx, JsonElement payload, SyncWireChange change)
    {
        using var newer = Command(c, tx, """
            SELECT 1 FROM SyncChange WHERE EntityType=$kind AND EntityId=$entity
                AND (Operation='Delete' OR ($operation<>'Delete' AND (CreatedUtc>$date OR (CreatedUtc=$date AND ChangeId>$change)))) LIMIT 1;
            """, ("$kind", change.EntityType), ("$entity", change.EntityId), ("$operation", change.Operation),
            ("$date", change.CreatedUtc), ("$change", change.ChangeId));
        if (newer.ExecuteScalar() is not null) return;

        if (change.EntityType == WeekEntity)
        {
            var week = payload.Deserialize<DutyAssignment>() ?? throw new JsonException();
            WriteWeek(c, tx, week with
            {
                ChairId = week.ChairId is int chair && HasPersonTombstone(c, tx, chair) ? null : week.ChairId,
                ReaderId = week.ReaderId is int reader && HasPersonTombstone(c, tx, reader) ? null : week.ReaderId
            });
        }
        else if (change.Operation == "Delete")
        {
            var id = payload.GetInt32();
            if (id != -1) DeletePerson(c, tx, id);
        }
        else
        {
            var person = payload.Deserialize<DutyPerson>() ?? throw new JsonException();
            if (person.Id != -1 && !HasPersonTombstone(c, tx, person.Id)) WritePerson(c, tx, person);
        }
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = c.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(c, tx, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static int? ReadInt(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
}

public sealed record DutyPerson(int Id, string Name, bool CanChair, bool CanRead, int? SpeakerId, int Priority);
public sealed record DutyPersonEdit(DutyPerson? Before, DutyPerson Updated);
public sealed record DutyProposalResult(int Filled, int Open, int? Month = null);
public sealed record DutySpeaker(int Id, string Name);
public sealed record DutyPeople(bool HasDatabase, IReadOnlyList<DutyPerson> People, IReadOnlyList<DutySpeaker> OwnSpeakers);
public sealed record DutyAssignment(int WeekKey, int? ChairId, int? ReaderId);
public sealed record DutyChoice(int? Id, string Name, bool IsUnavailable = false);
public sealed record DutyNames(string Chair, string Reader);
public sealed record DutyWeek(int WeekKey, DateTime Date, string Plan, string Away, DutyAssignment Assignment,
    IReadOnlyList<DutyChoice> Chairs, IReadOnlyList<DutyChoice> Readers, bool CanChair, bool CanRead);

public sealed record PlanningGaps(DateTime? Talk, DateTime? Chair, DateTime? Reader, int ThroughYear);
