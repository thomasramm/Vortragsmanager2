using Microsoft.Maui.Layouts;
using Vortragsmanager.Maui.Infrastructure;

namespace Vortragsmanager.Maui.Pages;

internal sealed class MailTemplatesPage : RosterEditorPage
{
    public MailTemplatesPage(LegacyDatabaseImporter database, Dictionary<int, string> saved) : base("Vorlagen")
    {
        var drafts = MailTemplates.All.ToDictionary(template => template.Id,
            template => MailTemplates.Resolve(template.Id, saved.GetValueOrDefault(template.Id)));
        Form.Children.Add(Heading("Mailvorlagen"));
        var picker = Field(Form, "Mailvorlage", new Picker { ItemsSource = MailTemplates.All.Select(template => template.Name).ToArray() });
        var fields = new FlexLayout { Wrap = FlexWrap.Wrap };
        Form.Children.Add(fields);
        var editor = Notes(Form, "Mailtext", "");
        var active = MailTemplates.All[0];
        picker.SelectedIndexChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            drafts[active.Id] = editor.Text ?? "";
            active = MailTemplates.All[picker.SelectedIndex];
            editor.Text = drafts[active.Id];
            fields.Children.Clear();
            foreach (var field in active.Fields)
            {
                var button = ActionButton(field, (_, _) =>
                {
                    var text = editor.Text ?? "";
                    var start = Math.Clamp(editor.CursorPosition, 0, text.Length);
                    var length = Math.Clamp(editor.SelectionLength, 0, text.Length - start);
                    editor.Text = text.Remove(start, length).Insert(start, field);
                    editor.Focus();
                    editor.CursorPosition = start + field.Length;
                    editor.SelectionLength = 0;
                });
                button.Margin = new Thickness(0, 0, 6, 4);
                SemanticProperties.SetHint(button, "Fügt den Platzhalter in den Mailtext ein");
                fields.Children.Add(button);
            }
            fields.IsVisible = fields.Children.Count > 0;
        };
        editor.Text = drafts[active.Id];
        picker.SelectedIndex = 0;
        Form.Children.Add(ActionButton("Standardtext wiederherstellen", icon: "undo", handler: (_, _) => editor.Text = active.DefaultText));
        var poster = new VerticalStackLayout { Spacing = 6, Children = { Heading("Aushangvorlage") } };
        var template = Heading(PosterTemplate.Name, "BodyText");
        poster.Children.Add(template);
        poster.Children.Add(ActionButton("Excel-Vorlage auswählen", icon: "table", handler: async (_, _) => await RunPageOperationAsync(async () =>
        {
            await PosterTemplate.SelectAsync();
            template.Text = PosterTemplate.Name;
        }, "Vorlage konnte nicht übernommen werden")));
        poster.Children.Add(ActionButton("Standardvorlage verwenden", icon: "undo", handler: async (_, _) => await RunPageOperationAsync(() =>
        {
            PosterTemplate.Reset();
            template.Text = PosterTemplate.Name;
            return Task.CompletedTask;
        }, "Vorlage konnte nicht zurückgesetzt werden")));
        poster.Children.Add(Heading("Eigene XLSX-Vorlagen verwenden Platzhalter wie {Datum_01}, {Thema_01} und {Name_01}. Die Auswahl wird sofort gespeichert.", "BodyText"));
        AddCard(Form, poster);
        AddSaveActions("Mailvorlagen speichern", async () =>
        {
            drafts[active.Id] = editor.Text ?? "";
            var changed = drafts.Where(pair => pair.Value != MailTemplates.Resolve(pair.Key, saved.GetValueOrDefault(pair.Key)))
                .ToDictionary();
            if (changed.Any(pair => pair.Key != 100 && string.IsNullOrWhiteSpace(pair.Value)))
                throw new InvalidOperationException("Gib einen Mailtext ein oder stelle den Standardtext wieder her.");
            if (changed.Count > 0) await MailTemplates.SaveAsync(database, changed);
            return true;
        }, () => Task.CompletedTask);
    }
}
