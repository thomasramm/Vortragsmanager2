using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class NewsPage : RosterEditorPage
{
    internal NewsPage(NewsItem news) : base("Neuigkeiten zum Vortragsmanager")
    {
        var paragraphs = new VerticalStackLayout { Spacing = 12 };
        foreach (var line in news.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            paragraphs.Children.Add(FormatMarkdownLine(line));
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
}
