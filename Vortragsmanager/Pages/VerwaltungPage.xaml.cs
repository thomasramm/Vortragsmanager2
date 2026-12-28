using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class VerwaltungPage : ContentPage
{
    private readonly ManagementService _management;
    private readonly AppSettings _settings;
    private readonly LegacyDatabaseImporter _database;
    private readonly LanSyncService _sync;
    private readonly TalkCatalogService _catalog;
    private int _menuColumns;
    private int _menuCount;
    private string _statusMessage = "";

    internal VerwaltungPage(ManagementService management, AppSettings settings, LegacyDatabaseImporter database, LanSyncService sync,
        TalkCatalogService catalog, SynchronisierenPage synchronization, AutomaticBackups backups)
    {
        InitializeComponent();
        ProgramVersionLabel.Text = $"Programmversion {AppInfo.Current.VersionString} (Build {AppInfo.Current.BuildString})";
        SyncVersionLabel.Text = $"Synchronisationsformat {LanSyncService.ProtocolVersion}";
        _management = management;
        _settings = settings;
        _database = database;
        _sync = sync;
        _catalog = catalog;
        BindingContext = this;
        var syncButton = AddMenuButton("Synchronisation", "ui_sync.png", () => synchronization.OpenAsync(Navigation));
        syncButton.IsVisible = settings.SyncEnabled;
        AddMenuButton("Versammlungen und Redner", "ui_roster.png", () => Navigation.PushModalAsync(new CongregationsPage(_management)));
        AddMenuButton("Abwesenheiten", "ui_absence.png", () => Navigation.PushModalAsync(new AbsencesPage(_management)));
        AddMenuButton("Vortragsthemen", "ui_topics.png", OpenTalkCatalogAsync);
        AddMenuButton("Vorlagen", "ui_templates.png", OpenTemplatesAsync);
        Task OpenSettingsAsync(bool showDatabase) => Navigation.PushModalAsync(
            new ProgrammeinstellungenPage(_settings, _database, _sync, _catalog, showDatabase));
        AddMenuButton("Programmeinstellungen", "ui_settings.png", () => OpenSettingsAsync(false));
        AddMenuButton("Sicherungen", "ui_history.png", () => Navigation.PushModalAsync(
            new BackupHistoryPage(backups, settings, () => OpenSettingsAsync(true))));
        AddMenuButton("Changelog", "ui_history.png", OpenChangelogAsync);
        ArrangeManagementMenu();
        settings.Changed += (_, _) =>
        {
            syncButton.IsVisible = settings.SyncEnabled;
            ArrangeManagementMenu();
        };
    }

    private Button AddMenuButton(string text, string icon, Func<Task> open)
    {
        var button = new Button
        {
            Text = text, ImageSource = icon, ContentLayout = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, 10),
            Style = (Style)Application.Current!.Resources["SecondaryButton"],
            HorizontalOptions = LayoutOptions.Fill, VerticalOptions = LayoutOptions.Fill, Padding = new Thickness(10, 6),
            LineBreakMode = LineBreakMode.WordWrap
        };
        button.Clicked += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await open(); }
            finally { button.IsEnabled = true; }
        };
        ManagementMenu.Children.Add(button);
        return button;
    }


    private void OnManagementMenuSizeChanged(object? sender, EventArgs e) => ArrangeManagementMenu();

    private void ArrangeManagementMenu()
    {
        const double minimumButtonWidth = 210;
        var buttons = ManagementMenu.Children.OfType<Button>().Where(button => button.IsVisible).ToArray();
        if (buttons.Length == 0) return;
        var spacing = ManagementMenu.ColumnSpacing;
        var columns = Math.Clamp((int)((ManagementMenu.Width + spacing) / (minimumButtonWidth + spacing)), 1, Math.Min(4, buttons.Length));
        if (columns == _menuColumns && buttons.Length == _menuCount) return;

        _menuColumns = columns;
        _menuCount = buttons.Length;
        ManagementMenu.ColumnDefinitions.Clear();
        ManagementMenu.RowDefinitions.Clear();
        for (var index = 0; index < columns; index++) ManagementMenu.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var index = 0; index < buttons.Length; index++)
        {
            if (index % columns == 0) ManagementMenu.RowDefinitions.Add(new RowDefinition(new GridLength(60)));
            Grid.SetColumn(buttons[index], index % columns);
            Grid.SetRow(buttons[index], index / columns);
        }
    }

    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasStatus)); } }
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            var status = await _database.GetStatusAsync();
            DatabaseVersionLabel.Text = status.HasDatabase
                ? $"Datenbankversion {status.FormatVersion} · Lokales Schema {status.LocalSchemaVersion ?? "unbekannt"}"
                : "Keine lokale Datenbank eingerichtet";
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or InvalidDataException)
        {
            DatabaseVersionLabel.Text = "Datenbankversion nicht verfügbar";
        }
        await LoadActivityHistoryAsync();
    }

    private async Task OpenTalkCatalogAsync()
    {
        try
        {
            var talks = await _catalog.GetTalksAsync();
            await Navigation.PushModalAsync(new TalkCatalogPage(_catalog, talks));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Vortragsthemen konnten nicht geladen werden", exception.Message, "OK");
        }
    }

    private async Task OpenTemplatesAsync()
    {
        try
        {
            var templates = await MailTemplates.LoadAsync(_database);
            await Navigation.PushModalAsync(new MailTemplatesPage(_database, templates));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Mailvorlagen konnten nicht geladen werden", exception.Message, "OK");
        }
    }

    private async Task OpenChangelogAsync()
    {
        try
        {
            var entries = await ReleaseNotes.GetHistoryAsync();
            await Navigation.PushModalAsync(new ReleaseNotesPage(entries));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            await DisplayAlertAsync("Changelog konnte nicht geöffnet werden", exception.Message, "OK");
        }
    }

    private async void OnCopyActivityMailClicked(object? sender, EventArgs e)
    {
        if (sender is Button { BindingContext: ActivityHistoryItem item } && item.HasMail)
            await Clipboard.Default.SetTextAsync(item.MailText);
    }

}
