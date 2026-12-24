using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui;

internal static class DatabaseFiles
{
    private const string LastExportKey = "LastDatabaseExportUtc";

    internal static void ClearLastExport() => Preferences.Default.Remove(LastExportKey);

    internal static DateTimeOffset? LastExportUtc
    {
        get
        {
            var ticks = Preferences.Default.Get(LastExportKey, 0L);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }
    }

    internal static async Task DeleteLocalAsync(LegacyDatabaseImporter database, LanSyncService sync,
        AppSettings settings, bool requireDemo = false)
    {
        await sync.RunDatabaseMaintenanceAsync(async () =>
        {
            if (requireDemo && !(await database.GetStatusAsync()).IsDemo)
                throw new InvalidOperationException("Auf diesem Gerät ist keine Demo-Datenbank aktiv.");

            await database.DeleteLocalDatabaseAsync();
            ClearLastExport();
            settings.SetDemoMode(false);
        });
    }

    internal static async Task<bool> ExportAsync(Window window, LegacyDatabaseImporter database)
    {
        var snapshot = await database.CreateBackupAsync();
        try
        {
            var name = $"Vortragsmanager-Sicherung-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.sqlite3";
            if (!await SaveAsync(window, snapshot, database.DatabasePath, name)) return false;
            Preferences.Default.Set(LastExportKey, DateTimeOffset.UtcNow.UtcTicks);
            return true;
        }
        finally { File.Delete(snapshot); }
    }

    internal static Task<FileResult?> PickAsync() => FilePicker.Default.PickAsync(new PickOptions
    {
        PickerTitle = "Vortragsmanager-Datenbank oder Sicherung auswählen",
        FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
        {
            [DevicePlatform.WinUI] = new[] { ".sqlite3", ".sqlite", ".db" },
            [DevicePlatform.Android] = new[] { "*/*" },
            [DevicePlatform.iOS] = new[] { "public.data" }
        })
    });

    private static async Task<bool> SaveAsync(Window window, string snapshotPath, string databasePath, string suggestedName)
    {
#if WINDOWS
        if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
            throw new InvalidOperationException("Das Fenster für die Dateiauswahl ist nicht verfügbar.");
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedName) };
        picker.FileTypeChoices.Add("Vortragsmanager-Sicherung", new List<string> { ".sqlite3" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow));
        var selection = await picker.PickSaveFileAsync();
        if (selection is null) return false;
        if (string.Equals(selection.Path, databasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Wähle für die Sicherung eine andere Datei als die laufende Datenbank.");
        using var randomAccess = await selection.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        using var destination = randomAccess.AsStreamForWrite();
        destination.SetLength(0);
        await WriteSnapshotAsync(snapshotPath, destination);
        return true;
#elif ANDROID
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is not MainActivity activity)
            throw new InvalidOperationException("Das Fenster für die Dateiauswahl ist nicht verfügbar.");
        var location = await activity.PickBackupDestinationAsync(suggestedName);
        if (location is null) return false;
        using var destination = activity.ContentResolver?.OpenOutputStream(location, "wt")
            ?? throw new IOException("Die ausgewählte Datei konnte nicht zum Schreiben geöffnet werden.");
        await WriteSnapshotAsync(snapshotPath, destination);
        return true;
#elif IOS
        return await IosDatabaseExport.SaveAsync(snapshotPath, suggestedName);
#else
        throw new PlatformNotSupportedException("Der Datei-Export ist auf dieser Plattform nicht verfügbar.");
#endif
    }

    private static async Task WriteSnapshotAsync(string snapshotPath, Stream destination)
    {
        await using var snapshot = File.OpenRead(snapshotPath);
        await snapshot.CopyToAsync(destination);
        await destination.FlushAsync();
    }
}
