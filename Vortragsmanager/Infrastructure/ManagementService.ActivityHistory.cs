using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class ManagementService
{
    // Zeitstempel ohne Zeitzone stammen aus der lokalen Uhr. Zeitstempel mit Offset werden lokal angezeigt.
    private const string ActivityLocalDaySql = """
        CASE WHEN upper(substr(a.Datum,-1))='Z' OR (substr(a.Datum,-6,1) IN ('+','-') AND substr(a.Datum,-3,1)=':')
             THEN date(a.Datum,'localtime') ELSE date(a.Datum) END
        """;

    private const string ActivityPeriodSql = """
        CASE
            WHEN ({day}) >= $tomorrow THEN 6
            WHEN ({day}) >= $today THEN 0
            WHEN ({day}) >= $monday THEN 1
            WHEN ({day}) >= $month THEN 2
            WHEN ({day}) >= $previousMonth THEN 3
            WHEN ({day}) >= $year THEN 4
            ELSE 5
        END
        """;

    private static readonly string ActivityPeriodExpression = ActivityPeriodSql.Replace("{day}", "localDay", StringComparison.Ordinal);

    internal Task<IReadOnlyList<ActivityPeriodGroup>> GetActivityPeriodsAsync(DateOnly today) =>
        ReadActivityDatabaseAsync<IReadOnlyList<ActivityPeriodGroup>>(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                WITH activityDates AS (SELECT {ActivityLocalDaySql} AS localDay FROM Activity a)
                SELECT {ActivityPeriodExpression} AS period, COUNT(*), (SELECT MAX(rowid) FROM Activity)
                FROM activityDates GROUP BY period ORDER BY period;
                """;
            BindActivityPeriodDates(command, today);
            using var reader = command.ExecuteReader();
            var groups = new List<ActivityPeriodGroup>();
            while (reader.Read()) groups.Add(new((ActivityPeriod)reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2)));
            return groups;
        }, Array.Empty<ActivityPeriodGroup>());

    internal Task<IReadOnlyList<ActivityHistoryItem>> GetActivitiesForPeriodAsync(DateOnly today, ActivityPeriodGroup group,
        int offset, int limit) =>
        ReadActivityDatabaseAsync(connection => ReadRecentActivities(connection, null,
            page: new ActivityHistoryPage(today, group, offset, limit)), Array.Empty<ActivityHistoryItem>());

    private async Task<T> ReadActivityDatabaseAsync<T>(Func<SqliteConnection, T> read, T empty)
    {
        var status = await database.GetStatusAsync();
        if (!status.HasDatabase || status.DatabasePath is null) return empty;
        return await Task.Run(() =>
        {
            using var connection = Open(status.DatabasePath);
            return read(connection);
        });
    }

    private static void BindActivityPeriodDates(SqliteCommand command, DateOnly today)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateOnly(today.Year, today.Month, 1);
        Add("$tomorrow", today.AddDays(1));
        Add("$today", today);
        Add("$monday", monday);
        Add("$month", month);
        Add("$previousMonth", month.AddMonths(-1));
        Add("$year", new DateOnly(today.Year, 1, 1));

        void Add(string name, DateOnly date) => command.Parameters.AddWithValue(name, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    internal Task<UndoPreview> PreviewUndoAsync(string actionId) => UseRosterDatabaseAsync(connection =>
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        return PlanningHistory.Preview(connection, transaction, actionId);
    });

    internal Task ApplyUndoAsync(string actionId) => UseRosterDatabaseAsync(connection =>
    {
        using var transaction = connection.BeginTransaction();
        PlanningHistory.Undo(connection, transaction, actionId);
        transaction.Commit();
        return true;
    });

    private sealed record ActivityHistoryPage(DateOnly Today, ActivityPeriodGroup Group, int Offset, int Limit);
}

internal enum ActivityPeriod
{
    Today = 0, ThisWeek = 1, ThisMonth = 2, LastMonth = 3, ThisYear = 4, Older = 5, Future = 6
}

internal sealed record ActivityPeriodGroup(ActivityPeriod Period, int Count, long LastRowId)
{
    internal string Title => Period switch
    {
        ActivityPeriod.Today => "Heute",
        ActivityPeriod.ThisWeek => "Diese Woche",
        ActivityPeriod.ThisMonth => "Dieser Monat",
        ActivityPeriod.LastMonth => "Letzter Monat",
        ActivityPeriod.ThisYear => "Dieses Jahr",
        ActivityPeriod.Future => "Zukünftiges Datum",
        _ => "Älter"
    };
}
