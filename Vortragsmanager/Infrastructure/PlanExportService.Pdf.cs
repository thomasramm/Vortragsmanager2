using System.Text;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class PlanExportService
{
    private const int PageTop = 760;
    private const int PageBottom = 54;
    private const int SectionHeader = 47;
    private const int LineHeight = 12;
    private const int LeftColumn = 50;
    private const int RightColumn = 308;
    private const int TextWidth = 232;
    private const int TextSize = 9;

    public async Task<string> CreatePdfAsync(int year, CancellationToken cancellationToken = default)
    {
        var weeks = await dashboard.GetYearPlanForPdfAsync(year, cancellationToken);
        if (weeks.Count == 0) throw new InvalidOperationException("Für dieses Jahr sind keine Planungsdaten vorhanden.");
        var path = Path.Combine(FileSystem.CacheDirectory, $"Vortragsplan-{year}-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, BuildPlanPdf(year, weeks, cancellationToken), cancellationToken);
        return path;
    }

    internal static byte[] BuildPlanPdf(int year, IReadOnlyList<UpcomingWeek> weeks, CancellationToken cancellationToken = default)
    {
        var pages = new List<List<PdfWeekSection>>();
        var page = new List<PdfWeekSection>();
        pages.Add(page);
        var remainingHeight = PageTop - PageBottom;
        var maximumLines = (remainingHeight - SectionHeader) / LineHeight;
        foreach (var week in weeks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var own = WrapPdfText(week.OwnPlan).ToArray();
            var away = WrapPdfText(week.ExternalPlan).ToArray();
            var length = Math.Max(own.Length, away.Length);
            for (var start = 0; start < length; start += maximumLines)
            {
                var count = Math.Min(maximumLines, length - start);
                var title = $"{week.MeetingDate}  ·  {week.WeekLabel}" + (start == 0 ? "" : "  ·  Fortsetzung");
                var height = SectionHeader + count * LineHeight;
                if (height > remainingHeight)
                {
                    page = [];
                    pages.Add(page);
                    remainingHeight = PageTop - PageBottom;
                }
                page.Add(new(title, own.Skip(start).Take(count).ToArray(), away.Skip(start).Take(count).ToArray(), height));
                remainingHeight -= height;
            }
        }

        return BuildPdf(pages.Select((sections, index) => DrawPdfPage(year, sections, index + 1, pages.Count)).ToArray());
    }

    private static byte[] DrawPdfPage(int year, IReadOnlyList<PdfWeekSection> sections, int pageNumber, int pageCount)
    {
        using var stream = new MemoryStream();
        WriteAscii(stream, "0.11 0.22 0.33 rg\n");
        Text($"Vortragsplan {year}", 40, 797, 23, bold: true);
        WriteAscii(stream, "0.31 0.39 0.45 rg\n");
        Text($"Erstellt am {DateTime.Today:dd.MM.yyyy}", 40, 779, 9);
        var top = PageTop;
        foreach (var section in sections)
        {
            WriteAscii(stream, $"0.91 0.94 0.97 rg 40 {top - 22} 515 22 re f\n");
            WriteAscii(stream, "0.11 0.22 0.33 rg\n");
            Text(section.Heading, LeftColumn, top - 15, 11, bold: true);
            Text("Mein Plan", LeftColumn, top - 36, 9, bold: true);
            Text("Auswärtige Termine meiner Redner", RightColumn, top - 36, 9, bold: true);
            WriteAscii(stream, $"0.81 0.85 0.88 RG 0.5 w 297 {top - 28} m 297 {top - section.Height + 7} l S\n");
            WriteAscii(stream, "0.13 0.18 0.22 rg\n");
            for (var index = 0; index < section.Own.Length; index++) Text(section.Own[index], LeftColumn, top - 49 - index * LineHeight, TextSize);
            for (var index = 0; index < section.Away.Length; index++) Text(section.Away[index], RightColumn, top - 49 - index * LineHeight, TextSize);
            top -= section.Height;
        }

        WriteAscii(stream, "0.81 0.85 0.88 RG 0.5 w 40 42 m 555 42 l S\n0.31 0.39 0.45 rg\n");
        Text($"Seite {pageNumber} von {pageCount}", 40, 27, 8);
        return stream.ToArray();

        void Text(string text, int x, int y, int size, bool bold = false)
        {
            WriteAscii(stream, $"BT /{(bold ? "F2" : "F1")} {size} Tf 1 0 0 1 {x} {y} Tm ");
            stream.Write(PdfLiteral(text));
            WriteAscii(stream, " Tj ET\n");
        }
    }

    private static IEnumerable<string> WrapPdfText(string value, int availableWidth = TextWidth)
    {
        foreach (var segment in value.Replace("\r", "").Split('\n'))
        {
            var remaining = segment.Replace('\t', ' ').Trim();
            if (remaining.Length == 0) { yield return ""; continue; }
            while (remaining.Length > 0)
            {
                var length = 0;
                var width = 0;
                while (length < remaining.Length && (width += HelveticaWidth(remaining[length]) * TextSize) <= availableWidth * 1000)
                    length++;
                if (length == remaining.Length) { yield return remaining; break; }
                var space = remaining.LastIndexOf(' ', length);
                var end = space > 0 ? space : length;
                yield return remaining[..end];
                remaining = remaining[end..].TrimStart();
            }
        }
    }

    private static int HelveticaWidth(char character)
    {
        // Helvetica, Breiten in Tausendsteln eines Gevierts. Akzentbuchstaben verwenden die Breite des Grundzeichens.
        var letter = character switch { 'ä' => 'a', 'ö' => 'o', 'ü' => 'u', 'Ä' => 'A', 'Ö' => 'O', 'Ü' => 'U', _ => character };
        const string upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        const string lower = "abcdefghijklmnopqrstuvwxyz";
        ReadOnlySpan<int> upperWidths = [667,667,722,722,667,611,778,722,278,500,667,556,833,722,778,667,778,722,667,611,722,667,944,667,667,611];
        ReadOnlySpan<int> lowerWidths = [556,556,500,556,556,278,556,556,222,222,500,222,833,556,556,556,556,333,500,278,556,500,722,500,500,500];
        if (upper.IndexOf(letter) is var a && a >= 0) return upperWidths[a];
        if (lower.IndexOf(letter) is var b && b >= 0) return lowerWidths[b];
        return letter switch
        {
            >= '0' and <= '9' or 'ß' => 556,
            ' ' or '.' or ',' or ':' or ';' or '·' or '/' or '\\' => 278,
            '(' or ')' or '-' or '[' or ']' => 333,
            '–' => 556,
            _ => 1000
        };
    }

    private static byte[] BuildPdf(byte[][] pages)
    {
        using var output = new MemoryStream();
        var offsets = new List<long> { 0 };
        WriteAscii(output, "%PDF-1.4\n% Vortragsmanager\n");
        var regularFontId = 3 + pages.Length * 2;
        var boldFontId = regularFontId + 1;
        WriteObject(output, 1, Ascii("<< /Type /Catalog /Pages 2 0 R >>\n"));
        var kids = string.Join(" ", Enumerable.Range(0, pages.Length).Select(index => $"{3 + index * 2} 0 R"));
        WriteObject(output, 2, Ascii($"<< /Type /Pages /Kids [{kids}] /Count {pages.Length} >>\n"));
        for (var index = 0; index < pages.Length; index++)
        {
            var pageId = 3 + index * 2;
            var contentId = pageId + 1;
            WriteObject(output, pageId, Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {regularFontId} 0 R /F2 {boldFontId} 0 R >> >> /Contents {contentId} 0 R >>\n"));
            var content = pages[index];
            using var body = new MemoryStream();
            WriteAscii(body, $"<< /Length {content.Length} >>\nstream\n"); body.Write(content); WriteAscii(body, "\nendstream\n");
            WriteObject(output, contentId, body.ToArray());
        }
        WriteObject(output, regularFontId, Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\n"));
        WriteObject(output, boldFontId, Ascii("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\n"));

        var xref = output.Position;
        var objectCount = boldFontId;
        WriteAscii(output, $"xref\n0 {objectCount + 1}\n0000000000 65535 f \n");
        for (var id = 1; id <= objectCount; id++) WriteAscii(output, $"{ObjectOffset(id):D10} 00000 n \n");
        WriteAscii(output, $"trailer\n<< /Size {objectCount + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF");
        return output.ToArray();

        long ObjectOffset(int id) => offsets[id];
        void WriteObject(Stream stream, int id, byte[] content)
        {
            while (offsets.Count <= id) offsets.Add(0);
            offsets[id] = stream.Position;
            WriteAscii(stream, $"{id} 0 obj\n"); stream.Write(content); WriteAscii(stream, "endobj\n");
        }
    }

    private static byte[] PdfLiteral(string value)
    {
        using var stream = new MemoryStream();
        stream.WriteByte((byte)'(');
        foreach (var character in value)
        {
            var code = character switch
            {
                >= ' ' and <= '~' or >= '\u00A0' and <= '\u00FF' => (byte)character,
                '€' => (byte)0x80, '‘' => (byte)0x91, '’' => (byte)0x92, '“' => (byte)0x93, '”' => (byte)0x94,
                '„' => (byte)0x84, '…' => (byte)0x85, '–' => (byte)0x96, '—' => (byte)0x97, '•' => (byte)0x95,
                _ => (byte)'?'
            };
            if (code is (byte)'(' or (byte)')' or (byte)'\\') stream.WriteByte((byte)'\\');
            stream.WriteByte(code);
        }
        stream.WriteByte((byte)')');
        return stream.ToArray();
    }

    private static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);
    private static void WriteAscii(Stream stream, string value) => stream.Write(Ascii(value));

    private sealed record PdfWeekSection(string Heading, string[] Own, string[] Away, int Height);
}
