using System.Globalization;
using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;
using Vortragsmanager.Maui.Pages;

namespace Vortragsmanager.Maui;

public partial class MainPage
{
    private IReadOnlyList<UpcomingWeek> _scheduleWeeks = [];
    private bool _wideSchedule;

    private void RenderSchedule(IReadOnlyList<UpcomingWeek> weeks)
    {
        _scheduleWeeks = weeks;
        _wideSchedule = Schedule.Width >= 740;
        Schedule.IsVisible = weeks.Count > 0;
        BuildSchedule();
    }

    private void BuildSchedule()
    {
        Schedule.Children.Clear();
        Schedule.ColumnDefinitions.Clear();
        Schedule.RowDefinitions.Clear();
        var columns = _wideSchedule ? 3 : 1;
        for (var index = 0; index < columns; index++) Schedule.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var index = 0; index < _scheduleWeeks.Count; index++)
        {
            if (index % columns == 0) Schedule.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Schedule.Add(BuildMeetingCard(_scheduleWeeks[index], index == 0, _wideSchedule), index % columns, index / columns);
        }
    }


    private void RenderPlanningGaps(PlanningGaps gaps, DateTime today)
    {
        PlanningGapsRows.Children.Clear();
        Add("Vortrag", gaps.Talk);
        if (_settings.MeetingDutiesEnabled)
        {
            Add("Vorsitz", gaps.Chair);
            Add("Leser", gaps.Reader);
        }
        PlanningGapsCard.IsVisible = true;

        void Add(string task, DateTime? date)
        {
            var soon = date.HasValue && date.Value.Date <= today.Date.AddDays(28);
            var resources = Application.Current!.Resources;

            var title = MeetingLabel(task, "MetaValue");
            title.FontAttributes = FontAttributes.Bold;
            var label = MeetingLabel(date?.ToString("dddd, dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"))
                ?? $"Bis Ende {gaps.ThroughYear} vollständig geplant", "BodyText");
            if (soon)
            {
                label.FontAttributes = FontAttributes.Bold;
                label.TextColor = (Color)resources["Warning"];
            }
            var card = new Border
            {
                Padding = new Thickness(10, 7),
                Margin = new Thickness(0, 0, 8, 6),
                StrokeThickness = 0,
                BackgroundColor = Colors.Transparent,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 6 },
                Content = new VerticalStackLayout { Spacing = 2, Children = { title, label } }
            };
            FlexLayout.SetBasis(card, new FlexBasis(190));
            FlexLayout.SetGrow(card, 1);
            PlanningGapsRows.Children.Add(card);
        }
    }

    private Border BuildMeetingCard(UpcomingWeek week, bool isNext, bool alignDates)
    {
        var resources = Application.Current!.Resources;
        var body = new VerticalStackLayout { Spacing = 6 };
        if (isNext)
        {
            var next = MeetingLabel("Nächste Zusammenkunft", "MetaLabel");
            next.TextColor = (Color)resources["Accent"];
            next.FontAttributes = FontAttributes.Bold;
            body.Children.Add(next);
        }
        else if (alignDates) body.Children.Add(MeetingLabel(" ", "MetaLabel"));
        var date = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        var dateLabel = MeetingLabel(week.MeetingDateValue.ToString("dddd, dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")), "MetaValue");
        dateLabel.FontAttributes = FontAttributes.Bold;
        SemanticProperties.SetHeadingLevel(dateLabel, SemanticHeadingLevel.Level2);
        var calendarWeek = MeetingLabel(week.WeekLabel, "MetaLabel");
        calendarWeek.VerticalTextAlignment = TextAlignment.Center;
        date.Add(dateLabel, 0, 0);
        date.Add(calendarWeek, 1, 0);
        body.Children.Add(date);

        if (week.IsUnplanned)
        {
            var ownPlan = MeetingLabel(week.OwnPlan, "BodyText");
            ownPlan.TextColor = (Color)resources["Warning"];
            body.Children.Add(ownPlan);
        }
        else
        {
            foreach (var entry in week.OwnEntries)
                body.Children.Add(BuildScheduleEntry(entry, booking => MailDraftPage.ShowReminderAsync(this,
                    () => _planning.CreateReminderMailAsync(booking), text => _planning.MarkReminderSentAsync(booking, text))));
        }
        if (week.HasExternalPlan)
        {
            body.Children.Add(new BoxView { HeightRequest = 1, Color = (Color)resources["Border"], Margin = new Thickness(0, 3) });
            var away = MeetingLabel("Auswärts", "MetaValue");
            away.FontAttributes = FontAttributes.Bold;
            body.Children.Add(away);
            foreach (var entry in week.ExternalEntries)
                body.Children.Add(BuildScheduleEntry(entry, booking => MailDraftPage.ShowReminderAsync(this,
                    () => _externalBooking.CreateReminderMailAsync(booking), text => _externalBooking.LogReminderAsync(booking, text))));
        }

        return new Border
        {
            Style = (Style)resources[isNext ? "InfoCard" : "SurfaceCard"],
            Padding = 13,
            Content = body
        };
    }

    private static View BuildScheduleEntry<TBooking>(ScheduleEntry<TBooking> entry, Func<TBooking, Task> remind)
        where TBooking : class
    {
        var label = MeetingLabel(entry.Text, "BodyText");
        if (entry.Booking is not { } booking) return label;

        var button = ButtonIcons.Set(new Button
        {
            Style = (Style)Application.Current!.Resources["SecondaryButton"],
            Padding = 7,
            WidthRequest = 40,
            MinimumHeightRequest = 40,
            VerticalOptions = LayoutOptions.Start
        }, "mail", spacing: 0);
        ButtonIcons.Describe(button, $"Erinnerungsmail für {entry.Text.Split('\n')[0]}");
        button.Clicked += async (_, _) => await remind(booking);
        var row = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        row.Add(label, 0, 0);
        row.Add(button, 1, 0);
        return row;
    }

    private static Label MeetingLabel(string text, string style) => new()
    {
        Text = text,
        Style = (Style)Application.Current!.Resources[style]
    };

    private void OnScheduleSizeChanged(object? sender, EventArgs e)
    {
        var wide = Schedule.Width >= 740;
        if (_wideSchedule == wide) return;
        _wideSchedule = wide;
        BuildSchedule();
    }
}
