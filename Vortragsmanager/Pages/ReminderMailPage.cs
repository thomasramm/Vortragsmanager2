using Microsoft.Data.Sqlite;

namespace Vortragsmanager.Maui.Pages;

internal sealed class ReminderMailPage : ContentPage
{
    private ReminderMailPage(string mail, Func<string, Task> recordReminder, Func<Task>? refresh)
    {
        Title = "Erinnerungsmail";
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
                await recordReminder(text);
            }
            catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException)
            {
                await DisplayAlertAsync("Erinnerung nicht gespeichert", exception.Message, "OK");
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
                Children = { new Label { Text = "Erinnerungsmail bearbeiten", Style = (Style)resources["SectionTitle"] }, editor, copy, cancel }
            }
        };
    }

    internal static async Task ShowAsync(Page owner, Func<Task<string>> createMail, Func<string, Task> recordReminder, Func<Task>? refresh = null)
    {
        try
        {
            var mail = await createMail();
            if (owner.Navigation.ModalStack.Count == 0)
                await owner.Navigation.PushModalAsync(new ReminderMailPage(mail, recordReminder, refresh));
        }
        catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException)
        {
            await owner.DisplayAlertAsync("Erinnerungsmail nicht verfügbar", exception.Message, "OK");
        }
    }
}
