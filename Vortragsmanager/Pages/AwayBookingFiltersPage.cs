using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class AwayBookingFiltersPage : RosterEditorPage
{
    internal AwayBookingFiltersPage(IReadOnlyList<ExternalBookingCalendarEntry> speakers,
        IReadOnlySet<int>? selected, bool includePast, Action<IReadOnlySet<int>?, bool> apply) : base("Auswärtstermine filtern")
    {
        var options = new VerticalStackLayout { Spacing = 8 };
        var history = Check(options, "Vergangene Termine anzeigen", includePast);
        AddCard(Form, options);

        var choices = new VerticalStackLayout { Spacing = 6, Children = { Heading("Redner") } };
        var checks = speakers.Select(speaker => (speaker.SpeakerId, Check(choices,
            speaker.SpeakerName, selected?.Contains(speaker.SpeakerId) ?? true))).ToArray();
        if (checks.Length > 0)
        {
            var actions = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
            actions.Children.Add(ActionButton("Alle auswählen", (_, _) => SetAll(true)));
            actions.Children.Add(ActionButton("Auswahl leeren", (_, _) => SetAll(false)));
            choices.Children.Insert(1, actions);
        }
        else choices.Children.Add(Heading("Im gewählten Jahr sind keine Redner eingeplant.", "BodyText"));
        AddCard(Form, choices);
        AddSaveActions("Filter übernehmen", () =>
        {
            var ids = checks.Where(item => item.Item2.IsChecked).Select(item => item.SpeakerId).ToHashSet();
            apply(ids.Count == checks.Length ? null : ids, history.IsChecked);
            return Task.FromResult(true);
        }, () => Task.CompletedTask, icon: "filter");

        void SetAll(bool enabled)
        {
            foreach (var (_, check) in checks) check.IsChecked = enabled;
        }
    }
}
