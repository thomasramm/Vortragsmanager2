using System.Globalization;

namespace Vortragsmanager.Maui.Infrastructure;

internal sealed record NewsItem(DateOnly Date, string Body);

internal static class News
{
    private const string Source = "https://raw.githubusercontent.com/thomasramm/Vortragsmanager2/refs/heads/main/news.md";
    private const string Key = "ConfirmedNewsDate";
    private const string Format = "yyyy-MM-dd";
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = 4 * 32768
    };

    internal static async Task<NewsItem?> LoadAsync()
    {
        try
        {
            var content = await Client.GetStringAsync(Source);
            return Parse(content, Preferences.Default.Get(Key, ""));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    internal static NewsItem? Parse(string content, string confirmed)
    {
        if (content.Length > 32768) return null;
        using var reader = new StringReader(content);
        if (!DateOnly.TryParseExact(reader.ReadLine()?.Trim(), Format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return null;
        if (DateOnly.TryParseExact(confirmed, Format, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var seen) && date <= seen) return null;
        var body = reader.ReadToEnd().Trim();
        return body.Length == 0 ? null : new(date, body);
    }

    internal static void Confirm(DateOnly date) =>
        Preferences.Default.Set(Key, date.ToString(Format, CultureInfo.InvariantCulture));
}
