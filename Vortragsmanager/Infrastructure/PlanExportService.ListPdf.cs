namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class PlanExportService
{
    private static async Task<string> WriteListPdfAsync(string name, string title, IReadOnlyList<ExportSheet> sheets)
    {
        var path = Path.Combine(FileSystem.CacheDirectory, $"{name}-{Guid.NewGuid():N}.pdf");
        var bytes = await Task.Run(() => BuildListPdf(title, sheets));
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    internal static byte[] BuildListPdf(string title, IReadOnlyList<ExportSheet> sheets)
    {
        var pages = new List<byte[]>();
        using var stream = new MemoryStream();
        var y = 0;
        var pageStart = 0;
        foreach (var sheet in sheets)
        {
            var heading = sheets.Count > 1 ? $"{title} – {sheet.Name}" : title;
            StartPage();
            var first = sheet.SpeakerLayout?.SpeakerHeading ?? (sheet.Name == "Koordinatoren" ? 1 : 0);
            if (sheet.SpeakerLayout is { } layout)
            {
                for (var i = 0; i < first; i++)
                {
                    var row = sheet.Rows[i];
                    DrawRow([row.FirstOrDefault() ?? "", row.ElementAtOrDefault(2) ?? ""], [258, 257],
                        i == 0 || i == layout.MeetingHeading);
                }
            }

            var labels = sheet.Rows[first];
            int[] widths = labels.Length switch
            {
                3 => [194, 130, 191],
                5 => [50, 225, 85, 75, 80],
                _ => []
            };
            if (widths.Length > 0) DrawRow(labels, widths, true);
            var index = 0;
            foreach (var row in sheet.Rows.Skip(first + 1))
            {
                if (row.Length == 0) continue;
                if (widths.Length > 0)
                {
                    if (y - RowHeight(row, widths) < PageBottom)
                    {
                        StartPage();
                        DrawRow(labels, widths, true);
                    }
                    DrawRow(row, widths, false, index++ % 2 == 1);
                    continue;
                }

                // Wide records use two columns so addresses and notes retain a readable font size.
                var split = row.Length switch { 7 => 4, _ when sheet.Name == "Redner" => 8, _ => 9 };
                var fields = row.Length == 7
                    ? new[] { row[0], row[1] }
                    : new[] { string.Join(" · ", row.Take(3).Where(v => v.Length > 0)), "" };
                var details = new[] { Fields(row.Length == 7 ? 2 : 3, split), Fields(split, row.Length) };
                int[] columns = [258, 257];
                int[] banner = row.Length == 7 ? [95, 420] : [515];
                if (y - RowHeight(fields, banner, true) - RowHeight(details, columns) < PageBottom && y < pageStart)
                    StartPage();
                DrawRow(fields, banner, true);
                DrawRow(details, columns, false);
                y -= 5;

                string Fields(int start, int end) => string.Join("\n", Enumerable.Range(start, end - start)
                    .Where(i => row[i].Length > 0)
                    .Select(i => labels[i] == "Auswärts" ? row[i] : $"{labels[i]}: {row[i]}"));
            }
            if (sheet.Rows.Count == first + 1) Text("Keine Einträge", 46, y - 16, 9);
            pages.Add(stream.ToArray());

            void StartPage()
            {
                if (y != 0) pages.Add(stream.ToArray());
                stream.SetLength(0);
                WriteAscii(stream, "0.11 0.22 0.33 rg\n");
                var baseline = 798;
                foreach (var line in WrapPdfText(heading, 250).Take(3))
                {
                    Text(line, 40, baseline, 16, true);
                    baseline -= 20;
                }
                Text($"Stand {DateTime.Today:dd.MM.yyyy}     ·     Seite {pages.Count + 1}", 40, 28, 8);
                y = pageStart = baseline - 18;
            }

            void DrawRow(string[] cells, int[] sizes, bool bold, bool stripe = false)
            {
                var lines = sizes.Select((width, i) => WrapPdfText(cells.ElementAtOrDefault(i) ?? "",
                    bold ? (width - 12) * 8 / 10 : width - 12).ToArray()).ToArray();
                var count = lines.Max(cell => cell.Length);
                for (var offset = 0; offset < count;)
                {
                    var capacity = (y - PageBottom - 8) / LineHeight;
                    if (capacity < 1) { StartPage(); continue; }
                    var take = Math.Min(capacity, count - offset);
                    var height = take * LineHeight + 8;
                    if (bold || stripe)
                        WriteAscii(stream, $"{(bold ? "0.86 0.92 0.96" : "0.95 0.97 0.98")} rg 40 {y - height} 515 {height} re f\n");
                    WriteAscii(stream, "0.11 0.22 0.33 rg\n");
                    var x = 46;
                    for (var col = 0; col < sizes.Length; col++)
                    {
                        for (var line = 0; line < take && offset + line < lines[col].Length; line++)
                            Text(lines[col][offset + line], x, y - 13 - line * LineHeight, TextSize, bold);
                        x += sizes[col];
                    }
                    y -= height;
                    offset += take;
                }
            }
            y = 0;
        }
        return BuildPdf(pages.ToArray());

        static int RowHeight(string[] cells, int[] sizes, bool bold = false) =>
            sizes.Select((width, i) => WrapPdfText(cells.ElementAtOrDefault(i) ?? "",
                bold ? (width - 12) * 8 / 10 : width - 12).Count()).Max() * LineHeight + 8;

        void Text(string value, int x, int baseline, int size, bool bold = false)
        {
            WriteAscii(stream, $"BT /{(bold ? "F2" : "F1")} {size} Tf 1 0 0 1 {x} {baseline} Tm ");
            stream.Write(PdfLiteral(value));
            WriteAscii(stream, " Tj ET\n");
        }
    }
}
