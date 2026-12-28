using System.Runtime.CompilerServices;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui;

public partial class MainPage : ContentPage
{
    private readonly LegacyDatabaseImporter _database;
    private readonly DashboardService _dashboard;
    private readonly PlanningService _planning;
    private readonly ExternalBookingService _externalBooking;
    private readonly SpeakerRequestService _speakerRequests;
    private readonly LanSyncService _sync;
    private readonly AppSettings _settings;
    private readonly MeetingDutyService _duties;
    private readonly Pages.SynchronisierenPage _synchronization;
    private readonly AutomaticBackups _backups;
    private string _statusMessage = "";
    private bool _isBusy;
    private bool _databaseError;
    private int _unplannedWeeks;

    internal MainPage(LegacyDatabaseImporter database, DashboardService dashboard, PlanningService planning, ExternalBookingService externalBooking,
        SpeakerRequestService speakerRequests, LanSyncService sync, AppSettings settings, MeetingDutyService duties, ManagementService management,
        Pages.SynchronisierenPage synchronization, AutomaticBackups backups)
    {
        InitializeComponent();
        _database = database;
        _dashboard = dashboard;
        _planning = planning;
        _externalBooking = externalBooking;
        _speakerRequests = speakerRequests;
        _sync = sync;
        _settings = settings;
        _duties = duties;
        _synchronization = synchronization;
        _backups = backups;
        _management = management;
        Shell.SetNavBarIsVisible(this, database.HasDatabase);
        Shell.SetTabBarIsVisible(this, database.HasDatabase);
        _sync.IncomingSyncCompleted += (_, _) => Dispatcher.Dispatch(async () => await RefreshSyncSummaryAsync());
        _settings.Changed += (_, _) => Dispatcher.Dispatch(async () => await RefreshSyncSummaryAsync());
        BindingContext = this;
    }

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    private bool HasDatabase { get; set; }
    public bool HasUnplannedWeeks => _unplannedWeeks > 0;
    public string UnplannedLabel => _unplannedWeeks == 1 ? "1 Termin ohne Planung" : $"{_unplannedWeeks} Termine ohne Planung";

    private async void OnOpenUnplannedClicked(object? sender, EventArgs e) => await Shell.Current.GoToAsync("//mein-plan");

