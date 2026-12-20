using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class ReleaseNotesPage : RosterEditorPage
{
    internal ReleaseNotesPage(ReleaseNotesUpdate update) : this(update.Entries, update) { }

    internal ReleaseNotesPage(IReadOnlyList<ReleaseNote> entries, ReleaseNotesUpdate? update = null)
        : base(update is null ? "Changelog" : "Was ist neu?")
    {
        if (update is not null)
            Form.Children.Add(Heading($"{DisplayVersion(update.Previous)} → {DisplayVersion(update.Current)}", "BodyText"));

        foreach (var note in entries)
        {
            var section = new VerticalStackLayout { Spacing = 6, Children = { Heading(note.Title) } };
            section.Children.Add(Heading(note.Body, "BodyText"));
            AddCard(Form, section);
        }

        if (update is null)
        {
            AddCloseToHeader();
            return;
        }

        AddSaveActions("Gelesen", () =>
        {
            ReleaseNotes.MarkSeen(update.Current);
            return Task.FromResult(true);
        }, () => Task.CompletedTask, icon: "accept");
    }

    private static string DisplayVersion(Version version) => version.ToString(version.Revision == 0 ? 3 : 4);
}
