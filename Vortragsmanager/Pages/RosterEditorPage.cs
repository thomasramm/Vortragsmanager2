using System.Globalization;
using Microsoft.Data.Sqlite;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal abstract partial class RosterEditorPage : ContentPage
{
    internal static readonly string[] Days = CultureInfo.GetCultureInfo("de-DE").DateTimeFormat.DayNames;
    protected readonly VerticalStackLayout Form = new() { Padding = new Thickness(24, 28), Spacing = 12 };
    private readonly Grid _layout = new() { RowDefinitions = { new(GridLength.Star), new(GridLength.Auto) } };
    private bool _saving;

    protected RosterEditorPage(string title)
    {
        Title = title;
        BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];
        Form.Children.Add(Heading(title, "Headline"));
        _layout.Add(new ScrollView { Content = Form }, 0, 0);
        Content = _layout;
    }

    internal static string DayName(int index) => index >= 0 && index < Days.Length ? Days[index] : "Wochentag auswählen";

    protected static Label Heading(string text, string style = "SectionTitle") =>
        new() { Text = text, Style = (Style)Application.Current!.Resources[style] };

    protected static Button ActionButton(string text, EventHandler handler, bool primary = false, string? icon = null)
    {
        var button = new Button
        {
            Text = text,
            HorizontalOptions = LayoutOptions.Start,
            Style = (Style)Application.Current!.Resources[primary ? "PrimaryButton" : "SecondaryButton"]
        };
        if (icon is not null) ButtonIcons.Set(button, primary ? $"{icon}_light" : icon);
        button.Clicked += handler;
        return button;
    }

    protected static T Field<T>(VerticalStackLayout layout, string label, T input) where T : View
    {
        SemanticProperties.SetDescription(input, label);
        layout.Children.Add(new VerticalStackLayout { Spacing = 3, Children = { Heading(label, "MetaValue"), input } });
        return input;
    }

    protected static Entry TextInput(VerticalStackLayout layout, string label, string? value, Keyboard? keyboard = null) =>
        Field(layout, label, new Entry { Text = value, Keyboard = keyboard ?? Keyboard.Default });

    protected static Editor Notes(VerticalStackLayout layout, string label, string value) =>
        Field(layout, label, new Editor { Text = value, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 75 });

    protected static CheckBox Check(VerticalStackLayout layout, string label, bool value, bool compact = false)
    {
        var box = new CheckBox { IsChecked = value, VerticalOptions = LayoutOptions.Center };
        if (compact) box.WidthRequest = 32;
        SemanticProperties.SetDescription(box, label);
        var text = Heading(label, "BodyText");
        text.VerticalOptions = LayoutOptions.Center;
        var row = new Grid
        {
            ColumnDefinitions = { new(compact ? new GridLength(32) : GridLength.Auto), new(GridLength.Star) },
            ColumnSpacing = 6
        };
        row.Add(box, 0, 0);
        row.Add(text, 1, 0);
        layout.Children.Add(row);
        return box;
    }

    protected static Border AddCard(VerticalStackLayout parent, VerticalStackLayout content)
    {
        var card = CreateCard(content);
        parent.Children.Add(card);
        return card;
    }

    protected static Border CreateCard(View content) =>
        new() { Style = (Style)Application.Current!.Resources["SurfaceCard"], Padding = 12, Content = content };

    protected static string Value(Entry input) => input.Text?.Trim() ?? "";

    protected static int? Number(Entry input, string label, int minimum = 0, int maximum = int.MaxValue, bool required = false)
    {
        var text = Value(input);
        if (!required && text.Length == 0) return null;
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= maximum)
            return value;
        throw new InvalidOperationException(maximum == int.MaxValue
            ? $"„{label}“ muss eine ganze Zahl ab {minimum} sein."
            : $"„{label}“ muss zwischen {minimum} und {maximum} liegen.");
    }

    protected void AddSaveActions(string saveLabel, Func<Task<bool>> save, Func<Task> saved, string icon = "save", Button? firstAction = null)
    {
        var actions = new FlexLayout
        {
            Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Start,
            Padding = new Thickness(Form.Padding.Left, 8, Form.Padding.Right, 8),
            MaximumWidthRequest = Form.MaximumWidthRequest
        };
        var saveButton = ActionButton(saveLabel, async (_, _) =>
            await CompleteEditAsync(save, saved, "Speichern fehlgeschlagen"), primary: true, icon: icon);
        saveButton.Margin = new Thickness(0, 0, 8, 4);
        if (firstAction is not null) actions.Children.Add(firstAction);
        actions.Children.Add(saveButton);
        var cancelButton = ActionButton("Abbrechen", icon: "close", handler: async (_, _) => await Navigation.PopModalAsync());
        cancelButton.Margin = new Thickness(0, 0, 0, 4);
        saveButton.HeightRequest = cancelButton.HeightRequest = 48;
        actions.Children.Add(cancelButton);
        _layout.Add(actions, 0, 1);
    }

    protected void AddCloseToHeader()
    {
        var title = Form.Children[0];
        Form.Children.RemoveAt(0);
        var header = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        header.Children.Add(title);
        header.Add(ActionButton("Schließen", icon: "close", handler: async (_, _) => await Navigation.PopModalAsync()), 1, 0);
        Form.Children.Insert(0, header);
    }

    protected Task CompleteEditAsync(Func<Task<bool>> edit, Func<Task> saved, string errorTitle) => RunPageOperationAsync(async () =>
    {
        if (!await edit()) return;
        await Navigation.PopModalAsync();
        await saved();
    }, errorTitle);

    protected async Task RunPageOperationAsync(Func<Task> operation, string errorTitle)
    {
        if (_saving) return;
        _saving = true;
        _layout.IsEnabled = false;
        try { await operation(); }
        catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or HttpRequestException or TaskCanceledException)
        {
            await DisplayAlertAsync(errorTitle, exception.Message, "OK");
        }
        finally
        {
            _layout.IsEnabled = true;
            _saving = false;
        }
    }

    protected override bool OnBackButtonPressed() => _saving || base.OnBackButtonPressed();
}

