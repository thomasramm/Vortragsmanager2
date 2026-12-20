using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public sealed class VorsitzUndLeserPage : ContentPage
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
    private readonly MeetingDutyService _duties;
    private readonly Grid _months = new() { ColumnSpacing = 12, RowSpacing = 12 };
    private readonly ScrollView _scroll = new();
    private readonly Button _generate;
    private readonly Label _monthLabel = new();
    private readonly Label _status = DutyView.Label("", "BodyText");
    private readonly Grid _layout = new() { RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, RowSpacing = 10, Padding = 14 };
    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private bool _busy;

    public VorsitzUndLeserPage(MeetingDutyService duties)
    {
        _duties = duties;
        Title = "Vorsitz und Leser";
        BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];
        var previous = DutyView.Button(null, async (_, _) => await ChangeMonthAsync(-1), "Startmonat zurück", icon: "left");
        var next = DutyView.Button(null, async (_, _) => await ChangeMonthAsync(1), "Startmonat vor", icon: "right");
        var resources = Application.Current.Resources;
        var arrowStyle = (Style)resources["CalendarToolbarArrow"];
        previous.Style = next.Style = arrowStyle;
        previous.ClearValue(Button.PaddingProperty);
        next.ClearValue(Button.PaddingProperty);
        previous.VerticalOptions = next.VerticalOptions = LayoutOptions.Center;
        _monthLabel.Style = (Style)resources["CalendarToolbarPeriod"];
        _monthLabel.MaximumWidthRequest = 170;
        _monthLabel.FontSize = 16;
        var months = new Grid
        {
            ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto) },
            ColumnSpacing = 4, Margin = new Thickness(0, 0, 16, 6)
        };
        months.Add(previous, 0, 0);
        months.Add(_monthLabel, 1, 0);
        months.Add(next, 2, 0);

        _generate = DutyView.Button("Vorschlag generieren", async (_, _) => await GenerateAsync(), icon: "calendar_add");
        var manage = DutyView.Button("Personen verwalten", async (_, _) => await Navigation.PushModalAsync(new DutyPeoplePage(_duties)), icon: "duties");
        manage.Style = _generate.Style = (Style)resources["CalendarToolbarButton"];
        manage.ClearValue(Button.PaddingProperty);
        _generate.ClearValue(Button.PaddingProperty);
        manage.Margin = new Thickness(0, 0, 6, 6);
        _generate.Margin = new Thickness(0, 0, 0, 6);
        var actions = new FlexLayout { Wrap = FlexWrap.Wrap, AlignItems = FlexAlignItems.Center, Children =
        {
            months, manage, _generate
        }};
        var header = new VerticalStackLayout { Spacing = 8, Children =
        {
            actions, _status
        }};
        _status.IsVisible = false;
        _layout.Add(header, 0, 0);
        _months.SizeChanged += (_, _) => ArrangeMonths();
        _scroll.Content = _months;
        _layout.Add(_scroll, 0, 1);
        Content = _layout;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await RefreshAsync();
    }

    private async Task ChangeMonthAsync(int offset)
    {
        if (_busy) return;
        var next = _month.AddMonths(offset);
        if (next.Year is < 1900 or > 2100) return;
        _month = next;
        await RefreshAsync();
        await _scroll.ScrollToAsync(0, 0, animated: false);
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        _layout.IsEnabled = false;
        try { await LoadCalendarAsync(); }
        catch (Exception exception) when (DutyView.IsDataError(exception)) { SetStatus(exception.Message); }
        finally { _layout.IsEnabled = true; _busy = false; }
    }

    private async Task GenerateAsync()
    {
        if (_busy) return;
        _busy = true;
        _layout.IsEnabled = false;
        try
        {
            var result = await _duties.GenerateProposalAsync(_month.Year, _month.Month);
            await LoadCalendarAsync();
            var filled = result.Filled == 1 ? "Eine Zuteilung ergänzt." : $"{result.Filled} Zuteilungen ergänzt.";
            var open = result.Open == 1 ? " Für eine Aufgabe war keine passende Person verfügbar."
                : result.Open > 1 ? $" Für {result.Open} Aufgaben waren keine passenden Personen verfügbar." : "";
            SetStatus(result.Month is int proposedMonth
                ? $"{German.DateTimeFormat.GetMonthName(proposedMonth)} {_month.Year} · {filled}{open}"
                : "Es gibt keine offenen Zuteilungen.");
        }
        catch (Exception exception) when (DutyView.IsDataError(exception)) { SetStatus(exception.Message); }
        finally { _layout.IsEnabled = true; _busy = false; }
    }

    private async Task LoadCalendarAsync()
    {
        var offset = _scroll.ScrollY;
        _monthLabel.Text = _month.Month == 12 ? _month.ToString("MMMM yyyy", German)
            : $"{_month.ToString("MMMM", German)} bis Dezember {_month.Year}";
        var weeks = await _duties.GetCalendarAsync(_month.Year, _month.Month);
        _months.Children.Clear();
        foreach (var group in weeks.GroupBy(week => week.Date.Month))
        {
            var month = new VerticalStackLayout { Spacing = 6 };
            var title = DutyView.Label(German.DateTimeFormat.GetMonthName(group.Key), "SectionTitle");
            SemanticProperties.SetHeadingLevel(title, SemanticHeadingLevel.Level2);
            month.Children.Add(title);
            foreach (var week in group) month.Children.Add(BuildWeek(week));
            var card = DutyView.Card(month);
            card.VerticalOptions = LayoutOptions.Start;
            _months.Children.Add(card);
        }

        ArrangeMonths(force: true);
        _generate.IsEnabled = weeks.Count > 0;
        SetStatus(weeks.Count == 0 ? "Übernimm eine Datenbank, um den Kalender anzuzeigen." : "");
        if (offset > 0) await _scroll.ScrollToAsync(0, offset, animated: false);
    }

    private void ArrangeMonths(bool force = false)
    {
        var count = _months.Children.Count;
        var columns = _months.Width >= 1060 && count > 1 ? 2 : 1;
        if (!force && _months.ColumnDefinitions.Count == columns) return;
        _months.ColumnDefinitions.Clear();
        _months.RowDefinitions.Clear();
        for (var index = 0; index < columns; index++) _months.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        for (var index = 0; index < (count + columns - 1) / columns; index++)
            _months.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var index = 0; index < count; index++)
        {
            _months.SetRow(_months.Children[index], index / columns);
            _months.SetColumn(_months.Children[index], index % columns);
        }
    }

    private View BuildWeek(DutyWeek week)
    {
        var dateAndPlan = new VerticalStackLayout { Spacing = 3 };
        dateAndPlan.Children.Add(DutyView.Label(week.Date.ToString("dddd, dd.MM.yyyy", German), "MetaValue", bold: true));
        dateAndPlan.Children.Add(DutyView.Label(string.IsNullOrWhiteSpace(week.Plan) ? "Kein Vortrag oder Ereignis eingetragen" : week.Plan, "BodyText"));
        if (!string.IsNullOrWhiteSpace(week.Away)) dateAndPlan.Children.Add(DutyView.Label($"Auswärts · {week.Away}", "MetaLabel"));

        var roles = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Star) }, ColumnSpacing = 10 };
        roles.Add(BuildRole(week, chair: true), 0, 0);
        roles.Add(BuildRole(week, chair: false), 1, 0);

        var content = new Grid { ColumnSpacing = 14, RowSpacing = 5, Padding = new Thickness(0, 5), RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto) } };
        content.Add(dateAndPlan, 0, 0);
        content.Add(roles, 0, 1);
        content.SizeChanged += (_, _) =>
        {
            var wide = content.Width >= 470;
            if (wide == (content.ColumnDefinitions.Count == 2)) return;
            if (wide)
            {
                content.ColumnDefinitions.Add(new(new GridLength(2, GridUnitType.Star)));
                content.ColumnDefinitions.Add(new(new GridLength(3, GridUnitType.Star)));
            }
            else content.ColumnDefinitions.Clear();
            content.RowSpacing = wide ? 0 : 5;
            Grid.SetRow(roles, wide ? 0 : 1);
            Grid.SetColumn(roles, wide ? 1 : 0);
        };
        return content;
    }

    private View BuildRole(DutyWeek week, bool chair)
    {
        var name = chair ? "Vorsitz" : "Leser";
        var allowed = chair ? week.CanChair : week.CanRead;
        var current = chair ? week.Assignment.ChairId : week.Assignment.ReaderId;
        if (!allowed && current is null)
            return new VerticalStackLayout { Spacing = 2, Children =
                { DutyView.Label(name, "MetaLabel"), DutyView.Label("Nicht vorgesehen", "MetaValue") } };

        var options = (chair ? week.Chairs : week.Readers).ToList();
        var picker = new Picker { ItemsSource = options, ItemDisplayBinding = new Binding(nameof(DutyChoice.Name)) };
        var selected = options.FirstOrDefault(choice => choice.Id == current);
        picker.SelectedItem = selected;
        var hasConflict = selected?.IsUnavailable == true;
        SemanticProperties.SetDescription(picker, $"{name} am {week.Date:dd.MM.yyyy}{(hasConflict ? ", Terminkonflikt" : "")}");
        picker.SelectedIndexChanged += async (_, _) =>
        {
            if (_busy || picker.SelectedItem is not DutyChoice option || option.Id == current) return;
            _busy = true;
            _layout.IsEnabled = false;
            try
            {
                await _duties.SetAssignmentAsync(week.Assignment, chair, option.Id);
                await LoadCalendarAsync();
                SetStatus("Zuteilung gespeichert.");
            }
            catch (Exception exception) when (DutyView.IsDataError(exception))
            {
                try { await LoadCalendarAsync(); }
                catch (Exception reloadError) when (DutyView.IsDataError(reloadError)) { SetStatus(reloadError.Message); }
                await DisplayAlertAsync("Zuteilung konnte nicht gespeichert werden", exception.Message, "OK");
            }
            finally { _layout.IsEnabled = true; _busy = false; }
        };
        var role = new VerticalStackLayout { Spacing = 2, Children = { DutyView.Label(name, "MetaLabel"), picker } };
        if (!hasConflict) return role;

        var error = (Color)Application.Current!.Resources["Error"];
        var warning = DutyView.Label("Terminkonflikt", "MetaLabel", bold: true);
        warning.TextColor = error;
        role.Children.Add(warning);
        return new Border
        {
            BackgroundColor = Color.FromArgb("#FCE9E7"),
            Stroke = new SolidColorBrush(error),
            StrokeThickness = 2,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
            Padding = new Thickness(6, 4),
            Content = role
        };
    }

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.IsVisible = text.Length > 0;
    }
}

internal static class DutyView
{
    public static Label Label(string text, string style, bool bold = false) => new()
    {
        Text = text,
        Style = (Style)Application.Current!.Resources[style],
        FontAttributes = bold ? FontAttributes.Bold : FontAttributes.None
    };

    public static Button Button(string? text, EventHandler? click, string? description = null, string? icon = null)
    {
        var button = new Button
        {
            Text = text,
            Style = (Style)Application.Current!.Resources["SecondaryButton"],
            Padding = new Thickness(12, 8)
        };
        if (icon is not null) ButtonIcons.Set(button, icon);
        if (description is not null) ButtonIcons.Describe(button, description);
        if (click is not null) button.Clicked += click;
        return button;
    }

    public static Border Card(View content) => new()
    {
        Style = (Style)Application.Current!.Resources["SurfaceCard"],
        Padding = new Thickness(12),
        Content = content
    };

    public static bool IsDataError(Exception exception) => exception is IOException or InvalidOperationException or SqliteException or InvalidDataException;
}
