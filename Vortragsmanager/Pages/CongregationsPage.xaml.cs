using Microsoft.Data.Sqlite;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class CongregationsPage
{
    private readonly ManagementService _management;
    private RosterDetails? _selectedRoster;

    internal CongregationsPage(ManagementService management)
    {
        _management = management;
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RefreshRosterAsync();
    }

    private async void OnCloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();
    private Task? _rosterRefresh;
    private int? _nextCongregationSelection;
    private int _rosterSelection;
    private bool _editingRoster;

    private Task RefreshRosterAsync() =>
        _rosterRefresh is { IsCompleted: false } ? _rosterRefresh : _rosterRefresh = RefreshRosterCoreAsync();

    private async Task RefreshRosterCoreAsync()
    {
        CongregationPicker.IsEnabled = false;
        try
        {
            var selected = (CongregationPicker.SelectedItem as RosterCongregation)?.Id;
            var options = await _management.GetRosterCongregationsAsync();
            selected = _nextCongregationSelection ?? selected;
            _nextCongregationSelection = null;
            CongregationPicker.ItemsSource = options.ToList();
            CongregationPicker.SelectedItem = options.FirstOrDefault(item => item.Id == selected);
            await LoadSelectedRosterAsync();
        }
        catch (Exception exception) when (IsRosterError(exception))
        {
            ShowRosterStatus(exception.Message);
        }
        finally
        {
            CongregationPicker.IsEnabled = true;
        }
    }

    private async void OnCongregationChanged(object? sender, EventArgs e)
    {
        if (CongregationPicker.IsEnabled) await LoadSelectedRosterAsync();
    }

    private async Task LoadSelectedRosterAsync()
    {
        var selection = ++_rosterSelection;
        var selected = CongregationPicker.SelectedItem as RosterCongregation;
        if (selected is null || _selectedRoster?.Congregation.Id != selected.Id)
        {
            _markedTalks.Clear();
            _selectedRoster = null;
            RosterDetails.IsVisible = false;
        }
        ShowRosterStatus(CongregationPicker.ItemsSource?.Count > 0 ? "" : "Es sind keine Versammlungen eingerichtet.");
        if (selected is null) return;

        try
        {
            var details = await _management.GetRosterDetailsAsync(selected.Id);
            if (selection != _rosterSelection) return;
            if (details is null)
            {
                _selectedRoster = null;
                RosterDetails.IsVisible = false;
                ShowRosterStatus("Die Versammlung wurde nicht gefunden.");
                return;
            }
            _selectedRoster = details;
            RenderCongregationOverview(details);
            RosterDetails.IsVisible = true;
        }
        catch (Exception exception) when (IsRosterError(exception))
        {
            if (selection == _rosterSelection) ShowRosterStatus(exception.Message);
        }
    }

    private async void OnEditCongregation(object? sender, EventArgs e)
    {
        if (_selectedRoster is not { } roster || _editingRoster) return;
        await OpenRosterEditorAsync(new CongregationEditorPage(_management, roster, CongregationSavedAsync));
    }

    private async void OnAddCongregation(object? sender, EventArgs e)
    {
        if (_editingRoster) return;
        await OpenRosterEditorAsync(new CongregationEditorPage(_management, null, CongregationSavedAsync));
    }

    private async void OnDeleteCongregation(object? sender, EventArgs e)
    {
        if (_selectedRoster is not { } roster || _editingRoster) return;
        _editingRoster = true;
        try
        {
            var name = roster.Congregation.Name;
            var message = $"„{name}“ und ihre Redner werden entfernt. Gebuchte Vorträge behalten das Thema und werden „Unbekannt“ zugeordnet. Offene Anfragen der Versammlung werden gelöscht.";
            if (roster.IsOwnCongregation) message += "\nDamit wird auch die Zuordnung als eigene Versammlung aufgehoben.";
            if (!await DisplayAlertAsync("Versammlung löschen", message, "Versammlung löschen", "Abbrechen")) return;
            await _management.RemoveCongregationAsync(roster.Congregation.Id, name);
            await RosterSavedAsync($"„{name}“ wurde gelöscht.");
            if (_selectedRoster is null && CongregationPicker.ItemsSource?.Count == 0)
                ShowRosterStatus($"„{name}“ wurde gelöscht. Es sind keine Versammlungen eingerichtet.");
        }
        catch (Exception exception) when (IsRosterError(exception))
        {
            await DisplayAlertAsync("Versammlung konnte nicht gelöscht werden", exception.Message, "OK");
        }
        finally { _editingRoster = false; }
    }

    private async Task CongregationSavedAsync(string message, int id)
    {
        _nextCongregationSelection = id;
        await RefreshRosterAsync();
        if (_nextCongregationSelection.HasValue) await RefreshRosterAsync();
        if (_selectedRoster?.Congregation.Id == id) ShowRosterStatus(message);
    }

    private async void OnAddRosterSpeaker(object? sender, EventArgs e) => await OpenSpeakerEditorAsync(null);

    private async Task OpenSpeakerEditorAsync(RosterSpeaker? speaker)
    {
        if (_selectedRoster is not { } roster || _editingRoster || CongregationPicker.ItemsSource is not List<RosterCongregation> congregations) return;
        await OpenRosterEditorAsync(new RosterSpeakerEditorPage(_management, roster, congregations, speaker, RosterSavedAsync));
    }

    private async Task OpenRosterEditorAsync(Page editor)
    {
        _editingRoster = true;
        try
        {
            await Navigation.PushModalAsync(editor);
        }
        catch (Exception exception) when (IsRosterError(exception))
        {
            ShowRosterStatus(exception.Message);
        }
        finally
        {
            _editingRoster = false;
        }
    }

    private async Task RosterSavedAsync(string message)
    {
        await RefreshRosterAsync();
        if (string.IsNullOrEmpty(RosterStatus.Text)) ShowRosterStatus(message);
    }

    private void ShowRosterStatus(string message)
    {
        RosterStatus.Text = message;
        RosterStatus.IsVisible = message.Length > 0;
    }

    private static bool IsRosterError(Exception exception) => exception is IOException or SqliteException or InvalidOperationException or UnauthorizedAccessException;
}
