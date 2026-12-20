using System.Collections.ObjectModel;
using System.Globalization;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class MeinPlanPage : ContentPage
{
    private readonly DashboardService _dashboard;
    private readonly PlanningService _planning;
    private readonly SpeakerRequestService _speakerRequests;
    private readonly MeetingDutyService _duties;
    private readonly AppSettings _settings;
    private readonly ManagementService _management;
    private IReadOnlyDictionary<int, string> _absenceNames = new Dictionary<int, string>();
    private IReadOnlyDictionary<int, DutyNames> _dutyNames = new Dictionary<int, DutyNames>();
    private IReadOnlyList<PlanCalendarMonth> _calendarMonths = [];
    private int _year = DateTime.Today.Year;
    private bool _showHistory;
    private int _firstMonth = 1;

    public bool CanToggleHistory => _firstMonth > 1;
    public string HistoryToggleText => _showHistory ? "Frühere Monate ausblenden" : "Frühere Monate einblenden";

    private async void OnToggleHistoryClicked(object? sender, EventArgs e)
    {
        _showHistory = !_showHistory;
        OnPropertyChanged(nameof(HistoryToggleText));
        BuildMonthCards();
        await PlanScroll.ScrollToAsync(0, 0, animated: false);
    }
    private string _unplannedSummary = "";
    private string _statusMessage = "";
    private int _openInquiryCount;
    private bool _isLoading;
    private bool _reloadRequested;
    private double _availableWidth;
    private DateTime? _meetingToFocus;
    private View? _focusedWeekRow;

    internal MeinPlanPage(DashboardService dashboard, PlanningService planning, SpeakerRequestService speakerRequests,
        MeetingDutyService duties, AppSettings settings, TalkCatalogService catalog, ManagementService management)
    {
        InitializeComponent();
        _dashboard = dashboard;
        _planning = planning;
        _speakerRequests = speakerRequests;
        _duties = duties;
        _settings = settings;
        _management = management;
        catalog.Changed += (_, _) => Dispatcher.Dispatch(async () => { if (IsVisible) await LoadYearPlanAsync(); });
        BindingContext = this;
    }

    public ObservableCollection<UpcomingWeek> Weeks { get; } = new();

    public string YearLabel => _year.ToString(CultureInfo.InvariantCulture);
    public string UnplannedSummary { get => _unplannedSummary; private set => SetProperty(ref _unplannedSummary, value); }
    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool IsEmpty => _calendarMonths.Count == 0;
    public int OpenInquiryCount { get => _openInquiryCount; private set { _openInquiryCount = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasOpenInquiries)); } }
    public bool HasOpenInquiries => OpenInquiryCount > 0;
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    public bool CanToggleDuties => _settings.MeetingDutiesEnabled;
    public string DutiesToggleText => _settings.ShowDutiesInPlan ? "Vorsitz und Leser ausblenden" : "Vorsitz und Leser einblenden";
    public string AbsencesToggleText => _settings.ShowAbsencesInPlan ? "Abwesenheiten ausblenden" : "Abwesenheiten anzeigen";

    private async void OnToggleDutiesClicked(object? sender, EventArgs e)
    {
        if (IsLoading || !CanToggleDuties) return;
        _settings.SetPlanDisplay(showDuties: !_settings.ShowDutiesInPlan);
        OnPropertyChanged(nameof(DutiesToggleText));
        await ReloadDisplayAsync();
    }

    private async void OnToggleAbsencesClicked(object? sender, EventArgs e)
    {
        if (IsLoading) return;
        _settings.SetPlanDisplay(showAbsences: !_settings.ShowAbsencesInPlan);
        OnPropertyChanged(nameof(AbsencesToggleText));
        await ReloadDisplayAsync();
    }

    private async Task ReloadDisplayAsync()
    {
        var offset = PlanScroll.ScrollY;
        await LoadYearPlanAsync();
        if (offset > 0) await PlanScroll.ScrollToAsync(0, offset, animated: false);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        OnPropertyChanged(nameof(CanToggleDuties));
        OnPropertyChanged(nameof(DutiesToggleText));
        OnPropertyChanged(nameof(AbsencesToggleText));
        await LoadYearPlanAsync();
    }

    internal void FocusMeeting(DateTime meeting)
    {
        _meetingToFocus = meeting.Date;
        _year = meeting.Year;
        OnPropertyChanged(nameof(YearLabel));
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        var available = Math.Max(240, width - 28);
        if (Math.Abs(available - _availableWidth) > 35)
        {
            _availableWidth = available;
            BuildMonthCards();
        }
    }

    private async void OnPreviousYearClicked(object? sender, EventArgs e)
    {
        if (_year > 1900) { _year--; OnPropertyChanged(nameof(YearLabel)); await LoadYearPlanAsync(); }
    }

    private async void OnNextYearClicked(object? sender, EventArgs e)
    {
        if (_year < 2100) { _year++; OnPropertyChanged(nameof(YearLabel)); await LoadYearPlanAsync(); }
    }

    private async Task LoadYearPlanAsync()
    {
        if (IsLoading)
        {
            _reloadRequested = true;
            return;
        }
        IsLoading = true;
        StatusMessage = "";
        try
        {
            var year = _year;
            var today = DateTime.Today;
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            var includeDecember = year == today.Year && monday.Year < year;
            _firstMonth = year == today.Year && !includeDecember ? monday.Month : 1;
            if (_meetingToFocus is DateTime targetDate && targetDate.Month < _firstMonth)
                _showHistory = true;
            OnPropertyChanged(nameof(CanToggleHistory));
            OnPropertyChanged(nameof(HistoryToggleText));
            var weeks = await _dashboard.GetYearPlanAsync(year);
            Weeks.Clear();
            foreach (var week in weeks) Weeks.Add(week);
            _calendarMonths = await _dashboard.GetYearCalendarAsync(year);
            _dutyNames = _settings.ShowDutiesInPlan
                ? await _duties.GetAssignedNamesAsync(year) : new Dictionary<int, DutyNames>();
            _absenceNames = _settings.ShowAbsencesInPlan
                ? await _dashboard.GetYearAbsencesAsync(year) : new Dictionary<int, string>();
            // Keep the entire preceding December visible through Sunday.
            if (includeDecember && _calendarMonths.Count > 0)
            {
                var december = await _dashboard.GetCalendarFromMonthAsync(year - 1, 12);
                _calendarMonths = [new PlanCalendarMonth(12, $"Dezember {year - 1}", december), .. _calendarMonths];
                if (_settings.ShowDutiesInPlan)
                    _dutyNames = MergeYears(await _duties.GetAssignedNamesAsync(year - 1), _dutyNames);
                if (_settings.ShowAbsencesInPlan)
                    _absenceNames = MergeYears(await _dashboard.GetYearAbsencesAsync(year - 1), _absenceNames);
            }
            OnPropertyChanged(nameof(IsEmpty));
            OpenInquiryCount = (await _speakerRequests.GetPendingRequestsAsync()).Count;
            var openWeeks = weeks.Count(week => week.IsUnplanned);
            UnplannedSummary = weeks.Count == 0 ? "Jahresplan nicht verfügbar" : openWeeks == 0 ? "Alle Termine sind geplant" : $"Noch {openWeeks} Zusammenkünfte ohne Planung";
            if (weeks.Count == 0) StatusMessage = "Richte zuerst deine Planung auf der Übersicht ein.";
            BuildMonthCards();
            if (_focusedWeekRow is { } target)
            {
                _meetingToFocus = null;
                _focusedWeekRow = null;
                await PlanScroll.ScrollToAsync(target, ScrollToPosition.Start, animated: false);
            }
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            Weeks.Clear(); _calendarMonths = []; OnPropertyChanged(nameof(IsEmpty)); BuildMonthCards();
            UnplannedSummary = "Jahresplan konnte nicht geladen werden"; StatusMessage = exception.Message;
        }
        finally
        {
            IsLoading = false;
            if (_reloadRequested)
            {
                _reloadRequested = false;
                await LoadYearPlanAsync();
            }
        }
    }

    private static IReadOnlyDictionary<int, T> MergeYears<T>(IReadOnlyDictionary<int, T> previous, IReadOnlyDictionary<int, T> current)
    {
        var merged = new Dictionary<int, T>(previous);
        foreach (var pair in current) merged[pair.Key] = pair.Value;
        return merged;
    }

    private void BuildMonthCards()
    {
        if (MonthsLayout is null) return;
        _focusedWeekRow = null;
        MonthsLayout.Children.Clear();
        if (_calendarMonths.Count == 0) return;
        var columns = Math.Clamp((int)(_availableWidth / 255), 1, 4);
        var spacing = 8d;
        var cardWidth = Math.Max(220, (_availableWidth - columns * spacing) / columns);
        foreach (var month in _calendarMonths)
        {
            if (!_showHistory && month.Number < _firstMonth) continue;
            var rows = new VerticalStackLayout { Spacing = 2 };
            rows.Children.Add(new Label { Text = month.Name, FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#263746"), Margin = new Thickness(2, 0, 0, 4) });
            foreach (var week in month.Weeks)
            {
                var rowIndex = rows.Children.Count;
                if (week.IsUnplanned || week.Entries.All(entry => entry.Kind == PlanCalendarEntryKind.Request))
                    rows.Children.Add(CreateMissingWeekRow(week));
                else foreach (var entry in week.Entries)
                {
                    rows.Children.Add(CreateEntryRow(week, entry));
                    if (entry.Warning is { } warning)
                        rows.Children.Add(new Label
                        {
                            Text = $"Vortrag {entry.TalkId} · {warning}",
                            FontSize = 11,
                            FontAttributes = FontAttributes.Bold,
                            Margin = new Thickness(27, 0, 0, 3),
                            TextColor = (Color)Application.Current!.Resources["Error"]
                        });
                }
                if (_settings.ShowDutiesInPlan && _dutyNames.TryGetValue(week.WeekKey, out var names)
                    && (names.Chair.Length > 0 || names.Reader.Length > 0))
                    rows.Children.Add(CreateDutyRow(names));
                if (_settings.ShowAbsencesInPlan && _absenceNames.TryGetValue(week.WeekKey, out var absent))
                    rows.Children.Add(new Label
                    {
                        Text = $"Abwesend · {absent}",
                        FontSize = 11,
                        Margin = new Thickness(27, 0, 0, 1),
                        TextColor = (Color)Application.Current!.Resources["TextSecondary"]
                    });
                if (week.MeetingDate.Date == _meetingToFocus && rows.Children[rowIndex] is View weekRow)
                    _focusedWeekRow = weekRow;
            }
            var card = new Border
            {
                Content = rows,
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, spacing, spacing),
                WidthRequest = cardWidth,
                BackgroundColor = Color.FromArgb("#FFFFFF"),
                Stroke = Color.FromArgb("#DCE3E8"),
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 }
            };
            MonthsLayout.Children.Add(card);
        }
    }

    private static Grid CreateDutyRow(DutyNames names)
    {
        var row = new Grid { Margin = new Thickness(27, 0, 0, 1), ColumnSpacing = 6 };
        if (names.Chair.Length > 0) Add($"Vorsitz · {names.Chair}");
        if (names.Reader.Length > 0) Add($"Leser · {names.Reader}");
        return row;

        void Add(string text)
        {
            var column = row.ColumnDefinitions.Count;
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            row.Add(new Label
            {
                Text = text,
                FontSize = 11,
                TextColor = (Color)Application.Current!.Resources["TextSecondary"]
            }, column, 0);
        }
    }

    private View CreateMissingWeekRow(PlanCalendarWeek week)
    {
        var pending = week.Entries.Any(entry => entry.Kind == PlanCalendarEntryKind.Request);
        var row = new VerticalStackLayout { Spacing = 3, Padding = new Thickness(4, 4),
            BackgroundColor = Color.FromArgb(pending ? "#FFF0DA" : "#FCE9E7") };
        var title = pending ? "Anfrage offen" : "Noch nicht geplant";
        row.Children.Add(new Label { Text = $"{week.MeetingDate:dd}  ·  {title}", FontSize = 12,
            FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb(pending ? "#784700" : "#873B36") });
        if (pending)
            row.Children.Add(CreateSmallButton("Anfragen öffnen", "inbox", "Offene Anfragen für diesen Termin",
                async (_, _) => await Navigation.PushModalAsync(new OpenInquiriesPage(_speakerRequests, week: week.WeekKey))));
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitionCollection { new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Star } }, ColumnSpacing = 3 };
        actions.Add(CreateSmallButton("Suchen", "search", "Redner suchen", (_, _) => OnSearchSpeakerClicked(week)), 0);
        actions.Add(CreateSmallButton("Vortrag", "add", "Vortrag eintragen", async (_, _) => await ChooseBookingAsync(week.WeekKey)), 1);
        actions.Add(CreateSmallButton("Ereignis", "add", "Ereignis eintragen", async (_, _) => await EditEventAsync(week, null)), 2);
        row.Children.Add(actions);
        return row;
    }

    private View CreateEntryRow(PlanCalendarWeek week, PlanCalendarEntry entry)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitionCollection { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto) }, ColumnSpacing = 2, Padding = new Thickness(2, 1) };
        grid.Children.Add(new Label { Text = week.MeetingDate.ToString("dd", CultureInfo.InvariantCulture), FontSize = 12, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#455866"), VerticalTextAlignment = TextAlignment.Center, WidthRequest = 23 });
        var labelColor = entry.Kind == PlanCalendarEntryKind.Booking && entry.IsOwnCongregation ? "#1F542C" : "#536979";
        var label = new Label { Text = entry.Label, FontSize = 12, TextColor = Color.FromArgb(labelColor), VerticalTextAlignment = TextAlignment.Center, LineBreakMode = LineBreakMode.TailTruncation, MaxLines = 1 };
        Grid.SetColumn(label, 1); grid.Children.Add(label);
        if (entry.Kind == PlanCalendarEntryKind.Booking)
        {
            var reminder = CreateIconButton("mail", "Erinnerungsmail versenden", async (_, _) => await SendReminderAsync(entry)); Grid.SetColumn(reminder, 2); grid.Children.Add(reminder);
            var more = CreateIconButton("more", "Buchung bearbeiten, verschieben oder löschen", async (_, _) => await ShowBookingActionsAsync(week));
            grid.Add(more, 3);
        }
        else if (entry.Kind == PlanCalendarEntryKind.Event)
        {
            var edit = CreateIconButton("edit", "Ereignis bearbeiten oder löschen", async (_, _) => await ShowEventActionsAsync(week, entry)); grid.Add(edit, 3);
        }
        if (entry.Kind != PlanCalendarEntryKind.Event) return grid;
        return new Border
        {
            Content = grid,
            Padding = new Thickness(1, 0),
            BackgroundColor = Color.FromArgb("#EAF3FA"),
            StrokeThickness = 0,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 4 }
        };
    }

    private static Button CreateIconButton(string icon, string automationName, EventHandler handler)
    {
        var button = new Button { Padding = new Thickness(2, 0), WidthRequest = 30, HeightRequest = 28, MinimumHeightRequest = 28, MinimumWidthRequest = 30, CornerRadius = 5, BackgroundColor = Color.FromArgb("#EDF2F5"), TextColor = Color.FromArgb("#31546A") };
        ButtonIcons.Describe(button, automationName);
        button.Clicked += handler;
        return ButtonIcons.Set(button, icon);
    }

    private static Button CreateSmallButton(string text, string icon, string automationName, EventHandler handler)
    {
        var button = new Button { Text = text, FontSize = 10, Padding = new Thickness(3, 3), HeightRequest = 30, MinimumHeightRequest = 30, HorizontalOptions = LayoutOptions.Fill, CornerRadius = 5, BackgroundColor = Color.FromArgb("#FFFFFF"), BorderColor = Color.FromArgb("#E4BCB8"), BorderWidth = 1, TextColor = Color.FromArgb("#763B36"), Margin = new Thickness(0, 0, 3, 0) };
        SemanticProperties.SetDescription(button, automationName);
        button.Clicked += handler;
        return ButtonIcons.Set(button, icon, spacing: 2);
    }

    private async void OnSearchSpeakerClicked(PlanCalendarWeek week)
    {
        await Navigation.PushModalAsync(new RednerAnfragenPage(_dashboard, _speakerRequests, week.WeekKey));
    }

    private async Task ChooseBookingAsync(int weekKey, PlanAssignment? previous = null, CongregationChoice? congregation = null)
    {
        try
        {
            var congregations = await _planning.GetCongregationsAsync();
            if (congregations.Count == 0) { await DisplayAlertAsync("Keine Versammlungen", "Es sind keine Versammlungen gespeichert.", "OK"); return; }
            var selectedCongregation = congregation ?? (previous is null && congregations.Count == 1
                ? congregations[0] : await ChooseAsync("Versammlung auswählen", congregations, item => item.Name, previous?.CongregationId));
            if (selectedCongregation is null) return;
            var speakers = await _planning.GetSpeakersAsync(selectedCongregation.Id);
            if (previous is not null && selectedCongregation.Id == previous.CongregationId
                && speakers.All(item => item.Id != previous.SpeakerId)
                && await _planning.GetSpeakerAsync(previous.SpeakerId) is { } currentSpeaker)
                speakers = speakers.Append(currentSpeaker).ToArray();
            const string addSpeaker = "Redner anlegen";
            var selectedSpeaker = await ChooseAsync("Redner auswählen", speakers, item => item.DisplayName, previous?.SpeakerId,
                extraAction: addSpeaker, onExtraAction: () => RosterSpeakerEditorPage.OpenNewAsync(Navigation, _management,
                    selectedCongregation.Id, () => ChooseBookingAsync(weekKey, previous, selectedCongregation)));
            if (selectedSpeaker is null) return;
            var talks = await _planning.GetTalksAsync(selectedSpeaker.Id);
            if (previous is not null && selectedSpeaker.Id == previous.SpeakerId && talks.All(item => item.Id != previous.TalkId))
                talks = talks.Append(new TalkChoice(previous.TalkId, "Bisheriger Vortrag")).ToArray();
            if (talks.Count == 0) { await DisplayAlertAsync("Keine Vorträge", "Für diesen Redner sind keine gültigen Vorträge hinterlegt.", "OK"); return; }
            var selectedTalk = await ChooseAsync("Vortragsnummer auswählen", talks, item => item.DisplayLabel, previous?.TalkId);
            if (selectedTalk is null) return;
            if (previous is not null && selectedSpeaker.Id == previous.SpeakerId && selectedTalk.Id == previous.TalkId) return;
            if (previous is null) await _planning.AssignAsync(weekKey, selectedSpeaker.Id, selectedTalk.Id);
            else await _planning.UpdateAssignmentAsync(previous, selectedSpeaker.Id, selectedTalk.Id);
            StatusMessage = previous is null ? "Der Vortrag wurde eingetragen." : "Die Buchung wurde aktualisiert.";
            await LoadYearPlanAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Buchung nicht möglich", exception.Message, "OK");
        }
    }

    private async Task<T?> ChooseAsync<T>(string title, IReadOnlyList<T> items, Func<T, string> label, int? selectedId = null,
        string? extraAction = null, Func<Task>? onExtraAction = null) where T : class
    {
        var labels = items.Select(item =>
        {
            int? id = item switch
            {
                CongregationChoice congregation => congregation.Id,
                SpeakerChoice speaker => speaker.Id,
                TalkChoice talk => talk.Id,
                _ => null
            };
            var text = label(item);
            return selectedId is not null && id == selectedId ? $"{text} (bisher)" : text;
        }).ToArray();
        var chosen = await DisplayActionSheetAsync(title, "Abbrechen", null, extraAction is null ? labels : [.. labels, extraAction]);
        if (extraAction is not null && chosen == extraAction && onExtraAction is not null)
        {
            await onExtraAction();
            return null;
        }
        var index = Array.IndexOf(labels, chosen);
        return index >= 0 ? items[index] : null;
    }

    private async Task ShowBookingActionsAsync(PlanCalendarWeek week)
    {
        PlanAssignment? assignment;
        try
        {
            assignment = await _planning.GetAssignmentAsync(week.WeekKey);
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Buchung konnte nicht geöffnet werden", exception.Message, "OK");
            return;
        }
        if (assignment is null)
        {
            await DisplayAlertAsync("Buchung nicht mehr vorhanden", "Der Planeintrag wurde inzwischen entfernt.", "OK");
            await LoadYearPlanAsync();
            return;
        }

        const string edit = "Buchung bearbeiten";
        const string move = "Buchung verschieben";
        const string delete = "Buchung löschen";
        var action = await DisplayActionSheetAsync($"Buchung · {week.MeetingDate:dd.MM.yyyy}", "Abbrechen", null, edit, move, delete);
        if (action == edit) await ChooseBookingAsync(week.WeekKey, assignment);
        else if (action == move) await MoveBookingAsync(week, assignment);
        else if (action == delete) await DeleteBookingAsync(week, assignment);
    }

    private async Task MoveBookingAsync(PlanCalendarWeek sourceWeek, PlanAssignment assignment)
    {
        var input = await DisplayPromptAsync("Buchung verschieben", "Neues Zusammenkunftsdatum eingeben (TT.MM.JJJJ)", "Weiter", "Abbrechen", "", 10, Keyboard.Numeric, sourceWeek.MeetingDate.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")));
        if (input is null) return;
        if (!DateTime.TryParse(input, CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var date)) { await DisplayAlertAsync("Datum ungültig", "Bitte gib ein Datum im Format TT.MM.JJJJ ein.", "OK"); return; }
        var targetWeek = GetWeekKey(date);
        if (targetWeek == assignment.WeekKey) { await DisplayAlertAsync("Gleicher Termin", "Das neue Datum liegt in derselben Planungswoche.", "OK"); return; }
        var target = await _planning.GetAssignmentAsync(targetWeek);
        var swap = false;
        if (target is not null)
        {
            var choice = await DisplayActionSheetAsync("Am Zieldatum ist bereits eine Buchung", "Abbrechen", null, "Zielbuchung löschen", "Buchungen tauschen");
            if (choice == "Zielbuchung löschen") swap = false;
            else if (choice == "Buchungen tauschen") swap = true;
            else return;
        }
        try
        {
            if (target is not null && !swap)
            {
                var confirm = await DisplayAlertAsync("Zielbuchung löschen?", "Die vorhandene Buchung am Zieldatum wird entfernt und durch diese Buchung ersetzt.", "Weiter", "Abbrechen");
                if (!confirm) return;
            }
            await _planning.MoveAssignmentAsync(assignment, targetWeek, swap);
            StatusMessage = swap ? "Die Buchungen wurden getauscht." : "Die Buchung wurde verschoben.";
            await LoadYearPlanAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Verschieben nicht möglich", exception.Message, "OK");
        }
    }

    private async Task DeleteBookingAsync(PlanCalendarWeek week, PlanAssignment assignment)
    {
        if (!await DisplayAlertAsync("Buchung löschen?", $"Der Planeintrag für den {week.MeetingDate:dd.MM.yyyy} wird entfernt.", "Löschen", "Abbrechen")) return;
        try { await _planning.DeleteAssignmentAsync(assignment); StatusMessage = "Die Buchung wurde gelöscht."; await LoadYearPlanAsync(); }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await DisplayAlertAsync("Löschen nicht möglich", exception.Message, "OK"); }
    }

    private async Task SendReminderAsync(PlanCalendarEntry entry)
    {
        if (entry.SpeakerId is null || entry.TalkId is null || entry.CongregationId is null) return;
        var assignment = new PlanAssignment(entry.WeekKey, entry.SpeakerId.Value, entry.TalkId.Value, entry.CongregationId.Value);
        try
        {
            var mail = await _planning.CreateReminderMailAsync(assignment);
            var editor = new Editor { Text = mail, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 280 };
            var copy = new Button { Text = "Mailtext kopieren und protokollieren", Style = (Style)Application.Current!.Resources["PrimaryButton"] };
            ButtonIcons.Set(copy, "copy_light");
            copy.Clicked += async (_, _) =>
            {
                try { await Clipboard.Default.SetTextAsync(editor.Text ?? ""); await _planning.MarkReminderSentAsync(assignment, editor.Text ?? ""); await Navigation.PopModalAsync(); await LoadYearPlanAsync(); }
                catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await DisplayAlertAsync("Erinnerung nicht gespeichert", exception.Message, "OK"); }
            };
            var cancel = new Button { Text = "Abbrechen", Style = (Style)Application.Current!.Resources["SecondaryButton"] };
            ButtonIcons.Set(cancel, "close");
            cancel.Clicked += async (_, _) => await Navigation.PopModalAsync();
            await Navigation.PushModalAsync(new ContentPage { Title = "Erinnerungsmail", BackgroundColor = (Color)Application.Current!.Resources["PageBackground"], Content = new VerticalStackLayout { Padding = 16, Spacing = 10, Children = { new Label { Text = "Erinnerungsmail bearbeiten", FontSize = 20, FontAttributes = FontAttributes.Bold }, editor, copy, cancel } } });
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await DisplayAlertAsync("Erinnerungsmail nicht verfügbar", exception.Message, "OK"); }
    }

    private async Task ShowEventActionsAsync(PlanCalendarWeek week, PlanCalendarEntry entry)
    {
        var action = await DisplayActionSheetAsync(entry.EventName ?? "Ereignis", "Abbrechen", null, "Ereignis bearbeiten", "Ereignis löschen");
        if (action == "Ereignis bearbeiten") await EditEventAsync(week, entry);
        else if (action == "Ereignis löschen")
        {
            if (!await DisplayAlertAsync("Ereignis löschen?", $"{entry.EventName} am {week.MeetingDate:dd.MM.yyyy} wird entfernt.", "Löschen", "Abbrechen")) return;
            try { await _planning.DeleteEventAsync(entry); StatusMessage = "Das Ereignis wurde gelöscht."; await LoadYearPlanAsync(); }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await DisplayAlertAsync("Löschen nicht möglich", exception.Message, "OK"); }
        }
    }

    private async Task EditEventAsync(PlanCalendarWeek week, PlanCalendarEntry? previous)
    {
        var types = new[] { "Dienstwoche", "Regionaler Kongress", "Kreiskongress", "Streaming", "Sonstiges" };
        var chosenType = await DisplayActionSheetAsync("Ereignistyp auswählen", "Abbrechen", null, types);
        var typeIndex = Array.IndexOf(types, chosenType);
        if (typeIndex < 0) return;
        var type = typeIndex + 1;
        var defaultName = type switch { 1 => "Dienstwoche", 2 => "Regionaler Kongress", 3 => "Kreiskongress", 4 => "Streaming", _ => "Sonstiges" };
        var name = defaultName;
        if (type is 4 or 5)
        {
            name = await DisplayPromptAsync("Ereignisname", "Bezeichnung für den Plan", "Weiter", "Abbrechen", initialValue: previous?.EventName ?? defaultName);
            if (name is null) return;
        }
        var topic = "";
        var speaker = "";
        int? talkId = null;
        if (type is 1 or 4 or 5)
        {
            topic = await DisplayPromptAsync("Thema", "Optionales Thema oder Hinweis", "Weiter", "Überspringen", initialValue: previous?.EventTopic ?? "") ?? "";
            speaker = await DisplayPromptAsync("Vortragender", "Optionaler Name", "Speichern", "Überspringen", initialValue: previous?.EventSpeaker ?? "") ?? "";
        }
        if (type is 4 or 5)
        {
            var chooseTalk = await DisplayActionSheetAsync("Soll ein Vortrag zugeordnet werden?", "Ohne Vortrag", null, "Vortrag auswählen");
            if (chooseTalk == "Vortrag auswählen")
            {
                var talks = await _planning.GetAllTalksAsync();
                var selectedTalk = await ChooseAsync("Vortrag auswählen", talks, item => item.DisplayLabel, previous?.TalkId);
                if (selectedTalk is null) return;
                talkId = selectedTalk.Id;
            }
        }
        try { await _planning.SaveEventAsync(previous, week.WeekKey, type, name, topic, speaker, talkId); StatusMessage = "Das Ereignis wurde gespeichert."; await LoadYearPlanAsync(); }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException) { await DisplayAlertAsync("Ereignis nicht gespeichert", exception.Message, "OK"); }
    }

    private async void OnSpeakerRequestClicked(object? sender, EventArgs e) => await Navigation.PushModalAsync(new RednerAnfragenPage(_dashboard, _speakerRequests));
    private async void OnOpenInquiriesClicked(object? sender, EventArgs e) => await Navigation.PushModalAsync(new OpenInquiriesPage(_speakerRequests));

    private static int GetWeekKey(DateTime date)
    {
        var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7)); var year = monday.Year;
        var firstMonday = new DateTime(year, 1, 1); firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var week = (int)((monday - firstMonday).TotalDays / 7) + 1;
        if (monday.Month == 1 && week > 51) year--; else if (monday.Month == 12 && week == 1) year++;
        return year * 100 + week;
    }

    private void SetProperty<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; OnPropertyChanged(propertyName);
        if (propertyName == nameof(StatusMessage)) OnPropertyChanged(nameof(HasStatus));
    }
}
