using System.Collections.ObjectModel;
using Microsoft.Data.Sqlite;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class AbsencesPage : ContentPage
{
    private readonly ManagementService _management;
    private int _absenceLoad;

    internal AbsencesPage(ManagementService management)
    {
        _management = management;
        InitializeComponent();
        BindingContext = this;
        FromDatePicker.Date = DateTime.Today;
        ThroughDatePicker.Date = DateTime.Today.AddDays(30);
        UpdateAbsenceEndDateLimit();
        FromDatePicker.DateSelected += async (_, _) =>
        {
            UpdateAbsenceEndDateLimit();
            await LoadAbsencesAsync();
        };
    }

    public ObservableCollection<ManagedAbsence> Absences { get; } = new();

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RefreshOwnSpeakersAsync();
        await LoadAbsencesAsync();
    }

    private async void OnCloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();

    private void UpdateAbsenceEndDateLimit()
    {
        var from = (FromDatePicker.Date ?? DateTime.Today).Date;
        ThroughDatePicker.MinimumDate = from;
        if (ThroughDatePicker.Date is not DateTime through || through.Date < from)
            ThroughDatePicker.Date = from;
    }


    private async void OnSpeakerChanged(object? sender, EventArgs e)
    {
        SetAbsenceStatus("");
        await LoadAbsencesAsync();
    }


    private void OnAbsenceLayoutSizeChanged(object? sender, EventArgs e)
    {
        var wide = AbsenceLayout.Width >= 560;
        if (Grid.GetColumn(AbsenceList) == (wide ? 1 : 0)) return;
        Grid.SetColumnSpan(AbsenceEntry, wide ? 1 : 2);
        Grid.SetColumnSpan(AbsenceList, wide ? 1 : 2);
        Grid.SetColumn(AbsenceList, wide ? 1 : 0);
        Grid.SetRow(AbsenceList, wide ? 0 : 1);
    }

    private void SetAbsenceStatus(string message)
    {
        AbsenceStatus.Text = message;
        AbsenceStatus.IsVisible = message.Length > 0;
    }

    private async Task LoadAbsencesAsync()
    {
        var request = ++_absenceLoad;
        Absences.Clear();
        if (SpeakerPicker.SelectedItem is not ManagedSpeaker speaker) return;
        try
        {
            var items = await _management.GetAbsenceScheduleAsync(speaker.Id, FromDatePicker.Date ?? DateTime.Today);
            if (request != _absenceLoad) return;
            foreach (var item in items) Absences.Add(item);
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            if (request == _absenceLoad) SetAbsenceStatus("Abwesenheiten konnten nicht geladen werden: " + exception.Message);
        }
    }


    private async void OnSaveAbsencesClicked(object? sender, EventArgs e)
    {
        if (SpeakerPicker.SelectedItem is not ManagedSpeaker speaker) return;
        try
        {
            var result = await _management.AddAbsencesAsync(speaker.Id, FromDatePicker.Date ?? DateTime.Today, ThroughDatePicker.Date ?? DateTime.Today);
            if (ReferenceEquals(SpeakerPicker.SelectedItem, speaker))
            {
                var message = result.Added == 1 ? "Eine Abwesenheit gespeichert." : $"{result.Added} Abwesenheiten gespeichert.";
                if (result.AlreadyRecorded > 0) message += $" Bereits eingetragen: {result.AlreadyRecorded}.";
                if (result.SkippedMeetings.Count > 0)
                    message += " Wegen Vortragsbuchung übersprungene Versammlungstage: " +
                        string.Join(", ", result.SkippedMeetings.Select(date => date.ToString("dd.MM.yyyy"))) + ".";
                else if (result.Added == 0 && result.AlreadyRecorded == 0)
                    message = "Im gewählten Zeitraum liegt kein Versammlungstag.";
                SetAbsenceStatus(message);
            }
            await LoadAbsencesAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            await DisplayAlertAsync("Abwesenheit konnte nicht gespeichert werden", exception.Message, "OK");
        }
    }

    private async void OnRemoveAbsenceClicked(object? sender, EventArgs e)
    {
        if (SpeakerPicker.SelectedItem is not ManagedSpeaker speaker || sender is not Button { BindingContext: ManagedAbsence { CanRemove: true } absence }) return;
        try
        {
            if (await _management.RemoveAbsenceAsync(speaker.Id, absence.WeekKey) && ReferenceEquals(SpeakerPicker.SelectedItem, speaker))
                SetAbsenceStatus("Abwesenheit entfernt.");
            await LoadAbsencesAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Abwesenheit konnte nicht entfernt werden", exception.Message, "OK");
        }
    }


    private async Task RefreshOwnSpeakersAsync()
    {
        try
        {
            var selected = (SpeakerPicker.SelectedItem as ManagedSpeaker)?.Id;
            var speakers = (await _management.GetOwnSpeakersAsync()).ToList();
            SpeakerPicker.ItemsSource = speakers;
            SpeakerPicker.SelectedItem = speakers.FirstOrDefault(item => item.Id == selected) ?? speakers.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException or UnauthorizedAccessException)
        {
            SetAbsenceStatus($"Eigene Redner konnten nicht geladen werden. {exception.Message}");
        }
    }
}
