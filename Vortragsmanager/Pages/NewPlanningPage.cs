using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class NewPlanningPage : RosterEditorPage
{
    internal NewPlanningPage(LegacyDatabaseImporter database, LanSyncService synchronization, Func<Task> openPlan)
        : base("Neue Planung starten")
    {
        Form.Children.Add(Heading("Wann findet der öffentliche Vortrag in deiner Versammlung statt?", "BodyText"));
        var fields = new VerticalStackLayout { Spacing = 8 };
        var name = TextInput(fields, "Name der eigenen Versammlung", "");
        var day = Field(fields, "Wochentag", new Picker { ItemsSource = CongregationEditorPage.Days, SelectedIndex = 0 });
        var time = Field(fields, "Uhrzeit", new TimePicker { Time = TimeSpan.FromHours(10) });
        AddCard(Form, fields);
        AddSaveActions("Planung erstellen", async () =>
        {
            if (day.SelectedIndex < 0 || time.Time is not { } meetingTime)
                throw new InvalidOperationException("Wähle den Wochentag und die Uhrzeit der Zusammenkunft.");
            await synchronization.RunDatabaseMaintenanceAsync(() =>
                database.CreateAsync(Value(name), (DayOfWeek)day.SelectedIndex, meetingTime, DeviceInfo.Current.Name));
            return true;
        }, openPlan);
    }
}
