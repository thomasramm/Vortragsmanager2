using System.Globalization;
using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class CongregationsPage
{
    private readonly Dictionary<int, HashSet<int>> _markedTalks = [];

    private void RenderCongregationOverview(RosterDetails overview)
    {
        var congregation = overview.Congregation;
        var coordinator = new VerticalStackLayout { Spacing = 6 };
        AddOverviewValue(coordinator, "Name", congregation.Coordinator);
        AddOverviewValue(coordinator, "Telefon", congregation.CoordinatorPhone);
        AddOverviewValue(coordinator, "Mobil", congregation.CoordinatorMobile);
        AddOverviewValue(coordinator, "E-Mail", congregation.CoordinatorMail);
        AddOverviewValue(coordinator, "JW-E-Mail", congregation.CoordinatorJw);

        var travel = new VerticalStackLayout { Spacing = 6 };
        AddOverviewValue(travel, "Anschrift", string.Join(Environment.NewLine,
            new[] { congregation.Address1, congregation.Address2 }.Where(value => !string.IsNullOrWhiteSpace(value))));
        if (congregation.Distance is int distance) AddOverviewValue(travel, "Entfernung", $"{distance} km");
        AddOverviewValue(travel, "Wegbeschreibung", congregation.Directions);

        var other = new VerticalStackLayout { Spacing = 6 };
        if (overview.IsOwnCongregation) other.Children.Add(OverviewLabel("Eigene Versammlung", "MetaValue", bold: true));
        if (congregation.Circuit is >= 0) AddOverviewValue(other, "Kreis", congregation.Circuit.Value.ToString(CultureInfo.CurrentCulture));
        AddOverviewValue(other, "Telefon", congregation.Phone);
        AddOverviewValue(other, "Zoom", congregation.Zoom);
        AddOverviewValue(other, "Zusammenkunftszeiten", string.Join(Environment.NewLine,
            congregation.Meetings.Select(meeting => $"{meeting.Year} · {RosterEditorPage.DayName(meeting.Day)} · {meeting.Time}")));
        if (DateTime.TryParse(congregation.Updated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var updated)
            && updated != DateTime.MinValue)
            AddOverviewValue(other, "Aktualisiert", updated.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));

        SetOverviewGroups(CongregationGroups,
            OverviewCard("Koordinator", coordinator, "Keine Kontaktdaten eingetragen."),
            OverviewCard("Anreise", travel, "Keine Anreisedaten eingetragen."),
            OverviewCard("Sonstiges", other, "Keine weiteren Angaben eingetragen."));

        RosterSpeakerList.Children.Clear();
        foreach (var speaker in overview.Speakers) RosterSpeakerList.Children.Add(CreateSpeakerCard(speaker));
        if (overview.Speakers.Count == 0)
            RosterSpeakerList.Children.Add(OverviewLabel("Für diese Versammlung sind noch keine Redner eingetragen.", "BodyText"));

        var incoming = VisitList(overview.History.Incoming);
        var outgoing = VisitList(overview.History.Outgoing);
        var activities = new VerticalStackLayout { Spacing = 8 };
        foreach (var activity in overview.History.Activities)
        {
            var row = AddHistoryRow(activities, activity.Title, activity.Date, activity.Details);
            if (activity.HasMail)
                row.Children.Add(ButtonIcons.Set(OverviewButton("Mailtext kopieren", async (_, _) => await Clipboard.Default.SetTextAsync(activity.MailText)), "copy"));
        }
        SetOverviewGroups(CongregationHistoryGroups,
            OverviewCard("Redner bei uns", incoming, "Keine bisherigen Besuche erfasst."),
            OverviewCard(overview.IsOwnCongregation ? "Unsere Redner auswärts" : "Unsere Redner bei ihnen", outgoing, "Keine bisherigen Besuche erfasst."),
            OverviewCard("Aktivitäten", activities, "Keine Aktivitäten erfasst."));
    }

    private Border CreateSpeakerCard(RosterSpeaker speaker)
    {
        var row = new Grid
        {
            ColumnDefinitions = { new(new GridLength(110)), new(GridLength.Star), new(GridLength.Auto) },
            ColumnSpacing = 6
        };
        row.SizeChanged += (_, _) =>
        {
            // Reserve enough space for at least one badge and both actions on narrow screens.
            var nameWidth = Math.Min(Math.Clamp(Math.Floor(row.Width * 0.3), 64, 175), Math.Max(0, Math.Floor(row.Width) - 130));
            if (row.Width > 0 && row.ColumnDefinitions[0].Width.Value != nameWidth)
                row.ColumnDefinitions[0].Width = new GridLength(nameWidth);
        };

        var identity = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        identity.Children.Add(OverviewLabel(speaker.Name, speaker.IsActive ? "MetaValue" : "BodyText", bold: true));
        var details = new List<string> { speaker.IsElder ? "Ältester" : "Dienstamtgehilfe" };
        if (!speaker.IsActive) details.Add("Nicht Aktiv");
        if (!speaker.CanInvite) details.Add("Einladen deaktiviert");
        identity.Children.Add(OverviewLabel(string.Join(" · ", details), "MetaLabel"));
        row.Add(identity, 0, 0);

        if (!_markedTalks.TryGetValue(speaker.Id, out var selected))
            _markedTalks[speaker.Id] = selected = [];
        selected.IntersectWith(speaker.Talks.Select(talk => talk.Number));

        var delete = RosterIconButton("delete_danger", $"Markierte Vorträge von {speaker.Name} löschen",
            async (_, _) => await RemoveMarkedTalksAsync(speaker, selected));
        delete.IsEnabled = selected.Count > 0;
        const string removeTooltip = "Markierte Vorträge entfernen";
        ToolTipProperties.SetText(delete, removeTooltip);

        if (speaker.Talks.Length > 0)
        {
            var numbers = new FlexLayout
            {
                Wrap = FlexWrap.Wrap,
                AlignItems = FlexAlignItems.Center,
                AlignContent = FlexAlignContent.Center,
                VerticalOptions = LayoutOptions.Center
            };
            foreach (var talk in speaker.Talks)
            {
                var number = talk.Number;
                var chip = OverviewButton(number.ToString(CultureInfo.InvariantCulture), (sender, _) =>
                {
                    if (_editingRoster || sender is not Button button) return;
                    if (!selected.Add(number)) selected.Remove(number);
                    SetTalkChipState(button, number, selected.Contains(number));
                    delete.IsEnabled = selected.Count > 0;
                });
                chip.Padding = new Thickness(5, 0);
                chip.Margin = new Thickness(0, 2, 4, 2);
                chip.MinimumWidthRequest = 36;
                chip.MinimumHeightRequest = 32;
                chip.HeightRequest = 32;
                chip.FontSize = 13;
                chip.CornerRadius = 9;
                SetTalkChipState(chip, number, selected.Contains(number));
                numbers.Children.Add(chip);
            }
            row.Add(numbers, 1, 0);
        }
        else
        {
            var empty = OverviewLabel("Keine Vorträge", "MetaLabel");
            empty.VerticalOptions = LayoutOptions.Center;
            row.Add(empty, 1, 0);
        }

        var actions = new HorizontalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Center };
        var deleteTarget = new Grid { BackgroundColor = Colors.Transparent, Children = { delete } };
        ToolTipProperties.SetText(deleteTarget, removeTooltip);
        actions.Children.Add(deleteTarget);
        actions.Children.Add(RosterIconButton("edit", $"{speaker.Name} bearbeiten", async (_, _) => await OpenSpeakerEditorAsync(speaker)));
        row.Add(actions, 2, 0);
        return new Border
        {
            Style = (Style)Application.Current!.Resources["SurfaceCard"],
            BackgroundColor = (Color)Application.Current.Resources[speaker.IsActive ? "Surface" : "PageBackground"],
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
            Padding = new Thickness(10, 8),
            Content = row
        };
    }

    private static Button RosterIconButton(string icon, string description, EventHandler click)
    {
        var button = OverviewButton("", click);
        button.Margin = 0;
        button.Padding = 0;
        button.WidthRequest = 36;
        button.HeightRequest = 40;
        ButtonIcons.Describe(button, description);
        return ButtonIcons.Set(button, icon);
    }

    private static void SetTalkChipState(Button button, int number, bool isSelected)
    {
        var colors = Application.Current!.Resources;
        button.BackgroundColor = (Color)colors[isSelected ? "Error" : "SurfaceTint"];
        button.TextColor = isSelected ? Colors.White : (Color)colors["TextPrimary"];
        button.BorderColor = (Color)colors[isSelected ? "Error" : "Border"];
        button.FontAttributes = isSelected ? FontAttributes.Bold : FontAttributes.None;
        SemanticProperties.SetDescription(button, isSelected ? $"Vortrag {number}, zum Löschen markiert" : $"Vortrag {number}, unmarkiert");
    }

    private async Task RemoveMarkedTalksAsync(RosterSpeaker speaker, HashSet<int> selected)
    {
        if (_editingRoster || selected.Count == 0) return;
        _editingRoster = true;
        try
        {
            var numbers = selected.ToHashSet();
            var removed = await _management.RemoveRosterTalksAsync(speaker, numbers);
            selected.ExceptWith(numbers);
            await RefreshRosterAsync();
            if (string.IsNullOrEmpty(RosterStatus.Text))
                ShowRosterStatus(removed == 1 ? "Eine Vortragszuordnung gelöscht."
                    : removed > 1 ? $"{removed} Vortragszuordnungen gelöscht." : "Die ausgewählten Vorträge sind bereits entfernt.");
        }
        catch (Exception exception) when (IsRosterError(exception))
        {
            await DisplayAlertAsync("Vorträge konnten nicht entfernt werden", exception.Message, "OK");
        }
        finally
        {
            _editingRoster = false;
        }
    }

    private static void AddOverviewValue(VerticalStackLayout card, string caption, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        card.Children.Add(new VerticalStackLayout
        {
            Spacing = 1,
            Children = { OverviewLabel(caption, "MetaLabel"), OverviewLabel(value, "MetaValue") }
        });
    }

    internal static Border OverviewCard(string title, VerticalStackLayout body, string? emptyText = null)
    {
        if (body.Children.Count == 0 && emptyText is not null) body.Children.Add(OverviewLabel(emptyText, "MetaLabel"));
        return new Border
        {
            Style = (Style)Application.Current!.Resources["InfoCard"],
            Padding = 12,
            Content = new VerticalStackLayout { Spacing = 8, Children = { OverviewLabel(title, "MetaValue", bold: true), body } }
        };
    }

    private static Label OverviewLabel(string text, string style, bool bold = false) => new()
    {
        Text = text,
        Style = (Style)Application.Current!.Resources[style],
        FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None,
        LineBreakMode = LineBreakMode.WordWrap
    };

    private static Button OverviewButton(string text, EventHandler click)
    {
        var button = new Button
        {
            Text = text,
            Style = (Style)Application.Current!.Resources["SecondaryButton"],
            Margin = new Thickness(0, 0, 6, 4),
            Padding = new Thickness(12, 6),
            MinimumHeightRequest = 40
        };
        button.Clicked += click;
        return button;
    }

    private static VerticalStackLayout VisitList(IReadOnlyList<RosterVisit> visits)
    {
        var body = new VerticalStackLayout { Spacing = 8 };
        foreach (var visit in visits) AddHistoryRow(body, visit.Speaker, visit.Date, visit.Details);
        return body;
    }

    private static VerticalStackLayout AddHistoryRow(VerticalStackLayout body, string title, string date, string details)
    {
        if (body.Children.Count > 0)
            body.Children.Add(new BoxView { HeightRequest = 1, Color = (Color)Application.Current!.Resources["Border"] });
        var row = new VerticalStackLayout { Spacing = 2 };
        row.Children.Add(OverviewLabel(date, "MetaLabel"));
        row.Children.Add(OverviewLabel(title, "MetaValue", bold: true));
        if (!string.IsNullOrWhiteSpace(details)) row.Children.Add(OverviewLabel(details, "MetaLabel"));
        body.Children.Add(row);
        return row;
    }

    internal static void SetOverviewGroups(Grid grid, params View[] groups)
    {
        grid.Children.Clear();
        foreach (var group in groups) grid.Children.Add(group);
        ArrangeOverviewGroups(grid, force: true);
    }

    private void OnOverviewGroupsSizeChanged(object? sender, EventArgs e)
    {
        if (sender is Grid grid) ArrangeOverviewGroups(grid);
    }

    internal static void ArrangeOverviewGroups(Grid grid, bool force = false, double minimumGroupWidth = 220)
    {
        if (grid.Children.Count == 0) return;
        var columns = Math.Clamp((int)((grid.Width + grid.ColumnSpacing) / (minimumGroupWidth + grid.ColumnSpacing)), 1, grid.Children.Count);
        if (!force && grid.ColumnDefinitions.Count == columns) return;

        var rows = (grid.Children.Count + columns - 1) / columns;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var index = 0; index < columns; index++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var index = 0; index < rows; index++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var index = 0; index < grid.Children.Count; index++)
        {
            grid.SetColumn(grid.Children[index], index % columns);
            grid.SetRow(grid.Children[index], index / columns);
            // Give the final card the full row when it is on its own.
            grid.SetColumnSpan(grid.Children[index], index == grid.Children.Count - 1 && index % columns == 0 ? columns : 1);
        }
    }
}
