using Microsoft.Data.Sqlite;
using Vortragsmanager.Maui.Infrastructure;
using Vortragsmanager.Maui.Pages;

namespace Vortragsmanager.Maui;

public partial class MainPage
{
    private readonly ManagementService _management;
    private SetupOverview? _setupOverview;

    private void UpdateDatabaseView()
    {
        var showOverview = HasDatabase || _databaseError;
        Onboarding.IsVisible = !showOverview;
        DatabaseErrorCard.IsVisible = _databaseError;
        DemoCard.IsVisible = SetupNextStepCard.IsVisible = false;
        _setupOverview = null;
        Shell.SetNavBarIsVisible(this, showOverview);
        Shell.SetTabBarIsVisible(this, showOverview);
    }

    private void OnOnboardingOptionsSizeChanged(object? sender, EventArgs e)
    {
        if (StartDemoCard is null) return;

        var wide = OnboardingActions.Width >= 680;
        if (wide == (Grid.GetColumn(ReceiveDatabaseCard) == 1)) return;

        OnboardingActions.ColumnDefinitions[1].Width = wide ? GridLength.Star : new GridLength(0);
        OnboardingActions.ColumnSpacing = wide ? 12 : 0;
        Grid.SetRow(ReceiveDatabaseCard, wide ? 0 : 1);
        Grid.SetColumn(ReceiveDatabaseCard, wide ? 1 : 0);
        Grid.SetRow(NewPlanningCard, wide ? 1 : 2);
        Grid.SetRow(StartDemoCard, wide ? 1 : 3);
        Grid.SetColumn(StartDemoCard, wide ? 1 : 0);
    }

    private async void OnImportClicked(object? sender, EventArgs e) => await RunSetupAsync(async () =>
    {
        var file = await DatabaseFiles.PickAsync();
        if (file is null || !await DisplayAlertAsync("Datenbank übernehmen",
            $"„{file.FileName}“ wird auf dieses Gerät kopiert. Das Original bleibt unverändert.", "Übernehmen", "Abbrechen")) return;

        StatusMessage = "Die Datenbank wird geprüft und lokal übernommen …";
        await _sync.RunDatabaseMaintenanceAsync(async () =>
        {
            await using var input = await file.OpenReadAsync();
            await _database.ImportAsync(input, DeviceInfo.Current.Name, file.FileName);
        });
        StatusMessage = "";
        await RefreshStatusAsync();
        if (_setupOverview is not { } overview) return;
        var next = overview.NextPlannedMeeting is { } date ? $"{date:dddd, dd.MM.yyyy}" : "Noch kein Termin geplant";
        var summary = $"Eigene Versammlung: {overview.CongregationName ?? "Bitte auf der Übersicht auswählen"}\n"
            + $"Übernommene Redner: {overview.SpeakerCount}\nNächster geplanter Termin: {next}";
        if (await DisplayAlertAsync("Daten übernommen", summary, "Mein Plan öffnen", "Zur Übersicht"))
            await OpenUpcomingPlanAsync();
    });

    private async void OnFindDatabaseClicked(object? sender, EventArgs e) =>
        await DisplayAlertAsync("Windows-Datenbank finden",
            "Der Dateiname steht in der Titelleiste von Vortragsmanager DeLuxe (für Windows). Standardmäßig liegt „vortragsmanager.sqlite3“ im Ordner „Dokumente“. Wähle die Datei über „Datei auswählen“ aus. Du kannst dort auch eine Sicherung öffnen.",
            "OK");

    private async void OnNewPlanningClicked(object? sender, EventArgs e) => await RunSetupAsync(() =>
        Navigation.PushModalAsync(new NewPlanningPage(_database, _sync, OpenUpcomingPlanAsync)));

    private async void OnDemoClicked(object? sender, EventArgs e) => await RunSetupAsync(async () =>
    {
        StatusMessage = "Die Demo wird vorbereitet …";
        await _sync.RunDatabaseMaintenanceAsync(() =>
            _database.CreateAsync("", DayOfWeek.Sunday, TimeSpan.FromHours(10), DeviceInfo.Current.Name, demo: true));
        StatusMessage = "";
        await RefreshStatusAsync();
        if (!_databaseError && await DisplayAlertAsync("Demo ist bereit",
            "Die Beispielplanung enthält Einladungen, Ereignisse und absichtliche Konflikte. Über „Datenbank löschen“ in der Übersicht kommst du nach dem Testen zurück zur Startauswahl.",
            "Mein Plan öffnen", "Zur Übersicht"))
            await OpenUpcomingPlanAsync();
    });

