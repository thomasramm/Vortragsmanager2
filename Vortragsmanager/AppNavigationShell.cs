namespace Vortragsmanager.Maui;

public sealed class AppNavigationShell : Shell
{
    private readonly Pages.MeinPlanPage _plan;

    internal AppNavigationShell(MainPage overview, Pages.MeinPlanPage plan, Pages.AuswaertigeRednerPage externalSpeakers, Pages.VerwaltungPage management, Pages.VorsitzUndLeserPage duties, Pages.ExportListsPage lists, AppSettings settings)
    {
        _plan = plan;
        FlyoutBehavior = FlyoutBehavior.Disabled;

        var tabs = new TabBar();
#if IOS
        SetTabBarBackgroundColor(tabs, Colors.White);
        SetTabBarUnselectedColor(tabs, Colors.Black);
        SetTabBarTitleColor(tabs, Colors.Black);
        SetTabBarForegroundColor(tabs, Color.FromArgb("#0057B8"));
#endif
        tabs.Items.Add(CreateTab("Übersicht", "overview", overview, "ui_home.png"));
        tabs.Items.Add(CreateTab("Mein Plan", "mein-plan", plan, "ui_calendar.png"));
        tabs.Items.Add(CreateTab("Auswärts", "auswaertige-redner", externalSpeakers, "ui_away.png"));
        tabs.Items.Add(CreateTab("Listen", "listen-ausgeben", lists, "ui_list.png"));
        var dutiesTab = CreateTab("Vorsitz und Leser", "vorsitz-und-leser", duties, "ui_duties.png");
        dutiesTab.IsVisible = settings.MeetingDutiesEnabled;
        tabs.Items.Add(dutiesTab);
        tabs.Items.Add(CreateTab("Verwaltung", "verwaltung", management, "ui_manage.png"));
        Items.Add(tabs);
        settings.Changed += (_, _) => dutiesTab.IsVisible = settings.MeetingDutiesEnabled;
    }

    internal Task OpenPlanAsync(DateTime meeting)
    {
        _plan.FocusMeeting(meeting);
        return GoToAsync("//mein-plan");
    }

    private static ShellSection CreateTab(string title, string route, Page page, string icon)
    {
        var section = new ShellSection { Title = title, Icon = icon };
        section.Items.Add(new ShellContent
        {
            Title = title,
            Route = route,
            Icon = icon,
            Content = page
        });
        return section;
    }
}
