namespace Vortragsmanager.Maui.Infrastructure;

internal static class PosterTemplate
{
    private const string NameKey = "PosterTemplateName";
    private static string TemplatePath => Path.Combine(FileSystem.AppDataDirectory, "Aushang-Vorlage.xlsx");

    internal static string Name => File.Exists(TemplatePath)
        ? Preferences.Default.Get(NameKey, "Eigene Excel-Vorlage") : "Standardvorlage";

    internal static FileResult? GetFile() => File.Exists(TemplatePath) ? new FileResult(TemplatePath) : null;

    internal static async Task SelectAsync()
    {
        var selected = await FilePicker.Default.PickAsync(new PickOptions
        {
            PickerTitle = "Excel-Vorlage für den Aushang auswählen",
            FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
            {
                [DevicePlatform.WinUI] = new[] { ".xlsx" },
                [DevicePlatform.Android] = new[] { "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
                [DevicePlatform.iOS] = new[] { "org.openxmlformats.spreadsheetml.sheet" }
            })
        });
        if (selected is null) return;
        var stagedPath = TemplatePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var source = await selected.OpenReadAsync())
            await using (var destination = File.Create(stagedPath))
                await source.CopyToAsync(destination);
            File.Move(stagedPath, TemplatePath, overwrite: true);
        }
        finally { File.Delete(stagedPath); }
        Preferences.Default.Set(NameKey, selected.FileName);
    }

    internal static void Reset()
    {
        File.Delete(TemplatePath);
        Preferences.Default.Remove(NameKey);
    }
}
