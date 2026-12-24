using Foundation;
using UIKit;

namespace Vortragsmanager.Maui;

internal static class IosDatabaseExport
{
    internal static async Task<bool> SaveAsync(string snapshotPath, string suggestedName)
    {
        var stagingDirectory = Path.Combine(FileSystem.CacheDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        var stagedFile = Path.Combine(stagingDirectory, suggestedName);
        try
        {
            await using (var source = File.OpenRead(snapshotPath))
            await using (var destination = File.Create(stagedFile))
                await source.CopyToAsync(destination);

            var presenter = Microsoft.Maui.ApplicationModel.Platform.GetCurrentUIViewController()
                ?? throw new InvalidOperationException("Das Fenster für die Dateiauswahl ist nicht verfügbar.");
            using var url = NSUrl.FromFilename(stagedFile);
            using var picker = new UIDocumentPickerViewController([url], true)
            {
                ModalInPresentation = true
            };
            var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            picker.DidPickDocumentAtUrls += (_, args) => saved.TrySetResult(args.Urls.Length > 0);
            picker.WasCancelled += (_, _) => saved.TrySetResult(false);
            presenter.PresentViewController(picker, true, null);
            return await saved.Task;
        }
        finally
        {
            File.Delete(stagedFile);
            Directory.Delete(stagingDirectory);
        }
    }
}
