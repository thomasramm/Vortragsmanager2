using System.Globalization;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui;

internal static class SyncProgressText
{
    internal static string LastSync(LocalSyncProgress progress) =>
        progress.LastSuccessfulSync?.ToLocalTime().ToString("dd.MM.yyyy 'um' HH:mm", CultureInfo.GetCultureInfo("de-DE"))
        ?? "Noch kein Abgleich protokolliert.";

    internal static string Pending(LocalSyncProgress progress) => progress.PendingLocalChanges switch
    {
        0 => "Keine lokalen Änderungen ausstehend.",
        1 => "1 lokale Änderung steht zum Abgleich aus.",
        _ => $"{progress.PendingLocalChanges} lokale Änderungen stehen zum Abgleich aus."
    };
}
