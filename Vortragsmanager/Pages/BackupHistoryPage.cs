using System.Globalization;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class BackupHistoryPage : RosterEditorPage
{
    private readonly AutomaticBackups _backups;
    private readonly VerticalStackLayout _entries = new() { Spacing = 8 };
    private readonly Label _status = Heading("", "BodyText");

    internal BackupHistoryPage(AutomaticBackups backups, AppSettings settings, Func<Task>? openDatabaseSettings = null) : base("Sicherungen")
    {
        _backups = backups;
        AddCloseToHeader();
        var options = new VerticalStackLayout { Spacing = 8 };
        var enabled = Check(options, "Automatische Sicherungen auf diesem Gerät", settings.AutomaticBackupsEnabled);
        enabled.CheckedChanged += async (_, args) =>
        {
            settings.AutomaticBackupsEnabled = args.Value;
            if (args.Value) await RefreshAsync();
        };
        options.Children.Add(Heading("Die App sichert deine Planung bei geöffneter App etwa alle 15 Minuten. Ältere Stände werden ausgedünnt und bis zu zwölf Monate aufbewahrt.", "BodyText"));
        if (openDatabaseSettings is not null)
        {
            options.Children.Add(Heading("Die Sicherungen bleiben auf diesem Gerät. Für eine Kopie an einem anderen Ort verwende den Datenbankexport.", "BodyText"));
            var link = Heading("Zum Datenbankexport", "BodyText");
            link.HorizontalOptions = LayoutOptions.Start;
            link.TextColor = (Color)Application.Current!.Resources["Accent"];
            link.TextDecorations = TextDecorations.Underline;
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await openDatabaseSettings();
            link.GestureRecognizers.Add(tap);
            options.Children.Add(link);
        }
        else options.Children.Add(Heading("Die Sicherungen bleiben auf diesem Gerät.", "BodyText"));
        AddCard(Form, options);
        Form.Children.Add(_status);
        Form.Children.Add(_entries);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RefreshAsync();
    }

    private Task RefreshAsync() => RunPageOperationAsync(async () =>
    {
        await _backups.CreateIfDueAsync();
        await LoadEntriesAsync();
    }, "Sicherungen konnten nicht geladen werden");

    private async Task LoadEntriesAsync()
    {
        var backups = await _backups.GetEntriesAsync();
        _status.Text = _backups.LastError is { } error ? "Automatische Sicherung fehlgeschlagen: " + error
            : backups.Count == 0 ? "Noch keine Sicherungen vorhanden." : "";
        _status.IsVisible = _status.Text.Length > 0;
        _entries.Children.Clear();
        foreach (var timestamp in backups)
        {
            var date = timestamp.ToLocalTime().ToString("dd.MM.yyyy, HH:mm:ss", CultureInfo.GetCultureInfo("de-DE"));
            var buttons = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
            buttons.Children.Add(ActionButton("Wiederherstellen", async (_, _) => await RestoreAsync(timestamp, date), icon: "history"));
            buttons.Children.Add(ActionButton("Löschen", async (_, _) => await DeleteAsync(timestamp, date), icon: "delete_danger"));
            AddCard(_entries, new VerticalStackLayout { Spacing = 6, Children = { Heading(date, "MetaValue"), buttons } });
        }
    }

    private Task RestoreAsync(DateTimeOffset timestamp, string date) => RunPageOperationAsync(async () =>
    {
        if (!await DisplayAlertAsync("Sicherung wiederherstellen?",
            $"Der Stand vom {date} ersetzt die lokale Planung. Eine vorhandene Planung wird davor gesichert.",
            "Wiederherstellen", "Abbrechen")) return;
        await _backups.RestoreAsync(timestamp);
        await Navigation.PopModalAsync();
        await Shell.Current.GoToAsync("//overview");
    }, "Sicherung konnte nicht wiederhergestellt werden");

    private Task DeleteAsync(DateTimeOffset timestamp, string date) => RunPageOperationAsync(async () =>
    {
        if (!await DisplayAlertAsync("Sicherung löschen?", $"Die lokale Sicherung vom {date} wird gelöscht.", "Löschen", "Abbrechen")) return;
        await _backups.DeleteAsync(timestamp);
        await LoadEntriesAsync();
    }, "Sicherung konnte nicht gelöscht werden");
}
