using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class PlanExportService
{
    private static readonly Regex PosterField = new(@"\{(Datum|Thema|Name|Versammlung|Vorsitz|Leser|Auswärts(?:_Name|_Ort|_Nr)?)_(\d{2})\}");

    internal async Task<string> CreateListAsync(ExportKind kind, int year, DateTime start, int count,
        FileResult? template, MeetingDutyService duties, bool pdf)
    {
        if (kind != ExportKind.Poster)
        {
            var sheets = await dashboard.GetExportSheetsAsync(kind, year);
            var name = kind == ExportKind.Data ? "Datenexport" : kind == ExportKind.Speakers ? "Rednerdaten" : sheets[0].Name;
            if (pdf) return await WriteListPdfAsync(name, kind == ExportKind.Talks ? name : $"{name} {year}", sheets);
            return WriteWorkbook(name, sheets);
        }

        var (congregation, weeks) = await dashboard.GetPosterWeeksAsync(start, count);
        var assignments = new Dictionary<int, DutyNames>();
        foreach (var dateYear in weeks.Select(week => week.Date.Year).Distinct())
            foreach (var item in await duties.GetAssignedNamesAsync(dateYear))
                assignments[item.Key] = item.Value;

        string[] headings = ["Datum", "Thema", "Name", "Versammlung", "Vorsitz", "Leser", "Auswärts"];
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var rows = new List<string[]>();
        for (var index = 0; index < weeks.Length; index++)
        {
            var week = weeks[index];
            var duty = assignments.GetValueOrDefault(week.Key);
            var away = string.Join(", ", week.Away.Select(row => $"{row[0]} in {row[1]}"));
            var row = new[]
            {
                week.Date.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("de-DE")),
                week.Incoming.Count == 0 ? "Planung noch offen" : JoinColumn(week.Incoming, 0),
                JoinColumn(week.Incoming, 1), JoinColumn(week.Incoming, 2),
                duty?.Chair ?? "", duty?.Reader ?? "", away.Length == 0 ? "" : $"Redner auswärts: {away}"
            };
            rows.Add(row);
            for (var column = 0; column < headings.Length; column++)
                values[$"{headings[column]}_{index + 1:00}"] = row[column];
            values[$"Auswärts_Name_{index + 1:00}"] = JoinColumn(week.Away, 0);
            values[$"Auswärts_Ort_{index + 1:00}"] = JoinColumn(week.Away, 1);
            values[$"Auswärts_Nr_{index + 1:00}"] = string.Join(", ", week.Away.Select(row => $"{row[0]} in {row[1]} ({row[2]})"));
        }

        if (pdf)
        {
            rows.Insert(0, headings);
            return await WriteListPdfAsync("Aushang", $"Aushang – {congregation}", [new ExportSheet("Aushang", rows, [])]);
        }
        if (template is null) return await WriteStandardPosterAsync(congregation, weeks, rows);
        return await FillPosterTemplateAsync(template, values);
    }

    private static string JoinColumn(IReadOnlyList<string[]> rows, int column) =>
        string.Join(", ", rows.Select(row => row[column]).Where(value => value.Length > 0));

    private static async Task<string> FillPosterTemplateAsync(FileResult template, Dictionary<string, string> values)
    {
        var path = Path.Combine(FileSystem.CacheDirectory, $"Aushang-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using (var source = await template.OpenReadAsync())
            await using (var copy = File.Create(path))
                await source.CopyToAsync(copy);
            using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
            var shared = archive.GetEntry("xl/sharedStrings.xml");
            var strings = shared is null ? [] : ReadPart(shared).Root!.Elements(Spreadsheet + "si").Select(CellText).ToArray();
            var worksheets = archive.Entries.Where(entry => entry.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)
                && entry.FullName.Count(character => character == '/') == 2 && entry.FullName.EndsWith(".xml", StringComparison.Ordinal)).ToArray();
            var dateStyles = ReadDateStyles(archive.GetEntry("xl/styles.xml"));
            var workbook = archive.GetEntry("xl/workbook.xml");
            var date1904 = workbook is not null && ((string?)ReadPart(workbook).Root?.Element(Spreadsheet + "workbookPr")?.Attribute("date1904")) is "1" or "true";
            var found = false;
            foreach (var entry in worksheets)
            {
                var document = ReadPart(entry);
                var changed = false;
                foreach (var cell in document.Descendants(Spreadsheet + "c"))
                {
                    if (cell.Element(Spreadsheet + "f") is not null) continue;
                    var value = (string?)cell.Attribute("t") switch
                    {
                        "s" when int.TryParse(cell.Element(Spreadsheet + "v")?.Value, out var index)
                            && index >= 0 && index < strings.Length => strings[index],
                        "inlineStr" => CellText(cell),
                        _ => ""
                    };
                    if (!PosterField.IsMatch(value)) continue;
                    var replacement = PosterField.Replace(value, match => values.GetValueOrDefault($"{match.Groups[1].Value}_{match.Groups[2].Value}", ""));
                    cell.Elements().Where(element => element.Name == Spreadsheet + "v" || element.Name == Spreadsheet + "is").Remove();
                    if (Regex.IsMatch(value, @"^\{Datum_\d{2}\}$") &&
                        int.TryParse((string?)cell.Attribute("s"), out var style) && dateStyles.Contains(style) &&
                        DateTime.TryParseExact(replacement, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        var serial = date1904 ? (date - new DateTime(1904, 1, 1)).Days :
                            (date - new DateTime(1899, 12, 31)).Days + (date >= new DateTime(1900, 3, 1) ? 1 : 0);
                        cell.SetAttributeValue("t", null);
                        cell.AddFirst(new XElement(Spreadsheet + "v", serial));
                    }
                    else
                    {
                        cell.SetAttributeValue("t", "inlineStr");
                        cell.AddFirst(new XElement(Spreadsheet + "is",
                            new XElement(Spreadsheet + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), replacement)));
                    }
                    changed = true;
                }

                if (!changed) continue;
                found = true;
                var name = entry.FullName;
                entry.Delete();
                AddXml(archive, name, document);
            }
            if (!found) throw new InvalidDataException("Die Excel-Datei enthält keine Aushang-Platzhalter wie {Datum_01} oder {Thema_01}.");
            return path;
        }
        catch (System.Xml.XmlException exception)
        {
            File.Delete(path);
            throw new InvalidDataException("Die ausgewählte Excel-Vorlage ist beschädigt.", exception);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private static HashSet<int> ReadDateStyles(ZipArchiveEntry? part)
    {
        if (part is null) return [];
        var root = ReadPart(part).Root;
        if (root is null) return [];
        var formats = root.Element(Spreadsheet + "numFmts")?.Elements(Spreadsheet + "numFmt")
            .Where(format => Regex.IsMatch(Regex.Replace((string?)format.Attribute("formatCode") ?? "",
                "\"[^\"]*\"|\\\\.|\\[[^\\]]*\\]", ""), "[dy]", RegexOptions.IgnoreCase))
            .Select(format => (int?)format.Attribute("numFmtId")).ToHashSet() ?? [];
        return root.Element(Spreadsheet + "cellXfs")?.Elements(Spreadsheet + "xf")
            .Select((style, index) => (Format: (int?)style.Attribute("numFmtId"), Index: index))
            .Where(style => style.Format is >= 14 and <= 22 or >= 27 and <= 36 or >= 50 and <= 58 || formats.Contains(style.Format))
            .Select(style => style.Index).ToHashSet() ?? [];
    }

    private static XDocument ReadPart(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static string CellText(XElement element) =>
        string.Concat(element.Descendants(Spreadsheet + "t").Where(text => text.Parent?.Name != Spreadsheet + "rPh").Select(text => text.Value));
}
