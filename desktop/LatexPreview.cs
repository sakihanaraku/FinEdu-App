using System.Text;
using System.Text.RegularExpressions;

namespace FinEduApp;

/// <summary>
/// Converts common LaTeX lesson/document sources into Markdown with $...$ / $$...$$ math so the
/// existing MarkdownView (Markdig + WpfMath) can render a readable LaTeX preview.
/// </summary>
internal static class LatexPreview
{
    public static string ToMarkdown(string tex)
    {
        var text = (tex ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        text = Regex.Replace(text, @"(?<!\\)%.*$", "", RegexOptions.Multiline);
        var titleMatch = Regex.Match(text, @"\\title\{([^{}]*)\}");
        var documentTitle = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : "";
        var begin = text.IndexOf("\\begin{document}", StringComparison.Ordinal);
        if (begin >= 0) text = text[(begin + "\\begin{document}".Length)..];
        var end = text.IndexOf("\\end{document}", StringComparison.Ordinal);
        if (end >= 0) text = text[..end];
        if (documentTitle.Length > 0) text = "\n\n# " + documentTitle + "\n\n" + text;

        // Preamble / layout commands that have no meaning in a rendered preview.
        text = Regex.Replace(text, @"\\(documentclass|usepackage|newcommand|renewcommand|setlength|pagestyle|thispagestyle|bibliographystyle|bibliography|geometry|linespread)\b(\[[^\]]*\])?(\{[^{}]*\})*", "");
        text = Regex.Replace(text, @"\\(vspace|hspace)\*?\{[^{}]*\}", "");
        text = Regex.Replace(text, @"\\title\{([^{}]*)\}", "\n\n# $1\n\n");
        text = Regex.Replace(text, @"\\(author|date)\{[^{}]*\}", "");
        text = Regex.Replace(text, @"\\(maketitle|tableofcontents|newpage|clearpage|pagebreak)\b", "\n\n");
        text = Regex.Replace(text, @"\\label\{[^{}]*\}", "");
        text = Regex.Replace(text, @"\\(nonumber|notag)\b", "");
        text = Regex.Replace(text, @"\\(noindent|centering|smallskip|medskip|bigskip)\b", "");

        // Headings.
        text = Regex.Replace(text, @"\\section\*?\{([^{}]*)\}", "\n\n## $1\n\n");
        text = Regex.Replace(text, @"\\subsection\*?\{([^{}]*)\}", "\n\n### $1\n\n");
        text = Regex.Replace(text, @"\\subsubsection\*?\{([^{}]*)\}", "\n\n#### $1\n\n");
        text = Regex.Replace(text, @"\\paragraph\*?\{([^{}]*)\}", "\n\n**$1** ");

        // Math environments become display math blocks.
        text = Regex.Replace(text,
            @"\\begin\{(equation|align|gather|multline|eqnarray|displaymath)\*?\}([\s\S]*?)\\end\{\1\*?\}",
            m => "\n\n$$" + m.Groups[2].Value.Trim() + "$$\n\n");
        text = Regex.Replace(text, @"\\\[([\s\S]*?)\\\]", m => "\n\n$$" + m.Groups[1].Value.Trim() + "$$\n\n");
        text = Regex.Replace(text, @"\\\(([\s\S]*?)\\\)", m => "$" + m.Groups[1].Value.Trim() + "$");

        // Lists.
        text = Regex.Replace(text, @"\\begin\{enumerate\}([\s\S]*?)\\end\{enumerate\}", m => BuildList(m.Groups[1].Value, ordered: true));
        text = Regex.Replace(text, @"\\begin\{itemize\}([\s\S]*?)\\end\{itemize\}", m => BuildList(m.Groups[1].Value, ordered: false));

        // Tables.
        text = Regex.Replace(text, @"\\begin\{tabular\}\{[^}]*\}([\s\S]*?)\\end\{tabular\}", m => BuildTable(m.Groups[1].Value));

        // Figures.
        text = Regex.Replace(text, @"\\includegraphics(\[[^\]]*\])?\{([^{}]*)\}", "（图片：$2）");

        // Common inline formatting (two passes allow one level of nesting).
        for (var pass = 0; pass < 2; pass++)
        {
            text = Regex.Replace(text, @"\\(textbf|bfseries)\{([^{}]*)\}", "**$2**");
            text = Regex.Replace(text, @"\\(textit|emph|itshape)\{([^{}]*)\}", "*$2*");
            text = Regex.Replace(text, @"\\underline\{([^{}]*)\}", "$1");
            text = Regex.Replace(text, @"\\(texttt|mathtt)\{([^{}]*)\}", "`$2`");
            text = Regex.Replace(text, @"\\(text|textrm|mbox|mathrm)\{([^{}]*)\}", "$2");
        }
        text = Regex.Replace(text, @"\\footnote\{([^{}]*)\}", "（注：$1）");
        text = Regex.Replace(text, @"\\(cite|ref|eqref)\{([^{}]*)\}", "[$2]");

        // Remaining environment wrappers (center, quote, abstract, figure, table, ...).
        text = Regex.Replace(text, @"\\begin\{[^{}]*\}(\{[^{}]*\})?", "\n\n");
        text = Regex.Replace(text, @"\\end\{[^{}]*\}", "\n\n");

        // Remaining control words / symbols (never touch commands inside $...$ / $$...$$ math).
        text = ReplaceOutsideMath(text, "~", " ");
        text = MapOutsideMath(text, part => part
            .Replace("\\%", "%").Replace("\\_", "_").Replace("\\&", "&").Replace("\\#", "#")
            .Replace("\\{", "{").Replace("\\}", "}"));
        text = MapOutsideMath(text, part => Regex.Replace(part, @"\\(quad|qquad|,|;|:|!| )", " "));
        text = MapOutsideMath(text, part => Regex.Replace(part, @"\\[a-zA-Z]+\*?", ""));

        // Line breaks outside math: \\ -> newline, & outside tables -> space.
        text = ReplaceOutsideMath(text, "\\\\", "\n");
        text = ReplaceOutsideMath(text, "&", " ");

        text = Regex.Replace(text, @"[ \t]+\n", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    private static string BuildList(string body, bool ordered)
    {
        var items = Regex.Split(body, @"\\item\b").Skip(1).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (items.Count == 0) return "\n\n";
        var sb = new StringBuilder("\n\n");
        for (var i = 0; i < items.Count; i++)
            sb.Append(ordered ? $"{i + 1}. " : "- ").Append(items[i].Replace("\n", " ").Trim()).Append('\n');
        return sb.Append('\n').ToString();
    }

    private static string BuildTable(string body)
    {
        var rows = Regex.Split(body, @"\\\\")
            .Select(r => r.Replace("\\hline", "").Trim())
            .Where(r => r.Length > 0)
            .Select(r => r.Split('&').Select(c => c.Trim()).ToArray())
            .ToList();
        if (rows.Count == 0) return "\n\n";
        var columns = rows.Max(r => r.Length);
        var sb = new StringBuilder("\n\n");
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i].Concat(Enumerable.Repeat("", columns - rows[i].Length));
            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
            if (i == 0) sb.Append('|').Append(string.Join("|", Enumerable.Repeat(" --- ", columns))).Append("|\n");
        }
        return sb.Append('\n').ToString();
    }

    private static string ReplaceOutsideMath(string text, string oldValue, string newValue) =>
        MapOutsideMath(text, part => part.Replace(oldValue, newValue));

    private static string MapOutsideMath(string text, Func<string, string> map)
    {
        var parts = Regex.Split(text, @"(\$\$[\s\S]*?\$\$|\$[^$\n]*\$)");
        for (var i = 0; i < parts.Length; i++)
            if (!parts[i].StartsWith('$')) parts[i] = map(parts[i]);
        return string.Concat(parts);
    }
}
