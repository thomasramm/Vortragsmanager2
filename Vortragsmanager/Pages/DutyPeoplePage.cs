using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class DutyPeoplePage : ContentPage
{
    private readonly MeetingDutyService _duties;
    private readonly VerticalStackLayout _people = new() { Spacing = 8 };
    private readonly Label _status = DutyView.Label("", "BodyText");
    private readonly List<PersonRow> _rows = [];
    private readonly List<DutyPerson> _removed = [];
    private readonly Grid _layout = new()
    {
        Padding = 18, RowSpacing = 10,
        RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) }
    };
    private readonly Button _add;
    private readonly Button _save;
    private IReadOnlyList<DutySpeaker> _speakers = [];
    private bool _busy;
    private bool _loaded;

    public DutyPeoplePage(MeetingDutyService duties)
    {
        _duties = duties;
        Title = "Personen verwalten";
        BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];
        _add = DutyView.Button("Person hinzufügen", (_, _) => { AddPerson(null); SetStatus(""); }, icon: "add");
        _save = ButtonIcons.Set(new Button
        {
            Text = "Änderungen speichern",
            Style = (Style)Application.Current.Resources["PrimaryButton"],
            Margin = new Thickness(0, 0, 8, 4)
        }, "save_light");
        _save.Clicked += async (_, _) => await SaveAsync();
        var header = new VerticalStackLayout { Spacing = 8, Children =
        {
            DutyView.Label(Title, "Headline"),
            DutyView.Label("Häufigkeit 1 ist für manuelle Zuteilungen vorgesehen.", "BodyText"),
            _add, _status
        }};

        var back = ButtonIcons.Set(new Button
        {
            Text = "Zurück zum Kalender",
            Style = (Style)Application.Current.Resources["SecondaryButton"],
            Margin = new Thickness(0, 0, 0, 4)
        }, "left");
        back.Clicked += async (_, _) => await CloseAsync();
        _save.HeightRequest = back.HeightRequest = 48;
        var actions = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Start, Children =
            { _save, back } };
        _layout.Add(header, 0, 0);
        _layout.Add(new ScrollView { Content = _people }, 0, 1);
        _layout.Add(actions, 0, 2);
        Content = _layout;
        _status.IsVisible = false;
        _add.IsEnabled = _save.IsEnabled = false;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_loaded || _busy) return;
        _busy = true;
        try { await LoadAsync(); }
        catch (Exception exception) when (DutyView.IsDataError(exception)) { SetStatus(exception.Message); }
        finally { _busy = false; }
    }

    protected override bool OnBackButtonPressed()
    {
        if (!_busy) _ = CloseAsync();
        return true;
    }

    private async Task LoadAsync()
    {
        var data = await _duties.GetPeopleAsync();
        _speakers = data.OwnSpeakers;
        _rows.Clear();
        _removed.Clear();
        _people.Children.Clear();
        foreach (var person in data.People) AddPerson(person);
        _add.IsEnabled = _save.IsEnabled = data.HasDatabase;
        _loaded = true;
        SetStatus(!data.HasDatabase ? "Übernimm zuerst eine Datenbank." : _rows.Count == 0 ? "Noch keine Personen eingetragen." : "");
    }

    private void AddPerson(DutyPerson? person)
    {
        var name = new Entry { Text = person?.Name };
        var chair = new CheckBox { IsChecked = person?.CanChair ?? false };
        var reader = new CheckBox { IsChecked = person?.CanRead ?? false };
        var frequencies = Enumerable.Range(1, 5).ToList();
        var frequency = new Picker { ItemsSource = frequencies, SelectedIndex = (person?.Priority ?? 3) - 1 };
        var links = new List<DutyChoice> { new(null, "Keine Verknüpfung") };
        links.AddRange(_speakers.Select(speaker => new DutyChoice(speaker.Id, speaker.Name)));
        if (person?.SpeakerId is int id && links.All(link => link.Id != id)) links.Add(new(id, "Verknüpfung nicht verfügbar"));
        var linked = new Picker { ItemsSource = links, ItemDisplayBinding = new Binding(nameof(DutyChoice.Name)) };
        linked.SelectedItem = links.FirstOrDefault(link => link.Id == person?.SpeakerId) ?? links[0];
        linked.SelectedIndexChanged += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text) && linked.SelectedItem is DutyChoice { Id: not null } speaker)
                name.Text = speaker.Name;
        };

        var remove = DutyView.Button(null, null, "Person aus der Liste entfernen", icon: "delete_danger");
        remove.VerticalOptions = LayoutOptions.End;

        View[] fields =
        [
            Field("Name", name), Field("Vorsitz", chair), Field("Leser", reader),
            Field("Verknüpfter Redner", linked), Field("Häufigkeit", frequency), remove
        ];
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 5 };
        foreach (var field in fields) grid.Children.Add(field);
        Arrange(wide: false);
        grid.SizeChanged += (_, _) =>
        {
            var wide = grid.Width >= 620;
            if (wide != (grid.ColumnDefinitions.Count == 6)) Arrange(wide);
        };
        var card = DutyView.Card(grid);
        var row = new PersonRow(person, () => new(person?.Id ?? 0, name.Text?.Trim() ?? "", chair.IsChecked, reader.IsChecked,
            (linked.SelectedItem as DutyChoice)?.Id, frequency.SelectedItem is int rating ? rating : 3));
        _rows.Add(row);
        _people.Children.Add(card);
        remove.Clicked += (_, _) =>
        {
            if (person is not null) _removed.Add(person);
            _rows.Remove(row);
            _people.Children.Remove(card);
        };

        void Arrange(bool wide)
        {
            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            var columns = wide
                ? new[] { GridLength.Star, new GridLength(58), new GridLength(54), GridLength.Star, new GridLength(85), GridLength.Auto }
                : new[] { GridLength.Star, GridLength.Star, GridLength.Star };
            foreach (var column in columns) grid.ColumnDefinitions.Add(new ColumnDefinition(column));
            for (var i = 0; i < (wide ? 1 : 3); i++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var mobile = new (int Column, int Row, int Span)[] { (0, 0, 3), (0, 1, 1), (1, 1, 1), (0, 2, 2), (2, 2, 1), (2, 1, 1) };
            for (var index = 0; index < fields.Length; index++)
            {
                var place = wide ? (Column: index, Row: 0, Span: 1) : mobile[index];
                Grid.SetColumn(fields[index], place.Column);
                Grid.SetRow(fields[index], place.Row);
                Grid.SetColumnSpan(fields[index], place.Span);
            }
        }
    }

    private static View Field(string name, View input)
    {
        SemanticProperties.SetDescription(input, name);
        return new VerticalStackLayout { Spacing = 2, Children = { DutyView.Label(name, "MetaLabel"), input } };
    }

    private IReadOnlyList<DutyPersonEdit> Edits() => _rows.Select(row => new DutyPersonEdit(row.Original, row.Read()))
        .Where(edit => edit.Before != edit.Updated).ToArray();

    private async Task SaveAsync()
    {
        if (_busy) return;
        var edits = Edits();
        if (edits.Count == 0 && _removed.Count == 0) { SetStatus("Es gibt keine Änderungen."); return; }
        _busy = true;
        _layout.IsEnabled = false;
        try
        {
            if (_removed.Count > 0 && !await DisplayAlertAsync("Personen entfernen",
                "Beim Entfernen einer Person werden auch ihre Vorsitz- und Leserzuteilungen entfernt.", "Speichern", "Abbrechen")) return;
            await _duties.SavePeopleAsync(edits, _removed);
            await LoadAsync();
            SetStatus("Änderungen gespeichert.");
        }
        catch (Exception exception) when (DutyView.IsDataError(exception)) { SetStatus(exception.Message); }
        finally { _layout.IsEnabled = true; _busy = false; }
    }

    private async Task CloseAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if ((_removed.Count > 0 || Edits().Count > 0) && !await DisplayAlertAsync("Ungespeicherte Änderungen",
                "Möchtest du die Personenliste verlassen und deine Änderungen verwerfen?", "Verwerfen", "Weiter bearbeiten")) return;
            await Navigation.PopModalAsync();
        }
        finally { _busy = false; }
    }

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.IsVisible = text.Length > 0;
    }

    private sealed record PersonRow(DutyPerson? Original, Func<DutyPerson> Read);
}