internal sealed class CongregationEditorPage : RosterEditorPage
{
    private readonly VerticalStackLayout _meetingList = new() { Spacing = 8 };
    private readonly List<MeetingEditor> _meetings = [];

    public CongregationEditorPage(ManagementService management, RosterDetails? roster, Func<string, int, Task> saved,
        bool setOwnByDefault = false)
        : base(roster is null ? "Versammlung hinzufügen" : "Versammlung bearbeiten")
    {
        var original = roster?.Congregation;
        var fields = original ?? new CongregationDetails(0, "", null, "", "", "", null, "", "", "", "", "", "", "", "", []);
        var isOwn = roster?.IsOwnCongregation ?? false;
        int savedId = 0;
        var name = TextInput(Form, "Name der Versammlung", fields.Name);

        var coordinatorFields = new VerticalStackLayout { Spacing = 8 };
        var coordinator = TextInput(coordinatorFields, "Name", fields.Coordinator);
        var coordinatorPhone = TextInput(coordinatorFields, "Telefon", fields.CoordinatorPhone, Keyboard.Telephone);
        var coordinatorMobile = TextInput(coordinatorFields, "Mobil", fields.CoordinatorMobile, Keyboard.Telephone);
        var coordinatorMail = TextInput(coordinatorFields, "E-Mail", fields.CoordinatorMail, Keyboard.Email);
        var coordinatorJw = TextInput(coordinatorFields, "JW-E-Mail", fields.CoordinatorJw, Keyboard.Email);

        var travelFields = new VerticalStackLayout { Spacing = 8 };
        var address1 = TextInput(travelFields, "Anschrift (Zeile 1)", fields.Address1);
        var address2 = TextInput(travelFields, "Anschrift (Zeile 2)", fields.Address2);
        var distance = TextInput(travelFields, "Entfernung (km)", fields.Distance?.ToString(), Keyboard.Numeric);
        var directions = Notes(travelFields, "Wegbeschreibung", fields.Directions);

        var otherFields = new VerticalStackLayout { Spacing = 8 };
        var own = Check(otherFields, "Eigene Versammlung", isOwn || setOwnByDefault);
        own.IsEnabled = !isOwn && !setOwnByDefault;
        var circuit = TextInput(otherFields, "Kreis", fields.Circuit is >= 0 ? fields.Circuit.ToString() : "", Keyboard.Numeric);
        var phone = TextInput(otherFields, "Telefon", fields.Phone, Keyboard.Telephone);
        var zoom = TextInput(otherFields, "Zoom", fields.Zoom);
        otherFields.Children.Add(Heading("Zusammenkunftszeiten", "MetaValue"));
        otherFields.Children.Add(_meetingList);
        foreach (var meeting in fields.Meetings) AddMeeting(meeting);
        var addMeeting = ActionButton("Zusammenkunftszeit hinzufügen", icon: "add", handler: (_, _) =>
        {
            var years = _meetings.Select(row => int.TryParse(row.Year.Text, out var year) ? year : 0).ToHashSet();
            var nextYear = DateTime.Today.Year;
            while (years.Contains(nextYear)) nextYear++;
            var last = _meetings.LastOrDefault();
            AddMeeting(new(nextYear, last?.Day.SelectedIndex ?? 0, last?.Time.Text ?? ""));
        });
        addMeeting.LineBreakMode = LineBreakMode.WordWrap;
        otherFields.Children.Add(addMeeting);

        var groups = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        groups.SizeChanged += (_, _) => CongregationsPage.ArrangeOverviewGroups(groups);
        CongregationsPage.SetOverviewGroups(groups,
            CongregationsPage.OverviewCard("Koordinator", coordinatorFields),
            CongregationsPage.OverviewCard("Anreise", travelFields),
            CongregationsPage.OverviewCard("Sonstiges", otherFields));
        Form.Children.Add(groups);

        AddSaveActions("Versammlung speichern", async () =>
        {
            var setOwn = !isOwn && own.IsChecked;
            var updated = fields with
            {
                Name = Value(name), Circuit = Number(circuit, "Kreis") ?? -1, Address1 = Value(address1), Address2 = Value(address2),
                Directions = directions.Text?.Trim() ?? "", Distance = Number(distance, "Entfernung"), Phone = Value(phone),
                Zoom = Value(zoom), Coordinator = Value(coordinator), CoordinatorPhone = Value(coordinatorPhone),
                CoordinatorMobile = Value(coordinatorMobile), CoordinatorMail = Value(coordinatorMail), CoordinatorJw = Value(coordinatorJw),
                Meetings = _meetings.Select(row => new RosterMeeting(Number(row.Year, "Jahr", 1, 9999, required: true)!.Value,
                    row.Day.SelectedIndex, Value(row.Time))).ToArray()
            };
            if (setOwn && !await DisplayAlertAsync("Eigene Versammlung ändern",
                $"„{updated.Name}“ als eigene Versammlung für die Planung übernehmen?", "Übernehmen", "Abbrechen")) return false;
            savedId = await management.SaveCongregationAsync(original, updated, setOwn);
            return true;
        }, () => saved(original is null ? "Versammlung angelegt." : "Versammlungsdaten gespeichert.", savedId));
    }

