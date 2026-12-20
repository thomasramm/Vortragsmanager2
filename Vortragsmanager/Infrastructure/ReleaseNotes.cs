using System.Text.RegularExpressions;

namespace Vortragsmanager.Maui.Infrastructure;

internal static class ReleaseNotes
{
    private const string Source = "https://raw.githubusercontent.com/thomasramm/Vortragsmanager/refs/heads/master/Changelog.md";
    private const string SeenVersionKey = "LastSeenAppRelease";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
    private static readonly Regex Heading = new(@"^#{1,6}\s+Version\s+(\d+(?:\.\d+){1,3})(?=\s|#|$).*", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    internal static async Task<ReleaseNotesUpdate?> GetUpdateAsync()
    {
        if (!Version.TryParse(AppInfo.Current.VersionString, out var current)) return null;
        current = Normalize(current);
        if (!Version.TryParse(Preferences.Default.Get(SeenVersionKey, ""), out var previous))
        {
            MarkSeen(current);
            return null;
        }

        previous = Normalize(previous);
        if (previous >= current) return null;
        var markdown = await Client.GetStringAsync(Source);
        var entries = ReadBetween(markdown, previous, current);
        return entries.Count == 0 ? null : new(previous, current, entries);
    }

    internal static void MarkSeen(Version version) => Preferences.Default.Set(SeenVersionKey, version.ToString());

    internal static async Task<IReadOnlyList<ReleaseNote>> GetHistoryAsync()
    {
        await using var stream = await FileSystem.OpenAppPackageFileAsync("Changelog.md");
        using var reader = new StreamReader(stream);
        var notes = ReadEntries(await reader.ReadToEndAsync());
        if (notes.Count == 0) throw new InvalidDataException("Das mitgelieferte Changelog enthält keine Versionseinträge.");
        return notes;
    }

    internal static IReadOnlyList<ReleaseNote> ReadBetween(string markdown, Version previous, Version current)
    {
        previous = Normalize(previous);
        current = Normalize(current);
        var notes = ReadEntries(markdown).Where(note => note.Version > previous && note.Version <= current).ToArray();
        // Ein Update kann vor den zugehörigen Einträgen auf GitHub bereitstehen.
        return notes.Any(note => note.Version == current) ? notes : [];
    }

    private static IReadOnlyList<ReleaseNote> ReadEntries(string markdown)
    {
        markdown = markdown.Replace("\r", "");
        var headings = Heading.Matches(markdown);
        var notes = new List<ReleaseNote>();
        for (var index = 0; index < headings.Count; index++)
        {
            var heading = headings[index];
            if (!Version.TryParse(heading.Groups[1].Value, out var parsed)) continue;
            var version = Normalize(parsed);

            var start = heading.Index + heading.Length;
            var end = index + 1 < headings.Count ? headings[index + 1].Index : markdown.Length;
            notes.Add(new(version, heading.Value.Trim('#', ' ', '\t'), markdown[start..end].Trim()));
        }

        return notes.OrderByDescending(note => note.Version).ToArray();
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}

internal sealed record ReleaseNote(Version Version, string Title, string Body);
internal sealed record ReleaseNotesUpdate(Version Previous, Version Current, IReadOnlyList<ReleaseNote> Entries);
