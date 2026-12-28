using System.Text.RegularExpressions;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class NewsPage : RosterEditorPage
{
    private static readonly Regex Inline = new(@"\*\*(?<bold>[^*]+)\*\*|\[(?<title>[^\]]+)\]\((?<url>[^)]+)\)", RegexOptions.NonBacktracking);

    internal NewsPage(NewsItem news) : base("Neuigkeiten zum Vortragsmanager")
    {
        var paragraphs = new VerticalStackLayout { Spacing = 12 };
        foreach (var line in news.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            paragraphs.Children.Add(FormatLine(line));
        AddCard(Form, paragraphs);

        var footer = new VerticalStackLayout { Spacing = 4, Padding = new Thickness(24, 8) };
        var hide = Check(footer, "Nicht mehr anzeigen", false);
        footer.Children.Add(ActionButton("Schließen", async (_, _) => await Navigation.PopModalAsync(), true, "close"));
        ((Grid)Content).Add(footer, 0, 1);
        NavigatedFrom += (_, _) =>
        {
            if (hide.IsChecked) News.Confirm(news.Date);
        };
    }

    private Label FormatLine(string text)
    {
        var size = text.StartsWith("# ") ? 23 : text.StartsWith("## ") ? 18 : 15;
        if (size > 15) text = text.TrimStart('#', ' ');
        var formatted = new FormattedString();
        void Append(string value, bool bold = false, Uri? link = null)
        {
            if (value.Length == 0) return;
            var span = new Span
            {
                Text = value, FontSize = size,
                FontAttributes = bold || size > 15 ? FontAttributes.Bold : FontAttributes.None
            };
            if (link is not null)
            {
                span.TextColor = (Color)Application.Current!.Resources["Accent"];
                span.TextDecorations = TextDecorations.Underline;
                var tap = new TapGestureRecognizer();
                tap.Tapped += async (_, _) => await OpenLinkAsync(link);
                span.GestureRecognizers.Add(tap);
            }
            formatted.Spans.Add(span);
        }

        var start = 0;
        foreach (Match match in Inline.Matches(text))
        {
            Append(text[start..match.Index]);
            if (match.Groups["bold"].Success)
                Append(match.Groups["bold"].Value, bold: true);
            else if (Uri.TryCreate(match.Groups["url"].Value, UriKind.Absolute, out var uri)
                     && uri.Scheme is "https" or "mailto")
                Append(match.Groups["title"].Value, link: uri);
            else
                Append(match.Value);
            start = match.Index + match.Length;
        }
        Append(text[start..]);
        var label = Heading("", "BodyText");
        label.FormattedText = formatted;
        return label;
    }

    private async Task OpenLinkAsync(Uri uri)
    {
        try
        {
            if (await Launcher.Default.OpenAsync(uri)) return;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        await DisplayAlertAsync("Link konnte nicht geöffnet werden", uri.AbsoluteUri, "OK");
    }
}
