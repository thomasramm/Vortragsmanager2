using System.Collections.ObjectModel;
using Microsoft.Data.Sqlite;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

public partial class VerwaltungPage
{
    private const int ActivityPageSize = 30;
    private HashSet<ActivityPeriod>? _expandedActivityPeriods;
    private int _activityLoad;

    private async Task LoadActivityHistoryAsync()
    {
        var load = ++_activityLoad;
        var today = DateOnly.FromDateTime(DateTime.Today);
        try
        {
            var groups = await _management.GetActivityPeriodsAsync(today);
            if (load != _activityLoad) return;
            StatusMessage = "";
            ActivityGroups.Children.Clear();
            if (groups.Count == 0)
            {
                ActivityGroups.Children.Add(new Label { Text = "Noch keine Aktivitäten vorhanden.", Style = (Style)ResourcesForApp["BodyText"] });
                return;
            }

            _expandedActivityPeriods ??= [groups[0].Period];
            var initialLoads = new List<Func<Task>>();
            foreach (var group in groups)
                AddActivityExpander(today, group, initialLoads);
            foreach (var fetch in initialLoads)
            {
                if (load != _activityLoad) return;
                await fetch();
            }
        }
        catch (Exception exception) when (IsActivityError(exception))
        {
            if (load == _activityLoad) StatusMessage = "Aktivitäten konnten nicht geladen werden: " + exception.Message;
        }
    }

    private void AddActivityExpander(DateOnly today, ActivityPeriodGroup group, List<Func<Task>> initialLoads)
    {
        var expanded = _expandedActivityPeriods!;
        var open = expanded.Contains(group.Period);
        var header = ActivityButton("");
        var items = new ObservableCollection<ActivityHistoryItem>();
        var entries = new VerticalStackLayout { Spacing = 5 };
        BindableLayout.SetItemsSource(entries, items);
        BindableLayout.SetItemTemplate(entries, (DataTemplate)Resources["ActivityEntryTemplate"]);
        var message = new Label { Style = (Style)ResourcesForApp["MetaLabel"], IsVisible = false };
        var more = ButtonIcons.Set(ActivityButton("Weitere Einträge laden"), "down");
        more.IsVisible = false;
        more.HorizontalOptions = LayoutOptions.Start;
        var body = new VerticalStackLayout { Spacing = 6, Children = { entries, message, more }, IsVisible = open };
        var panel = new VerticalStackLayout { Spacing = 6, Children = { header, body } };
        header.Clicked += async (_, _) => await ToggleAsync();
        more.Clicked += async (_, _) => await LoadNextPageAsync();
        ActivityGroups.Children.Add(panel);
        UpdateHeader();
        if (open) initialLoads.Add(LoadNextPageAsync);

        async Task ToggleAsync()
        {
            body.IsVisible = !body.IsVisible;
            if (body.IsVisible) expanded.Add(group.Period);
            else expanded.Remove(group.Period);
            UpdateHeader();
            if (body.IsVisible && items.Count == 0) await LoadNextPageAsync();
        }

        void UpdateHeader()
        {
            header.Text = $"{group.Title} ({group.Count})";
            ButtonIcons.Set(header, body.IsVisible ? "down" : "right");
            SemanticProperties.SetHint(header, body.IsVisible ? "Zeitraum einklappen" : "Zeitraum aufklappen");
        }

        async Task LoadNextPageAsync()
        {
            if (!more.IsEnabled) return;
            more.IsEnabled = false;
            message.IsVisible = false;
            try
            {
                var page = await _management.GetActivitiesForPeriodAsync(today, group, items.Count, ActivityPageSize + 1);
                foreach (var item in page.Take(ActivityPageSize)) items.Add(item);
                more.IsVisible = page.Count > ActivityPageSize;
                if (items.Count == 0)
                {
                    message.Text = "Für diesen Zeitraum sind keine Aktivitäten vorhanden.";
                    message.IsVisible = true;
                }
            }
            catch (Exception exception) when (IsActivityError(exception))
            {
                message.Text = "Einträge konnten nicht geladen werden. " + exception.Message;
                message.IsVisible = true;
                more.IsVisible = true;
            }
            finally { more.IsEnabled = true; }
        }
    }

    private async void OnUndoActivityClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ActivityHistoryItem { UndoActionId: { } id } } button || !button.IsEnabled) return;
        button.IsEnabled = false;
        try
        {
            var preview = await _management.PreviewUndoAsync(id);
            await Navigation.PushModalAsync(new UndoPreviewPage(preview, _management, LoadActivityHistoryAsync));
        }
        catch (Exception exception) when (IsActivityError(exception) || exception is InvalidOperationException)
        {
            await DisplayAlertAsync("Änderung konnte nicht geöffnet werden", exception.Message, "OK");
            await LoadActivityHistoryAsync();
        }
        finally { button.IsEnabled = true; }
    }

    private static ResourceDictionary ResourcesForApp => Application.Current!.Resources;

    private static Button ActivityButton(string text) => new()
    {
        Text = text, Style = (Style)ResourcesForApp["SecondaryButton"],
        HorizontalOptions = LayoutOptions.Fill, Padding = new Thickness(12, 8)
    };

    private static bool IsActivityError(Exception exception) => exception is IOException or SqliteException or InvalidDataException;
}
