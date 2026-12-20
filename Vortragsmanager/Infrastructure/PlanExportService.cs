using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class PlanExportService(DashboardService dashboard)
{
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    public async Task<string> CreateExcelAsync(int year, CancellationToken cancellationToken = default)
    {
        var weeks = await dashboard.GetYearPlanAsync(year, cancellationToken);
        if (weeks.Count == 0) throw new InvalidOperationException("Für dieses Jahr sind keine Planungsdaten vorhanden.");
        var speakers = await dashboard.GetSpeakerExportListAsync(cancellationToken);
        var planRows = new List<string[]> { new[] { "Datum", "Kalenderwoche", "Mein Plan", "Auswärtige Redner" } };
        planRows.AddRange(weeks.Select(week => new[] { week.MeetingDate, week.WeekLabel, week.OwnPlan, week.ExternalPlan }));
        var speakerRows = new List<string[]> { new[] { "Redner", "Telefon", "Mobil", "Vorträge", "Hinweis" } };
        speakerRows.AddRange(speakers.Select(speaker => new[] { speaker.Name, speaker.Phone, speaker.Mobile, speaker.Talks, speaker.PublicInfo }));
        return WriteWorkbook($"Vortragsplan-{year}", new ExportSheet[] { new("Jahresplan", planRows, [28, 18, 52, 52]),
            new("Rednerliste", speakerRows, [30, 20, 20, 35, 60]) });
    }

    internal static string WriteWorkbook(string name, IReadOnlyList<ExportSheet> sheets)
    {
        const string worksheet = "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml";
        const string relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        XNamespace package = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string styleType = "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml";
        var printSpeakerList = sheets.Any(sheet => sheet.SpeakerLayout is not null);
        var parts = sheets.Select((sheet, index) => (Sheet: sheet, Id: index + 1)).ToArray();
        var path = Path.Combine(FileSystem.CacheDirectory, $"{name}-{Guid.NewGuid():N}.xlsx");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        AddXml(archive, "[Content_Types].xml", new XDocument(new XElement(ContentTypes + "Types",
            new XElement(ContentTypes + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ContentTypes + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(ContentTypes + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            printSpeakerList ? new XElement(ContentTypes + "Override", new XAttribute("PartName", "/xl/styles.xml"), new XAttribute("ContentType", styleType)) : null,
            parts.Select(part => new XElement(ContentTypes + "Override", new XAttribute("PartName", $"/xl/worksheets/sheet{part.Id}.xml"), new XAttribute("ContentType", worksheet))))));
        AddXml(archive, "_rels/.rels", new XDocument(new XElement(package + "Relationships",
            new XElement(package + "Relationship", new XAttribute("Id", "rId1"), new XAttribute("Type", relationship + "officeDocument"), new XAttribute("Target", "xl/workbook.xml")))));
        AddXml(archive, "xl/workbook.xml", new XDocument(new XElement(Spreadsheet + "workbook", new XAttribute(XNamespace.Xmlns + "r", OfficeRelationships),
            new XElement(Spreadsheet + "sheets", parts.Select(part => new XElement(Spreadsheet + "sheet", new XAttribute("name", part.Sheet.Name),
                new XAttribute("sheetId", part.Id), new XAttribute(OfficeRelationships + "id", $"rId{part.Id}")))))));
        AddXml(archive, "xl/_rels/workbook.xml.rels", new XDocument(new XElement(package + "Relationships",
            printSpeakerList ? new XElement(package + "Relationship", new XAttribute("Id", "rIdStyles"),
                new XAttribute("Type", relationship + "styles"), new XAttribute("Target", "styles.xml")) : null,
            parts.Select(part => new XElement(package + "Relationship", new XAttribute("Id", $"rId{part.Id}"),
                new XAttribute("Type", relationship + "worksheet"), new XAttribute("Target", $"worksheets/sheet{part.Id}.xml"))))));
        if (printSpeakerList) AddXml(archive, "xl/styles.xml", SpeakerListStyles());
        foreach (var part in parts)
            AddXml(archive, $"xl/worksheets/sheet{part.Id}.xml", BuildSheet(part.Sheet));
        return path;
    }

    private static XDocument BuildSheet(ExportSheet sheet)
    {
        var (rows, widths, layout) = (sheet.Rows, sheet.Widths, sheet.SpeakerLayout);
        var sheetData = new XElement(Spreadsheet + "sheetData");
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = new XElement(Spreadsheet + "row", new XAttribute("r", rowIndex + 1));
            for (var column = 0; column < rows[rowIndex].Length; column++)
            {
                var address = $"{(char)('A' + column)}{rowIndex + 1}";
                var cell = new XElement(Spreadsheet + "c", new XAttribute("r", address));
                if (layout is not null) cell.SetAttributeValue("s", layout.CellStyle(rowIndex));
                WriteInline(cell, rows[rowIndex][column] ?? "");
                row.Add(cell);
            }
            sheetData.Add(row);
        }

        var worksheet = new XElement(Spreadsheet + "worksheet",
            layout is null ? null : new XElement(Spreadsheet + "sheetPr", new XElement(Spreadsheet + "pageSetUpPr", new XAttribute("fitToPage", 1))),
            new XElement(Spreadsheet + "dimension", new XAttribute("ref", $"A1:{(char)('A' + widths.Length - 1)}{rows.Count}")),
            layout is null ? null : new XElement(Spreadsheet + "sheetViews", new XElement(Spreadsheet + "sheetView",
                new XAttribute("showGridLines", 0), new XAttribute("workbookViewId", 0))),
            new XElement(Spreadsheet + "cols", widths.Select((width, index) => new XElement(Spreadsheet + "col", new XAttribute("min", index + 1), new XAttribute("max", index + 1), new XAttribute("width", width), new XAttribute("customWidth", "1")))),
            sheetData,
            layout is null ? null : new XElement(Spreadsheet + "pageMargins", new XAttribute("left", 0.3), new XAttribute("right", 0.3),
                new XAttribute("top", 0.5), new XAttribute("bottom", 0.5), new XAttribute("header", 0.2), new XAttribute("footer", 0.2)),
            layout is null ? null : new XElement(Spreadsheet + "pageSetup", new XAttribute("paperSize", 9),
                new XAttribute("orientation", "portrait"), new XAttribute("fitToWidth", 1), new XAttribute("fitToHeight", 0)));
        return new XDocument(worksheet);
    }

    private static void AddXml(ZipArchive archive, string path, XDocument document)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        document.Save(writer);
    }

}
internal sealed record ExportSheet(string Name, IReadOnlyList<string[]> Rows, int[] Widths, SpeakerListLayout? SpeakerLayout = null);

internal sealed record SpeakerListLayout(int MeetingHeading, int SpeakerHeading, int SpeakerCount)
{
    internal int CellStyle(int index)
    {
        if (index == 0 || index == MeetingHeading || index == SpeakerHeading) return 1;
        return index > SpeakerHeading && index <= SpeakerHeading + SpeakerCount ? 2 : 3;
    }
}
