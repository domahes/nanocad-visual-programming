using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml.Linq;
using Graph.Core;

namespace Graph.Editing;

public sealed record TabularData(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    string SheetName = "Specification");

/// <summary>
/// Import/export of engineering tables and BIM specifications in CSV, JSON, and OpenXML XLSX.
/// Export enforces L2 policy: explicit user path approval and allowed-root confinement.
/// </summary>
public static class TableExchange
{
    public const int MaxFileBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly XNamespace NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace NsRelDoc = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace NsRelPkg = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace NsContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static TabularData FromGraphResult(GraphResult result)
    {
        result.RequireComplete("Спецификация BIM");
        if (result.HasUnmaterializedGeometry) throw new GraphException("Требуется материализация точной геометрии; неполная BIM-таблица запрещена.","geometry_kernel_required");
        var all = new List<object>();
        all.AddRange(result.Lines);
        all.AddRange(result.Circles);
        all.AddRange(result.Arcs);
        all.AddRange(result.Polylines);
        all.AddRange(result.Lines3D);
        all.AddRange(result.Polylines3D);
        all.AddRange(result.Boxes3D);
        all.AddRange(result.Extrusions3D);
        all.AddRange(result.Splines);
        all.AddRange(result.Arcs3D);
        all.AddRange(result.Solids3D);
        all.AddRange(result.Texts);
        all.AddRange(result.Dimensions);
        all.AddRange(result.Hatches);
        all.AddRange(result.Blocks);
        if (all.Count == 0)
            return new TabularData(new[] { "Category", "Mark", "Material", "Level", "Layer", "Count", "Length", "Volume" },
                Array.Empty<IReadOnlyList<string>>());
        return ParseJson(CoreTableOps.TableFromBim(all.AsReadOnly(), "spec"));
    }

    public static string ToJson(TabularData table) =>
        JsonSerializer.Serialize(new { columns = table.Columns, rows = table.Rows }, JsonOptions);

