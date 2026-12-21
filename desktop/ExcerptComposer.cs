using System.Text.RegularExpressions;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FinEduApp;

/// <summary>
/// Converts only the exact selected fragments into canonical, editable notebook blocks.
/// No method here reads the whole source message; provenance text is used only for the
/// indivisible formula/table/code block that was actually selected.
/// </summary>
internal static class ExcerptComposer
{
    internal const string DraftImagePrefix = "finedu-draft-image:";
    internal const string DraftImageName = "本地图片";
    private static readonly Regex QuoteBullet = new(@"^\s*(?:[•◦▪·●○■□⁃-]|\d+[.)、])\s*", RegexOptions.Compiled);
    private static readonly Regex OrderedPrefix = new(@"^\s*(\d+)[.)、]\s*", RegexOptions.Compiled);
    private static readonly Regex TableDivider = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)+\|?\s*$", RegexOptions.Compiled);
    private static readonly Regex DraftImageLine = new(
        @"^\s*!\[(?<alt>(?:\\.|[^\]\\])*)\]\(\s*<(?<url>finedu-draft-image:[a-f0-9]{20})>\s*\)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsDraftImageToken(string? token) =>
        token is { Length: 39 } && token.StartsWith(DraftImagePrefix, StringComparison.Ordinal) &&
        token[DraftImagePrefix.Length..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static List<StudioBlock> FromSnapshot(TextSelectionSnapshot? snapshot)
    {
        var blocks = new List<StudioBlock>();
        if (snapshot == null || !snapshot.StructureExact) return blocks;
        var pendingList = new List<string>();
        var pendingOrdered = false;
        var pendingListTop = -1;

        void FlushList()
        {
            if (pendingList.Count == 0) return;
            if (blocks.Count + 1 + pendingList.Count > NotebookShared.MaxBlocks)
            {
                pendingList.Clear();
                return;
            }
            blocks.Add(StudioBlock.MakeList(pendingOrdered, pendingList));
            pendingList.Clear();
            pendingListTop = -1;
        }

        foreach (var fragment in snapshot.Fragments)
        {
            var markup = fragment.RestorableText.Length > 0 ? fragment.RestorableText : fragment.Text;
            if (string.IsNullOrWhiteSpace(markup) && fragment.BlockKind != "table") continue;
            var kind = fragment.BlockKind;
            var inList = fragment.Path.Split('/').Any(part => part.EndsWith(":list-item", StringComparison.Ordinal));
            if (inList && (kind is "paragraph" or "text" or "html" or "heading"))
            {
                var item = QuoteBullet.Replace(markup.Trim(), "", 1).Trim();
                if (item.Length == 0) continue;
                var ordered = OrderedPrefix.IsMatch(fragment.Text.Trim()) ||
                    OrderedPrefix.IsMatch(fragment.SourceMarkdown.TrimStart());
                if (pendingList.Count > 0 && (pendingListTop != fragment.TopLevelBlockIndex || pendingOrdered != ordered))
                    FlushList();
                pendingOrdered = ordered;
                pendingListTop = fragment.TopLevelBlockIndex;
                pendingList.Add(item);
                continue;
            }
            FlushList();

            if (kind is "rule" or "container") continue;
            if (kind == "image")
            {
                // Keep only an opaque in-draft slot. The answer's URL/path is never carried
                // forward, and no filesystem or network access happens while composing.
                var alt = fragment.LocalImageAlt.Trim();
                if (alt.Length == 0) alt = "图片";
                var key = $"{fragment.Path}\n{fragment.SourceStart}\n{alt}";
                var token = DraftImagePrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
                blocks.Add(StudioBlock.MakeImage(token, DraftImageName, alt));
                continue;
            }
            if (kind is "code" or "code-fence")
            {
                var (language, sourceCode) = CodeParts(fragment.SourceMarkdown);
                var codeText = fragment.WholeParagraph && sourceCode.Length > 0
                    ? sourceCode
                    : markup.Trim('\r', '\n');
                if (codeText.Length == 0) continue;
                blocks.Add(StudioBlock.MakeCode(language, codeText));
                continue;
            }
            if (kind == "math")
            {
                var latex = MathLatex(markup);
                if (latex.Length == 0) continue;
                blocks.Add(StudioBlock.MakeFormula(latex, latex));
                continue;
            }
            if (kind == "table")
            {
                var rows = TableRows(fragment.SourceMarkdown);
                if (rows.Count > 0)
                {
                    blocks.Add(StudioBlock.MakeTable(rows));
                    continue;
                }
                // Text fallback is safer than inventing a table when the selected source cannot be parsed.
            }

            var isQuote = fragment.Path.Split('/').Any(part => part.EndsWith(":quote", StringComparison.Ordinal));
            if (isQuote)
            {
                var quote = markup.Trim();
                if (quote.Length > 0) blocks.Add(StudioBlock.MakeQuote(quote));
            }
            else
            {
                var text = markup.Trim();
                if (text.Length > 0) blocks.Add(StudioBlock.MakeText(text));
            }
        }
        FlushList();
        if (blocks.Count > NotebookShared.MaxBlocks) blocks.RemoveRange(NotebookShared.MaxBlocks, blocks.Count - NotebookShared.MaxBlocks);
        return blocks;
    }

    public static string ToMarkdown(IEnumerable<StudioBlock> blocks) =>
        string.Join("\n\n", blocks.Select(ToEditableMarkdown));

    /// <summary>Draft-only Markdown. Images use opaque in-memory slots, never a filesystem path.</summary>
    public static string ToEditableMarkdown(StudioBlock block)
    {
        if (block.Type != "image" || !IsDraftImageToken(block.AssetId))
            return StudioExcerpt.ToMarkdown(block);
        var alt = string.Join(" ", (block.Alt ?? block.Name ?? "图片").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (alt.Length == 0) alt = "图片";
        alt = alt.Replace("\\", "\\\\").Replace("]", "\\]");
        return $"![{alt}](<{block.AssetId}>)";
    }

    public static string JoinMarkdown(string existing, IEnumerable<StudioBlock> incoming)
    {
        var addition = ToMarkdown(incoming);
        if (addition.Length == 0) return existing ?? "";
        if (string.IsNullOrWhiteSpace(existing)) return addition;
        return existing.TrimEnd() + "\n\n" + addition;
    }

    public static List<StudioBlock> ParseSaved(string markdown)
    {
        var result = new List<StudioBlock>();
        var other = new System.Text.StringBuilder();
        void FlushText()
        {
            if (other.Length == 0) return;
            result.AddRange(StudioExcerpt.BlocksFromMarkdown(other.ToString()));
            other.Clear();
        }
        foreach (var line in (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var match = DraftImageLine.Match(line);
            var token = match.Success ? match.Groups["url"].Value.ToLowerInvariant() : "";
            if (match.Success && IsDraftImageToken(token))
            {
                FlushText();
                var alt = Regex.Replace(match.Groups["alt"].Value, @"\\(.)", "$1").Trim();
                if (alt.Length == 0) alt = "图片";
                result.Add(StudioBlock.MakeImage(token, DraftImageName, alt));
            }
            else
            {
                other.Append(line).Append('\n');
            }
        }
        FlushText();
        return result;
    }

    private static string MathLatex(string source)
    {
        var s = (source ?? "").Trim();
        if (s.Length >= 4 && s.StartsWith("$$", StringComparison.Ordinal) && s.EndsWith("$$", StringComparison.Ordinal))
            s = s[2..^2];
        else if (s.Length >= 4 && s.StartsWith("\\[", StringComparison.Ordinal) && s.EndsWith("\\]", StringComparison.Ordinal))
            s = s[2..^2];
        else if (s.Length >= 4 && s.StartsWith("\\(", StringComparison.Ordinal) && s.EndsWith("\\)", StringComparison.Ordinal))
            s = s[2..^2];
        else if (s.Length >= 2 && s.StartsWith('$') && s.EndsWith('$') && !s.StartsWith("$$", StringComparison.Ordinal))
            s = s[1..^1];
        return s.Trim();
    }

    private static (string Language, string Code) CodeParts(string source)
    {
        var lines = (source ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length > 0)
        {
            var fence = Regex.Match(lines[0], @"^\s*(`{3,}|~{3,})\s*([\w#+.-]*)");
            if (fence.Success)
            {
                var marker = fence.Groups[1].Value;
                var language = fence.Groups[2].Value;
                var end = lines.Length;
                if (end > 1 && Regex.IsMatch(lines[end - 1], @"^\s*" + Regex.Escape(marker[0].ToString()) + "{" + marker.Length + @",}\s*$"))
                    end--;
                if (end > 1) return (language, string.Join("\n", lines[1..end]));
                return (language, "");
            }
            if (lines[0].Length > 0 && lines[0].StartsWith("    ", StringComparison.Ordinal))
            {
                var code = string.Join("\n", lines.Select(l => l.StartsWith("    ", StringComparison.Ordinal) ? l[4..] : l));
                return ("", code.TrimEnd('\n'));
            }
        }
        return ("", "");
    }

    private static List<List<string>> TableRows(string source)
    {
        var rows = new List<List<string>>();
        foreach (var rawLine in (source ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || !line.Contains('|')) continue;
            if (TableDivider.IsMatch(line)) continue;
            var s = line;
            if (s.StartsWith('|')) s = s[1..];
            if (s.EndsWith('|')) s = s[..^1];
            var cells = s.Split('|').Select(c => c.Trim().Replace("\\|", "|")).ToList();
            if (cells.Any(c => c.Length > 0)) rows.Add(cells);
        }
        if (rows.Count == 0) return rows;
        var width = rows.Max(r => r.Count);
        foreach (var row in rows) while (row.Count < width) row.Add("");
        return rows;
    }
}
