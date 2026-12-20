using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class RednerAnfragenPage : ContentPage
{
    private readonly DashboardService _dashboard;
    private readonly SpeakerRequestService _requests;
    private readonly int? _preselectedWeekKey;
    private SpeakerSearchFilters _filters = SpeakerSearchFilters.Default();
    private CongregationChoice? _selectedCongregation;
    private bool _initialized;
    private int _searchVersion;

    public RednerAnfragenPage(DashboardService dashboard, SpeakerRequestService requests, int? preselectedWeekKey = null)
    {
        InitializeComponent();
        _dashboard = dashboard;
        _requests = requests;
        _preselectedWeekKey = preselectedWeekKey;
        BindingContext = this;
    }

    public ObservableCollection<OpenWeekRow> OpenWeeks { get; } = [];
    public ObservableCollection<CongregationChoice> Congregations { get; } = [];
    public ObservableCollection<SuggestionGroupRow> Groups { get; } = [];
    public CongregationChoice? SelectedCongregation
    {
        get => _selectedCongregation;
        set
        {
            if (_selectedCongregation == value) return;
            _selectedCongregation = value;
            OnPropertyChanged();
            InvalidateSearch();
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_initialized) return;
        _initialized = true;
        try
        {
            var year = DateTime.Today.Year;
            var years = new[] { year, year + 1, _preselectedWeekKey is null ? year : _preselectedWeekKey.Value / 100 }.Distinct();
            var weeks = new List<UpcomingWeek>();
            foreach (var planYear in years) weeks.AddRange(await _dashboard.GetYearPlanAsync(planYear));
            foreach (var week in weeks.Where(week => week.IsUnplanned && week.MeetingDateValue.Date >= DateTime.Today)
                .OrderBy(week => week.MeetingDateValue))
            {
                var row = new OpenWeekRow(week.WeekKey, week.MeetingDateValue) { IsSelected = week.WeekKey == _preselectedWeekKey };
                row.PropertyChanged += (_, _) => InvalidateSearch();
                OpenWeeks.Add(row);
            }
            Congregations.Add(new(-1, "Alle Versammlungen", "", "", ""));
            foreach (var congregation in await _requests.GetOtherCongregationsAsync()) Congregations.Add(congregation);
            SelectedCongregation = Congregations.FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            _initialized = false;
            OpenWeeks.Clear();
            Congregations.Clear();
            await DisplayAlertAsync("Daten nicht verfügbar", exception.Message, "OK");
        }
    }

    private void OnDatePresetChanged(object? sender, EventArgs e)
    {
        if (sender is not Picker picker || picker.SelectedIndex < 0 || OpenWeeks.Count == 0) return;
        var months = new[] { 0, 1, 3, 6, 12 }[picker.SelectedIndex];
        var until = months == 0 ? OpenWeeks[0].Date : DateTime.Today.AddMonths(months);
        foreach (var row in OpenWeeks) row.IsSelected = row.Date <= until;
    }

    private async void OnFiltersClicked(object? sender, EventArgs e) =>
        await Navigation.PushModalAsync(new SpeakerSearchFiltersPage(_filters, Congregations.Where(item => item.Id >= 0), filters =>
        {
            _filters = filters;
            InvalidateSearch();
        }));

    private void InvalidateSearch()
    {
        _searchVersion++;
        Groups.Clear();
    }

    private async void OnFindClicked(object? sender, EventArgs e)
    {
        var weeks = OpenWeeks.Where(row => row.IsSelected).Select(row => row.WeekKey).ToArray();
        if (weeks.Length == 0)
        {
            await DisplayAlertAsync("Termine auswählen", "Wähle mindestens einen freien Termin aus.", "OK");
            return;
        }

        InvalidateSearch();
        var version = _searchVersion;
        var congregation = SelectedCongregation;
        var scope = congregation is { Id: >= 0 } ? [congregation] : Congregations.Where(item => item.Id >= 0).ToArray();
        try
        {
            var groups = await _requests.GetSuggestionsAsync(scope, weeks, _filters);
            if (version != _searchVersion) return;
            foreach (var group in groups) Groups.Add(new(group.Congregation, group.Speakers.Select(speaker => new SuggestionRow(speaker)).ToArray()));
            if (Groups.Count == 0) await DisplayAlertAsync("Keine passenden Vorschläge", "Ändere die Filter oder wähle andere Termine.", "OK");
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            if (version == _searchVersion) await DisplayAlertAsync("Vorschläge nicht verfügbar", exception.Message, "OK");
        }
    }

    private async void OnCreateClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: SuggestionGroupRow group } button) return;
        var chosen = group.Speakers.Where(row => row.IsSelected && row.SelectedTalk is not null)
            .Select(row => new SelectedSuggestion(row.Id, row.Name, row.SelectedTalk!.Id, row.SelectedTalk.Title, row.SelectedTalk.AvailableWeeks)).ToArray();
        if (chosen.Length == 0)
        {
            await DisplayAlertAsync("Redner auswählen", "Wähle mindestens einen Redner mit Vortrag aus.", "OK");
            return;
        }

        var weeks = chosen.SelectMany(row => row.WeekKeys ?? []).Distinct().Order().ToArray();
        button.IsEnabled = false;
        try
        {
            var mail = await _requests.PreviewRequestMailAsync(group.Congregation, weeks, chosen);
            await Navigation.PushModalAsync(new SpeakerRequestDraftPage(_requests, group.Congregation, weeks, chosen, mail, InvalidateSearch));
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            await DisplayAlertAsync("Anfrage konnte nicht erstellt werden", exception.Message, "OK");
        }
        finally { button.IsEnabled = true; }
    }

    private async void OnCloseClicked(object? sender, EventArgs e) => await Navigation.PopModalAsync();
}

