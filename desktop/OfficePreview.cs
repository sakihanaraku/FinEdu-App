using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace FinEduApp;

/// <summary>
/// Dependency-free Office preview component: reads OpenXML Word / Excel / PowerPoint packages
/// (and CSV/TSV) directly and converts them into Markdown tables/headings so the drawer's
/// MarkdownView renders them with the app's typography. Legacy binary .doc/.xls/.ppt files are
/// reported as unsupported and open with the system default program instead.
/// </summary>
internal static class OfficePreview
{
    private const int MaxChars = 200_000;
    private const int MaxSheetRows = 150;
    private const int MaxSheetColumns = 12;
    private const int MaxTableColumns = 10;
    private const int MaxSlides = 60;

    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static bool IsModernOffice(string extension) =>
        extension is ".docx" or ".xlsx" or ".pptx";

    public static bool IsLegacyOffice(string extension) =>
        extension is ".doc" or ".xls" or ".ppt";

    public static string KindLabel(string extension) => extension switch
    {
        ".docx" or ".doc" => "Word 文档",
        ".xlsx" or ".xls" => "Excel 表格",
        ".pptx" or ".ppt" => "PowerPoint 演示文稿",
        ".csv" or ".tsv" => "表格文本",
        _ => "Office 文档",
    };

