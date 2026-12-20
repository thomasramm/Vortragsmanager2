using System.Globalization;
using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class ExportListsPage : ContentPage
{
    private const int MinimumYear = 1900;
    private const int MaximumYear = 2100;
    private const double CardWidth = 180;
    private const double CardSpacing = 10;
    private readonly PlanExportService _exports;
    private readonly MeetingDutyService _duties;
    private readonly DatePicker _start = new() { Date = DateTime.Today, Format = "dd.MM.yyyy", HorizontalOptions = LayoutOptions.Fill };
    private readonly Entry _weeks = new() { Text = "12", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
    private int _year = Math.Clamp(DateTime.Today.Year, MinimumYear, MaximumYear);
    private bool _exporting;

    internal ExportListsPage(PlanExportService exports, MeetingDutyService duties)
    {
        _exports = exports;
        _duties = duties;
        Title = "Listen";
        BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];
        SemanticProperties.SetDescription(_start, "Startdatum des Aushangs");
        SemanticProperties.SetDescription(_weeks, "Anzahl Wochen für den Aushang");

        var yearLabel = Text("", "CalendarToolbarPeriod");
        var previous = YearButton("left", "Vorheriges Jahr");
        var next = YearButton("right", "Nächstes Jahr");
        previous.Clicked += (_, _) => ChangeYear(-1);
        next.Clicked += (_, _) => ChangeYear(1);
        ChangeYear(0);
        var yearControls = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto) }, ColumnSpacing = 4 };
        yearControls.Add(previous, 0, 0);
        yearControls.Add(yearLabel, 1, 0);
        yearControls.Add(next, 2, 0);
        var yearHeader = new Grid { ColumnDefinitions = { new(GridLength.Auto), new(GridLength.Star) }, ColumnSpacing = 16 };
        yearHeader.Add(yearControls, 0, 0);
        yearHeader.Add(Text("Listenausgabe nach Jahr", "SectionTitle"), 1, 0);

        var pdf = new RadioButton { Content = "PDF", IsChecked = true, GroupName = "PlanExportFormat" };
        var excel = new RadioButton { Content = "Excel", GroupName = "PlanExportFormat" };
        var formats = new VerticalStackLayout { Children = { pdf, excel } };
        Task ExportSelectedPlanAsync() => ExportPlanAsync(pdf.IsChecked);
        var planButton = ExportButton("Mein Plan", "export", ExportSelectedPlanAsync);
        planButton.LineBreakMode = LineBreakMode.WordWrap;

        var withYear = ArrangeCards(
            ExportCard(planButton, "preview_mein_plan_pdf.png", "Mein Plan im gewählten Format ausgeben", ExportSelectedPlanAsync, formats),
            ListCard("Kontaktliste", "preview_kontakt.png", ExportKind.Contacts),
            ListCard("Rednerdaten", "preview_redner.png", ExportKind.Speakers,
                Text("Zusammenkunftszeiten für dieses Jahr und das Folgejahr", "MetaLabel")),
            ListCard("Datenexport", "preview_daten.png", ExportKind.Data,
                Text("Zusammenkunftszeiten im Koordinatorenblatt", "MetaLabel")));

        var posterOptions = new Grid
        {
            ColumnDefinitions = { new(GridLength.Star) }, RowSpacing = 2,
            RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto) }
        };
        posterOptions.Add(Text("Startdatum", "MetaLabel"), 0, 0);
        posterOptions.Add(_start, 0, 1);
        posterOptions.Add(Text("Anzahl Wochen", "MetaLabel"), 0, 2);
        posterOptions.Add(_weeks, 0, 3);
        var other = ArrangeCards(
            ListCard("Aushang", "preview_aushang.png", ExportKind.Poster, posterOptions),
            ListCard("Vorträge", "preview_vortraege.png", ExportKind.Talks));
        Content = new ScrollView { Content = new VerticalStackLayout { Padding = 16, Spacing = 12, Children =
        {
            yearHeader, withYear, Text("Weitere Ausgaben", "SectionTitle"), other
        } } };

        void ChangeYear(int offset)
        {
            _year = Math.Clamp(_year + offset, MinimumYear, MaximumYear);
            yearLabel.Text = _year.ToString(CultureInfo.InvariantCulture);
            previous.IsEnabled = _year > MinimumYear;
            next.IsEnabled = _year < MaximumYear;
        }
    }

    private static Layout ArrangeCards(params Border[] cards)
    {
        if (!OperatingSystem.IsAndroid())
        {
            var flex = new FlexLayout { Wrap = FlexWrap.Wrap, AlignItems = FlexAlignItems.Start };
            foreach (var card in cards) flex.Children.Add(card);
            return flex;
        }

        // Auto-sized grid rows reserve only the height of the tallest card in each row.
        var grid = new Grid { ColumnSpacing = CardSpacing };
        foreach (var card in cards)
        {
            card.Margin = new Thickness(0, 0, 0, CardSpacing);
            card.VerticalOptions = LayoutOptions.Start;
            grid.Children.Add(card);
        }

        ArrangeColumns(1);
        grid.SizeChanged += (_, _) =>
            ArrangeColumns(Math.Clamp((int)((grid.Width + CardSpacing) / (CardWidth + CardSpacing)), 1, cards.Length));
        return grid;

        void ArrangeColumns(int columns)
        {
            if (grid.ColumnDefinitions.Count == columns) return;

            grid.ColumnDefinitions.Clear();
            grid.RowDefinitions.Clear();
            for (var column = 0; column < columns; column++)
                grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(CardWidth)));
            for (var index = 0; index < cards.Length; index++)
            {
                if (index % columns == 0) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetColumn(cards[index], index % columns);
                Grid.SetRow(cards[index], index / columns);
            }
        }
    }

    private static Button YearButton(string icon, string description)
    {
        var button = ButtonIcons.Set(new Button { Style = (Style)Application.Current!.Resources["CalendarToolbarArrow"] }, icon);
        ButtonIcons.Describe(button, description);
        return button;
    }

    private Border ListCard(string title, string preview, ExportKind kind, View? options = null) =>
        ExportCard(ExportButton(title, "export", () => ExportListAsync(kind)), preview, $"{title} als Excel ausgeben", () => ExportListAsync(kind), options);

    private static Border ExportCard(View header, string preview, string description, Func<Task> export, View? options = null)
    {
        var image = new ImageButton { Source = preview, Aspect = Aspect.AspectFit, HeightRequest = 130, Padding = 0, BackgroundColor = Colors.Transparent };
        image.Clicked += async (_, _) => await export();
        SemanticProperties.SetDescription(image, description);
        var box = new VerticalStackLayout { Spacing = 6, Children = { header, image } };
        if (options is not null) box.Children.Add(options);
        return new Border
        {
            Style = (Style)Application.Current!.Resources["SurfaceCard"], WidthRequest = CardWidth, Padding = 8,
            Margin = new Thickness(0, 0, CardSpacing, CardSpacing), Content = box
        };
    }

    private Task ExportListAsync(ExportKind kind) => ShareAsync(async () =>
    {
        var count = 0;
        if (kind == ExportKind.Poster && (!int.TryParse(_weeks.Text, out count) || count is < 1 or > 53))
            throw new InvalidOperationException("Gib eine Anzahl zwischen 1 und 53 Wochen ein.");
        var year = kind is ExportKind.Contacts or ExportKind.Speakers or ExportKind.Data ? _year : DateTime.Today.Year;
        return await _exports.CreateListAsync(kind, year, _start.Date ?? DateTime.Today, count, PosterTemplate.GetFile(), _duties);
    }, "Excel-Liste");

    private Task ExportPlanAsync(bool pdf) =>
        ShareAsync(() => pdf ? _exports.CreatePdfAsync(_year) : _exports.CreateExcelAsync(_year),
            pdf ? "Mein Plan ausgeben (PDF)" : "Mein Plan ausgeben (Excel)");

    private async Task ShareAsync(Func<Task<string>> create, string title)
    {
        if (_exporting) return;
        _exporting = true;
        try
        {
            var path = await create();
            await Share.Default.RequestAsync(new ShareFileRequest { Title = title, File = new ShareFile(path) });
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            await DisplayAlertAsync("Export nicht möglich", exception.Message, "OK");
        }
        finally { _exporting = false; }
    }

    private static Label Text(string text, string style) =>
        new() { Text = text, Style = (Style)Application.Current!.Resources[style], VerticalTextAlignment = TextAlignment.Center };

    private static Button ExportButton(string text, string icon, Func<Task> export)
    {
        var button = new Button
        {
            Text = text, Style = (Style)Application.Current!.Resources["SecondaryButton"],
            HorizontalOptions = LayoutOptions.Fill, Padding = new Thickness(8, 6)
        };
        button.Clicked += async (_, _) => await export();
        return ButtonIcons.Set(button, icon);
    }
}