    private async void OnReceiveDatabaseClicked(object? sender, EventArgs e) => await RunSetupAsync(async () =>
    {
        if (!_settings.SyncEnabled)
        {
            if (!await DisplayAlertAsync("Synchronisation aktivieren?",
                "Für die Übernahme im WLAN muss der Geräteabgleich aktiviert sein.", "Aktivieren", "Abbrechen")) return;
            await _sync.SetEnabledAsync(true);
            _settings.SetProgrammeOptions(_settings.ConfiguredMeetingDuties, true, _settings.CatalogUpdateDays);
        }
        await _synchronization.OpenAsync(Navigation, receiveDatabase: true);
    });

    private async void OnDeleteDemoDatabaseClicked(object? sender, EventArgs e)
    {
        if (!DemoCard.IsVisible || !DeleteDemoDatabaseButton.IsEnabled) return;

        DeleteDemoDatabaseButton.IsEnabled = false;
        try
        {
            if (!await DisplayAlertAsync("Demo-Datenbank löschen?",
                "Die Beispielplanung und deine Änderungen daran werden auf diesem Gerät unwiederbringlich gelöscht.",
                "Datenbank löschen", "Abbrechen")) return;

            await DatabaseFiles.DeleteLocalAsync(_database, _sync, _settings, requireDemo: true);
            await RefreshStatusAsync();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            await RefreshStatusAsync();
            await DisplayAlertAsync("Datenbank konnte nicht gelöscht werden", exception.Message, "OK");
        }
        finally { DeleteDemoDatabaseButton.IsEnabled = true; }
    }

    private async Task RunSetupAsync(Func<Task> action)
    {
        if (IsImporting || HasDatabase) return;
        StatusMessage = "";
        IsImporting = true;
        try { await action(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or SqliteException)
        {
            StatusMessage = exception.Message;
        }
        finally { IsImporting = false; }
    }

    private async Task OpenUpcomingPlanAsync()
    {
        if (Shell.Current is AppNavigationShell shell)
        {
            var weeks = await _dashboard.GetUpcomingWeeksAsync();
            await shell.OpenPlanAsync(weeks.FirstOrDefault()?.MeetingDateValue ?? DateTime.Today);
        }
    }

    private void ShowSetupNextStep(SetupOverview overview)
    {
        var needsCongregation = overview.CongregationId is null;
        SetupNextStepCard.IsVisible = needsCongregation || overview.SpeakerCount == 0;
        SetupNextStepText.Text = needsCongregation
            ? "Wähle deine eigene Versammlung aus, damit der Vortragsmanager die Planung richtig zuordnen kann."
            : "Lege einen Redner mit seinen Vortragsthemen an, um den ersten Vortrag einzutragen.";
        SetupNextStepButton.Text = needsCongregation ? "Eigene Versammlung auswählen" : "Ersten Redner anlegen";
    }

    private async void OnSetupNextStepClicked(object? sender, EventArgs e)
    {
        SetupNextStepButton.IsEnabled = false;
        try
        {
            if (_setupOverview?.CongregationId is int congregation)
            {
                await RosterSpeakerEditorPage.OpenNewAsync(Navigation, _management, congregation, RefreshStatusAsync);
                return;
            }

            var options = await _management.GetRosterCongregationsAsync();
            if (options.Count == 0)
            {
                await Navigation.PushModalAsync(new CongregationEditorPage(_management, null,
                    (_, _) => RefreshStatusAsync(), setOwnByDefault: true));
                return;
            }

            var labels = options.Select(item => options.Count(other => other.Name == item.Name) > 1
                ? $"{item.Name} ({item.Id})" : item.Name).ToArray();
            var selected = Array.IndexOf(labels, await DisplayActionSheetAsync("Eigene Versammlung auswählen", "Abbrechen", null, labels));
            if (selected < 0) return;
            await _management.SelectOwnCongregationAsync(options[selected].Id);
            await RefreshStatusAsync();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or SqliteException)
        {
            await DisplayAlertAsync("Einrichtung konnte nicht fortgesetzt werden", exception.Message, "OK");
        }
        finally { SetupNextStepButton.IsEnabled = true; }
    }
}
