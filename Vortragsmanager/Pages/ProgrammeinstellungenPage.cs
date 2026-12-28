using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class ProgrammeinstellungenPage : RosterEditorPage
{
    private readonly LegacyDatabaseImporter _database;
    private readonly LanSyncService _sync;
    private readonly AppSettings _settings;
    private readonly Label _databaseStatus = Heading("", "BodyText");
    private readonly Button _export;
    private readonly Button _delete;

    public ProgrammeinstellungenPage(AppSettings settings, LegacyDatabaseImporter database, LanSyncService sync, TalkCatalogService catalog,
        bool showDatabase = false)
        : base("Programmeinstellungen")
    {
        _database = database;
        _sync = sync;
        _settings = settings;
        var section = new VerticalStackLayout { Spacing = 8, Children = { Heading("Vorsitz und Leser") } };
        var enabled = Check(section, "Vorsitz und Leser aktivieren", settings.ConfiguredMeetingDuties);
        AddCard(Form, section);
        var syncSection = new VerticalStackLayout { Spacing = 8, Children = { Heading("Synchronisation") } };
        var syncEnabled = Check(syncSection, "Geräteabgleich aktivieren", settings.SyncEnabled);
        syncSection.Children.Add(Heading("Der Abgleich überträgt Änderungen zwischen deinen Geräten im lokalen Netzwerk.", "BodyText"));
        AddCard(Form, syncSection);

        var catalogSection = new VerticalStackLayout { Spacing = 8, Children = { Heading("Vortragsthemen") } };
        var updateStatus = Heading("", "BodyText");
        updateStatus.IsVisible = false;
        var updateDays = new Entry
        {
            Text = settings.CatalogUpdateDays.ToString(), Keyboard = Keyboard.Numeric, WidthRequest = 80
        };
        const string intervalLabel = "Suchintervall in Tagen (0 für manuelle Pflege)";
        SemanticProperties.SetDescription(updateDays, intervalLabel);
        catalogSection.Children.Add(Heading(intervalLabel, "MetaValue"));
        var checkCatalog = ActionButton("Jetzt nach geänderten Vortragsthemen suchen", icon: "sync", handler: async (_, _) =>
            await RunPageOperationAsync(async () =>
            {
                if (!await DisplayAlertAsync("Vortragsliste prüfen?",
                    "Beim Import werden Änderungen an den zentralen Vortragsthemen überschrieben.", "Jetzt prüfen", "Abbrechen")) return;
                updateStatus.IsVisible = true;
                updateStatus.Text = "Die zentrale Vortragsliste wird geprüft …";
                try { updateStatus.Text = (await catalog.CheckForUpdatesAsync()).StatusMessage; }
                catch
                {
                    updateStatus.IsVisible = false;
                    throw;
                }
            }, "Prüfung fehlgeschlagen"));
        checkCatalog.LineBreakMode = LineBreakMode.WordWrap;
        catalogSection.Children.Add(new FlexLayout
        {
            Wrap = FlexWrap.Wrap, AlignItems = FlexAlignItems.Center,
            Children = { updateDays, checkCatalog }
        });
        updateDays.Margin = new Thickness(0, 0, 8, 0);
        catalogSection.Children.Add(updateStatus);
        AddCard(Form, catalogSection);
        _export = ActionButton("Datenbank exportieren", icon: "export", handler: async (_, _) => await ExportAsync());
        _delete = ActionButton("Datenbank löschen", icon: "delete_danger", handler: async (_, _) => await DeleteAsync());
        _delete.TextColor = (Color)Application.Current!.Resources["Error"];
        var databaseActions = new FlexLayout { Wrap = FlexWrap.Wrap };
        databaseActions.Children.Add(_export);
        databaseActions.Children.Add(ActionButton("Datenbank importieren", icon: "import", handler: async (_, _) => await ImportAsync()));
        databaseActions.Children.Add(_delete);
        foreach (var button in databaseActions.Children.OfType<Button>()) button.Margin = new Thickness(0, 0, 8, 4);
        var databaseSection = new VerticalStackLayout
        {
            Spacing = 9,
            Children =
            {
                Heading("Datenbank"), _databaseStatus, databaseActions
            }
        };
        var databaseCard = AddCard(Form, databaseSection);
        if (showDatabase) databaseCard.Loaded += ScrollToDatabase;

        async void ScrollToDatabase(object? sender, EventArgs args)
        {
            databaseCard.Loaded -= ScrollToDatabase;
            if (Form.Parent is ScrollView scroll)
                await scroll.ScrollToAsync(databaseCard, ScrollToPosition.Start, false);
        }
        UpdateDatabaseStatus();
        AddSaveActions("Einstellungen speichern", async () =>
        {
            var days = Number(updateDays, "Prüfintervall", 0, 365, required: true)!.Value;
            await _sync.SetEnabledAsync(syncEnabled.IsChecked);
            settings.SetProgrammeOptions(enabled.IsChecked, syncEnabled.IsChecked, days);
            return true;
        }, () => Task.CompletedTask);
    }

    private Task ExportAsync() => RunPageOperationAsync(async () =>
    {
        var window = Window ?? throw new InvalidOperationException("Das Fenster für die Dateiauswahl ist nicht verfügbar.");
        if (await DatabaseFiles.ExportAsync(window, _database))
            _databaseStatus.Text = "Die Sicherungsdatei wurde gespeichert.";
    }, "Datenbank konnte nicht exportiert werden");

    private Task ImportAsync() => RunPageOperationAsync(async () =>
    {
        var file = await DatabaseFiles.PickAsync();
        if (file is null) return;
        var replacing = _database.HasDatabase;
        var message = replacing
            ? $"„{file.FileName}“ ersetzt alle derzeit lokal gespeicherten Daten. Möchtest du fortfahren?"
            : $"„{file.FileName}“ als lokale Datenbank übernehmen?";
        if (!await DisplayAlertAsync("Datenbank importieren", message, replacing ? "Daten ersetzen" : "Importieren", "Abbrechen")) return;
        await _sync.RunDatabaseMaintenanceAsync(async () =>
        {
            await using var source = await file.OpenReadAsync();
            await _database.ImportAsync(source, DeviceInfo.Current.Name, file.FileName, replaceExisting: replacing);
        });
        DatabaseFiles.ClearLastExport();
        _settings.SetDemoMode((await _database.GetStatusAsync()).IsDemo);
        UpdateDatabaseStatus("Datenbank importiert.");
    }, "Datenbank konnte nicht importiert werden");

    private Task DeleteAsync() => RunPageOperationAsync(async () =>
    {
        if (!await DisplayAlertAsync("Lokale Datenbank unwiederbringlich löschen?",
            "Die aktuelle lokale Datenbank wird gelöscht. Bereits erstellte Sicherungen und exportierte Dateien bleiben verfügbar.",
            "Ich bestätige das Löschen", "Abbrechen")) return;

        await DatabaseFiles.DeleteLocalAsync(_database, _sync, _settings);
        await Navigation.PopModalAsync();
        await Shell.Current.GoToAsync("//overview");
    }, "Datenbank konnte nicht gelöscht werden");

    private void UpdateDatabaseStatus(string? message = null)
    {
        var available = _database.HasDatabase;
        _export.IsEnabled = _delete.IsEnabled = available;
        _databaseStatus.Text = message ?? (available
            ? "Exportiere eine Sicherung, um deine Daten später wiederherstellen zu können."
            : "Auf diesem Gerät ist noch keine Datenbank eingerichtet.");
    }
}