    public bool IsImporting
    {
        get => _isBusy;
        private set { if (SetProperty(ref _isBusy, value)) OnboardingActions.IsEnabled = !value; }
    }
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    private bool _checkingReleaseNotes;
    private Task<NewsItem?>? _startupNews;
    private bool _newsShown;

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RefreshStatusAsync();
        RestoreBackupButton.IsVisible = (!HasDatabase || _databaseError) && _backups.HasEntries;
        if (HasDatabase && !_databaseError && !IsImporting)
        {
            await _backups.CreateIfDueAsync();
            _startupNews ??= News.LoadAsync();
            await ShowReleaseNotesAsync();
            var news = await _startupNews;
            if (news is not null && !_newsShown && !_checkingReleaseNotes && !IsImporting &&
                Shell.Current?.CurrentPage == this && Navigation.ModalStack.Count == 0)
            {
                _newsShown = true;
                await Navigation.PushModalAsync(new Pages.NewsPage(news));
            }
        }
    }

    private async void OnOpenBackupHistoryClicked(object? sender, EventArgs e) =>
        await Navigation.PushModalAsync(new Pages.BackupHistoryPage(_backups, _settings));

    private async Task ShowReleaseNotesAsync()
    {
        if (_checkingReleaseNotes) return;
        _checkingReleaseNotes = true;
        try
        {
            var update = await ReleaseNotes.GetUpdateAsync();
            if (update is not null && Shell.Current?.CurrentPage == this && Navigation.ModalStack.Count == 0)
                await Navigation.PushModalAsync(new Pages.ReleaseNotesPage(update));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
        }
        finally { _checkingReleaseNotes = false; }
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            var status = await _database.GetStatusAsync();
            if (HasDatabase && !status.HasDatabase) StatusMessage = "";
            HasDatabase = status.HasDatabase;
            _databaseError = false;
            _settings.SetDemoMode(status.IsDemo);
            UpdateDatabaseView();
            if (!status.HasDatabase)
            {
                SyncSummary.IsVisible = false;
                BackupSummary.IsVisible = false;
                RenderSchedule([]);
                PlanningGapsCard.IsVisible = false;
                UpdatePendingWork(0, []);
                return;
            }

            _setupOverview = await _database.ReadSetupOverviewAsync();
            ShowSetupNextStep(_setupOverview);
            DemoCard.IsVisible = status.IsDemo;
            var weeks = await _dashboard.GetUpcomingWeeksAsync();
            RenderSchedule(weeks);
            var today = DateTime.Today;
            RenderPlanningGaps(await _duties.GetUpcomingGapsAsync(today, _settings.MeetingDutiesEnabled), today);
            await RefreshSyncSummaryAsync();
            var unplanned = weeks.Count(week => week.IsUnplanned);
            try
            {
                UpdatePendingWork(unplanned, await _speakerRequests.GetPendingRequestsAsync());
            }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
            {
                UpdatePendingWork(unplanned, []);
                StatusMessage = "Offene Antworten konnten nicht geladen werden: " + exception.Message;
            }
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            HasDatabase = _database.HasDatabase;
            _databaseError = true;
            UpdateDatabaseView();
            PlanningGapsCard.IsVisible = false;
            SyncSummary.IsVisible = false;
            BackupSummary.IsVisible = false;
            RenderSchedule([]);
            UpdatePendingWork(0, []);
            StatusMessage = exception.Message;
        }
    }

    private async void OnOpenSyncClicked(object? sender, EventArgs e)
    {
        if (_settings.SyncEnabled) await _synchronization.OpenAsync(Navigation);
    }

    private async Task RefreshSyncSummaryAsync()
    {
        BackupSummary.IsVisible = !_settings.SyncEnabled && HasDatabase && !_databaseError;
        if (BackupSummary.IsVisible) UpdateBackupDate();
        if (!_settings.SyncEnabled || _databaseError)
        {
            SyncSummary.IsVisible = false;
            return;
        }
        try
        {
            var progress = await _sync.GetLocalSyncProgressAsync();
            SyncSummary.IsVisible = _settings.SyncEnabled && progress.HasDatabase;
            SyncSummaryDate.Text = progress.LastSuccessfulSync is null ? SyncProgressText.LastSync(progress)
                : $"Letzter erfolgreicher Abgleich · {SyncProgressText.LastSync(progress)}";
            SyncSummaryChanges.Text = SyncProgressText.Pending(progress);
            SyncOptionsButton.IsVisible = progress.PendingLocalChanges > 0;
            SyncSummaryChanges.TextColor = (Color)Application.Current!.Resources[progress.PendingLocalChanges > 0 ? "Warning" : "TextSecondary"];
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            SyncSummary.IsVisible = false;
        }
    }

    private void UpdateBackupDate()
    {
        if (DatabaseFiles.LastExportUtc is not { } last)
        {
            BackupSummaryDate.Text = "Noch kein manueller Datenbankexport auf diesem Gerät.";
            return;
        }

        var age = DateTimeOffset.UtcNow - last;
        var elapsed = age.TotalDays >= 1 ? age.Days == 1 ? "Vor 1 Tag" : $"Vor {age.Days} Tagen"
            : age.TotalHours >= 1 ? age.Hours == 1 ? "Vor 1 Stunde" : $"Vor {age.Hours} Stunden"
            : age.TotalMinutes >= 1 ? age.Minutes == 1 ? "Vor 1 Minute" : $"Vor {age.Minutes} Minuten"
            : "Gerade eben";
        BackupSummaryDate.Text = $"Letzter Export · {elapsed} ({last.ToLocalTime():dd.MM.yyyy, HH:mm})";
    }

    private async void OnExportBackupClicked(object? sender, EventArgs e)
    {
        if (!BackupExportButton.IsEnabled) return;
        BackupExportButton.IsEnabled = false;
        try
        {
            var window = Window ?? throw new InvalidOperationException("Das Fenster für die Dateiauswahl ist nicht verfügbar.");
            if (await DatabaseFiles.ExportAsync(window, _database)) UpdateBackupDate();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            await DisplayAlertAsync("Datenbank konnte nicht exportiert werden", exception.Message, "OK");
        }
        finally { BackupExportButton.IsEnabled = true; }
    }

    private void UpdatePendingWork(int unplannedWeeks, IReadOnlyList<PendingSpeakerRequest> requests)
    {
        _unplannedWeeks = unplannedWeeks;
        OnPropertyChanged(nameof(HasUnplannedWeeks));
        OnPropertyChanged(nameof(UnplannedLabel));

        var resources = Application.Current!.Resources;
        OpenInquiriesRows.Children.Clear();
        foreach (var group in requests.GroupBy(request => request.CongregationId))
        {
            var request = group.First();
            var label = string.IsNullOrWhiteSpace(request.Coordinator)
                ? request.Congregation : $"{request.Congregation} · {request.Coordinator}";
            var dates = string.Join(", ", group.Select(item => item.RequestDateLabel).Where(date => !string.IsNullOrWhiteSpace(date)).Distinct());
            var link = new Button
            {
                Text = dates.Length == 0 ? label : $"{label}\n{dates}",
                Style = (Style)resources["SecondaryButton"],
                Margin = new Thickness(0, 0, 8, 8),
                MaximumWidthRequest = 320,
                LineBreakMode = LineBreakMode.WordWrap
            };
            ButtonIcons.Set(link, "inbox");
            SemanticProperties.SetHint(link, "Öffnet die Anfragen dieser Versammlung.");
            link.Clicked += async (_, _) => await Navigation.PushModalAsync(new Pages.OpenInquiriesPage(_speakerRequests, request.CongregationId));
            OpenInquiriesRows.Children.Add(link);
        }
        OpenInquiriesCard.IsVisible = OpenInquiriesRows.Children.Count > 0;
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        if (propertyName == nameof(StatusMessage))
            OnPropertyChanged(nameof(HasStatus));
        return true;
    }

}