    public static TabularData ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("columns", out var colsEl) || colsEl.ValueKind != JsonValueKind.Array)
            throw new GraphException("Табличный JSON должен содержать массив columns.", "invalid_table");
        if (!root.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
            throw new GraphException("Табличный JSON должен содержать массив rows.", "invalid_table");
        var cols = colsEl.EnumerateArray().Select(c => c.ToString()).ToArray();
        var rows = new List<IReadOnlyList<string>>();
        foreach (var r in rowsEl.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Array)
                throw new GraphException("Каждая строка таблицы должна быть массивом.", "invalid_table");
            rows.Add(r.EnumerateArray().Select(v => v.ToString()).ToArray());
        }
        return new TabularData(cols, rows.AsReadOnly());
    }

    public static string ToCsv(TabularData table) => CoreTableOps.TableToCsv(ToJson(table), "csv");

    public static TabularData ParseCsv(string csv) => ParseJson(CoreTableOps.TableFromCsv(csv, "csv"));

    public static void WriteXlsx(TabularData table, Stream output)
    {
        string safeSheet = string.IsNullOrWhiteSpace(table.SheetName) ? "Specification" : table.SheetName;
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        WriteXml(zip, "[Content_Types].xml", new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(NsContentTypes + "Types",
                new XElement(NsContentTypes + "Default", new XAttribute("Extension", "rels"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(NsContentTypes + "Default", new XAttribute("Extension", "xml"),
                    new XAttribute("ContentType", "application/xml")),
                new XElement(NsContentTypes + "Override", new XAttribute("PartName", "/xl/workbook.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
                new XElement(NsContentTypes + "Override", new XAttribute("PartName", "/xl/worksheets/sheet1.xml"),
                    new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")))));

        WriteXml(zip, "_rels/.rels", new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(NsRelPkg + "Relationships",
                new XElement(NsRelPkg + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml")))));

        WriteXml(zip, "xl/workbook.xml", new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(NsMain + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", NsRelDoc),
                new XElement(NsMain + "sheets",
                    new XElement(NsMain + "sheet",
                        new XAttribute("name", safeSheet),
                        new XAttribute("sheetId", "1"),
                        new XAttribute(NsRelDoc + "id", "rId1"))))));

        WriteXml(zip, "xl/_rels/workbook.xml.rels", new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(NsRelPkg + "Relationships",
                new XElement(NsRelPkg + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", "worksheets/sheet1.xml")))));

        var sheetData = new XElement(NsMain + "sheetData");
        sheetData.Add(BuildRow(1, table.Columns, forceString: true));
        for (int r = 0; r < table.Rows.Count; r++)
            sheetData.Add(BuildRow(r + 2, table.Rows[r], forceString: false));

        WriteXml(zip, "xl/worksheets/sheet1.xml", new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(NsMain + "worksheet", sheetData)));
    }

    public static TabularData ReadXlsx(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var shared = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry != null)
        {
            using var s = ssEntry.Open();
            var doc = XDocument.Load(s);
            foreach (var si in doc.Descendants(NsMain + "si"))
                shared.Add(string.Concat(si.Descendants(NsMain + "t").Select(t => t.Value)));
        }

        var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new GraphException("В книге XLSX отсутствует xl/worksheets/sheet1.xml.", "invalid_table");
        using var sheetStream = sheetEntry.Open();
        var sheetDoc = XDocument.Load(sheetStream);

        var parsedRows = new List<List<string>>();
        foreach (var rowEl in sheetDoc.Descendants(NsMain + "row"))
        {
            var dict = new SortedDictionary<int, string>();
            int nextCol = 0;
            foreach (var cell in rowEl.Elements(NsMain + "c"))
            {
                string? refAttr = (string?)cell.Attribute("r");
                int colIdx = string.IsNullOrEmpty(refAttr) ? nextCol : ParseColumnIndex(refAttr);
                nextCol = colIdx + 1;

                string? typeAttr = (string?)cell.Attribute("t");
                string val;
                if (typeAttr == "s")
                {
                    int idx = int.Parse(cell.Element(NsMain + "v")?.Value ?? "0", CultureInfo.InvariantCulture);
                    val = idx >= 0 && idx < shared.Count ? shared[idx] : "";
                }
                else if (typeAttr == "inlineStr")
                {
                    val = string.Concat(cell.Descendants(NsMain + "t").Select(t => t.Value));
                }
                else
                {
                    val = cell.Element(NsMain + "v")?.Value ?? "";
                }
                dict[colIdx] = val;
            }
            if (dict.Count == 0) continue;
            int width = dict.Keys.Max() + 1;
            var arr = new string[width];
            for (int i = 0; i < width; i++) arr[i] = dict.TryGetValue(i, out string? v) ? v : "";
            parsedRows.Add(arr.ToList());
        }

        if (parsedRows.Count == 0)
            return new TabularData(Array.Empty<string>(), Array.Empty<IReadOnlyList<string>>());
        var cols = parsedRows[0].ToArray();
        var rows = parsedRows.Skip(1).Select(r => (IReadOnlyList<string>)r.ToArray()).ToArray();
        return new TabularData(cols, rows);
    }

    public static void Export(TabularData table, string path, IEnumerable<string> allowedRoots, bool userApprovedPath)
    {
        if (!userApprovedPath)
            throw new GraphException("Экспорт таблицы требует явного подтверждения пути пользователем (L2 / --approve).",
                "approval_required");
        string full = ValidatePath(path, allowedRoots, mustExist: false);
        string ext = Path.GetExtension(full).ToLowerInvariant();
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        switch (ext)
        {
            case ".csv":
                File.WriteAllText(full, ToCsv(table), new UTF8Encoding(true));
                break;
            case ".json":
                File.WriteAllText(full, ToJson(table), new UTF8Encoding(false));
                break;
            case ".xlsx":
                using (var fs = File.Create(full))
                    WriteXlsx(table, fs);
                break;
            default:
                throw new GraphException($"Неподдерживаемый формат таблицы «{ext}» (ожидается .csv, .json или .xlsx).",
                    "unsupported_format");
        }
    }

    public static TabularData Import(string path, IEnumerable<string> allowedRoots)
    {
        string full = ValidatePath(path, allowedRoots, mustExist: true);
        if (new FileInfo(full).Length > MaxFileBytes)
            throw new GraphException($"Файл таблицы превышает предел {MaxFileBytes / (1024 * 1024)} МиБ.", "file_too_large");
        string ext = Path.GetExtension(full).ToLowerInvariant();
        return ext switch
        {
            ".csv" => ParseCsv(File.ReadAllText(full, Encoding.UTF8)),
            ".json" => ParseJson(File.ReadAllText(full, Encoding.UTF8)),
            ".xlsx" => ReadXlsxFile(full),
            _ => throw new GraphException($"Неподдерживаемый формат таблицы «{ext}» (ожидается .csv, .json или .xlsx).",
                "unsupported_format")
        };
    }

    private static TabularData ReadXlsxFile(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadXlsx(fs);
    }

    private static string ValidatePath(string path, IEnumerable<string> allowedRoots, bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new GraphException("Укажите путь к файлу таблицы.", "invalid_arguments");
        string full = Path.GetFullPath(path);
        var roots = allowedRoots.Select(r => Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            .ToArray();
        if (roots.Length > 0 && !roots.Any(r =>
                full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, r, StringComparison.OrdinalIgnoreCase)))
            throw new GraphException($"Доступ к пути «{path}» запрещён политикой безопасности.", "access_denied");
        if (mustExist && !File.Exists(full))
            throw new GraphException($"Файл не найден: «{path}».", "file_not_found");
        return full;
    }

    private static XElement BuildRow(int rowNum, IReadOnlyList<string> values, bool forceString)
    {
        var row = new XElement(NsMain + "row", new XAttribute("r", rowNum));
        for (int c = 0; c < values.Count; c++)
        {
            string cellRef = ColumnName(c) + rowNum.ToString(CultureInfo.InvariantCulture);
            string raw = values[c] ?? "";
            if (!forceString && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && double.IsFinite(num))
            {
                row.Add(new XElement(NsMain + "c",
                    new XAttribute("r", cellRef),
                    new XElement(NsMain + "v", raw)));
            }
            else
            {
                row.Add(new XElement(NsMain + "c",
                    new XAttribute("r", cellRef),
                    new XAttribute("t", "inlineStr"),
                    new XElement(NsMain + "is", new XElement(NsMain + "t", raw))));
            }
        }
        return row;
    }

    private static void WriteXml(ZipArchive zip, string entryName, XDocument doc)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        doc.Save(writer, SaveOptions.DisableFormatting);
    }

    private static string ColumnName(int zeroBased)
    {
        int n = zeroBased;
        var sb = new StringBuilder();
        while (n >= 0)
        {
            sb.Insert(0, (char)('A' + (n % 26)));
            n = (n / 26) - 1;
        }
        return sb.ToString();
    }

    private static int ParseColumnIndex(string cellRef)
    {
        int idx = 0;
        for (int i = 0; i < cellRef.Length; i++)
        {
            char ch = cellRef[i];
            if (ch is >= 'A' and <= 'Z') idx = idx * 26 + (ch - 'A' + 1);
            else if (ch is >= 'a' and <= 'z') idx = idx * 26 + (ch - 'a' + 1);
            else break;
        }
        return Math.Max(0, idx - 1);
    }
}
