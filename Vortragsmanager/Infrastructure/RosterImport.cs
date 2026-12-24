using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace Vortragsmanager.Maui.Infrastructure;

internal static class RosterImport
{
    internal static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;

    internal static Dictionary<string, HashSet<int>> Read(Stream stream, string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var rows = extension switch
        {
            ".csv" => ReadCsv(stream),
            ".xlsx" => ReadExcel(stream),
            _ => throw new InvalidDataException("Wähle eine XLSX- oder CSV-Datei.")
        };
        var header = rows.FirstOrDefault(row => row.Any(value => !string.IsNullOrWhiteSpace(value))) ?? [];
        var name = Array.FindIndex(header, value => value.Trim().Equals("Name", StringComparison.OrdinalIgnoreCase)
            || value.Trim().Equals("Redner", StringComparison.OrdinalIgnoreCase));
        var talks = Array.FindIndex(header, value => value.Trim().Equals("Vorträge", StringComparison.OrdinalIgnoreCase)
            || value.Trim().Equals("Vortragsnummer", StringComparison.OrdinalIgnoreCase));
        if (name < 0 || talks < 0) throw new InvalidDataException("Die Kopfzeile muss die Spalten „Name“ und „Vorträge“ enthalten.");

        var result = new Dictionary<string, HashSet<int>>(NameComparer);
        foreach (var row in rows.Skip(Array.IndexOf(rows, header) + 1))
        {
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            var speaker = row.ElementAtOrDefault(name)?.Trim();
            if (string.IsNullOrWhiteSpace(speaker)) throw new InvalidDataException("Mindestens eine Datenzeile enthält keinen Namen.");
            if (extension == ".csv" && row.Length != header.Length)
                throw new InvalidDataException($"Die CSV-Zeile für „{speaker}“ hat eine andere Spaltenzahl als die Kopfzeile.");
            if (!result.TryGetValue(speaker, out var numbers)) result[speaker] = numbers = [];
            foreach (var value in (row.ElementAtOrDefault(talks) ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                    throw new InvalidDataException($"Ungültige Vortragsnummer bei {speaker}: {value}");
                numbers.Add(number);
            }
        }
        if (result.Count == 0) throw new InvalidDataException("Die Datei enthält keine Redner.");
        return result;
    }

    private static string[][] ReadCsv(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        buffer.Position = 0;
        string csv;
        try
        {
            using var decoder = new StreamReader(buffer, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            csv = decoder.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            csv = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(buffer.ToArray());
        }
        using var reader = new StringReader(csv);
        var firstLine = reader.ReadLine();
        while (firstLine is not null && string.IsNullOrWhiteSpace(firstLine)) firstLine = reader.ReadLine();
        var delimiter = firstLine?.Contains(';') == true ? ";" : firstLine?.Contains('\t') == true ? "\t" : ",";
        using var parser = new TextFieldParser(new StringReader(csv));
        parser.SetDelimiters(delimiter);
        var rows = new List<string[]>();
        try { while (!parser.EndOfData) rows.Add(parser.ReadFields() ?? []); }
        catch (MalformedLineException exception) { throw new InvalidDataException($"CSV-Zeile {exception.LineNumber} konnte nicht gelesen werden.", exception); }
        return rows.ToArray();
    }

    private static string[][] ReadExcel(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        XDocument Load(string path)
        {
            using var part = (archive.GetEntry(path) ?? throw new InvalidDataException("Die Excel-Datei ist unvollständig.")).Open();
            return XDocument.Load(part);
        }
        var workbook = Load("xl/workbook.xml").Root!;
        var ns = workbook.Name.Namespace;
        var sheet = workbook.Element(ns + "sheets")?.Elements(ns + "sheet").FirstOrDefault();
        var id = sheet?.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == "id")?.Value;
        var target = Load("xl/_rels/workbook.xml.rels").Root!.Elements()
            .FirstOrDefault(item => id is not null && (string?)item.Attribute("Id") == id)?.Attribute("Target")?.Value;
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidDataException("Die Excel-Datei enthält kein Arbeitsblatt.");
        var sheetPath = new Uri(new Uri("https://workbook.invalid/xl/workbook.xml"), target).AbsolutePath.TrimStart('/');
        var shared = archive.GetEntry("xl/sharedStrings.xml") is null ? [] :
            Load("xl/sharedStrings.xml").Root!.Elements().Select(Text).ToArray();
        var data = Load(sheetPath).Root!;
        ns = data.Name.Namespace;
        return (data.Element(ns + "sheetData")?.Elements(ns + "row") ?? []).Select(row =>
        {
            var values = new List<string>();
            foreach (var cell in row.Elements(ns + "c"))
            {
                var reference = (string?)cell.Attribute("r");
                var index = reference is null ? values.Count : reference.TakeWhile(char.IsAsciiLetterUpper)
                    .Aggregate(0, (column, letter) => column * 26 + letter - 'A' + 1) - 1;
                if (index < 0 || index >= 16384) throw new InvalidDataException("Ungültige Excel-Spaltenreferenz.");
                while (values.Count <= index) values.Add("");
                var value = (string?)cell.Element(ns + "v") ?? "";
                values[index] = (string?)cell.Attribute("t") switch
                {
                    "inlineStr" => Text(cell),
                    "s" => int.TryParse(value, out var key) && key >= 0 && key < shared.Length
                        ? shared[key] : throw new InvalidDataException("Ungültiger Excel-Textverweis."),
                    "e" => throw new InvalidDataException($"Excel-Zelle {reference} enthält einen Fehler."),
                    _ => value
                };
            }
            return values.ToArray();
        }).ToArray();

        static string Text(XElement item) => string.Concat(item.Descendants().Where(node => node.Name.LocalName == "t").Select(node => node.Value));
    }
}
