using System.Text;
using System.Text.RegularExpressions;

namespace FinEduApp;

/// <summary>
/// Converts visible assistant Markdown into ordered notebook blocks for the excerpt editor,
/// and turns notebook blocks back into Markdown/plain text for display, copying and search.
/// No hidden protocol ever survives this layer.
/// </summary>
internal static class StudioExcerpt
{
    private static readonly Regex InlineFormula = new(@"(?<!\\)\$\$(.+?)(?<!\\)\$\$|(?<!\\)\$(?!\$)(.+?)(?<!\\)\$",
        RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex OrderedItem = new(@"^\s*\d+[.)、]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex UnorderedItem = new(@"^\s*[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableDivider = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)+\|?\s*$", RegexOptions.Compiled);

    public static bool IsSafeVisibleLine(string line)
    {
        var trimmed = line.TrimStart();
        return !trimmed.Contains("FINEDU_STUDIO_META", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("FINEDU_SUGGESTION", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("FINEDU_", StringComparison.Ordinal)
            && !trimmed.StartsWith("<think", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Contains("</think", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parse visible Markdown (assistant answer) into ordered, editable notebook blocks.</summary>
    public static List<StudioBlock> BlocksFromMarkdown(string markdown)
    {
        var blocks = new List<StudioBlock>();
        if (string.IsNullOrWhiteSpace(markdown)) return blocks;
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (!IsSafeVisibleLine(line)) { i++; continue; }

            // fenced code block
            var fence = Regex.Match(line, @"^\s*(`{3,}|~{3,})\s*([\w#+.-]*)\s*$");
            if (fence.Success)
            {
                var marker = fence.Groups[1].Value;
                var language = fence.Groups[2].Value;
                var code = new StringBuilder();
                i++;
                while (i < lines.Length && !Regex.IsMatch(lines[i], @"^\s*" + Regex.Escape(marker[0].ToString()) + "{" + marker.Length + @",}\s*$"))
                {
                    // Input lines are already normalized above; emit LF explicitly so a confirmed
                    // excerpt never stores a stray CR at the end of its code block.
                    if (IsSafeVisibleLine(lines[i])) code.Append(lines[i]).Append('\n');
                    i++;
                }
                if (i < lines.Length) i++;
                var text = code.ToString().TrimEnd('\n');
                if (text.Length > 0) blocks.Add(StudioBlock.MakeCode(language, text));
                continue;
            }

            // display math ($$ ... $$ possibly multi-line)
            if (Regex.IsMatch(line, @"^\s*\$\$\s*$"))
            {
                var math = new List<string>();
                i++;
                while (i < lines.Length && !Regex.IsMatch(lines[i], @"^\s*\$\$\s*$"))
                {
                    if (IsSafeVisibleLine(lines[i])) math.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;
                var latex = string.Join("\n", math).Trim();
                if (latex.Length > 0) blocks.Add(StudioBlock.MakeFormula(latex, latex));
                continue;
            }
            if (Regex.IsMatch(line, @"^\s*\$\$.+\$\$\s*$"))
            {
                var latex = line.Trim().Trim('$').Trim();
                if (latex.Length > 0) blocks.Add(StudioBlock.MakeFormula(latex, latex));
                i++;
                continue;
            }

            // pipe table: header + divider + body rows
            if (line.Contains('|') && i + 1 < lines.Length && TableDivider.IsMatch(lines[i + 1]))
            {
                var rows = new List<List<string>>();
                rows.Add(SplitTableRow(line));
                i += 2;
                while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    if (IsSafeVisibleLine(lines[i])) rows.Add(SplitTableRow(lines[i]));
                    i++;
                }
                rows = rows.Where(r => r.Any(c => c.Length > 0)).ToList();
                if (rows.Count > 0)
                {
                    var width = rows.Max(r => r.Count);
                    foreach (var row in rows) while (row.Count < width) row.Add("");
                    blocks.Add(StudioBlock.MakeTable(rows));
                }
                continue;
            }

            // list
            var ordered = OrderedItem.Match(line);
            var unordered = UnorderedItem.Match(line);
            if (ordered.Success || unordered.Success)
            {
                var isOrdered = ordered.Success;
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var m = isOrdered ? OrderedItem.Match(lines[i]) : UnorderedItem.Match(lines[i]);
                    if (!m.Success) break;
                    if (IsSafeVisibleLine(lines[i])) items.Add(m.Groups[1].Value.Trim());
                    i++;
                }
                if (items.Count > 0) blocks.Add(StudioBlock.MakeList(isOrdered, items));
                continue;
            }

            // blockquote
            if (Regex.IsMatch(line, @"^\s*>\s?"))
            {
                var quote = new List<string>();
                while (i < lines.Length && Regex.IsMatch(lines[i], @"^\s*>\s?"))
                {
                    if (IsSafeVisibleLine(lines[i])) quote.Add(Regex.Replace(lines[i], @"^\s*>\s?", "").TrimEnd());
                    i++;
                }
                var text = string.Join("\n", quote).Trim();
                if (text.Length > 0) blocks.Add(StudioBlock.MakeQuote(text));
                continue;
            }

            // blank line
            if (string.IsNullOrWhiteSpace(line)) { i++; continue; }

            // heading / horizontal rule / plain paragraph -> text (inline formulas split out)
            if (Regex.IsMatch(line, @"^\s*([-*_])\s*\1\s*\1[\s\-*_]*$")) { i++; continue; }
            var para = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                if (para.Count > 0 && (Regex.IsMatch(lines[i], @"^\s*(`{3,}|~{3,})") ||
                    Regex.IsMatch(lines[i], @"^\s*\$\$\s*$") || Regex.IsMatch(lines[i], @"^\s*>\s?") ||
                    OrderedItem.IsMatch(lines[i]) || UnorderedItem.IsMatch(lines[i])))
                    break;
                if (IsSafeVisibleLine(lines[i])) para.Add(lines[i].Trim());
                i++;
            }
            if (para.Count == 0) { i++; continue; }
            var paragraph = string.Join("\n", para);
            paragraph = Regex.Replace(paragraph, @"^#{1,6}\s+", "");
            paragraph = Regex.Replace(paragraph, @"^\s*[-*_]{3,}\s*$", "", RegexOptions.Multiline).Trim();
            if (paragraph.Length == 0) continue;
            AddTextWithFormulas(blocks, paragraph);
        }
        return blocks;
    }

    private static void AddTextWithFormulas(List<StudioBlock> blocks, string paragraph)
    {
        var pos = 0;
        foreach (Match m in InlineFormula.Matches(paragraph))
        {
            if (m.Index > pos)
            {
                var text = paragraph[pos..m.Index].Trim();
                if (text.Length > 0) blocks.Add(StudioBlock.MakeText(text));
            }
            var latex = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            if (latex.Length > 0) blocks.Add(StudioBlock.MakeFormula(latex, latex));
            pos = m.Index + m.Length;
        }
        if (pos < paragraph.Length)
        {
            var tail = paragraph[pos..].Trim();
            if (tail.Length > 0) blocks.Add(StudioBlock.MakeText(tail));
        }
    }

    private static List<string> SplitTableRow(string line)
    {
        var s = line.Trim();
        if (s.StartsWith('|')) s = s[1..];
        if (s.EndsWith('|')) s = s[..^1];
        return s.Split('|').Select(c => c.Trim().Replace("\\|", "|")).ToList();
    }

    /// <summary>Render a notebook block as Markdown for MarkdownView (image blocks handled by the caller).</summary>
    public static string ToMarkdown(StudioBlock block)
    {
        switch (block.Type)
        {
            case "text": return block.Text ?? "";
            case "quote":
                return string.Join("\n", (block.Text ?? "").Split('\n').Select(l => "> " + l));
            case "formula":
                var latex = block.Latex ?? "";
                return string.IsNullOrWhiteSpace(latex) ? (block.Fallback ?? "") : "$$\n" + latex + "\n$$";
            case "code":
                var lang = string.IsNullOrWhiteSpace(block.Language) ? "" : block.Language!.Trim();
                return "```" + lang + "\n" + (block.Text ?? "") + "\n```";
            case "list":
                var items = block.Items ?? new List<string>();
                return string.Join("\n", items.Select((it, idx) => (block.Ordered == true ? $"{idx + 1}. " : "- ") + it));
            case "table":
                var rows = block.Rows ?? new List<List<string>>();
                if (rows.Count == 0) return block.Text ?? "";
                var width = rows.Max(r => r.Count);
                string Cell(string c) => c.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
                var sb = new StringBuilder();
                sb.Append("| ").Append(string.Join(" | ", Enumerable.Range(0, width).Select(c => Cell(c < rows[0].Count ? rows[0][c] : "")))).AppendLine(" |");
                sb.Append("| ").Append(string.Join(" | ", Enumerable.Range(0, width).Select(_ => "---"))).AppendLine(" |");
                for (var r = 1; r < rows.Count; r++)
                    sb.Append("| ").Append(string.Join(" | ", Enumerable.Range(0, width).Select(c => Cell(c < rows[r].Count ? rows[r][c] : "")))).AppendLine(" |");
                return sb.ToString().TrimEnd();
            case "image":
                return $"*[图片：{block.Alt ?? block.Name ?? "图片"}]*";
            default:
                return block.Text ?? "";
        }
    }

    public static string BlockPlainText(StudioBlock block)
    {
        switch (block.Type)
        {
            case "text": return block.Text ?? "";
            case "quote": return block.Text ?? "";
            case "formula": return string.IsNullOrWhiteSpace(block.Fallback) ? (block.Latex ?? "") : block.Fallback!;
            case "code": return block.Text ?? "";
            case "list": return string.Join("\n", (block.Items ?? new List<string>()).Select((it, idx) => (block.Ordered == true ? $"{idx + 1}. " : "• ") + it));
            case "table":
                if (block.Rows is { Count: > 0 }) return string.Join("\n", block.Rows.Select(r => string.Join(" | ", r)));
                return block.Text ?? "";
            case "image": return $"[图片：{block.Alt ?? block.Name ?? "图片"}]";
            default: return block.Text ?? "";
        }
    }

    public static string PlainText(IEnumerable<StudioBlock> blocks) =>
        string.Join("\n\n", blocks.Select(BlockPlainText).Where(t => !string.IsNullOrWhiteSpace(t)));

    public static string SingleLine(string? text, int max = 80)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var flat = string.Join(" ", text.Split(new[] { '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= max ? flat : flat[..Math.Max(0, max - 1)] + "…";
    }
}
