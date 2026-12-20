using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using XamlMath.Boxes;
using XamlMath.Rendering;
using XamlMath.Rendering.Transformations;

namespace FinEduApp;

internal sealed record RenderedFormula(
    DrawingImage Image,
    double Width,
    double Height,
    string Source);

/// <summary>
/// Normalizes LLM-emitted LaTeX delimiters in Markdown (<c>\[...\]</c>, <c>\(...\)</c>,
/// single-line <c>$$...$$</c>) while leaving fenced and inline code spans untouched.
/// </summary>
internal static class LatexPreprocessor
{
    public static string NormalizeMarkdown(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return "";
        if (!markdown.Contains('\\') && !markdown.Contains("$$")) return markdown;

        var text = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(text.Length + 32);
        var i = 0;
        var len = text.Length;
        var atLineStart = true;
        var inFence = false;
        char fenceChar = '\0';
        var fenceLen = 0;
        var inDisplayDollar = false;

        while (i < len)
        {
            if (atLineStart)
            {
                // Detect fenced code block open/close (allowing optional leading spaces / blockquote markers).
                var p = i;
                while (p < len && (text[p] == ' ' || text[p] == '\t' || text[p] == '>')) p++;
                if (p < len && (text[p] == '`' || text[p] == '~'))
                {
                    var ch = text[p];
                    var count = 0;
                    while (p + count < len && text[p + count] == ch) count++;
                    if (count >= 3)
                    {
                        var lineEnd = text.IndexOf('\n', p + count);
                        if (lineEnd < 0) lineEnd = len;
                        var rest = text[(p + count)..lineEnd];
                        if (!inFence)
                        {
                            // Backtick info strings cannot contain backticks per CommonMark.
                            if (ch == '~' || !rest.Contains('`'))
                            {
                                inFence = true;
                                fenceChar = ch;
                                fenceLen = count;
                            }
                        }
                        else if (ch == fenceChar && count >= fenceLen && string.IsNullOrWhiteSpace(rest))
                        {
                            inFence = false;
                        }
                        sb.Append(text, i, lineEnd - i);
                        if (lineEnd < len) { sb.Append('\n'); i = lineEnd + 1; }
                        else { i = len; }
                        atLineStart = true;
                        continue;
                    }
                }
            }

            if (inFence)
            {
                var lineEnd = text.IndexOf('\n', i);
                if (lineEnd < 0)
                {
                    sb.Append(text, i, len - i);
                    break;
                }
                sb.Append(text, i, lineEnd - i + 1);
                i = lineEnd + 1;
                atLineStart = true;
                continue;
            }

            // Inside an already-opened $$ ... $$ display block: copy verbatim until closing $$.
            if (inDisplayDollar)
            {
                if (text[i] == '\\' && i + 1 < len)
                {
                    sb.Append(text, i, 2);
                    atLineStart = false;
                    i += 2;
                    continue;
                }
                if (text[i] == '$' && i + 1 < len && text[i + 1] == '$')
                {
                    sb.Append("$$");
                    inDisplayDollar = false;
                    atLineStart = false;
                    i += 2;
                    continue;
                }
                sb.Append(text[i]);
                atLineStart = text[i] == '\n';
                i++;
                continue;
            }

            // Inline code spans: `...` or ``...`` (exact matching tick count).
            if (text[i] == '`')
            {
                var ticks = 0;
                while (i + ticks < len && text[i + ticks] == '`') ticks++;
                var close = FindClosingBackticks(text, i + ticks, ticks);
                if (close >= 0)
                {
                    var end = close + ticks;
                    sb.Append(text, i, end - i);
                    atLineStart = false;
                    i = end;
                    continue;
                }
                sb.Append(text, i, ticks);
                atLineStart = false;
                i += ticks;
                continue;
            }

            // Display math using $$ ... $$: expand single-line standalone $$...$$ into multi-line MathBlock
            // so Markdig parses it as a centered block rather than an inline span.
            if (text[i] == '$' && i + 1 < len && text[i + 1] == '$')
            {
                var lineEnd = text.IndexOf('\n', i + 2);
                if (lineEnd < 0) lineEnd = len;
                var sameLineClose = FindUnescaped(text, "$$", i + 2, lineEnd);
                if (sameLineClose >= 0)
                {
                    var inner = text[(i + 2)..sameLineClose].Trim();
                    var after = text[(sameLineClose + 2)..lineEnd];
                    if (atLineStart && string.IsNullOrWhiteSpace(after) && inner.Length > 0)
                    {
                        EnsureBlockBreakBefore(sb);
                        sb.Append("$$\n").Append(inner).Append("\n$$");
                        if (lineEnd < len) { sb.Append('\n'); i = lineEnd + 1; atLineStart = true; }
                        else { i = len; atLineStart = false; }
                        continue;
                    }
                    // Inline $$...$$ inside a paragraph: copy through as-is (renderer handles DelimiterCount==2).
                    sb.Append(text, i, sameLineClose + 2 - i);
                    i = sameLineClose + 2;
                    atLineStart = false;
                    continue;
                }
                inDisplayDollar = true;
                sb.Append("$$");
                atLineStart = false;
                i += 2;
                continue;
            }

            // Escaped sequences or LaTeX \[ ... \] / \( ... \).
            if (text[i] == '\\' && i + 1 < len)
            {
                var next = text[i + 1];
                if (next == '[')
                {
                    var close = FindUnescaped(text, @"\]", i + 2, len);
                    if (close >= 0)
                    {
                        var inner = text[(i + 2)..close].Trim();
                        if (inner.Length > 0)
                        {
                            EnsureBlockBreakBefore(sb);
                            sb.Append("$$\n").Append(inner).Append("\n$$");
                            i = close + 2;
                            // Skip trailing spaces on the closing line and ensure block separation.
                            var afterPos = i;
                            while (afterPos < len && (text[afterPos] == ' ' || text[afterPos] == '\t')) afterPos++;
                            if (afterPos < len && text[afterPos] == '\n')
                            {
                                sb.Append('\n');
                                i = afterPos + 1;
                                atLineStart = true;
                            }
                            else if (afterPos < len)
                            {
                                sb.Append("\n\n");
                                i = afterPos;
                                atLineStart = true;
                            }
                            else
                            {
                                i = len;
                                atLineStart = false;
                            }
                            continue;
                        }
                    }
                }
                else if (next == '(')
                {
                    // Do not cross blank lines so an unclosed \( never swallows the rest of the document.
                    var limit = text.IndexOf("\n\n", i + 2, StringComparison.Ordinal);
                    if (limit < 0) limit = len;
                    var close = FindUnescaped(text, @"\)", i + 2, limit);
                    if (close >= 0)
                    {
                        var inner = text[(i + 2)..close].Trim();
                        if (inner.Length > 0)
                        {
                            inner = inner.Replace('\n', ' ');
                            // Avoid unescaped $ breaking Markdig inline math delimiters.
                            inner = EscapeBareDollar(inner);
                            sb.Append('$').Append(inner).Append('$');
                            i = close + 2;
                            atLineStart = false;
                            continue;
                        }
                    }
                }

                // Preserve any other backslash escape verbatim (including \\, \$, \\(, \\[).
                sb.Append(text, i, 2);
                atLineStart = false;
                i += 2;
                continue;
            }

            var c = text[i];
            sb.Append(c);
            if (c == '\n') atLineStart = true;
            else if (c != ' ' && c != '\t') atLineStart = false;
            i++;
        }

        return sb.ToString();
    }

