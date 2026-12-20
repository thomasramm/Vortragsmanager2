using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class UndoPreviewPage : RosterEditorPage
{
    internal UndoPreviewPage(UndoPreview preview, ManagementService management, Func<Task> saved)
        : base("Änderung rückgängig machen")
    {
        Form.Children.Add(Heading(preview.Label));
        AddCard(Form, new VerticalStackLayout { Spacing = 6, Children =
        {
            Heading("Aktueller Stand"), Heading(preview.Current, "BodyText")
        } });
        AddCard(Form, new VerticalStackLayout { Spacing = 6, Children =
        {
            Heading("Stand nach dem Rückgängigmachen"), Heading(preview.Restored, "BodyText")
        } });

        if (preview.Conflict is { } reason)
        {
            var warning = Heading(reason, "BodyText");
            warning.TextColor = (Color)Application.Current!.Resources["Error"];
            Form.Children.Add(warning);
            AddCloseToHeader();
            return;
        }

        AddSaveActions("Änderung rückgängig machen", async () =>
        {
            await management.ApplyUndoAsync(preview.ActionId);
            return true;
        }, saved, icon: "undo");
    }
}
