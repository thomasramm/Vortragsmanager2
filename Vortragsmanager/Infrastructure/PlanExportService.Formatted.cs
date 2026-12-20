using System.IO.Compression;
using System.Xml.Linq;

namespace Vortragsmanager.Maui.Infrastructure;

public sealed partial class PlanExportService
{
    private static async Task<string> WriteStandardPosterAsync(string congregation, IReadOnlyList<PosterWeek> weeks,
        IReadOnlyList<string[]> values)
    {
        var path = Path.Combine(FileSystem.CacheDirectory, $"Aushang-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using (var template = await FileSystem.OpenAppPackageFileAsync("StandardAushang.xlsx"))
            await using (var copy = File.Create(path))
                await template.CopyToAsync(copy);

            using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
            var entry = archive.GetEntry("xl/worksheets/sheet1.xml")
                ?? throw new InvalidDataException("Das Tabellenblatt der Standardvorlage fehlt.");
            var document = ReadPart(entry);
            var sheet = document.Root!;
            var data = sheet.Element(Spreadsheet + "sheetData")!;
            var prototypes = data.Elements(Spreadsheet + "row").Take(3).ToArray();
            data.RemoveNodes();
            var merges = sheet.Element(Spreadsheet + "mergeCells")!;
            merges.RemoveNodes();
            for (var index = 0; index < weeks.Count; index++)
            {
                var number = index * 4 + 1;
                var rows = prototypes.Select((prototype, offset) =>
                {
                    var row = new XElement(prototype);
                    row.SetAttributeValue("r", number + offset);
                    foreach (var cell in row.Elements(Spreadsheet + "c"))
                        cell.SetAttributeValue("r", ((string)cell.Attribute("r")!)[0] + (number + offset).ToString());
                    data.Add(row);
                    return row.Elements(Spreadsheet + "c").ToArray();
                }).ToArray();
                var rowValues = values[index];
                var date = rows[0][0];
                date.SetAttributeValue("t", null);
                date.SetElementValue(Spreadsheet + "v", (int)weeks[index].Date.ToOADate());
                WriteInline(rows[0][1], rowValues[1]);
                WriteInline(rows[0][4], rowValues[4].Length == 0 ? "" : "Vorsitz");
                WriteInline(rows[0][5], rowValues[4]);
                WriteInline(rows[1][2], rowValues[2]);
                WriteInline(rows[1][3], rowValues[3]);
                WriteInline(rows[1][4], rowValues[5].Length == 0 ? "" : "Leser");
                WriteInline(rows[1][5], rowValues[5]);
                WriteInline(rows[2][1], rowValues[6]);
                merges.Add(new XElement(Spreadsheet + "mergeCell", new XAttribute("ref", $"B{number + 2}:F{number + 2}")));
            }
            merges.SetAttributeValue("count", weeks.Count);
            sheet.Element(Spreadsheet + "dimension")?.SetAttributeValue("ref", $"A1:F{weeks.Count * 4 - 1}");
            var heading = congregation.Length == 0 ? "Öffentliche Vorträge" : $"Öffentliche Vorträge der Versammlung {congregation}";
            sheet.Element(Spreadsheet + "headerFooter")?.SetElementValue(Spreadsheet + "oddHeader",
                "&C&\"Tahoma,Bold\"&18" + heading.Replace("&", "&&"));
            entry.Delete();
            AddXml(archive, "xl/worksheets/sheet1.xml", document);

            // Die Beispielwerte der Vorlage werden durch die Daten des aktuellen Aushangs ersetzt.
            archive.GetEntry("xl/sharedStrings.xml")?.Delete();
            AddXml(archive, "xl/sharedStrings.xml", new XDocument(new XElement(Spreadsheet + "sst",
                new XAttribute("count", 0), new XAttribute("uniqueCount", 0))));
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    private static void WriteInline(XElement cell, string text)
    {
        cell.SetAttributeValue("t", "inlineStr");
        cell.Elements().Where(element => element.Name == Spreadsheet + "v" || element.Name == Spreadsheet + "is").Remove();
        cell.Add(new XElement(Spreadsheet + "is",
            new XElement(Spreadsheet + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
    }

    private static XDocument SpeakerListStyles() => XDocument.Parse("""
        <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
          <fonts count="2">
            <font><sz val="11"/><name val="Calibri"/></font>
            <font><b/><sz val="11"/><name val="Calibri"/></font>
          </fonts>
          <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
          <borders count="2"><border/><border><top style="dotted"><color rgb="FF737373"/></top></border></borders>
          <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
          <cellXfs count="4">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
            <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1" applyAlignment="1">
              <alignment vertical="top" wrapText="1"/>
            </xf>
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1">
              <alignment vertical="top" wrapText="1"/>
            </xf>
          </cellXfs>
          <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
        </styleSheet>
        """);
}
