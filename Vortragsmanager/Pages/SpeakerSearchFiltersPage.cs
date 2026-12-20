using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class SpeakerSearchFiltersPage : RosterEditorPage
{
    internal SpeakerSearchFiltersPage(SpeakerSearchFilters current, IEnumerable<CongregationChoice> congregations, Action<SpeakerSearchFilters> save)
        : base("Suchfilter")
    {
        var venue = new VerticalStackLayout { Spacing = 6, Children = { Heading("Versammlungen") } };
        var circuits = TextInput(venue, "Kreise (durch Komma getrennt)", string.Join(", ", current.Circuits));
        var distance = TextInput(venue, "Maximale Entfernung in km", current.Distance?.ToString(), Keyboard.Numeric);
        var excludeOpen = Check(venue, "Versammlungen mit offener Anfrage ausblenden", current.HideOpenCongregations);
        var choices = new VerticalStackLayout { Spacing = 2, IsVisible = current.Congregations.Count > 0 };
        choices.Children.Add(Heading("Leere Auswahl durchsucht alle Versammlungen.", "BodyText"));
        var selected = congregations.Select(congregation =>
            (congregation.Id, Box: Check(choices, congregation.Name, current.Congregations.Contains(congregation.Id)))).ToArray();
        venue.Children.Add(ActionButton("Versammlungen auswählen", icon: "roster", handler: (_, _) => choices.IsVisible = !choices.IsVisible));
        venue.Children.Add(choices);
        AddCard(Form, venue);

        var speaker = new VerticalStackLayout { Spacing = 6, Children = { Heading("Redner") } };
        var cancelled = Check(speaker, "Redner mit noch aktueller Absage ausblenden", current.HideCancelledSpeakers);
        var booked = Check(speaker, "Bereits eingeplante Redner ausblenden", current.HideBookedSpeakers);
        var months = TextInput(speaker, "Redner ausblenden nach Besuch in den letzten Monaten (0 = aus)", current.SpeakerMonths.ToString(), Keyboard.Numeric);
        AddCard(Form, speaker);

        var talk = new VerticalStackLayout { Spacing = 6, Children = { Heading("Vorträge") } };
        var numbers = TextInput(talk, "Vortragsnummern (durch Komma getrennt)", string.Join(", ", current.TalkNumbers));
        var planned = Check(talk, "Bereits eingeplante Vorträge ausblenden", current.HideBookedTalks);
        var pending = Check(talk, "Bereits angefragte Vorträge ausblenden", current.HideRequestedTalks);
        var recent = TextInput(talk, "Vorträge ausblenden, die in den letzten Monaten gehalten wurden (0 = aus)", current.TalkMonths.ToString(), Keyboard.Numeric);
        AddCard(Form, talk);

        AddSaveActions("Filter übernehmen", () =>
        {
            save(new(ParseNumbers(circuits), Number(distance, "Entfernung"), excludeOpen.IsChecked,
                cancelled.IsChecked, booked.IsChecked, Number(months, "Redner-Zeitraum", 0, 120, true)!.Value,
                ParseNumbers(numbers), planned.IsChecked, pending.IsChecked, Number(recent, "Vortrags-Zeitraum", 0, 120, true)!.Value, selected.Where(item => item.Box.IsChecked).Select(item => item.Id).ToHashSet()));
            return Task.FromResult(true);
        }, () => Task.CompletedTask, icon: "filter");
    }

    private static HashSet<int> ParseNumbers(Entry input)
    {
        var numbers = new HashSet<int>();
        foreach (var part in Value(input).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var number) || number <= 0)
                throw new InvalidOperationException("Gib positive Zahlen durch Komma getrennt ein.");
            numbers.Add(number);
        }
        return numbers;
    }
}
