using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Pages;

internal sealed class MailDraftPage : ContentPage
{
    internal static Button CopyButton(Page page, Editor editor)
    {
        var button = ButtonIcons.Set(new Button { Text = "Mailtext kopieren", Style = (Style)Application.Current!.Resources["SecondaryButton"],
            Margin = new Thickness(0, 0, 8, 4), HeightRequest = 48 }, "copy");
        button.Clicked += async (_, _) =>
        {
            try { await Clipboard.Default.SetTextAsync(editor.Text ?? ""); }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                await page.DisplayAlertAsync("Mailtext nicht kopiert", exception.Message, "OK");
            }
        };
        return button;
    }

    internal MailDraftPage(string title, string mail, Func<string, Task> recordMail, Func<Task>? refresh, string actionLabel = "Mailversand protokollieren", string errorTitle = "Mailtext nicht protokolliert")
    {
        Title = title;
        var resources = Application.Current!.Resources;
        BackgroundColor = (Color)resources["PageBackground"];
        var editor = new Editor { Text = mail, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 280 };
        var copy = CopyButton(this, editor);
        var record = ButtonIcons.Set(new Button { Text = actionLabel, Style = (Style)resources["PrimaryButton"], HeightRequest = 48 }, "save_light");
        var actions = new FlexLayout
        {
            Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
            AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Start,
            Children = { copy, record }
        };
        var cancel = ButtonIcons.Set(new Button { Text = "Abbrechen", Style = (Style)resources["SecondaryButton"] }, "close");
        record.Clicked += async (_, _) =>
        {
            if (!record.IsEnabled) return;
            record.IsEnabled = copy.IsEnabled = cancel.IsEnabled = false;
            try
            {
                await recordMail(editor.Text ?? "");
            }
            catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException)
            {
                await DisplayAlertAsync(errorTitle, exception.Message, "OK");
                record.IsEnabled = copy.IsEnabled = cancel.IsEnabled = true;
                return;
            }

            if (Navigation.ModalStack.LastOrDefault() == this) await Navigation.PopModalAsync();
            if (refresh is not null) await refresh();
        };
        cancel.Clicked += async (_, _) => await Navigation.PopModalAsync();
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 16,
                Spacing = 10,
                Children = { new Label { Text = title, Style = (Style)resources["SectionTitle"] }, editor, actions, cancel }
            }
        };
    }

    internal static Task ShowReminderAsync(Page owner, Func<Task<string>> createMail, Func<string, Task> recordMail, Func<Task>? refresh = null) =>
        ShowAsync(owner, "Erinnerungsmail", createMail, recordMail, refresh);

    internal static async Task ShowAsync(Page owner, string title, Func<Task<string>> createMail, Func<string, Task> recordMail, Func<Task>? refresh = null)
    {
        try
        {
            var mail = await createMail();
            if (owner.Navigation.ModalStack.Count == 0)
                await owner.Navigation.PushModalAsync(new MailDraftPage(title, mail, recordMail, refresh));
        }
        catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException)
        {
            await owner.DisplayAlertAsync("Mailentwurf nicht verfügbar", exception.Message, "OK");
        }
    }
}