    private static int FindClosingBackticks(string text, int start, int count)
    {
        var i = start;
        var len = text.Length;
        while (i < len)
        {
            if (text[i] == '`')
            {
                var run = 0;
                while (i + run < len && text[i + run] == '`') run++;
                if (run == count) return i;
                i += run;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static int FindUnescaped(string text, string marker, int start, int end)
    {
        var i = start;
        while (i <= end - marker.Length)
        {
            if (text.AsSpan(i, marker.Length).SequenceEqual(marker.AsSpan()))
            {
                // Count preceding backslashes; even count means not escaped.
                var slashes = 0;
                for (var k = i - 1; k >= start && text[k] == '\\'; k--) slashes++;
                if ((slashes & 1) == 0) return i;
            }
            i++;
        }
        return -1;
    }

    private static void EnsureBlockBreakBefore(StringBuilder sb)
    {
        if (sb.Length == 0) return;
        // Trim trailing horizontal spaces on the current line.
        while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t')) sb.Length--;
        if (sb.Length == 0) return;
        if (sb[^1] != '\n') sb.Append("\n\n");
        else if (sb.Length >= 2 && sb[^2] != '\n') sb.Append('\n');
    }

    private static string EscapeBareDollar(string value)
    {
        if (!value.Contains('$')) return value;
        var sb = new StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '$' && (i == 0 || value[i - 1] != '\\'))
                sb.Append(@"\$");
            else
                sb.Append(value[i]);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Translates standard LaTeX math constructs commonly emitted by LLMs into the subset
/// natively supported by WpfMath 2.1.0 (e.g., <c>cases</c>, <c>aligned</c>, <c>bmatrix</c>,
/// <c>\dfrac</c>, <c>\implies</c>, <c>\mathbb</c>, and bare CJK runs).
/// </summary>
internal static class LatexNormalizer
{
    private static readonly Regex RowSpacingRegex = new(@"\\\\\s*\[[^\]]*\]", RegexOptions.Compiled);
    private static readonly Regex DropArgCommandRegex = new(@"\\(?:tag\*?|label)\s*\{[^{}]*\}", RegexOptions.Compiled);
    private static readonly Regex DropNoArgCommandRegex = new(
        @"\\(?:displaystyle|textstyle|scriptstyle|scriptscriptstyle|limits|nolimits|nonumber|notag|allowbreak|big|Big|bigg|Bigg|bigl|bigr|Bigl|Bigr|biggl|biggr|Biggl|Biggr|middle)(?![A-Za-z])",
        RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Replacement)[] SimpleCommandMaps =
    [
        (new Regex(@"\\[dtc]frac(?![A-Za-z])", RegexOptions.Compiled), @"\frac"),
        (new Regex(@"\\[dt]binom(?![A-Za-z])", RegexOptions.Compiled), @"\binom"),
        (new Regex(@"\\qquad(?![A-Za-z])", RegexOptions.Compiled), @"\;\;\;\;"),
        (new Regex(@"\\quad(?![A-Za-z])", RegexOptions.Compiled), @"\;\;"),
        (new Regex(@"\\implies(?![A-Za-z])", RegexOptions.Compiled), @"\Rightarrow"),
        (new Regex(@"\\impliedby(?![A-Za-z])", RegexOptions.Compiled), @"\Leftarrow"),
        (new Regex(@"\\iff(?![A-Za-z])", RegexOptions.Compiled), @"\Leftrightarrow"),
        (new Regex(@"\\gets(?![A-Za-z])", RegexOptions.Compiled), @"\leftarrow"),
        (new Regex(@"\\dots[cbmi]?(?![A-Za-z])", RegexOptions.Compiled), @"\ldots"),
        (new Regex(@"\\over(?:right|left)arrow(?![A-Za-z])", RegexOptions.Compiled), @"\vec"),
        (new Regex(@"\\[lr]vert(?![A-Za-z])", RegexOptions.Compiled), "|"),
        (new Regex(@"\\[lr]Vert(?![A-Za-z])", RegexOptions.Compiled), @"\|"),
        (new Regex(@"\\textnormal(?![A-Za-z])", RegexOptions.Compiled), @"\text"),
        (new Regex(@"\\mbox(?![A-Za-z])", RegexOptions.Compiled), @"\text"),
        (new Regex(@"\\hbox(?![A-Za-z])", RegexOptions.Compiled), @"\text"),
        (new Regex(@"\\bmod(?![A-Za-z])", RegexOptions.Compiled), @"\;\mathrm{mod}\;"),
        (new Regex(@"\\coloneqq(?![A-Za-z])", RegexOptions.Compiled), ":="),
        (new Regex(@"\\star(?![A-Za-z])", RegexOptions.Compiled), "*"),
        (new Regex(@"\\ast(?![A-Za-z])", RegexOptions.Compiled), "*"),
    ];

    private static readonly HashSet<string> FontCommands =
    [
        "operatorname", "mathbf", "mathbb", "boldsymbol", "bm",
        "mathsf", "mathfrak", "mathtt", "textbf", "textrm", "textit"
    ];

    private static readonly Dictionary<char, string> UnicodeMathSymbols = new()
    {
        ['×'] = @"\times ",
        ['÷'] = @"\div ",
        ['±'] = @"\pm ",
        ['∓'] = @"\mp ",
        ['≤'] = @"\le ",
        ['≥'] = @"\ge ",
        ['≠'] = @"\neq ",
        ['≈'] = @"\approx ",
        ['≡'] = @"\equiv ",
        ['∞'] = @"\infty ",
        ['·'] = @"\cdot ",
        ['°'] = @"^\circ ",
        ['→'] = @"\to ",
        ['←'] = @"\leftarrow ",
        ['⇒'] = @"\Rightarrow ",
        ['⇔'] = @"\Leftrightarrow ",
        ['∈'] = @"\in ",
        ['∉'] = @"\notin ",
        ['⊂'] = @"\subset ",
        ['⊆'] = @"\subseteq ",
        ['∪'] = @"\cup ",
        ['∩'] = @"\cap ",
        ['∀'] = @"\forall ",
        ['∃'] = @"\exists ",
        ['π'] = @"\pi ",
        ['α'] = @"\alpha ",
        ['β'] = @"\beta ",
        ['γ'] = @"\gamma ",
        ['δ'] = @"\delta ",
        ['θ'] = @"\theta ",
        ['λ'] = @"\lambda ",
        ['μ'] = @"\mu ",
        ['σ'] = @"\sigma ",
        ['ω'] = @"\omega ",
        ['Δ'] = @"\Delta ",
        ['Ω'] = @"\Omega ",
        ['∑'] = @"\sum ",
        ['∏'] = @"\prod ",
        ['∫'] = @"\int ",
        ['∂'] = @"\partial ",
        ['∠'] = @"\angle ",
        ['⊥'] = @"\perp ",
        ['∥'] = @"\parallel ",
        ['△'] = @"\triangle ",
        ['−'] = "-",
        ['–'] = "-",
        ['—'] = "-",
    };

    public static string Normalize(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0) return "";

        s = RowSpacingRegex.Replace(s, @"\\");
        s = DropArgCommandRegex.Replace(s, "");
        s = DropNoArgCommandRegex.Replace(s, " ");
        if (s.Contains(@"\begin{")) s = RewriteEnvironments(s);
        foreach (var (pattern, replacement) in SimpleCommandMaps)
            s = pattern.Replace(s, replacement);
        s = RewriteFontCommands(s);
        s = RewriteBareUnicodeAndCjk(s);
        return s.Trim();
    }

    private static readonly Regex BeginEnvironment = new(@"\\begin\{([A-Za-z*]+)\}");

    private static string RewriteEnvironments(string input)
    {
        // Iteratively rewrite innermost supported \begin{env}...\end{env} blocks.
        var current = input;
        for (var pass = 0; pass < 16; pass++)
        {
            var match = FindInnermostEnvironment(current);
            if (match == null) break;
            var (start, end, envName, body) = match.Value;
            var replacement = ConvertEnvironment(envName, body);
            if (replacement == null) break;
            current = string.Concat(current.AsSpan(0, start), replacement, current.AsSpan(end));
        }
        return current;
    }

    private static (int Start, int End, string Env, string Body)? FindInnermostEnvironment(string s)
    {
        var matches = BeginEnvironment.Matches(s);
        for (var idx = matches.Count - 1; idx >= 0; idx--)
        {
            var m = matches[idx];
            var env = m.Groups[1].Value;
            if (!IsRewritableEnvironment(env)) continue;
            var endToken = @"\end{" + env + "}";
            var closeIdx = s.IndexOf(endToken, m.Index + m.Length, StringComparison.Ordinal);
            if (closeIdx < 0) continue;
            var body = s[(m.Index + m.Length)..closeIdx];
            return (m.Index, closeIdx + endToken.Length, env, body);
        }
        return null;
    }

    private static bool IsRewritableEnvironment(string env) => env is
        "aligned" or "align*" or "alignat" or "alignat*" or "eqnarray" or "eqnarray*" or
        "gather" or "gather*" or "multline" or "multline*" or "split" or
        "cases" or "dcases" or "rcases" or
        "matrix" or "smallmatrix" or "bmatrix" or "Bmatrix" or "vmatrix" or "Vmatrix" or "array";

    private static string? ConvertEnvironment(string env, string body)
    {
        switch (env)
        {
            case "aligned":
            case "align*":
            case "eqnarray":
            case "eqnarray*":
            case "gather":
            case "gather*":
            case "multline":
            case "multline*":
            case "split":
                return @"\begin{align}" + body + @"\end{align}";
            case "alignat":
            case "alignat*":
                return @"\begin{align}" + StripLeadingBraceGroup(body) + @"\end{align}";
            case "cases":
            case "dcases":
            case "rcases":
                return @"\cases{" + body.Trim() + "}";
            case "matrix":
            case "smallmatrix":
                return @"\matrix{" + body.Trim() + "}";
            case "bmatrix":
                return @"\left[\matrix{" + body.Trim() + @"}\right]";
            case "Bmatrix":
                return @"\left\{\matrix{" + body.Trim() + @"}\right\}";
            case "vmatrix":
                return @"\left|\matrix{" + body.Trim() + @"}\right|";
            case "Vmatrix":
                return @"\left\|\matrix{" + body.Trim() + @"}\right\|";
            case "array":
                return @"\matrix{" + StripLeadingBraceGroup(body).Trim() + "}";
            default:
                return null;
        }
    }

    private static string StripLeadingBraceGroup(string s)
    {
        var i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i >= s.Length || s[i] != '{') return s;
        var depth = 0;
        for (var j = i; j < s.Length; j++)
        {
            if (s[j] == '{') depth++;
            else if (s[j] == '}')
            {
                depth--;
                if (depth == 0) return s[(j + 1)..];
            }
        }
        return s;
    }

    private static string RewriteFontCommands(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length && char.IsAsciiLetter(s[i + 1]))
            {
                var start = i + 1;
                var end = start;
                while (end < s.Length && char.IsAsciiLetter(s[end])) end++;
                var cmd = s[start..end];
                if (FontCommands.Contains(cmd))
                {
                    var brace = end;
                    while (brace < s.Length && char.IsWhiteSpace(s[brace])) brace++;
                    if (brace < s.Length && s[brace] == '{')
                    {
                        var close = FindMatchingBrace(s, brace);
                        if (close > brace)
                        {
                            var content = s[(brace + 1)..close];
                            var hasNonAscii = content.Any(c => c > 127);
                            sb.Append(hasNonAscii ? @"\text{" : @"\mathrm{").Append(content).Append('}');
                            i = close + 1;
                            continue;
                        }
                    }
                }
                sb.Append(s, i, end - i);
                i = end;
                continue;
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    private static string RewriteBareUnicodeAndCjk(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        var i = 0;
        while (i < s.Length)
        {
            // Keep \text{...} content untouched so we never double-wrap Chinese inside \text{}.
            if (s[i] == '\\' && s.AsSpan(i).StartsWith(@"\text".AsSpan()) &&
                (i + 5 == s.Length || !char.IsAsciiLetter(s[i + 5])))
            {
                var brace = i + 5;
                while (brace < s.Length && char.IsWhiteSpace(s[brace])) brace++;
                if (brace < s.Length && s[brace] == '{')
                {
                    var close = FindMatchingBrace(s, brace);
                    if (close > brace)
                    {
                        sb.Append(s, i, close - i + 1);
                        i = close + 1;
                        continue;
                    }
                }
            }

            // Preserve LaTeX command tokens.
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                sb.Append(s, i, 2);
                i += 2;
                continue;
            }

            if (UnicodeMathSymbols.TryGetValue(s[i], out var tex))
            {
                sb.Append(tex);
                i++;
                continue;
            }

            // Wrap contiguous bare CJK / fullwidth punctuation runs into \text{...}.
            if (IsCjkOrFullwidth(s[i]))
            {
                var start = i;
                while (i < s.Length && IsCjkOrFullwidth(s[i])) i++;
                sb.Append(@"\text{").Append(s, start, i - start).Append('}');
                continue;
            }

            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    private static int FindMatchingBrace(string s, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static bool IsCjkOrFullwidth(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\u3000' && c <= '\u303F') ||
        (c >= '\uFF00' && c <= '\uFFEF');
}

/// <summary>
/// Renders LaTeX math strings into frozen WPF <see cref="DrawingImage"/> vectors via WpfMath,
/// with bounded caching and symmetric axis-centered canvases for inline baseline alignment.
/// </summary>
internal static class LatexRenderer
{
    private const int MaxFormulaChars = 4000;
    private const int MaxCacheEntries = 256;
    private const string TextFontName = "Microsoft YaHei UI";

    internal readonly record struct CacheKey(string Source, bool Display, int FontTenths, uint Argb);
    private static readonly Dictionary<CacheKey, RenderedFormula?> Cache = [];
    private static readonly Queue<CacheKey> CacheOrder = new();

    // Keep each batch alive even when another document evicts entries from the shared cache.
    [ThreadStatic] private static Batch? activeBatch;
    [ThreadStatic] internal static int DrawCount;

    internal sealed class Batch
    {
        private readonly Dictionary<CacheKey, RenderedFormula?> images = new();

        internal void Prepare(string source, bool display, double size, Brush brush)
        {
            var key = Key(source, display, size, brush);
            if (images.ContainsKey(key)) return;
            TryRender(source, display, size, brush, out var image);
            images[key] = image;
        }

        internal void Apply(Action append)
        {
            var previous = activeBatch;
            activeBatch = this;
            try { append(); }
            finally { activeBatch = previous; }
        }

        internal bool Find(CacheKey key, out RenderedFormula? image) => images.TryGetValue(key, out image);
    }

    private static CacheKey Key(string source, bool display, double size, Brush brush) =>
        new(source, display, (int)Math.Round(size * 10), BrushArgb(brush));

    public static bool TryRender(
        string rawLatex,
        bool displayMode,
        double fontSize,
        Brush foreground,
        out RenderedFormula? rendered)
    {
        rendered = null;
        if (string.IsNullOrWhiteSpace(rawLatex) || rawLatex.Length > MaxFormulaChars) return false;

        var key = Key(rawLatex, displayMode, fontSize, foreground);
        if (activeBatch != null && activeBatch.Find(key, out rendered)) return rendered != null;
        // Only frozen images cross dispatchers. Never hold the cache lock while drawing.
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                rendered = cached;
                return cached != null;
            }
        }
        DrawCount++;
        rendered = RenderCore(rawLatex, displayMode, fontSize, foreground);
        lock (Cache)
        {
            if (!Cache.ContainsKey(key)) Store(key, rendered);
        }
        return rendered != null;
    }

    private static RenderedFormula? RenderCore(string rawLatex, bool displayMode, double fontSize, Brush foreground)
    {
        var normalized = LatexNormalizer.Normalize(rawLatex);
        if (normalized.Length == 0) return null;

        try
        {
            var formula = WpfTeXFormulaParser.Instance.Parse(normalized);
            var style = displayMode ? TexStyle.Display : TexStyle.Text;
            var scale = displayMode ? fontSize * 1.18 : fontSize * 1.05;
            var env = WpfTeXEnvironment.Create(style, scale, TextFontName, foreground);

            // Measure exact TeX box metrics (width, ascent above baseline, descent below baseline)
            // using the public IElementRenderer hook with zero reflection.
            var probe = new BoxMetricsProbe();
            formula.RenderTo(probe, env, 0, 0);

            var rawGroup = new DrawingGroup();
            using (var dc = rawGroup.Open())
            {
                formula.RenderTo(dc, env, scale, 0, 0);
            }

            var bounds = rawGroup.Bounds;
            if (bounds.IsEmpty || double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height) ||
                bounds.Width <= 0 || bounds.Height <= 0)
                return null;

            // Compute canvas dimensions & placement.
            var boxAscent = probe.Found ? probe.Height * scale : bounds.Height * 0.78;
            var boxDescent = probe.Found ? probe.Depth * scale : bounds.Height * 0.22;
            var padX = displayMode ? 4.0 : 1.5;
            var leftOverflow = Math.Max(0, -bounds.X);
            var drawX = padX + leftOverflow;
            var canvasWidth = Math.Ceiling(Math.Max(bounds.Right, probe.Found ? probe.Width * scale : bounds.Right) + leftOverflow + padX * 2);

            double drawY;
            double canvasHeight;
            if (displayMode)
            {
                var padY = 4.0;
                var topOverflow = Math.Max(0, -bounds.Y);
                drawY = padY + topOverflow;
                canvasHeight = Math.Ceiling(Math.Max(bounds.Bottom, boxAscent + boxDescent) + topOverflow + padY * 2);
            }
            else
            {
                // Symmetric canvas around the mathematical axis (~0.28 em above baseline) so that
                // InlineUIContainer with BaselineAlignment.Center aligns the formula's baseline
                // seamlessly with surrounding CJK/Latin text while never overlapping adjacent lines.
                var axisHeight = fontSize * 0.28;
                var topOverflow = Math.Max(0, -bounds.Y);
                var visualAscent = Math.Max(boxAscent + topOverflow, axisHeight) + 1.0;
                var visualDescent = Math.Max(Math.Max(boxDescent, bounds.Bottom - boxAscent), 0) + 1.0;
                var half = Math.Max(visualAscent - axisHeight, visualDescent + axisHeight);
                var targetBaselineY = half + axisHeight;
                drawY = targetBaselineY - boxAscent;
                canvasHeight = Math.Ceiling(half * 2.0);
            }

            var finalGroup = new DrawingGroup();
            using (var dc = finalGroup.Open())
            {
                // Transparent anchor rect locks DrawingImage bounds to exact canvas dimensions.
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, canvasWidth, canvasHeight));
                dc.PushTransform(new TranslateTransform(drawX, drawY));
                dc.DrawDrawing(rawGroup);
                dc.Pop();
            }
            finalGroup.Freeze();

            var image = new DrawingImage(finalGroup);
            image.Freeze();
            return new RenderedFormula(image, canvasWidth, canvasHeight, rawLatex.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static void Store(CacheKey key, RenderedFormula? value)
    {
        if (Cache.Count >= MaxCacheEntries)
        {
            while (CacheOrder.Count > MaxCacheEntries / 2)
                Cache.Remove(CacheOrder.Dequeue());
        }
        Cache[key] = value;
        CacheOrder.Enqueue(key);
    }

    private static uint BrushArgb(Brush brush)
    {
        if (brush is SolidColorBrush solid)
        {
            var c = solid.Color;
            return ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        }
        return 0xFF172F39;
    }

    /// <summary>Captures the root TeX box dimensions without emitting any visuals.</summary>
    private sealed class BoxMetricsProbe : IElementRenderer
    {
        public bool Found { get; private set; }
        public double Width { get; private set; }
        public double Height { get; private set; }
        public double Depth { get; private set; }

        public void RenderElement(Box box, double x, double y)
        {
            if (Found) return;
            Found = true;
            Width = box.TotalWidth;
            Height = box.Height;
            Depth = box.Depth;
        }

        public void RenderCharacter(CharInfo info, double x, double y, IBrush? foreground) { }
        public void RenderRectangle(XamlMath.Rendering.Rectangle rectangle, IBrush? foreground) { }
        public void RenderLine(XamlMath.Rendering.Point point0, XamlMath.Rendering.Point point1, IBrush? foreground) { }
        public void RenderTransformed(Box box, IEnumerable<Transformation> transforms, double x, double y) { }
        public void FinishRendering() { }
    }
}