internal sealed class SpeakerRequestDraftPage : RosterEditorPage
{
    internal SpeakerRequestDraftPage(SpeakerRequestService requests, CongregationChoice congregation, int[] weeks,
        SelectedSuggestion[] speakers, string mail, Action saved) : base("Anfrage-Mail")
    {
        var editor = Notes(Form, $"Anfrage an {congregation.Name}", mail);
        AddSaveActions("Anfrage speichern und Mailtext kopieren", async () =>
        {
            var text = editor.Text ?? "";
            await requests.CreateRequestAsync(congregation, weeks, speakers, text);
            try { await Clipboard.Default.SetTextAsync(text); }
            catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException)
            {
                await DisplayAlertAsync("Anfrage gespeichert", "Der Text ist bei den offenen Anfragen verfügbar und konnte derzeit nicht kopiert werden.", "OK");
            }
            return true;
        }, () => { saved(); return Task.CompletedTask; });
    }
}

public sealed class OpenWeekRow(int weekKey, DateTime date) : INotifyPropertyChanged
{
    private bool _isSelected;
    public int WeekKey { get; } = weekKey;
    public DateTime Date { get; } = date;
    public string Label => Date.ToString("dddd, d. MMMM yyyy", CultureInfo.GetCultureInfo("de-DE"));
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record SuggestionGroupRow(CongregationChoice Congregation, IReadOnlyList<SuggestionRow> Speakers);

public sealed class SuggestionRow(SuggestedSpeaker speaker) : INotifyPropertyChanged
{
    private SuggestedTalk? _selectedTalk = speaker.Talks.FirstOrDefault();

    public int Id => speaker.Id;
    public string Name => speaker.Name;
    public string VisitLabel => $"Letzter Besuch bei uns: {SuggestedTalk.DateLabel(speaker.LastVisit)}";
    public List<SuggestedTalk> Talks => speaker.Talks;

    public bool IsSelected { get; set; }
    public SuggestedTalk? SelectedTalk
    {
        get => _selectedTalk;
        set
        {
            _selectedTalk = value;
            PropertyChanged?.Invoke(this, new(nameof(SelectedTalk)));

        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
