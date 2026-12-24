using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui;

public partial class App : Application
{
	private readonly LegacyDatabaseImporter _database;
	private readonly DashboardService _dashboard;
	private readonly PlanningService _planning;
	private readonly ExternalBookingService _externalBooking;
	private readonly LanSyncService _sync;
	private readonly ManagementService _management;
	private readonly PlanExportService _exports;
	private readonly SyncConflictService _conflicts;
	private readonly SpeakerRequestService _speakerRequests;
	private readonly MeetingDutyService _duties;
	private readonly AppSettings _settings;
	private readonly TalkCatalogService _catalog;
	private readonly AutomaticBackups _backups;

	public App(LegacyDatabaseImporter database, DashboardService dashboard, PlanningService planning, ExternalBookingService externalBooking, LanSyncService sync, ManagementService management, PlanExportService exports, SyncConflictService conflicts, SpeakerRequestService speakerRequests, MeetingDutyService duties, AppSettings settings)
	{
		InitializeComponent();
		_database = database;
		_dashboard = dashboard;
		_planning = planning;
		_externalBooking = externalBooking;
		_sync = sync;
		_management = management;
		_exports = exports;
		_conflicts = conflicts;
		_speakerRequests = speakerRequests;
		_duties = duties;
		_settings = settings;
		_catalog = new TalkCatalogService(database, settings);
		_backups = new AutomaticBackups(database, sync, settings);
		_settings.Changed += async (_, _) => await CheckCatalogAsync();
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var plan = new Pages.MeinPlanPage(_dashboard, _planning, _speakerRequests, _duties, _settings, _catalog, _management);
		var synchronization = new Pages.SynchronisierenPage(_sync, _conflicts);
		var window = new Window(new AppNavigationShell(
			new MainPage(_database, _dashboard, _planning, _externalBooking, _speakerRequests, _sync, _settings, _duties, _management, synchronization, _backups),
			plan,
			new Pages.AuswaertigeRednerPage(_externalBooking),

			new Pages.VerwaltungPage(_management, _settings, _database, _sync, _catalog, synchronization, _backups),
			new Pages.VorsitzUndLeserPage(_duties),
			new Pages.ExportListsPage(_exports, _duties), _settings));
		var timer = window.Dispatcher.CreateTimer();
		timer.Interval = TimeSpan.FromHours(1);
		timer.Tick += async (_, _) => await CheckCatalogAsync();
		window.Activated += async (_, _) =>
		{
			if (!timer.IsRunning) timer.Start();
			await CheckCatalogAsync();
		};
		window.Stopped += (_, _) => timer.Stop();
		window.Destroying += (_, _) => timer.Stop();
		var backupTimer = window.Dispatcher.CreateTimer();
		backupTimer.Interval = TimeSpan.FromMinutes(1);
		backupTimer.Tick += async (_, _) => await _backups.CreateIfDueAsync();
		window.Activated += async (_, _) =>
		{
			if (!backupTimer.IsRunning) backupTimer.Start();
			await _backups.CreateIfDueAsync();
		};
		window.Stopped += async (_, _) =>
		{
			backupTimer.Stop();
			await _backups.CreateIfDueAsync();
		};
		window.Destroying += (_, _) => backupTimer.Stop();
		return window;
	}

	private async Task CheckCatalogAsync()
	{
		if (_settings.CatalogUpdateDays == 0) return;
		try { await _catalog.CheckAsync(); }
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
			or IOException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
		{
			System.Diagnostics.Debug.WriteLine(exception);
		}
	}
}