    public static string Render(string path, out string summary)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var text = ext switch
        {
            ".docx" => DocxToMarkdown(path, out summary),
            ".xlsx" => XlsxToMarkdown(path, out summary),
            ".pptx" => PptxToMarkdown(path, out summary),
            ".csv" => DelimitedToMarkdown(path, ',', out summary),
            ".tsv" => DelimitedToMarkdown(path, '\t', out summary),
            _ => throw new NotSupportedException("不支持预览的 Office 格式：" + ext),
        };
        if (text.Length > MaxChars)
        {
            text = text[..MaxChars] + "\n\n…（内容较长，预览已截断）";
            summary += " · 已截断";
        }
        return text;
    }

    // ---------------------------------------------------------------- Word (.docx)

    public static string DocxToMarkdown(string path, out string summary)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("不是有效的 Word 文档（缺少 word/document.xml）。");
        var styleNames = ReadWordStyleNames(archive);
        XDocument doc;
        using (var stream = entry.Open()) doc = XDocument.Load(stream);
        var body = doc.Root?.Element(W + "body") ?? throw new InvalidDataException("Word 文档缺少正文。");

        var blocks = new List<string>();
        var paragraphs = 0;
        var tables = 0;
        foreach (var element in BodyElements(body))
        {
            if (element.Name == W + "p")
            {
                var rendered = RenderWordParagraph(element, styleNames);
                if (rendered.Length > 0) paragraphs++;
                blocks.Add(rendered);
            }
            else if (element.Name == W + "tbl")
            {
                var table = RenderWordTable(element, styleNames);
                if (table.Length > 0)
                {
                    tables++;
                    blocks.Add(table);
                }
            }
        }
        var markdown = CollapseBlankLines(string.Join("\n\n", blocks));
        summary = $"Word 文档 · {paragraphs} 段 · {tables} 个表格";
        return markdown.Length == 0 ? "（文档没有可预览的文字内容）" : markdown;
    }

    private static IEnumerable<XElement> BodyElements(XElement container)
    {
        foreach (var child in container.Elements())
        {
            if (child.Name == W + "p" || child.Name == W + "tbl")
            {
                yield return child;
            }
            else if (child.Name == W + "sdt")
            {
                var content = child.Element(W + "sdtContent");
                if (content == null) continue;
                foreach (var nested in BodyElements(content)) yield return nested;
            }
        }
    }

    private static Dictionary<string, string> ReadWordStyleNames(ZipArchive archive)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var entry = archive.GetEntry("word/styles.xml");
        if (entry == null) return map;
        try
        {
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            foreach (var style in doc.Descendants(W + "style"))
            {
                var id = style.Attribute(W + "styleId")?.Value;
                var name = style.Element(W + "name")?.Attribute(W + "val")?.Value;
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name)) map[id] = name;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException) { }
        return map;
    }

    private static string RenderWordParagraph(XElement p, Dictionary<string, string> styleNames)
    {
        var pPr = p.Element(W + "pPr");
        var styleId = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? "";
        var outlineLevel = ParseInt(pPr?.Element(W + "outlineLvl")?.Attribute(W + "val")?.Value, -1);
        var isList = pPr?.Element(W + "numPr") != null;
        var indentLevel = Math.Clamp(ParseInt(pPr?.Element(W + "numPr")?.Element(W + "ilvl")?.Attribute(W + "val")?.Value, 0), 0, 4);
        var headingLevel = HeadingLevel(styleId, styleNames, outlineLevel);

        var text = new StringBuilder();
        AppendWordInline(p, text);
        var line = text.ToString().Trim();
        if (line.Length == 0) return "";
        if (headingLevel > 0) return new string('#', headingLevel) + " " + line.Replace("\n", " ");
        if (isList) return new string(' ', indentLevel * 2) + "- " + line.Replace("\n", " ");
        return line;
    }

    private static int HeadingLevel(string styleId, Dictionary<string, string> styleNames, int outlineLevel)
    {
        if (outlineLevel >= 0 && outlineLevel <= 4) return outlineLevel + 1;
        var name = styleNames.TryGetValue(styleId, out var mapped) ? mapped : styleId;
        var lower = name.ToLowerInvariant();
        if (lower == "title" || lower == "标题") return 1;
        if (lower.StartsWith("heading", StringComparison.Ordinal) || lower.StartsWith("标题", StringComparison.Ordinal))
        {
            var digits = new string(lower.Where(char.IsDigit).ToArray());
            if (digits.Length > 0) return Math.Clamp(int.Parse(digits), 1, 4);
        }
        if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(styleId.Where(char.IsDigit).ToArray());
            if (digits.Length > 0) return Math.Clamp(int.Parse(digits), 1, 4);
        }
        return 0;
    }

    private static void AppendWordInline(XElement container, StringBuilder sb)
    {
        foreach (var node in container.Elements())
        {
            if (node.Name == W + "r")
            {
                AppendWordRun(node, sb);
            }
            else if (node.Name == W + "hyperlink" || node.Name == W + "ins" || node.Name == W + "smartTag" || node.Name == W + "sdt")
            {
                AppendWordInline(node.Name == W + "sdt" ? node.Element(W + "sdtContent") ?? node : node, sb);
            }
            else if (node.Name == W + "sdtContent")
            {
                AppendWordInline(node, sb);
            }
        }
    }

    private static void AppendWordRun(XElement run, StringBuilder sb)
    {
        var rPr = run.Element(W + "rPr");
        var bold = IsOn(rPr?.Element(W + "b"));
        var italic = IsOn(rPr?.Element(W + "i"));
        var piece = new StringBuilder();
        var hasImage = false;
        foreach (var child in run.Elements())
        {
            if (child.Name == W + "t") piece.Append(child.Value);
            else if (child.Name == W + "tab") piece.Append(" ");
            else if (child.Name == W + "br" || child.Name == W + "cr") piece.Append('\n');
            else if (child.Name == W + "drawing" || child.Name == W + "pict") hasImage = true;
        }
        var text = piece.ToString();
        if (text.Length > 0)
        {
            if (bold && italic) sb.Append("***").Append(text).Append("***");
            else if (bold) sb.Append("**").Append(text).Append("**");
            else if (italic) sb.Append('*').Append(text).Append('*');
            else sb.Append(text);
        }
        if (hasImage) sb.Append("（图片）");
    }

    private static bool IsOn(XElement? property)
    {
        if (property == null) return false;
        var value = property.Attribute(W + "val")?.Value;
        return value is null || (value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    private static string RenderWordTable(XElement table, Dictionary<string, string> styleNames)
    {
        var rows = new List<List<string>>();
        foreach (var tr in table.Elements(W + "tr"))
        {
            var cells = new List<string>();
            foreach (var tc in tr.Elements(W + "tc"))
            {
                var parts = new List<string>();
                foreach (var p in tc.Elements(W + "p"))
                {
                    var line = new StringBuilder();
                    AppendWordInline(p, line);
                    var clean = line.ToString().Trim();
                    if (clean.Length > 0) parts.Add(clean);
                }
                cells.Add(EscapeCell(string.Join(" ", parts)));
            }
            if (cells.Count > 0) rows.Add(cells);
        }
        if (rows.Count == 0) return "";
        var columns = Math.Min(MaxTableColumns, rows.Max(r => r.Count));
        if (columns == 0) return "";
        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Take(columns).Concat(Enumerable.Repeat("", Math.Max(0, columns - rows[r].Count)));
            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
            if (r == 0) sb.Append('|').Append(string.Join("|", Enumerable.Repeat(" --- ", columns))).Append("|\n");
        }
        return sb.ToString().TrimEnd();
    }

    // ---------------------------------------------------------------- Excel (.xlsx) & CSV

    public static string XlsxToMarkdown(string path, out string summary)
    {
        using var archive = ZipFile.OpenRead(path);
        var shared = ReadSharedStrings(archive);
        var sheets = ReadSheetTargets(archive);
        var sb = new StringBuilder();
        var shown = 0;
        foreach (var (name, target) in sheets)
        {
            var entry = archive.GetEntry(target) ?? FindSheetEntry(archive, target);
            if (entry == null) continue;
            XDocument sheetDoc;
            using (var stream = entry.Open()) sheetDoc = XDocument.Load(stream);
            var rows = ReadSheetRows(sheetDoc, shared);
            if (shown > 0) sb.Append("\n\n");
            sb.Append("## 工作表：").Append(string.IsNullOrWhiteSpace(name) ? $"Sheet{shown + 1}" : name).Append('\n');
            if (rows.Count == 0)
            {
                sb.Append("\n（空工作表）");
            }
            else
            {
                var maxColumns = rows.Max(r => r.Length);
                var truncatedCols = maxColumns > MaxSheetColumns;
                var truncatedRows = rows.Count > MaxSheetRows;
                sb.Append('\n').Append(TableToMarkdown(rows, Math.Min(maxColumns, MaxSheetColumns)));
                if (truncatedRows) sb.Append($"\n\n（仅显示前 {MaxSheetRows} 行，共 {rows.Count} 行）");
                if (truncatedCols) sb.Append($"\n\n（共 {maxColumns} 列，仅显示前 {MaxSheetColumns} 列）");
            }
            shown++;
            if (shown >= 8) break;
        }
        summary = $"Excel 工作簿 · {sheets.Count} 个工作表";
        return shown == 0 ? "（工作簿中没有可预览的工作表）" : sb.ToString().Trim();
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var list = new List<string>();
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry == null) return list;
        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        foreach (var si in doc.Descendants(S + "si"))
        {
            var text = string.Concat(si.Descendants(S + "t").Select(t => t.Value));
            list.Add(text);
        }
        return list;
    }

    private static List<(string Name, string Target)> ReadSheetTargets(ZipArchive archive)
    {
        var targets = new List<(string, string)>();
        var workbookEntry = archive.GetEntry("xl/workbook.xml");
        var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
        if (workbookEntry != null)
        {
            var relMap = new Dictionary<string, string>(StringComparer.Ordinal);
            if (relsEntry != null)
            {
                using var rs = relsEntry.Open();
                var relDoc = XDocument.Load(rs);
                foreach (var rel in relDoc.Descendants(Rel + "Relationship"))
                {
                    var id = rel.Attribute("Id")?.Value;
                    var target = rel.Attribute("Target")?.Value;
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target)) relMap[id] = target;
                }
            }
            using var ws = workbookEntry.Open();
            var book = XDocument.Load(ws);
            foreach (var sheet in book.Descendants(S + "sheet"))
            {
                var name = sheet.Attribute("name")?.Value ?? "";
                var rid = sheet.Attribute(R + "id")?.Value ?? "";
                if (rid.Length > 0 && relMap.TryGetValue(rid, out var target))
                    targets.Add((name, NormalizePartPath("xl", target)));
                else if (sheet.Attribute("sheetId")?.Value is { Length: > 0 } sheetId)
                    targets.Add((name, $"xl/worksheets/sheet{sheetId}.xml"));
            }
        }
        if (targets.Count > 0) return targets;
        var fallback = archive.Entries
            .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.FullName)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select((p, i) => ($"Sheet{i + 1}", p))
            .ToList();
        return fallback;
    }

    private static ZipArchiveEntry? FindSheetEntry(ZipArchive archive, string target)
    {
        var normalized = target.Replace('\\', '/').TrimStart('/');
        var direct = archive.GetEntry(normalized);
        if (direct != null) return direct;
        var tail = normalized.Contains('/') ? normalized[(normalized.LastIndexOf('/') + 1)..] : normalized;
        return archive.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                                                   string.Equals(Path.GetFileName(e.FullName), tail, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizePartPath(string baseFolder, string target)
    {
        var clean = target.Replace('\\', '/');
        if (clean.StartsWith('/')) return clean.TrimStart('/');
        var parts = new List<string>(baseFolder.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var piece in clean.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (piece == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (piece != ".") parts.Add(piece);
        }
        return string.Join('/', parts);
    }

    private static List<string[]> ReadSheetRows(XDocument sheetDoc, List<string> shared)
    {
        var rows = new List<string[]>();
        var sheetData = sheetDoc.Descendants(S + "sheetData").FirstOrDefault();
        if (sheetData == null) return rows;
        foreach (var row in sheetData.Elements(S + "row"))
        {
            var cells = new Dictionary<int, string>();
            var maxIndex = -1;
            var nextIndex = 0;
            foreach (var cell in row.Elements(S + "c"))
            {
                var reference = cell.Attribute("r")?.Value ?? "";
                var index = ColumnIndexFromReference(reference);
                if (index < 0) index = nextIndex;
                nextIndex = index + 1;
                var value = CellValue(cell, shared);
                if (value.Length == 0) continue;
                cells[index] = value;
                if (index > maxIndex) maxIndex = index;
            }
            if (maxIndex < 0) continue;
            var array = new string[maxIndex + 1];
            for (var i = 0; i <= maxIndex; i++) array[i] = cells.TryGetValue(i, out var v) ? EscapeCell(v) : "";
            rows.Add(array);
        }
        return rows;
    }

    private static string CellValue(XElement cell, List<string> shared)
    {
        var type = cell.Attribute("t")?.Value ?? "";
        if (type == "inlineStr")
            return string.Concat(cell.Descendants(S + "t").Select(t => t.Value)).Trim();
        var raw = cell.Element(S + "v")?.Value ?? "";
        if (raw.Length == 0) return "";
        if (type == "s")
            return int.TryParse(raw, out var idx) && idx >= 0 && idx < shared.Count ? shared[idx].Trim() : "";
        if (type == "b") return raw == "1" ? "TRUE" : "FALSE";
        if (type is "str" or "e") return raw.Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            if (Math.Abs(number - Math.Round(number)) < 1e-9 && Math.Abs(number) < 1e15)
                return ((long)Math.Round(number)).ToString(CultureInfo.InvariantCulture);
            return number.ToString("0.####", CultureInfo.InvariantCulture);
        }
        return raw.Trim();
    }

    private static int ColumnIndexFromReference(string reference)
    {
        if (reference.Length == 0) return -1;
        var index = 0;
        var sawLetter = false;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') { index = index * 26 + (ch - 'A' + 1); sawLetter = true; }
            else if (ch is >= 'a' and <= 'z') { index = index * 26 + (ch - 'a' + 1); sawLetter = true; }
            else break;
        }
        return sawLetter ? index - 1 : -1;
    }

    public static string DelimitedToMarkdown(string path, char delimiter, out string summary)
    {
        var raw = File.ReadAllText(path, Encoding.UTF8);
        var rows = ParseDelimited(raw, delimiter);
        summary = $"{(delimiter == '\t' ? "TSV" : "CSV")} 表格 · {rows.Count} 行";
        if (rows.Count == 0) return "（空表格）";
        var maxColumns = rows.Max(r => r.Count);
        var truncatedCols = maxColumns > MaxSheetColumns;
        var truncatedRows = rows.Count > MaxSheetRows;
        var sb = new StringBuilder(TableToMarkdown(rows.Select(r => r.ToArray()).ToList(), Math.Min(maxColumns, MaxSheetColumns)));
        if (truncatedRows) sb.Append($"\n\n（仅显示前 {MaxSheetRows} 行，共 {rows.Count} 行）");
        if (truncatedCols) sb.Append($"\n\n（共 {maxColumns} 列，仅显示前 {MaxSheetColumns} 列）");
        return sb.ToString();
    }

    private static List<List<string>> ParseDelimited(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(ch);
                continue;
            }
            if (ch == '"') { inQuotes = true; continue; }
            if (ch == delimiter) { row.Add(cell.ToString().Trim()); cell.Clear(); continue; }
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                row.Add(cell.ToString().Trim());
                cell.Clear();
                if (row.Any(c => c.Length > 0)) rows.Add(row);
                row = [];
                continue;
            }
            cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString().Trim());
            if (row.Any(c => c.Length > 0)) rows.Add(row);
        }
        return rows;
    }

    private static string TableToMarkdown(List<string[]> rows, int columns)
    {
        if (rows.Count == 0 || columns <= 0) return "";
        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Take(columns).Select(EscapeCell).Concat(Enumerable.Repeat("", Math.Max(0, columns - rows[r].Length)));
            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
            if (r == 0) sb.Append('|').Append(string.Join("|", Enumerable.Repeat(" --- ", columns))).Append("|\n");
        }
        return sb.ToString().TrimEnd();
    }

    // ---------------------------------------------------------------- PowerPoint (.pptx)

    public static string PptxToMarkdown(string path, out string summary)
    {
        using var archive = ZipFile.OpenRead(path);
        var slides = ReadSlideEntries(archive);
        var sb = new StringBuilder();
        var shown = 0;
        foreach (var entry in slides)
        {
            if (shown >= MaxSlides) break;
            XDocument slideDoc;
            using (var stream = entry.Open()) slideDoc = XDocument.Load(stream);
            var paragraphs = new List<string>();
            foreach (var p in slideDoc.Descendants(A + "p"))
            {
                var text = string.Concat(p.Descendants(A + "t").Select(t => t.Value)).Trim();
                if (text.Length > 0) paragraphs.Add(text);
            }
            if (shown > 0) sb.Append("\n\n");
            var title = paragraphs.FirstOrDefault() ?? "";
            sb.Append("## 第 ").Append(shown + 1).Append(" 页").Append(title.Length > 0 ? " · " + title : "");
            foreach (var line in paragraphs.Skip(1))
                sb.Append("\n- ").Append(line.Replace("\n", " "));
            if (paragraphs.Count == 0) sb.Append("\n\n（此页没有文字内容）");
            shown++;
        }
        summary = $"PowerPoint 演示文稿 · {slides.Count} 页";
        return shown == 0 ? "（演示文稿中没有可预览的幻灯片）" : sb.ToString().Trim();
    }

    private static List<ZipArchiveEntry> ReadSlideEntries(ZipArchive archive)
    {
        var ordered = new List<ZipArchiveEntry>();
        var presentation = archive.GetEntry("ppt/presentation.xml");
        var rels = archive.GetEntry("ppt/_rels/presentation.xml.rels");
        if (presentation != null && rels != null)
        {
            var relMap = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var rs = rels.Open())
            {
                var relDoc = XDocument.Load(rs);
                foreach (var rel in relDoc.Descendants(Rel + "Relationship"))
                {
                    var id = rel.Attribute("Id")?.Value;
                    var target = rel.Attribute("Target")?.Value;
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target)) relMap[id] = target;
                }
            }
            using var ps = presentation.Open();
            var doc = XDocument.Load(ps);
            foreach (var sldId in doc.Descendants(P + "sldId"))
            {
                var rid = sldId.Attribute(R + "id")?.Value ?? "";
                if (rid.Length == 0 || !relMap.TryGetValue(rid, out var target)) continue;
                var part = NormalizePartPath("ppt", target);
                var entry = archive.GetEntry(part);
                if (entry != null) ordered.Add(entry);
            }
        }
        if (ordered.Count > 0) return ordered;
        return archive.Entries
            .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => SlideNumber(e.FullName))
            .ToList();
    }

    private static int SlideNumber(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var digits = new string(name.Where(char.IsDigit).ToArray());
        return digits.Length > 0 && int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    // ---------------------------------------------------------------- shared helpers

    private static string EscapeCell(string value) =>
        (value ?? "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("|", "\\|").Trim();

    private static int ParseInt(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static string CollapseBlankLines(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
            {
                blank++;
                if (blank > 1) continue;
                sb.Append('\n');
            }
            else
            {
                blank = 0;
                sb.Append(line.TrimEnd()).Append('\n');
            }
        }
        return sb.ToString().Trim();
    }
}
