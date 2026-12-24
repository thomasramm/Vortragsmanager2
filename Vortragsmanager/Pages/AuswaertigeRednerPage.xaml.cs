using System.Collections.ObjectModel;
using System.Globalization;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class AuswaertigeRednerPage : ContentPage
{
    private readonly ExternalBookingService _service;
    private ExternalBookingDraft? _draft;
    private IReadOnlyList<MeetingDateOption> _monthDates = [];
    private IReadOnlyList<ExternalBookingMonth> _calendarMonths = [];
    private IReadOnlyList<ExternalBookingCalendarEntry> _visibleBookings = [];
    private IReadOnlySet<int>? _selectedSpeakerIds;
    private bool _includePastBookings = true;
    private int _year = DateTime.Today.Year;
    private double _availableWidth = 320;
    private bool _isLoadingCalendar;

    public AuswaertigeRednerPage(ExternalBookingService service)
    {
        InitializeComponent();
        _service = service;
        BindingContext = this;
        RequestedDatePicker.Date = DateTime.Today;
        YearLabel.Text = _year.ToString(CultureInfo.InvariantCulture);
    }

    public ObservableCollection<ExternalSpeakerOption> AvailableSpeakers { get; } = new();

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (CongregationPicker.ItemsSource is null)
            CongregationPicker.ItemsSource = (await _service.GetCongregationsAsync()).ToList();
        await LoadCalendarAsync();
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
        if (_isLoadingCalendar || _year <= 1900) return;
        _year--;
        YearLabel.Text = _year.ToString(CultureInfo.InvariantCulture);
        await LoadCalendarAsync();
    }

    private async void OnNextYearClicked(object? sender, EventArgs e)
    {
        if (_isLoadingCalendar || _year >= 2100) return;
        _year++;
        YearLabel.Text = _year.ToString(CultureInfo.InvariantCulture);
        await LoadCalendarAsync();
    }

    private void OnNewRequestClicked(object? sender, EventArgs e)
    {
        CalendarPanel.IsVisible = false;
        RequestPanel.IsVisible = true;
    }

    private void OnCalendarClicked(object? sender, EventArgs e) => ShowCalendar();

    private async void OnBookingFilterClicked(object? sender, EventArgs e)
    {
        if (_isLoadingCalendar || Navigation.ModalStack.Count > 0) return;
        var speakers = _calendarMonths.SelectMany(month => month.Days).SelectMany(day => day.Bookings)
            .DistinctBy(booking => booking.SpeakerId).OrderBy(booking => booking.SpeakerName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        await Navigation.PushModalAsync(new AwayBookingFiltersPage(speakers, _selectedSpeakerIds, _includePastBookings,
            (selected, includePast) =>
            {
                _selectedSpeakerIds = selected;
                _includePastBookings = includePast;
                BuildMonthCards();
            }));
    }

    private async void OnSendListClicked(object? sender, EventArgs e)
    {
        if (_isLoadingCalendar || _visibleBookings.Count == 0) return;
        var bookings = _visibleBookings;
        SendListButton.IsEnabled = false;
        try
        {
            await MailDraftPage.ShowAsync(this, "Liste der Vortragseinladungen",
                () => _service.CreateListMailAsync(bookings), text => _service.LogListMailAsync(bookings, text));
        }
        finally { SendListButton.IsEnabled = _visibleBookings.Count > 0; }
    }

    private void ShowCalendar()
    {
        RequestPanel.IsVisible = false;
        CalendarPanel.IsVisible = true;
    }

    private async Task LoadCalendarAsync()
    {
        if (_isLoadingCalendar) return;
        _isLoadingCalendar = true;
        BookingFilterButton.IsEnabled = SendListButton.IsEnabled = false;
        CalendarStatusLabel.IsVisible = false;
        try
        {
            _calendarMonths = await _service.GetBookedMonthsAsync(_year);
            BuildMonthCards();
            if (_calendarMonths.Count == 0)
            {
                CalendarStatusLabel.Text = "Importiere zuerst die Datenbank aus der bisherigen App.";
                CalendarStatusLabel.IsVisible = true;
            }
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            _calendarMonths = [];
            BuildMonthCards();
            CalendarStatusLabel.Text = "Buchungen konnten nicht geladen werden: " + exception.Message;
            CalendarStatusLabel.IsVisible = true;
        }
        finally { _isLoadingCalendar = false; }
    }

    private void BuildMonthCards()
    {
        if (CalendarMonthsLayout is null) return;
        CalendarMonthsLayout.Children.Clear();
        var today = DateTime.Today;
        var visibleMonths = _calendarMonths.Select(month => month with
        {
            Days = month.Days.Where(day => _includePastBookings || day.Date >= today)
                .Select(day => day with
                {
                    Bookings = day.Bookings.Where(booking => _selectedSpeakerIds?.Contains(booking.SpeakerId) ?? true).ToArray()
                }).Where(day => day.Bookings.Count > 0).ToArray()
        }).ToArray();
        _visibleBookings = visibleMonths.SelectMany(month => month.Days).SelectMany(day => day.Bookings).ToArray();
        BookingFilterButton.IsEnabled = _calendarMonths.Count > 0;
        BookingFilterButton.Text = _selectedSpeakerIds is not null || !_includePastBookings ? "Filter aktiv" : "Filter";
        SendListButton.IsEnabled = _visibleBookings.Count > 0;
        if (_calendarMonths.Count == 0) return;
        var columns = Math.Clamp((int)(_availableWidth / 255), 1, 4);
        const double spacing = 8;
        var cardWidth = Math.Max(220, (_availableWidth - columns * spacing) / columns);
        foreach (var month in visibleMonths)
        {
            var rows = new VerticalStackLayout { Spacing = 5 };
            rows.Children.Add(new Label { Text = month.Name, FontSize = 16, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#263746"), Margin = new Thickness(2, 0, 0, 4) });
            if (month.Days.Count == 0)
            {
                rows.Children.Add(new Label { Text = "Keine Buchungen", FontSize = 12, TextColor = Color.FromArgb("#7B8790"), Margin = new Thickness(3, 2) });
            }
            foreach (var day in month.Days)
            {
                var multiple = day.Bookings.Count > 1;
                var dayRows = new VerticalStackLayout { Spacing = 2, Padding = new Thickness(5, 4), BackgroundColor = multiple ? Color.FromArgb("#EAF3FA") : Colors.Transparent };
                var header = new Grid { ColumnDefinitions = new ColumnDefinitionCollection { new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Auto } } };
                header.Children.Add(new Label { Text = day.Date.ToString("ddd, dd.MM.", CultureInfo.GetCultureInfo("de-DE")), FontSize = 12, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#263746") });
                if (multiple)
                {
                    var count = new Label { Text = $"{day.Bookings.Count} Redner", FontSize = 10, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#356789"), HorizontalTextAlignment = TextAlignment.End };
                    Grid.SetColumn(count, 1);
                    header.Children.Add(count);
                }
                dayRows.Children.Add(header);
                foreach (var booking in day.Bookings)
                {
                    var detail = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitionCollection { new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto } },
                        ColumnSpacing = 2, Padding = new Thickness(2, 1), Margin = new Thickness(6, 0, 0, 1)
                    };
                    var labels = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center };
                    labels.Children.Add(new Label { Text = booking.SpeakerName, FontSize = 12, FontAttributes = FontAttributes.Bold, TextColor = Color.FromArgb("#263746"), LineBreakMode = LineBreakMode.TailTruncation, MaxLines = 1 });
                    labels.Children.Add(new Label { Text = string.IsNullOrWhiteSpace(booking.Talk) ? booking.CongregationName : $"{booking.CongregationName} · {booking.Talk}", FontSize = 10, TextColor = Color.FromArgb("#66737D"), LineBreakMode = LineBreakMode.TailTruncation, MaxLines = 1 });
                    detail.Children.Add(labels);
                    var reminder = CreateBookingIconButton("mail", "Erinnerungsmail senden", async (_, _) => await SendReminderAsync(booking));
                    var edit = CreateBookingIconButton("edit", "Termin bearbeiten", async (_, _) => await EditBookingAsync(booking));
                    var cancel = CreateBookingIconButton("close_danger", "Buchung absagen", async (_, _) => await CancelBookingAsync(booking));
                    Grid.SetColumn(reminder, 1); Grid.SetColumn(edit, 2); Grid.SetColumn(cancel, 3);
                    detail.Children.Add(reminder); detail.Children.Add(edit); detail.Children.Add(cancel);
                    dayRows.Children.Add(detail);
                }
                rows.Children.Add(dayRows);
            }
            var card = new Border
            {
                Content = rows, Padding = new Thickness(8), Margin = new Thickness(0, 0, spacing, spacing), WidthRequest = cardWidth,
                BackgroundColor = Colors.White, Stroke = Color.FromArgb("#DCE3E8"), StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 }
            };
            CalendarMonthsLayout.Children.Add(card);
        }
    }

    private static Button CreateBookingIconButton(string icon, string description, EventHandler handler)
    {
        var button = new Button { Padding = new Thickness(2, 0), WidthRequest = 30, HeightRequest = 28, MinimumHeightRequest = 28, MinimumWidthRequest = 30, CornerRadius = 5, BackgroundColor = Color.FromArgb("#EDF2F5"), TextColor = Color.FromArgb("#31546A") };
        ButtonIcons.Describe(button, description);
        button.Clicked += handler;
        return ButtonIcons.Set(button, icon);
    }

    private async void OnDateSelected(object? sender, DateChangedEventArgs e) => await LoadAvailableAsync();
    private async void OnFindAvailableClicked(object? sender, EventArgs e) => await LoadAvailableAsync();
    private async void OnMonthModeToggled(object? sender, ToggledEventArgs e) => await LoadAvailableAsync();

    private async Task LoadAvailableAsync()
    {
        DraftPanel.IsVisible = false;
        _draft = null;
        AvailableSpeakers.Clear();
        try
        {
            IReadOnlyList<ExternalSpeakerOption> available;
            if (MonthModeSwitch.IsToggled)
            {
                if (CongregationPicker.SelectedItem is not CongregationOption congregation)
                {
                    await DisplayAlertAsync("Versammlung auswählen", "Wähle zuerst die anfragende Versammlung aus.", "OK");
                    return;
                }
                _monthDates = await _service.GetMeetingDatesForMonthAsync(RequestedDatePicker.Date ?? DateTime.Today);
                available = await _service.GetAvailableSpeakersAsync(_monthDates.Select(x => x.WeekKey).Distinct().ToArray());
            }
            else
            {
                _monthDates = [];
                available = await _service.GetAvailableSpeakersAsync(GetWeekKey(RequestedDatePicker.Date ?? DateTime.Today));
            }
            foreach (var speaker in available)
            {
                var possibleDates = _monthDates.Where(item => speaker.AvailableWeekKeys?.Contains(item.WeekKey) == true).Select(item => item.Date).ToArray();
                var summary = MonthModeSwitch.IsToggled
                    ? "Mögliche Termine: " + string.Join(", ", possibleDates.Select(item => item.ToString("dd.MM.", System.Globalization.CultureInfo.GetCultureInfo("de-DE"))))
                    : "Frei am " + (RequestedDatePicker.Date ?? DateTime.Today).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"));
                AvailableSpeakers.Add(speaker with { AvailabilitySummary = summary });
            }
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            await DisplayAlertAsync("Verfügbarkeit nicht verfügbar", exception.Message, "OK");
        }
    }

    private async void OnSpeakerTapped(object? sender, TappedEventArgs e)
    {
        var selectedSpeaker = (sender as Element)?.BindingContext as ExternalSpeakerOption;
        if (selectedSpeaker is null) return;
        if (CongregationPicker.SelectedItem is not CongregationOption congregation)
        {
            await DisplayAlertAsync("Versammlung auswählen", "Wähle zuerst die anfragende Versammlung aus.", "OK");
            return;
        }
        var date = RequestedDatePicker.Date ?? DateTime.Today;
        if (MonthModeSwitch.IsToggled)
        {
            var dateChoices = _monthDates.Where(item => selectedSpeaker.AvailableWeekKeys?.Contains(item.WeekKey) == true).ToArray();
            if (dateChoices.Length == 0)
            {
                await DisplayAlertAsync("Kein möglicher Termin", "Für diesen Redner wurde im ausgewählten Monat kein freier Termin gefunden.", "OK");
                return;
            }
            if (dateChoices.Length == 1) date = dateChoices[0].Date;
            else
            {
                var labels = dateChoices.Select(x => x.Date.ToString("dddd, dd.MM.yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE"))).ToArray();
                var selectedDate = await DisplayActionSheetAsync("Möglichen Termin auswählen", "Abbrechen", null, labels);
                var selectedIndex = Array.IndexOf(labels, selectedDate);
                if (selectedIndex < 0) return;
                date = dateChoices[selectedIndex].Date;
            }
        }
        var talks = await _service.GetTalksAsync(selectedSpeaker.Id);
        if (talks.Count == 0)
        {
            await DisplayAlertAsync("Kein Vortrag hinterlegt", "Für diesen Redner wurden keine gültigen Vorträge gefunden.", "OK");
            return;
        }
        var choices = talks.Select(talk => $"{talk.Id} · {talk.Title}").ToArray();
        var selected = await DisplayActionSheetAsync("Vortrag auswählen", "Abbrechen", null, choices);
        var talk = talks.FirstOrDefault(item => $"{item.Id} · {item.Title}" == selected);
        if (talk is null) return;

        var decision = await DisplayActionSheetAsync("Anfrage bearbeiten", "Abbrechen", null, "Zusage vorbereiten", "Absage vorbereiten");
        if (decision != "Zusage vorbereiten" && decision != "Absage vorbereiten") return;
        var accept = decision == "Zusage vorbereiten";

        try
        {
            _draft = await _service.CreateDraftAsync(GetWeekKey(date), date, selectedSpeaker, congregation, talk, accept);
            DraftSummary.Text = (accept ? "Zusage" : "Absage") + " · " + selectedSpeaker.Name + " aus " + selectedSpeaker.Congregation + " · Vortrag " + talk.Id + " · " + congregation.Name + " · " + date.ToString("dd.MM.yyyy");
            CoordinatorMailEditor.Text = _draft.CoordinatorMail;
            SpeakerMailEditor.Text = _draft.SpeakerMail;
            SpeakerMailPanel.IsVisible = accept;
            SaveDraftButton.Text = accept ? "Zusage speichern" : "Absage protokollieren";
            DraftPanel.IsVisible = true;
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException or InvalidOperationException)
        {
            await DisplayAlertAsync("Mailtext konnte nicht erstellt werden", exception.Message, "OK");
        }
    }

    private async void OnCopyCoordinatorMailClicked(object? sender, EventArgs e) => await CopyMailAsync(CoordinatorMailEditor.Text);
    private async void OnCopySpeakerMailClicked(object? sender, EventArgs e) => await CopyMailAsync(SpeakerMailEditor.Text);

    private async Task CancelBookingAsync(ExternalBookingCalendarEntry booking)
    {
        var cancellationType = await DisplayActionSheetAsync("Warum wird die Buchung abgesagt?", "Abbrechen", null, "Zielversammlung hat die Einladung abgesagt", "Redner muss den Vortrag absagen");
        if (cancellationType == "Zielversammlung hat die Einladung abgesagt")
        {
            var reason = await DisplayPromptAsync("Grund der Absage", "Grund:", "Absagen", "Abbrechen", maxLength: 300);
            if (reason is null) return;
            if (string.IsNullOrWhiteSpace(reason))
            {
                await DisplayAlertAsync("Grund fehlt", "Bitte gib kurz an, warum die Zielversammlung die Einladung abgesagt hat.", "OK");
                return;
            }
            await CompleteCancellationAsync(booking, reason.Trim(), "", speakerCanceled: false);
        }
        else if (cancellationType == "Redner muss den Vortrag absagen")
        {
            try
            {
                var mailText = await _service.CreateCancellationMailAsync(booking);
                await ShowCancellationMailAsync(booking, mailText);
            }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                await DisplayAlertAsync("Absage-Mail nicht verfügbar", exception.Message, "OK");
            }
        }
    }

    private async Task CompleteCancellationAsync(ExternalBookingCalendarEntry booking, string reason, string mailText, bool speakerCanceled)
    {
        try
        {
            await _service.CancelBookingAsync(booking, reason, mailText, speakerCanceled);
            await LoadCalendarAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Absage nicht gespeichert", exception.Message, "OK");
        }
    }

    private async Task ShowCancellationMailAsync(ExternalBookingCalendarEntry booking, string mailText)
    {
        var editor = new Editor { Text = mailText, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 280 };
        var page = new ContentPage { Title = "Absage an Koordinator", BackgroundColor = (Color)Application.Current!.Resources["PageBackground"] };
        var copy = ButtonIcons.Set(new Button { Text = "Mail kopieren, Buchung absagen und protokollieren", Style = (Style)Application.Current.Resources["PrimaryButton"] }, "copy_light");
        copy.Clicked += async (_, _) =>
        {
            try
            {
                await Clipboard.Default.SetTextAsync(editor.Text ?? "");
                await _service.CancelBookingAsync(booking, "", editor.Text ?? "", speakerCanceled: true);
                await Navigation.PopModalAsync();
                await LoadCalendarAsync();
            }
            catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                await DisplayAlertAsync("Absage nicht gespeichert", exception.Message, "OK");
            }
        };
        var close = ButtonIcons.Set(new Button { Text = "Abbrechen", Style = (Style)Application.Current.Resources["SecondaryButton"] }, "close");
        close.Clicked += async (_, _) => await Navigation.PopModalAsync();
        page.Content = new VerticalStackLayout { Padding = 16, Spacing = 10, Children = { new Label { Text = $"Absage für {booking.SpeakerName} an {booking.CongregationName}", FontSize = 20, FontAttributes = FontAttributes.Bold }, editor, copy, close } };
        await Navigation.PushModalAsync(page);
    }

    private async Task EditBookingAsync(ExternalBookingCalendarEntry booking)
    {
        var dateText = await DisplayPromptAsync("Termin bearbeiten", "Neues Datum eingeben (TT.MM.JJJJ)", "Weiter", "Abbrechen", initialValue: booking.Date.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")));
        if (dateText is null) return;
        if (!DateTime.TryParse(dateText, CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var date))
        {
            await DisplayAlertAsync("Datum ungültig", "Bitte gib ein Datum im Format TT.MM.JJJJ ein.", "OK");
            return;
        }
        var congregations = await _service.GetAllCongregationsAsync();
        var congregationLabels = congregations.Select(item => item.Name).ToArray();
        var selectedCongregationLabel = await DisplayActionSheetAsync("Versammlung auswählen", "Abbrechen", null, congregationLabels);
        var congregation = congregations.FirstOrDefault(item => item.Name == selectedCongregationLabel);
        if (congregation is null) return;
        var speakers = await _service.GetOwnSpeakersAsync();
        var speakerLabels = speakers.Select(item => item.Name).ToArray();
        var selectedSpeakerLabel = await DisplayActionSheetAsync("Redner auswählen", "Abbrechen", null, speakerLabels);
        var speaker = speakers.FirstOrDefault(item => item.Name == selectedSpeakerLabel);
        if (speaker is null) return;
        var talks = await _service.GetTalksAsync(speaker.Id);
        if (talks.Count == 0)
        {
            await DisplayAlertAsync("Kein Vortrag hinterlegt", "Für diesen Redner wurden keine gültigen Vorträge gefunden.", "OK");
            return;
        }
        var talkLabels = talks.Select(item => $"{item.Id} · {item.Title}").ToArray();
        var selectedTalkLabel = await DisplayActionSheetAsync("Vortrag auswählen", "Abbrechen", null, talkLabels);
        var talk = talks.FirstOrDefault(item => $"{item.Id} · {item.Title}" == selectedTalkLabel);
        if (talk is null) return;
        if (!await DisplayAlertAsync("Änderung speichern?", $"{speaker.Name} · {date:dd.MM.yyyy} · {congregation.Name} · Vortrag {talk.Id}", "Speichern", "Abbrechen")) return;
        try
        {
            await _service.UpdateBookingAsync(booking, GetWeekKey(date), speaker.Id, congregation.Id, talk.Id);
            await LoadCalendarAsync();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Änderung nicht gespeichert", exception.Message, "OK");
        }
    }

    private Task SendReminderAsync(ExternalBookingCalendarEntry booking) =>
        MailDraftPage.ShowReminderAsync(this, () => _service.CreateReminderMailAsync(booking),
            text => _service.LogReminderAsync(booking, text));

    private static async Task CopyMailAsync(string? text)
    {
        if (!string.IsNullOrEmpty(text)) await Clipboard.Default.SetTextAsync(text);
    }

    private async void OnSaveBookingClicked(object? sender, EventArgs e)
    {
        if (_draft is null) return;
        try
        {
            if (_draft.IsAcceptance)
            {
                await _service.SaveAcceptedBookingAsync(_draft, CoordinatorMailEditor.Text ?? "", SpeakerMailEditor.Text ?? "");
                await DisplayAlertAsync("Zusage gespeichert", "Der Termin wurde eingetragen und in der Aktivitätenhistorie protokolliert.", "OK");
            }
            else
            {
                await _service.SaveDeclinedRequestAsync(_draft, CoordinatorMailEditor.Text ?? "");
                await DisplayAlertAsync("Absage protokolliert", "Die Absage wurde in der Aktivitätenhistorie gespeichert.", "OK");
            }
            DraftPanel.IsVisible = false;
            _draft = null;
            await LoadCalendarAsync();
            ShowCalendar();
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            await DisplayAlertAsync("Speichern nicht möglich", exception.Message, "OK");
        }
    }

    private static int GetWeekKey(DateTime date)
    {
        var monday = date.Date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var year = monday.Year;
        var firstMonday = new DateTime(year, 1, 1);
        firstMonday = firstMonday.AddDays((8 - (int)firstMonday.DayOfWeek) % 7);
        var week = (int)((monday - firstMonday).TotalDays / 7) + 1;
        if (monday.Month == 1 && week > 51) year--;
        else if (monday.Month == 12 && week == 1) year++;
        return year * 100 + week;
    }
}
