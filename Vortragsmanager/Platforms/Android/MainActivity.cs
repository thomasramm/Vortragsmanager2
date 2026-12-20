using Android.App;
using Android.Content;
using Android.Content.PM;

namespace Vortragsmanager.Maui;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private const int CreateBackupDocument = 8671;
    private TaskCompletionSource<Android.Net.Uri?>? _backupDestination;

    internal async Task<Android.Net.Uri?> PickBackupDestinationAsync(string suggestedName)
    {
        if (_backupDestination is not null) throw new InvalidOperationException("Eine Dateiauswahl ist bereits geöffnet.");
        _backupDestination = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var intent = new Intent(Intent.ActionCreateDocument);
            intent.AddCategory(Intent.CategoryOpenable);
            intent.SetType("application/vnd.sqlite3");
            intent.PutExtra(Intent.ExtraTitle, suggestedName);
            StartActivityForResult(intent, CreateBackupDocument);
            return await _backupDestination.Task;
        }
        catch (ActivityNotFoundException exception)
        {
            throw new InvalidOperationException("Die Android-Dateiauswahl ist nicht verfügbar.", exception);
        }
        finally { _backupDestination = null; }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == CreateBackupDocument)
            _backupDestination?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }

    protected override void OnDestroy()
    {
        _backupDestination?.TrySetResult(null);
        base.OnDestroy();
    }
}
