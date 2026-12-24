using System.Xml;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class CongregationsPage
{
    private async void OnImportRosterClicked(object? sender, EventArgs e)
    {
        if (_editingRoster || _selectedRoster is not { } roster) return;
        _editingRoster = true;
        try
        {
            if (!await DisplayAlertAsync("Rednerliste importieren",
                $"Ziel: {roster.Congregation.Name}\n\nXLSX oder CSV mit den Spalten „Name“ und „Vorträge“. Gib Vortragsnummern an, zum Beispiel „12, 45, 80“. Eine leere Vortragszelle steht für keine Vorträge.\n\nDie Zuordnung erfolgt über den Namen. Achte auf die exakte Schreibweise, damit vorhandene Redner richtig erkannt werden.",
                "Datei auswählen", "Abbrechen")) return;
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Rednerliste auswählen",
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    [DevicePlatform.WinUI] = [".xlsx", ".csv"],
                    [DevicePlatform.Android] = ["*/*"],
                    [DevicePlatform.iOS] = ["org.openxmlformats.spreadsheetml.sheet", "public.comma-separated-values-text"]
                })
            });
            if (file is null) return;

            await using var source = await file.OpenReadAsync();
            var rows = await Task.Run(() => RosterImport.Read(source, file.FileName));
            var preview = await _management.GetRosterDetailsAsync(roster.Congregation.Id)
                ?? throw new InvalidOperationException("Die ausgewählte Versammlung ist nicht mehr vorhanden.");
            var plan = ManagementService.PlanRosterImport(preview, rows);
            var deleteMissing = false;
            if (plan.Missing.Count > 0)
            {
                var names = string.Join(", ", plan.Missing.Take(12).Select(speaker => speaker.Name));
                if (plan.Missing.Count > 12) names += $" und {plan.Missing.Count - 12} weitere";
                const string delete = "Fehlende Redner löschen";
                var choice = await DisplayActionSheetAsync(
                    $"Diese Redner fehlen in der Liste: {names}. Beim Löschen werden vorhandene Buchungen wie beim manuellen Löschen „Unbekannt“ zugeordnet.",
                    "Import abbrechen", delete, "Fehlende Redner behalten");
                if (choice is not (delete or "Fehlende Redner behalten")) return;
                deleteMissing = choice == delete;
            }
            var added = plan.Changes.Where(change => change.Previous is null).Select(change => change.Name).ToArray();
            var updated = plan.Changes.Count - added.Length;
            var deleted = deleteMissing ? plan.Missing.Count : 0;
            if (plan.Changes.Count == 0 && deleted == 0)
            {
                await DisplayAlertAsync("Rednerliste", "Es gibt keine Änderungen.", "OK");
                return;
            }
            var summary = $"{added.Length} neue Redner, {updated} aktualisierte Redner, {deleted} gelöschte Redner.\n" +
                $"Vortragszuordnungen in den importierten Zeilen: {plan.Changes.Sum(change => change.Added)} hinzufügen, {plan.Changes.Sum(change => change.Removed)} entfernen.";
            if (added.Length > 0)
                summary += $"\n\nNeue Namen: {string.Join(", ", added.Take(12))}{(added.Length > 12 ? " …" : "")}";
            if (!await DisplayAlertAsync($"Import in {preview.Congregation.Name}", summary, "Importieren", "Abbrechen")) return;
            await _management.ApplyRosterImportAsync(preview, rows, deleteMissing);
            await RosterSavedAsync("Rednerliste importiert.");
        }
        catch (Exception exception) when (IsRosterError(exception) || exception is InvalidDataException or XmlException)
        {
            await DisplayAlertAsync("Rednerliste konnte nicht importiert werden", exception.Message, "OK");
        }
        finally { _editingRoster = false; }
    }
}
