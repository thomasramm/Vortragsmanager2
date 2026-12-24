using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class DashboardService(LegacyDatabaseImporter database)
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");

    public async Task<IReadOnlyList<UpcomingWeek>> GetUpcomingWeeksAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || string.IsNullOrWhiteSpace(status.DatabasePath))
            return [];

        return await Task.Run(() => ReadUpcomingWeeks(status.DatabasePath, DateTime.Today, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<UpcomingWeek>> GetYearPlanAsync(int year, CancellationToken cancellationToken = default) =>
        GetYearPlanAsync(year, false, cancellationToken);

    internal Task<IReadOnlyList<UpcomingWeek>> GetYearPlanForPdfAsync(int year, CancellationToken cancellationToken) =>
        GetYearPlanAsync(year, true, cancellationToken);

    private async Task<IReadOnlyList<UpcomingWeek>> GetYearPlanAsync(int year, bool bookingsOnly, CancellationToken cancellationToken)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || string.IsNullOrWhiteSpace(status.DatabasePath))
            return [];

        return await Task.Run(() => ReadYearPlan(status.DatabasePath, year, bookingsOnly, cancellationToken), cancellationToken);
    }

    public async Task<IReadOnlyList<PlanCalendarMonth>> GetYearCalendarAsync(int year, CancellationToken cancellationToken = default)
    {
        var months = await GetCalendarAsync(year, null, cancellationToken);
        if (!months.HasDatabase) return [];
        return Enumerable.Range(1, 12)
            .Select(month => new PlanCalendarMonth(month, GermanCulture.DateTimeFormat.GetMonthName(month),
                months.Weeks.Where(week => week.MeetingDate.Month == month).ToArray()))
            .ToArray();
    }

    internal async Task<IReadOnlyList<PlanCalendarWeek>> GetCalendarFromMonthAsync(int year, int month) =>
        (await GetCalendarAsync(year, month, CancellationToken.None)).Weeks;

    private async Task<(bool HasDatabase, IReadOnlyList<PlanCalendarWeek> Weeks)> GetCalendarAsync(int year, int? month, CancellationToken cancellationToken)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || string.IsNullOrWhiteSpace(status.DatabasePath)) return (false, []);
        return await Task.Run(() =>
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = status.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            var ownCongregationId = ReadParameter(connection, "MeineVersammlung", -1, transaction);
            var meetingDay = ReadParameter(connection, "Wochentag", 0, transaction);
            var beginning = month.HasValue ? new DateTime(year, month.Value, 1) : new DateTime(year, 1, 1);
            var count = 56 - (beginning.DayOfYear - 1) / 7;
            var dates = Enumerable.Range(0, count).Select(offset => GetWeekKey(beginning.AddDays(7 * offset))).Distinct()
                .Select(week => (WeekKey: week, Date: GetMeetingDate(week, meetingDay)))
                .Where(item => item.Date.Year == year && item.Date.Month >= (month ?? 1))
                .ToDictionary(item => item.WeekKey, item => item.Date);
            var entries = ReadCalendarEntries(connection, transaction, dates, ownCongregationId, cancellationToken);
            var weeks = dates.OrderBy(item => item.Value).Select(item =>
                new PlanCalendarWeek(item.Key, item.Value, entries[item.Key], entries[item.Key].Count == 0)).ToArray();
            return (true, (IReadOnlyList<PlanCalendarWeek>)weeks);
        }, cancellationToken);
    }

    private static Dictionary<int, List<PlanCalendarEntry>> ReadCalendarEntries(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyDictionary<int, DateTime> dates, int ownCongregationId, CancellationToken token)
    {
        var weeks = dates.Keys.ToDictionary(week => week, _ => new List<PlanCalendarEntry>());
        if (weeks.Count == 0) return weeks;
        var firstWeek = dates.Keys.Min();
        var lastWeek = dates.Keys.Max();

        SqliteCommand ReadRange(string sql)
        {
            token.ThrowIfCancellationRequested();
            var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$firstWeek", firstWeek);
            command.Parameters.AddWithValue("$lastWeek", lastWeek);
            return command;
        }

        using (var command = ReadRange($"""
            SELECT i.Status,i.IdAltester,i.IdVortrag,i.IdConregation,COALESCE(i.ErinnerungsmailGesendet,0),
                   COALESCE(s.Name,'Redner unbekannt'),COALESCE(c.Name,'Versammlung unbekannt'),i.Kommentar,COALESCE(t.Thema,''),s.IdConregation,COALESCE({TalkCatalogService.ExpirySql},''),i.Datum
            FROM Invitation i LEFT JOIN Speaker s ON s.Id=i.IdAltester
            LEFT JOIN Conregation c ON c.Id=i.IdConregation LEFT JOIN Talks t ON t.Nummer=i.IdVortrag
            WHERE i.Datum BETWEEN $firstWeek AND $lastWeek ORDER BY i.Datum,i.Status,s.Name,i.rowid;
            """))
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.GetValue(11) is not long value || !weeks.TryGetValue((int)value, out var entries)) continue;
                var weekKey = (int)value;
                var status = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                var speakerId = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1);
                var talkId = reader.IsDBNull(2) ? (int?)null : reader.GetInt32(2);
                var congregationId = reader.IsDBNull(3) ? (int?)null : reader.GetInt32(3);
                var speaker = ReadText(reader, 5) ?? "Redner unbekannt";
                var congregation = ReadText(reader, 6) ?? "Versammlung unbekannt";
                var talkTitle = ReadText(reader, 8) ?? "";
                var talk = talkId is null ? "" : $" · Vortrag {talkId}{(talkTitle.Length == 0 ? "" : $" · {talkTitle}")}";
                var label = status == 0 ? $"Anfrage · {congregation}" : $"{speaker}{talk}";
                var isOwnCongregation = ownCongregationId >= 0 && !reader.IsDBNull(9) && reader.GetInt32(9) == ownCongregationId;
                entries.Add(new PlanCalendarEntry(weekKey, status == 0 ? PlanCalendarEntryKind.Request : PlanCalendarEntryKind.Booking, label, speakerId, talkId, congregationId, reader.GetInt32(4) != 0, IsOwnCongregation: isOwnCongregation, SpeakerName: speaker, Warning: status == 1 ? TalkCatalogService.Warning(reader.GetString(10), dates[weekKey]) : null));
            }
        }
        using (var command = ReadRange($"""
            SELECT e.Typ,e.Name,e.Thema,e.VORTRAGENDER,e.IdVortrag,COALESCE(t.Thema,''),COALESCE({TalkCatalogService.ExpirySql},''),e.Datum
            FROM Events e LEFT JOIN Talks t ON t.Nummer=e.IdVortrag
            WHERE e.Datum BETWEEN $firstWeek AND $lastWeek ORDER BY e.Datum,e.Typ,e.Name,e.rowid;
            """))
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.GetValue(7) is not long value || !weeks.TryGetValue((int)value, out var entries)) continue;
                var weekKey = (int)value;
                var type = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                var name = ReadText(reader, 1) ?? "Ereignis";
                var topic = ReadText(reader, 2) ?? "";
                var speaker = ReadText(reader, 3) ?? "";
                var talkId = reader.IsDBNull(4) ? (int?)null : reader.GetInt32(4);
                var talkTitle = ReadText(reader, 5) ?? "";
                var details = string.Join(" · ", new[] { topic, speaker, talkId is null ? "" : $"Vortrag {talkId}{(talkTitle.Length == 0 ? "" : $" · {talkTitle}")}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
                entries.Add(new PlanCalendarEntry(weekKey, PlanCalendarEntryKind.Event, details.Length == 0 ? name : $"{name} · {details}", null, talkId, null, false, type, name, topic, speaker, Warning: TalkCatalogService.Warning(reader.GetString(6), dates[weekKey])));
            }
        }
        if (weeks.Values.Any(entries => entries.Count == 0))
        {
            using var command = ReadRange("SELECT DISTINCT Datum FROM OpenInquiryOptions WHERE Datum BETWEEN $firstWeek AND $lastWeek;");
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.GetValue(0) is long value && weeks.TryGetValue((int)value, out var entries) && entries.Count == 0)
                    entries.Add(new((int)value, PlanCalendarEntryKind.Request, "Anfrage offen", null, null, null, false));
            }
        }
        return weeks;
    }

    public async Task<IReadOnlyDictionary<int, string>> GetYearAbsencesAsync(int year)
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase || status.DatabasePath is null) return new Dictionary<int, string>();
        return await Task.Run<IReadOnlyDictionary<int, string>>(() =>
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = status.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH Unavailable(WeekKey,SpeakerId) AS (
                    SELECT Datum,PersonId FROM Abwesenheiten
                    UNION
                    SELECT Datum,IdSpeaker FROM Outside WHERE Reason=1
                )
                SELECT u.WeekKey, s.Name FROM Unavailable u JOIN Speaker s ON s.Id=u.SpeakerId
                WHERE u.WeekKey BETWEEN $from AND $to AND s.IdConregation=$own
                    AND s.Name IS NOT NULL AND TRIM(s.Name)<>''
                ORDER BY u.WeekKey, s.Name COLLATE NOCASE;
                """;
            command.Parameters.AddWithValue("$from", (year - 1) * 100 + 52);
            command.Parameters.AddWithValue("$to", year * 100 + 99);
            command.Parameters.AddWithValue("$own", ReadParameter(connection, "MeineVersammlung", -1));
            using var reader = command.ExecuteReader();
            var items = new List<(int Week, string Name)>();
            while (reader.Read()) items.Add((reader.GetInt32(0), reader.GetString(1)));
            return items.GroupBy(item => item.Week).ToDictionary(group => group.Key,
                group => string.Join(", ", group.Select(item => item.Name)));
        });
    }

    public async Task<IReadOnlyList<SpeakerExportItem>> GetSpeakerExportListAsync(CancellationToken cancellationToken = default)
    {
        var status = await database.GetStatusAsync(cancellationToken);
        if (!status.HasDatabase || status.DatabasePath is null) return [];
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = status.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            var congregationId = ReadParameter(connection, "MeineVersammlung", -1);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT s.Name,COALESCE(s.Telefon,''),COALESCE(s.Mobil,''),COALESCE(s.InfoPublic,''),
                       (SELECT group_concat(talks.Nummer, ', ') FROM (SELECT DISTINCT t.Nummer FROM Speaker_Vortrag sv JOIN Talks t ON t.Nummer=sv.IdTalk WHERE sv.IdSpeaker=s.Id ORDER BY t.Nummer) talks)
                FROM Speaker s WHERE s.IdConregation=$congregation AND COALESCE(s.Aktiv,1)<>0 ORDER BY s.Name;
                """;
            command.Parameters.AddWithValue("$congregation", congregationId);
            using var reader = command.ExecuteReader();
            var rows = new List<SpeakerExportItem>();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                rows.Add(new SpeakerExportItem(ReadText(reader, 0) ?? "", ReadText(reader, 1) ?? "", ReadText(reader, 2) ?? "", ReadText(reader, 4) ?? "", ReadText(reader, 3) ?? ""));
            }
            return (IReadOnlyList<SpeakerExportItem>)rows;
        }, cancellationToken);
    }

    private static IReadOnlyList<UpcomingWeek> ReadUpcomingWeeks(string path, DateTime today, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();

        var meetingDay = ReadParameter(connection, "Wochentag", defaultValue: 0);
        var start = GetMeetingDate(GetWeekKey(today), meetingDay) < today ? 1 : 0;
        var weeks = Enumerable.Range(start, 3)
            .Select(offset => today.AddDays(7 * offset))
            .Select(date => CreateWeek(connection, date, meetingDay, cancellationToken))
            .ToArray();

        return weeks;
    }

    private static IReadOnlyList<UpcomingWeek> ReadYearPlan(string path, int year, bool bookingsOnly, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();

        var meetingDay = ReadParameter(connection, "Wochentag", defaultValue: 0);
        var uniqueWeeks = new HashSet<int>();
        var weeks = new List<UpcomingWeek>();
        var beginning = new DateTime(year, 1, 1);

        for (var offset = 0; offset < 56; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var weekKey = GetWeekKey(beginning.AddDays(7 * offset));
            if (!uniqueWeeks.Add(weekKey))
                continue;

            if (GetMeetingDate(weekKey, meetingDay).Year == year)
                weeks.Add(CreateWeek(connection, beginning.AddDays(7 * offset), meetingDay, cancellationToken, bookingsOnly));
        }

        return weeks.OrderBy(week => week.MeetingDateValue).ToArray();
    }

    private static UpcomingWeek CreateWeek(SqliteConnection connection, DateTime referenceDate, int meetingDay, CancellationToken cancellationToken, bool bookingsOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var weekKey = GetWeekKey(referenceDate);
        var meetingDate = GetMeetingDate(weekKey, meetingDay);
        var ownEntries = ReadOwnPlan(connection, weekKey);
        var externalEntries = ReadExternalSpeakers(connection, weekKey, bookingsOnly);
        return new UpcomingWeek(
            weekKey,
            $"KW {weekKey % 100:00}",
            meetingDate.ToString("dddd, d. MMMM yyyy", GermanCulture),
            JoinSchedule(ownEntries, "Noch nichts eingeplant"),
            JoinSchedule(externalEntries, UpcomingWeek.NoExternalPlan),
            meetingDate)
        {
            OwnEntries = ownEntries,
            ExternalEntries = externalEntries
        };
    }

    private static string JoinSchedule<TBooking>(IReadOnlyList<ScheduleEntry<TBooking>> entries, string emptyText)
        where TBooking : class =>
        entries.Count == 0 ? emptyText : string.Join(Environment.NewLine + Environment.NewLine, entries.Select(entry => entry.Text));

    private static IReadOnlyList<ScheduleEntry<PlanAssignment>> ReadOwnPlan(SqliteConnection connection, int weekKey)
    {
        var entries = new List<ScheduleEntry<PlanAssignment>>();
        using (var invitation = connection.CreateCommand())
        {
            invitation.CommandText = """
                SELECT i.Status, i.IdConregation, requested.Name, s.Name, speakerCongregation.Name,
                       i.IdVortrag, t.Thema, i.Kommentar, i.IdAltester
                FROM Invitation i
                LEFT JOIN Conregation requested ON requested.Id = i.IdConregation
                LEFT JOIN Speaker s ON s.Id = i.IdAltester
                LEFT JOIN Conregation speakerCongregation ON speakerCongregation.Id = s.IdConregation
                LEFT JOIN Talks t ON t.Nummer = i.IdVortrag
                WHERE i.Datum = $week
                ORDER BY i.Status, s.Name;
                """;
            invitation.Parameters.AddWithValue("$week", weekKey);
            using var reader = invitation.ExecuteReader();
            while (reader.Read())
            {
                var status = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                var requestedCongregation = ReadText(reader, 2);
                var speakerName = ReadText(reader, 3);
                var speakerCongregation = ReadText(reader, 4);
                var talkNumber = reader.IsDBNull(5) ? null : reader.GetInt32(5).ToString(CultureInfo.InvariantCulture);
                var talkTitle = ReadText(reader, 6);
                var comment = ReadText(reader, 7);

                var entry = status switch
                {
                    0 => $"Anfrage offen bei {ValueOr(requestedCongregation, "unbekannte Versammlung")}",
                    1 => $"{ValueOr(speakerName, "Redner unbekannt")}{(string.IsNullOrWhiteSpace(speakerCongregation) ? "" : $" · {speakerCongregation}")}",
                    _ => ValueOr(speakerName, "Termin eingetragen")
                };
                if (!string.IsNullOrWhiteSpace(talkNumber))
                    entry += $"\nVortrag {talkNumber}{(string.IsNullOrWhiteSpace(talkTitle) ? "" : $" · {talkTitle}")}";
                if (!string.IsNullOrWhiteSpace(comment))
                    entry += $"\n{comment}";
                var booking = status == 1 && !reader.IsDBNull(1) && !reader.IsDBNull(5) && !reader.IsDBNull(8)
                    ? new PlanAssignment(weekKey, reader.GetInt32(8), reader.GetInt32(5), reader.GetInt32(1))
                    : null;
                entries.Add(new(entry, booking));
            }
        }

        using (var events = connection.CreateCommand())
        {
            events.CommandText = """
                SELECT e.Name, e.Thema, e.Vortragender, e.Typ, e.IdVortrag, t.Thema
                FROM Events e
                LEFT JOIN Talks t ON t.Nummer = e.IdVortrag
                WHERE e.Datum = $week
                ORDER BY e.Typ, e.Name;
                """;
            events.Parameters.AddWithValue("$week", weekKey);
            using var reader = events.ExecuteReader();
            while (reader.Read())
            {
                var title = ValueOr(ReadText(reader, 0), "Ereignis");
                var topic = ReadText(reader, 1);
                var speaker = ReadText(reader, 2);
                var talkNumber = reader.IsDBNull(4) ? null : reader.GetInt32(4).ToString(CultureInfo.InvariantCulture);
                var talkTitle = ReadText(reader, 5);
                var details = new List<string>();
                if (!string.IsNullOrWhiteSpace(topic)) details.Add(topic);
                if (!string.IsNullOrWhiteSpace(speaker)) details.Add(speaker);
                if (!string.IsNullOrWhiteSpace(talkNumber)) details.Add($"Vortrag {talkNumber}{(string.IsNullOrWhiteSpace(talkTitle) ? "" : $" · {talkTitle}")}");
                entries.Add(new(details.Count == 0 ? title : $"{title}\n{string.Join(" · ", details)}"));
            }
        }

        return entries;
    }

    private static IReadOnlyList<ScheduleEntry<ExternalBookingCalendarEntry>> ReadExternalSpeakers(SqliteConnection connection, int weekKey, bool bookingsOnly)
    {
        var entries = new List<ScheduleEntry<ExternalBookingCalendarEntry>>();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.Name, c.Name, o.Reason, o.IdTalk, t.Thema, o.IdSpeaker, o.IdConregation,
                   {ExternalBookingService.MeetingDaySql}
            FROM Outside o
            LEFT JOIN Speaker s ON s.Id = o.IdSpeaker
            LEFT JOIN Conregation c ON c.Id = o.IdConregation
            LEFT JOIN Talks t ON t.Nummer = o.IdTalk
            WHERE o.Datum = $week AND
                ($bookingsOnly=0 OR (COALESCE(o.Reason,0)=0 AND ($own<0 OR s.IdConregation=$own)))
            ORDER BY s.Name, c.Name;
            """;
        command.Parameters.AddWithValue("$week", weekKey);
        command.Parameters.AddWithValue("$bookingsOnly", bookingsOnly);
        command.Parameters.AddWithValue("$own", bookingsOnly ? ReadParameter(connection, "MeineVersammlung", -1) : -1);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var speaker = ValueOr(ReadText(reader, 0), "Redner unbekannt");
            var congregation = ReadText(reader, 1);
            var reason = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
            if (reason == 1)
            {
                entries.Add(new($"{speaker} · nicht verfügbar"));
                continue;
            }

            var talkNumber = reader.IsDBNull(3) ? null : reader.GetInt32(3).ToString(CultureInfo.InvariantCulture);
            var talkTitle = ReadText(reader, 4);
            var entry = string.IsNullOrWhiteSpace(congregation) ? speaker : $"{speaker} in {congregation}";
            var talk = talkNumber is null ? "" : $"Vortrag {talkNumber}{(string.IsNullOrWhiteSpace(talkTitle) ? "" : $" · {talkTitle}")}";
            if (talk.Length > 0) entry += $"\n{talk}";
            var booking = reason == 0 && !reader.IsDBNull(5) && !reader.IsDBNull(6)
                ? new ExternalBookingCalendarEntry(GetMeetingDate(weekKey, reader.GetInt32(7)), weekKey,
                    reader.GetInt32(5), reader.GetInt32(6), reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    speaker, congregation ?? "Versammlung unbekannt", talk)
                : null;
            entries.Add(new(entry, booking));
        }

        return entries;
    }

    private static int ReadParameter(SqliteConnection connection, string name, int defaultValue, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Wert FROM Parameter WHERE Name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", name);
        var value = command.ExecuteScalar() as string;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : defaultValue;
    }

    private static string? ReadText(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string ValueOr(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    internal static int GetWeekKey(DateTime date)
    {
        var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var year = monday.Year;
        var firstMonday = new DateTime(year, 1, 1);
        firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var week = (int)((monday - firstMonday).TotalDays / 7) + 1;

        if (monday.Month == 1 && week > 51)
            year--;
        else if (monday.Month == 12 && week == 1)
            year++;

        return year * 100 + week;
    }

    internal static DateTime GetMeetingDate(int weekKey, int meetingDay)
    {
        var year = weekKey / 100;
        var week = weekKey % 100;
        var firstMonday = new DateTime(year, 1, 1);
        firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var dayOffset = meetingDay == 0 ? 6 : meetingDay - 1;
        return firstMonday.AddDays((week - 1) * 7 + dayOffset);
    }
}

public sealed record UpcomingWeek(int WeekKey, string WeekLabel, string MeetingDate, string OwnPlan, string ExternalPlan, DateTime MeetingDateValue)
{
    internal IReadOnlyList<ScheduleEntry<PlanAssignment>> OwnEntries { get; init; } = [];
    internal IReadOnlyList<ScheduleEntry<ExternalBookingCalendarEntry>> ExternalEntries { get; init; } = [];
    internal const string NoExternalPlan = "Keine auswärtigen Termine";
    public bool IsUnplanned => OwnPlan == "Noch nichts eingeplant";
    public bool HasExternalPlan => ExternalPlan != NoExternalPlan;
    public bool HasPlanEntry => !IsUnplanned;
}

internal sealed record ScheduleEntry<TBooking>(string Text, TBooking? Booking = null) where TBooking : class;

public sealed record SpeakerExportItem(string Name, string Phone, string Mobile, string Talks, string PublicInfo);

public enum PlanCalendarEntryKind { Booking, Request, Event }

public sealed record PlanCalendarEntry(int WeekKey, PlanCalendarEntryKind Kind, string Label, int? SpeakerId, int? TalkId, int? CongregationId, bool ReminderSent, int? EventType = null, string? EventName = null, string? EventTopic = null, string? EventSpeaker = null, bool IsOwnCongregation = false, string? SpeakerName = null, string? Warning = null);

public sealed record PlanCalendarWeek(int WeekKey, DateTime MeetingDate, IReadOnlyList<PlanCalendarEntry> Entries, bool IsUnplanned);

public sealed record PlanCalendarMonth(int Number, string Name, IReadOnlyList<PlanCalendarWeek> Weeks);
