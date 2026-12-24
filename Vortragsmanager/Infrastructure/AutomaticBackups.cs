using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Infrastructure;

internal sealed class AutomaticBackups(LegacyDatabaseImporter database, LanSyncService sync, AppSettings settings)
{
    private const string TimestampFormat = "yyyyMMdd'T'HHmmssfffffff'Z'";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string DirectoryPath => Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "AutomaticBackups");
    internal string? LastError { get; private set; }
    internal bool HasEntries => Directory.Exists(DirectoryPath) && Directory.EnumerateFiles(DirectoryPath, "*.sqlite3").Any();

    internal async Task CreateIfDueAsync()
    {
        if (!settings.AutomaticBackupsEnabled || !database.HasDatabase || !await _gate.WaitAsync(0)) return;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var entries = ReadEntries();
            if (entries.Length > 0 && entries[0] <= now && now - entries[0] < TimeSpan.FromMinutes(15)) return;
            await SaveSnapshotAsync();

            var today = now.LocalDateTime.Date;
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            var month = new DateTime(today.Year, today.Month, 1);
            var oldestMonth = month.AddMonths(-12);
            var retainedPeriods = new HashSet<DateTime>();
            foreach (var timestamp in ReadEntries())
            {
                var local = timestamp.LocalDateTime;
                if (local.Date >= today) continue;

                var period = local.Date >= monday ? local.Date.AddHours(local.Hour)
                    : local.Date >= month ? local.Date : new DateTime(local.Year, local.Month, 1);
                if (local.Date < oldestMonth || !retainedPeriods.Add(period))
                    File.Delete(GetPath(timestamp));
            }
            LastError = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException or InvalidDataException)
        {
            LastError = exception.Message;
            System.Diagnostics.Debug.WriteLine(exception);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<DateTimeOffset>> GetEntriesAsync()
    {
        await _gate.WaitAsync();
        try { return ReadEntries(); }
        finally { _gate.Release(); }
    }

    internal async Task DeleteAsync(DateTimeOffset timestamp)
    {
        await _gate.WaitAsync();
        try { File.Delete(GetPath(timestamp)); }
        finally { _gate.Release(); }
    }

    internal async Task RestoreAsync(DateTimeOffset timestamp)
    {
        await _gate.WaitAsync();
        try
        {
            await sync.RunDatabaseMaintenanceAsync(async () =>
            {
                var path = GetPath(timestamp);
                await using var snapshot = File.OpenRead(path);
                await SaveSnapshotAsync();
                await database.ImportAsync(snapshot, DeviceInfo.Current.Name, Path.GetFileName(path), replaceExisting: true);
                DatabaseFiles.ClearLastExport();
                settings.SetDemoMode((await database.GetStatusAsync()).IsDemo);
            });
        }
        finally { _gate.Release(); }
    }

    private DateTimeOffset[] ReadEntries() => Directory.Exists(DirectoryPath)
        ? Directory.EnumerateFiles(DirectoryPath, "*.sqlite3")
            .Select(path => DateTimeOffset.TryParseExact(Path.GetFileNameWithoutExtension(path), TimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : (DateTimeOffset?)null)
            .OfType<DateTimeOffset>().OrderDescending().ToArray()
        : [];

    private string GetPath(DateTimeOffset timestamp) =>
        Path.Combine(DirectoryPath, timestamp.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture) + ".sqlite3");

    private async Task SaveSnapshotAsync()
    {
        var snapshot = await database.CreateAutomaticBackupAsync();
        if (snapshot is null) return;
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.Move(snapshot, GetPath(DateTimeOffset.UtcNow));
        }
        finally { File.Delete(snapshot); }
    }
}