    private void AddMeeting(RosterMeeting meeting)
    {
        var fields = new VerticalStackLayout { Spacing = 6 };
        var year = TextInput(fields, "Jahr", meeting.Year.ToString(), Keyboard.Numeric);
        var day = Field(fields, "Wochentag", new Picker { ItemsSource = Days, SelectedIndex = meeting.Day is >= 0 and <= 6 ? meeting.Day : -1 });
        var time = TextInput(fields, "Uhrzeit", meeting.Time);
        var card = AddCard(_meetingList, fields);
        var row = new MeetingEditor(year, day, time);
        _meetings.Add(row);
        var remove = ActionButton("Zusammenkunftszeit entfernen", icon: "delete_danger", handler: (_, _) =>
        {
            _meetings.Remove(row);
            _meetingList.Children.Remove(card);
        });
        remove.LineBreakMode = LineBreakMode.WordWrap;
        fields.Children.Add(remove);
    }

    private sealed record MeetingEditor(Entry Year, Picker Day, Entry Time);
}

internal sealed class RosterSpeakerEditorPage : RosterEditorPage
{
    internal static async Task OpenNewAsync(INavigation navigation, ManagementService management,
        int congregationId, Func<Task> saved)
    {
        var roster = await management.GetRosterDetailsAsync(congregationId)
            ?? throw new InvalidOperationException("Die Versammlung wurde nicht gefunden.");
        var congregations = await management.GetRosterCongregationsAsync();
        await navigation.PushModalAsync(new RosterSpeakerEditorPage(management, roster, congregations, null, _ => saved()));
    }

