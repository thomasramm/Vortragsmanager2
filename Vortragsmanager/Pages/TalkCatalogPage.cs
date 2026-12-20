using System.ComponentModel;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class TalkCatalogPage : ContentPage
{

    private readonly Grid _layout = new() { Padding = 14, RowSpacing = 8, RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto) } };
    private readonly Label _status = CatalogLabel("", "BodyText");
    private readonly CollectionView _table = new() { SelectionMode = SelectionMode.None };
    private TalkRow[] _rows = [];

    internal TalkCatalogPage(TalkCatalogService catalog, IReadOnlyList<CatalogTalk> talks)
    {

        Title = "Vortragsthemen";
        BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];
        var toolbar = new FlexLayout { Wrap = FlexWrap.Wrap };
        toolbar.Children.Add(CatalogButton("Vortrag hinzufügen", icon: "add", click: async (_, _) =>
            await Navigation.PushModalAsync(new AddCatalogTalkPage(catalog, async () =>
            {
                var old = _rows.Where(row => row.IsDirty).ToDictionary(row => row.Original.Number);
                ShowRows((await catalog.GetTalksAsync()).Select(talk => old.GetValueOrDefault(talk.Number) ?? new TalkRow(talk)));
            }))));
        toolbar.Children.Add(CatalogButton("Jetzt nach Updates suchen", icon: "sync", click: async (_, _) =>
        {
            var message = "Beim Import werden Änderungen an den zentralen Vortragsthemen überschrieben.";
            if (_rows.Any(row => row.IsDirty)) message += " Ungespeicherte Eingaben bleiben bis zu einem erfolgreichen Import erhalten.";
            if (!await DisplayAlertAsync("Vortragsliste prüfen?", message, "Jetzt prüfen", "Abbrechen")) return;
            await RunAsync(async () =>
            {
                _status.Text = "Die zentrale Vortragsliste wird geprüft …";
                var result = await catalog.CheckForUpdatesAsync();
                if (result.Updated) ShowRows((await catalog.GetTalksAsync()).Select(talk => new TalkRow(talk)));
                _status.Text = result.StatusMessage;
            }, "Prüfung fehlgeschlagen");
        }));
        var captions = CreateTableRow(CatalogLabel("Nr.", "MetaValue"), CatalogLabel("Thema", "MetaValue"),
            CatalogLabel("Gültig bis", "MetaValue"), CatalogLabel("Aktiv", "MetaValue"));
        _table.ItemTemplate = new DataTemplate(CreateTalkRow);
        var body = new Grid { RowSpacing = 4, RowDefinitions = { new(GridLength.Auto), new(GridLength.Star) } };
        body.Add(captions, 0, 0);
        body.Add(_table, 0, 1);
        var header = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        header.Add(CatalogLabel(Title, "Headline"), 0, 0);
        var close = CatalogButton("Schließen", icon: "close", click: async (_, _) => await CloseAsync());
        close.Margin = 0;
        header.Add(close, 1, 0);
        _layout.Add(new VerticalStackLayout { Spacing = 6, Children = { header, toolbar, _status } }, 0, 0);
        _layout.Add(body, 0, 1);
        var buttons = new FlexLayout { Wrap = FlexWrap.Wrap };
        buttons.Children.Add(CatalogButton("Änderungen speichern", icon: "save", click: async (_, _) => await RunAsync(async () =>
        {
            var changes = _rows.Where(row => row.IsDirty).Select(row =>
                new CatalogTalk(row.Original.Number, (row.Topic ?? "").Trim(), ParseExpiry(row.Expiry, row.Original.Number))).ToArray();
            if (changes.Length == 0) { _status.Text = "Es gibt keine Änderungen."; return; }
            await catalog.SaveAsync(changes);
            ShowRows((await catalog.GetTalksAsync()).Select(talk => new TalkRow(talk)));
            _status.Text = "Änderungen gespeichert.";
        }, "Speichern fehlgeschlagen"), primary: true));
        _layout.Add(buttons, 0, 2);
        Content = _layout;
        ShowRows(talks.Select(talk => new TalkRow(talk)));
    }

    private void ShowRows(IEnumerable<TalkRow> rows)
    {
        _rows = rows.ToArray();
        _table.ItemsSource = _rows;
    }

    private async Task RunAsync(Func<Task> work, string error)
    {
        if (!_layout.IsEnabled) return;
        _layout.IsEnabled = false;
        try { await work(); }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException
            or SqliteException or InvalidDataException or InvalidOperationException)
        {
            _status.Text = $"{error}. {exception.Message}";
        }
        finally { _layout.IsEnabled = true; }
    }

    private async Task CloseAsync()
    {
        if (!_rows.Any(row => row.IsDirty) || await DisplayAlertAsync("Ungespeicherte Änderungen", "Änderungen verwerfen?", "Verwerfen", "Weiter bearbeiten"))
            await Navigation.PopModalAsync();
    }

    protected override bool OnBackButtonPressed()
    {
        if (_layout.IsEnabled) _ = CloseAsync();
        return true;
    }

    private static View CreateTalkRow()
    {
        var number = CatalogLabel("", "MetaValue");
        number.SetBinding(Label.TextProperty, nameof(TalkRow.Number));
        var title = new Entry { Placeholder = "Thema" };
        var active = CatalogLabel("", "MetaValue");
        var expiry = new Entry { Placeholder = "TT.MM.JJJJ", MinimumWidthRequest = 0 };
        title.SetBinding(Entry.TextProperty, nameof(TalkRow.Topic), BindingMode.TwoWay);
        active.SetBinding(Label.TextProperty, nameof(TalkRow.ActiveText));
        expiry.SetBinding(Entry.TextProperty, nameof(TalkRow.Expiry), BindingMode.TwoWay);
        foreach (var field in new View[] { title, expiry })
            field.SetBinding(IsEnabledProperty, nameof(TalkRow.Editable));
        SemanticProperties.SetDescription(title, "Vortragsthema");
        SemanticProperties.SetDescription(active, "Vortrag aktiv");
        SemanticProperties.SetDescription(expiry, "Gültig bis");
        var row = CreateTableRow(number, title, expiry, active);
        row.SetBinding(OpacityProperty, nameof(TalkRow.RowOpacity));
        return row;
    }

    private static Grid CreateTableRow(View number, View title, View expiry, View active)
    {
        var row = new Grid
        {
            ColumnDefinitions = { new(new GridLength(35)), new(GridLength.Star), new(new GridLength(100)), new(new GridLength(44)) },
            ColumnSpacing = 5, Padding = new Thickness(4, 1)
        };
        row.Add(number, 0, 0);
        row.Add(title, 1, 0);
        row.Add(expiry, 2, 0);
        row.Add(active, 3, 0);
        return row;
    }

    private static Label CatalogLabel(string text, string style) =>
        new() { Text = text, Style = (Style)Application.Current!.Resources[style], VerticalTextAlignment = TextAlignment.Center };

    private static Button CatalogButton(string text, EventHandler click, string icon, bool primary = false)
    {
        var button = new Button { Text = text, Style = (Style)Application.Current!.Resources[primary ? "PrimaryButton" : "SecondaryButton"], Margin = new Thickness(0, 0, 8, 4) };
        ButtonIcons.Set(button, primary ? $"{icon}_light" : icon);
        button.Clicked += click;
        return button;
    }

    internal static DateOnly? ParseExpiry(string? text, int number)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateOnly.TryParseExact(text.Trim(), "dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var date)) return date;
        throw new InvalidOperationException($"Gib das Datum für Vortrag {number} im Format TT.MM.JJJJ ein.");
    }

    private sealed class TalkRow(CatalogTalk original) : INotifyPropertyChanged
    {
        internal CatalogTalk Original { get; } = original;
        public int Number => Original.Number;
        public bool Editable => Number > 0;
        public string Topic { get; set; } = original.Title;
        private string? _expiry = original.ValidThrough?.ToString("dd.MM.yyyy") ?? "";
        public string? Expiry
        {
            get => _expiry;
            set
            {
                if (_expiry == value) return;
                _expiry = value;
                PropertyChanged?.Invoke(this, new(nameof(Expiry)));
                PropertyChanged?.Invoke(this, new(nameof(ActiveText)));
                PropertyChanged?.Invoke(this, new(nameof(RowOpacity)));
            }
        }

        public string ActiveText => IsActive ? "Ja" : "Nein";
        public double RowOpacity => IsActive ? 1 : 0.62;
        private bool IsActive
        {
            get
            {
                if (string.IsNullOrWhiteSpace(Expiry)) return true;
                var date = DateOnly.TryParseExact(Expiry.Trim(), "dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var parsed)
                    ? parsed : Original.ValidThrough;
                return CatalogTalk.IsActive(date, DateOnly.FromDateTime(DateTime.Today));
            }
        }

        internal bool IsDirty => Editable && (Topic != Original.Title ||
            (Expiry ?? "") != (Original.ValidThrough?.ToString("dd.MM.yyyy") ?? ""));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}

internal sealed class AddCatalogTalkPage : RosterEditorPage
{
    internal AddCatalogTalkPage(TalkCatalogService catalog, Func<Task> saved) : base("Vortrag hinzufügen")
    {
        var number = TextInput(Form, "Vortragsnummer", "", Keyboard.Numeric);
        var title = TextInput(Form, "Thema", "");

        var expiry = TextInput(Form, "Gültig bis (TT.MM.JJJJ, optional)", "");
        AddSaveActions("Vortrag speichern", async () =>
        {
            var id = Number(number, "Vortragsnummer", 1, required: true)!.Value;
            await catalog.SaveAsync(new[] { new CatalogTalk(id, Value(title), TalkCatalogPage.ParseExpiry(Value(expiry), id)) }, adding: true);
            return true;
        }, saved);
    }
}
