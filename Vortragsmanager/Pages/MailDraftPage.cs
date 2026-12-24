using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Pages;

internal sealed class MailDraftPage : ContentPage
{
    private MailDraftPage(string title, string mail, Func<string, Task> recordMail, Func<Task>? refresh)
    {
        Title = title;
        var resources = Application.Current!.Resources;
        BackgroundColor = (Color)resources["PageBackground"];
        var editor = new Editor { Text = mail, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 280 };
        var copy = ButtonIcons.Set(new Button { Text = "Mailtext kopieren und protokollieren", Style = (Style)resources["PrimaryButton"] }, "copy_light");
        var cancel = ButtonIcons.Set(new Button { Text = "Abbrechen", Style = (Style)resources["SecondaryButton"] }, "close");
        copy.Clicked += async (_, _) =>
        {
            if (!copy.IsEnabled) return;
            copy.IsEnabled = cancel.IsEnabled = false;
            try
            {
                var text = editor.Text ?? "";
                await Clipboard.Default.SetTextAsync(text);
                await recordMail(text);
            }
            catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException)
            {
                await DisplayAlertAsync("Mailtext nicht protokolliert", exception.Message, "OK");
                copy.IsEnabled = cancel.IsEnabled = true;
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
                Children = { new Label { Text = title, Style = (Style)resources["SectionTitle"] }, editor, copy, cancel }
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