    private readonly VerticalStackLayout _talkList = new() { Spacing = 8 };
    private readonly List<TalkEditor> _talks = [];
    private readonly IReadOnlyList<RosterTalkOption> _catalog;
    private readonly Grid _talkColumns = CreateTalkRow();
    private readonly Label _noTalks = Heading("Noch keine Vorträge zugeordnet.", "BodyText");
    private bool _openingTalkPicker;

    public RosterSpeakerEditorPage(ManagementService management, RosterDetails roster, IReadOnlyList<RosterCongregation> congregations,
        RosterSpeaker? original, Func<string, Task> saved) : base(original is null ? "Redner hinzufügen" : "Redner bearbeiten")
    {
        Form.Padding = new Thickness(16, 22);
        Form.MaximumWidthRequest = 1040;

        var identity = new VerticalStackLayout { Spacing = 8, Children = { Heading("Rednerdaten") } };
        var name = TextInput(identity, "Name", original?.Name);
        var congregation = Field(identity, "Versammlung", new Picker
        {
            ItemsSource = congregations.ToList(),
            ItemDisplayBinding = new Binding(nameof(RosterCongregation.Name)),
            SelectedItem = congregations.FirstOrDefault(item => item.Id == (original?.CongregationId ?? roster.Congregation.Id))
        });
        var flags = new VerticalStackLayout { Spacing = 2 };
        var elder = Check(flags, "Ältester (sonst Dienstamtgehilfe)", original?.IsElder ?? true, compact: true);
        var active = Check(flags, "Aktiv (hält noch Vorträge)", original?.IsActive ?? true, compact: true);
        var invite = Check(flags, "Darf eingeladen werden", original?.CanInvite ?? true, compact: true);
        identity.Children.Add(flags);
        const string spacingLabel = "Mindestabstand zwischen Vorträgen (Wochen)";
        var spacing = new Entry { Text = (original?.SpacingWeeks ?? 4).ToString(), Keyboard = Keyboard.Numeric };
        SemanticProperties.SetDescription(spacing, spacingLabel);
        var spacingText = Heading(spacingLabel, "BodyText");
        spacingText.VerticalOptions = LayoutOptions.Center;
        var spacingRow = new Grid { ColumnDefinitions = { new(new GridLength(76)), new(GridLength.Star) }, ColumnSpacing = 8 };
        spacingRow.Add(spacing, 0, 0);
        spacingRow.Add(spacingText, 1, 0);
        identity.Children.Add(spacingRow);

        var mailFields = new VerticalStackLayout { Spacing = 8 };
        var mail = TextInput(mailFields, "E-Mail", original?.Mail, Keyboard.Email);
        var jwMail = TextInput(mailFields, "JW-E-Mail", original?.JwMail, Keyboard.Email);
        var phoneFields = new VerticalStackLayout { Spacing = 8 };
        var phone = TextInput(phoneFields, "Telefon", original?.Phone, Keyboard.Telephone);
        var mobile = TextInput(phoneFields, "Mobil", original?.Mobile, Keyboard.Telephone);
        var contact = new VerticalStackLayout { Spacing = 8, Children = { Heading("Kontakt"), ResponsiveColumns(138, mailFields, phoneFields) } };
        Form.Children.Add(ResponsiveColumns(350, CreateCard(identity), CreateCard(contact)));

        _catalog = roster.Catalog;
        var talksHeading = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        var talksTitle = Heading("Vorträge");
        talksTitle.VerticalOptions = LayoutOptions.Center;
        talksHeading.Add(talksTitle, 0, 0);
        talksHeading.Add(ActionButton("Vortrag hinzufügen", icon: "add", handler: async (_, _) => await OpenTalkPickerAsync()), 1, 0);
        _talkColumns.Add(Heading("Vortrag", "MetaLabel"), 0, 0);
        AddSongColumnLabel(_talkColumns, "Lied", 1);
        AddSongColumnLabel(_talkColumns, "Ersatzlied", 2);
        foreach (var talk in original?.Talks ?? []) AddTalk(talk);
        UpdateTalkListVisibility();
        Form.Children.Add(new VerticalStackLayout { Spacing = 8, Children = { talksHeading, _noTalks, _talkColumns, _talkList } });

        var notes = new VerticalStackLayout { Spacing = 8, Children = { Heading("Notizen") } };
        var privateInfo = Notes(notes, "Interne Notiz", original?.PrivateInfo ?? "");
        var publicInfo = Notes(notes, "Hinweis für andere Versammlungen", original?.PublicInfo ?? "");
        var photoFields = new VerticalStackLayout { Spacing = 8, Children = { Heading("Foto") } };
        var photo = original?.Photo;
        var image = new Image { WidthRequest = 120, HeightRequest = 120, Aspect = Aspect.AspectFit, HorizontalOptions = LayoutOptions.Start };
        var removePhoto = ActionButton("Foto entfernen", icon: "delete_danger", handler: (sender, _) =>
        {
            photo = null;
            image.Source = null;
            image.IsVisible = false;
            ((Button)sender!).IsVisible = false;
        });
        photoFields.Children.Add(image);
        var photoActions = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        var choosePhoto = ActionButton("Foto auswählen", icon: "photo", handler: async (_, _) =>
        {
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Rednerfoto auswählen", FileTypes = FilePickerFileType.Images });
                if (file is null) return;
                await using var stream = await file.OpenReadAsync();
                using var buffer = new MemoryStream();
                var bytes = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(bytes.AsMemory())) > 0)
                {
                    if (buffer.Length + read > ManagementService.MaximumPhotoSize)
                        throw new InvalidOperationException("Das Foto darf höchstens 512 KB groß sein.");
                    buffer.Write(bytes, 0, read);
                }
                if (buffer.Length == 0) throw new InvalidOperationException("Die Bilddatei ist leer.");
                photo = buffer.ToArray();
                ShowPhoto();
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                await DisplayAlertAsync("Foto konnte nicht geladen werden", exception.Message, "OK");
            }
        });
        choosePhoto.Margin = new Thickness(0, 0, 6, 4);
        removePhoto.Margin = new Thickness(0, 0, 0, 4);
        photoActions.Children.Add(choosePhoto);
        photoActions.Children.Add(removePhoto);
        photoFields.Children.Add(photoActions);
        ShowPhoto();
        Form.Children.Add(ResponsiveColumns(310, CreateCard(notes), CreateCard(photoFields)));

        if (original is not null)
        {
            var removeSpeaker = ActionButton("Redner entfernen", icon: "delete_danger", handler: async (_, _) => await CompleteEditAsync(async () =>
            {
                if (!await DisplayAlertAsync("Redner entfernen",
                    $"„{original.Name}“ aus der Rednerliste entfernen? Seine Planeinträge behalten ihr Vortragsthema und werden „Unbekannt“ zugeordnet. Offene Anfragen verlieren diesen Redner.",
                    "Entfernen", "Abbrechen")) return false;
                await management.RemoveRosterSpeakerAsync(original);
                return true;
            }, () => saved($"„{original.Name}“ wurde entfernt."), "Redner konnte nicht entfernt werden"));
            removeSpeaker.TextColor = (Color)Application.Current!.Resources["Error"];
            Form.Children.Add(removeSpeaker);
        }

        AddSaveActions("Redner speichern", async () =>
        {
            if (congregation.SelectedItem is not RosterCongregation target) throw new InvalidOperationException("Wähle die Versammlung des Redners aus.");
            var updated = new RosterSpeaker(original?.Id ?? 0, target.Id, Value(name), Value(mail), Value(phone), Value(mobile), Value(jwMail),
                elder.IsChecked, active.IsChecked, invite.IsChecked, Number(spacing, "Mindestabstand", required: true)!.Value,
                privateInfo.Text?.Trim() ?? "", publicInfo.Text?.Trim() ?? "", photo,
                _talks.OrderBy(row => row.Talk.Number).Select(row => row.Talk with
                {
                    Song = ReadSong(row.Song, "Lied", row.Talk.Song),
                    AlternateSong = ReadSong(row.AlternateSong, "Ersatzlied", row.Talk.AlternateSong)
                }).ToArray());
            await management.SaveRosterSpeakerAsync(original, updated);
            return true;
        }, () => saved(original is null ? "Redner hinzugefügt." : "Rednerdaten gespeichert."));

        void ShowPhoto()
        {
            var current = photo;
            image.Source = current is null ? null : ImageSource.FromStream(() => new MemoryStream(current, writable: false));
            image.IsVisible = removePhoto.IsVisible = current is not null;
        }
    }

    private void AddTalk(RosterTalk talk)
    {
        var fields = CreateTalkRow();
        var title = Heading(talk.Label, "MetaValue");
        title.VerticalOptions = LayoutOptions.Center;
        title.LineBreakMode = LineBreakMode.TailTruncation;
        title.MaxLines = 2;
        ToolTipProperties.SetText(title, talk.Label);
        var song = SongEntry("Lied", talk.Number, talk.Song);
        var alternateSong = SongEntry("Ersatzlied", talk.Number, talk.AlternateSong);
        fields.Add(title, 0, 0);
        fields.Add(song, 1, 0);
        fields.Add(alternateSong, 2, 0);
        var card = CreateCard(fields);
        card.Padding = 0;
        _talkList.Children.Add(card);
        var row = new TalkEditor(talk, song, alternateSong);
        _talks.Add(row);
        var remove = ActionButton("", icon: "delete_danger", handler: (_, _) =>
        {
            _talks.Remove(row);
            _talkList.Children.Remove(card);
            UpdateTalkListVisibility();
        });
        remove.Padding = 0;
        remove.WidthRequest = remove.HeightRequest = 44;
        remove.VerticalOptions = LayoutOptions.Center;
        ButtonIcons.Describe(remove, $"Vortrag {talk.Number} entfernen");
        fields.Add(remove, 3, 0);
        UpdateTalkListVisibility();
    }

    private async Task OpenTalkPickerAsync()
    {
        if (_openingTalkPicker) return;
        _openingTalkPicker = true;
        try
        {
            var assignedNumbers = _talks.Select(row => row.Talk.Number).ToHashSet();
            var available = _catalog.Where(talk => talk.Number != -1 && talk.IsCurrent && !assignedNumbers.Contains(talk.Number)).ToArray();
            await Navigation.PushModalAsync(new TalkPickerPage(available, talk => AddTalk(new(talk.Number, talk.Title))));
        }
        finally { _openingTalkPicker = false; }
    }

    private void UpdateTalkListVisibility()
    {
        _talkList.IsVisible = _talkColumns.IsVisible = _talks.Count > 0;
        _noTalks.IsVisible = _talks.Count == 0;
    }

    private static Grid ResponsiveColumns(double minimumWidth, params View[] fields)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        CongregationsPage.SetOverviewGroups(grid, fields);
        grid.SizeChanged += (_, _) => CongregationsPage.ArrangeOverviewGroups(grid, minimumGroupWidth: minimumWidth);
        return grid;
    }

    private static Grid CreateTalkRow() => new()
    {
        ColumnDefinitions = { new(GridLength.Star), new(new GridLength(54)), new(new GridLength(68)), new(new GridLength(44)) },
        ColumnSpacing = 6,
        Padding = new Thickness(10, 4)
    };

    private static void AddSongColumnLabel(Grid row, string text, int column)
    {
        var heading = Heading(text, "MetaLabel");
        heading.HorizontalTextAlignment = TextAlignment.Center;
        row.Add(heading, column, 0);
    }

    private static Entry SongEntry(string label, int talkNumber, int? song)
    {
        var text = song?.ToString(CultureInfo.InvariantCulture);
        var entry = new Entry
        {
            Text = text,
            Keyboard = Keyboard.Numeric,
            MaxLength = Math.Max(3, text?.Length ?? 0),
            MinimumWidthRequest = 0,
            WidthRequest = 54,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            HorizontalTextAlignment = TextAlignment.Center
        };
        SemanticProperties.SetDescription(entry, $"{label} für Vortrag {talkNumber}");
        return entry;
    }

    private static int? ReadSong(Entry input, string label, int? original) =>
        Value(input) == original?.ToString(CultureInfo.InvariantCulture) ? original : Number(input, label, maximum: 999);

    private sealed record TalkEditor(RosterTalk Talk, Entry Song, Entry AlternateSong);

    private sealed class TalkPickerPage : ContentPage
    {
        private readonly IReadOnlyList<RosterTalkOption> _available;
        private readonly Action<RosterTalkOption> _add;
        private readonly CollectionView _results = new() { SelectionMode = SelectionMode.None };
        private readonly Label _resultCount = Heading("", "BodyText");
        private bool _closing;

        internal TalkPickerPage(IReadOnlyList<RosterTalkOption> available, Action<RosterTalkOption> add)
        {
            _available = available;
            _add = add;
            Title = "Vortrag hinzufügen";
            BackgroundColor = (Color)Application.Current!.Resources["PageBackground"];

            var header = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
            header.Add(Heading(Title, "Headline"), 0, 0);
            header.Add(ActionButton("Schließen", icon: "close", handler: async (_, _) => await CloseAsync()), 1, 0);
            var search = new SearchBar { Placeholder = "Nach Nummer oder Thema suchen" };
            SemanticProperties.SetDescription(search, "Vortragsliste nach Nummer oder Thema filtern");
            search.TextChanged += (_, e) => ShowMatches(e.NewTextValue);
            _results.ItemTemplate = new DataTemplate(CreateResult);

            var layout = new Grid
            {
                Padding = new Thickness(16, 20),
                MaximumWidthRequest = 800,
                RowSpacing = 8,
                RowDefinitions = { new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star) }
            };
            layout.Add(header, 0, 0);
            layout.Add(search, 0, 1);
            layout.Add(_resultCount, 0, 2);
            layout.Add(_results, 0, 3);
            Content = layout;
            ShowMatches(null);
        }

        private View CreateResult()
        {
            var label = Heading("", "MetaValue");
            label.VerticalOptions = LayoutOptions.Center;
            label.SetBinding(Label.TextProperty, nameof(RosterTalkOption.Label));
            var add = ActionButton("Hinzufügen", icon: "add", handler: async (sender, _) =>
            {
                if (sender is Button { BindingContext: RosterTalkOption talk }) await CloseAsync(talk);
            });
            add.Padding = new Thickness(9, 6);
            add.MinimumHeightRequest = 44;
            add.VerticalOptions = LayoutOptions.Center;
            add.SetBinding(SemanticProperties.DescriptionProperty,
                new Binding(nameof(RosterTalkOption.Number), stringFormat: "Vortrag {0} hinzufügen"));
            var row = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
            row.Add(label, 0, 0);
            row.Add(add, 1, 0);
            var card = CreateCard(row);
            card.Padding = new Thickness(10, 4);
            card.Margin = new Thickness(0, 0, 0, 6);
            return card;
        }

        private void ShowMatches(string? text)
        {
            var search = text?.Trim() ?? "";
            var matches = _available.Where(talk => talk.Number.ToString(CultureInfo.InvariantCulture).Contains(search, StringComparison.Ordinal)
                || talk.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase));
            if (int.TryParse(search, out var number)) matches = matches.OrderByDescending(talk => talk.Number == number);
            var results = matches.ToArray();
            _results.ItemsSource = results;
            _resultCount.Text = results.Length switch
            {
                0 when search.Length == 0 => "Keine weiteren Vorträge verfügbar.",
                0 => "Keine passenden Vorträge gefunden.",
                1 => "1 Treffer",
                _ => $"{results.Length} Treffer"
            };
        }

        private async Task CloseAsync(RosterTalkOption? selected = null)
        {
            if (_closing || Navigation.ModalStack.LastOrDefault() != this) return;
            _closing = true;
            try
            {
                await Navigation.PopModalAsync();
                if (selected is not null) _add(selected);
            }
            finally { _closing = false; }
        }
    }
}
