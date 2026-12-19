using System.Text;

namespace FinEduApp;

/// <summary>
/// Converts common LaTeX math into native Office Math (OMML) markup for DOCX delivery,
/// so Word shows real equation objects (editable OMML, not flattened text). The in-app
/// preview and PNG delivery keep using WpfMath; <see cref="LatexText"/> remains the
/// fallback when a formula cannot be parsed.
/// </summary>
internal static class LatexOmml
{
    internal const string M = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    // Pre-emptive limits: StackOverflowException cannot be caught in .NET, so oversized or
    // deeply nested formulas are rejected before recursion can exhaust the stack.
    internal const int MaxInputLength = 4000;
    internal const int MaxDepth = 64;

    /// <summary>Controlled unwind thrown when a recursion limit is exceeded.</summary>
    private sealed class FormulaLimitException : Exception { }

    // ---------------------------------------------------------------- public API

    /// <summary>Returns an <c>m:oMathPara</c> fragment for display math, or null to fall back to text.</summary>
    public static string? BuildDisplay(string? latex, string jc = "center")
    {
        var nodes = ParseSafe(latex);
        if (nodes == null) return null;
        try
        {
            var sb = new StringBuilder();
            sb.Append("<m:oMathPara><m:oMathParaPr><m:jc m:val=\"").Append(jc).Append("\"/></m:oMathParaPr>");
            WriteMathBody(sb, nodes);
            sb.Append("</m:oMathPara>");
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Returns an <c>m:oMath</c> fragment for inline math, or null to fall back to text.</summary>
    public static string? BuildInline(string? latex)
    {
        var nodes = ParseSafe(latex);
        if (nodes == null) return null;
        try
        {
            var sb = new StringBuilder();
            WriteMathBody(sb, nodes);
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static List<Node>? ParseSafe(string? latex)
    {
        if (string.IsNullOrWhiteSpace(latex) || latex.Length > MaxInputLength) return null;
        var source = latex.Trim();
        if (source.Length >= 2 && source[0] == '$' && source[^1] == '$')
            source = source.Trim('$');
        else if (source.Length >= 2 && source[0] == '$' && source.IndexOf('$', 1) < 0)
            source = source[1..];
        if (source.Length > MaxInputLength) return null;
        try
        {
            var parser = new Parser(source);
            var nodes = parser.ParseAll();
            if (nodes.Count == 0 || !HasContent(nodes)) return null;
            return nodes;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasContent(IEnumerable<Node> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case TextNode t when t.Text.Length > 0:
                case FracNode or SqrtNode or ScriptNode or DelimNode or MatrixNode or EqArrayNode or NaryNode or AccentNode or BarNode or GroupChrNode or LimNode:
                    return true;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- AST nodes

    private readonly record struct RunStyle(bool Normal = false, bool Bold = false, bool Italic = false, bool Upright = false, string? Script = null, string? Font = null);

    private abstract class Node { }

    private sealed class TextNode : Node
    {
        public TextNode(string text, RunStyle style = default) { Text = text; Style = style; }
        public string Text { get; set; }
        public RunStyle Style { get; set; }
    }

    private sealed class RowNode : Node
    {
        public RowNode() { }
        public RowNode(IEnumerable<Node> items) { Items.AddRange(items); }
        public List<Node> Items { get; } = new();
    }

    private sealed class EmptyNode : Node
    {
        public static readonly EmptyNode Instance = new();
    }

    private sealed class AmpNode : Node
    {
        public static readonly AmpNode Instance = new();
    }

    private sealed class RowBreakNode : Node
    {
        public static readonly RowBreakNode Instance = new();
    }

    private sealed class FracNode : Node
    {
        public RowNode Num { get; set; } = new();
        public RowNode Den { get; set; } = new();
        public string Type { get; set; } = "bar";
    }

    private sealed class SqrtNode : Node
    {
        public RowNode? Deg { get; set; }
        public RowNode Body { get; set; } = new();
    }

    private sealed class ScriptNode : Node
    {
        public Node Base { get; set; } = new RowNode();
        public RowNode? Sub { get; set; }
        public RowNode? Sup { get; set; }
    }

    private sealed class DelimNode : Node
    {
        public string Open { get; set; } = "(";
        public string Close { get; set; } = ")";
        public string? Sep { get; set; }
        public List<RowNode> Bodies { get; } = new();
    }

    private sealed class MatrixNode : Node
    {
        public List<List<RowNode>> Rows { get; } = new();
        public List<string> Justify { get; set; } = new();
    }

    private sealed class EqArrayNode : Node
    {
        public List<RowNode> Rows { get; } = new();
    }

    private sealed class NaryNode : Node
    {
        public string Chr { get; set; } = "\u2211";
        public string LimLoc { get; set; } = "undOvr";
        public RowNode? Sub { get; set; }
        public RowNode? Sup { get; set; }
        public RowNode Body { get; set; } = new();
    }

    private sealed class AccentNode : Node
    {
        public string Chr { get; set; } = "\u0302";
        public RowNode Body { get; set; } = new();
    }

    private sealed class BarNode : Node
    {
        public string Pos { get; set; } = "top";
        public RowNode Body { get; set; } = new();
    }

    private sealed class GroupChrNode : Node
    {
        public string Chr { get; set; } = "\u23DF";
        public string Pos { get; set; } = "bot";
        public string VertJc { get; set; } = "top";
        public RowNode Body { get; set; } = new();
    }

    private sealed class LimNode : Node
    {
        public RowNode Base { get; set; } = new();
        public RowNode Lim { get; set; } = new();
        public bool Lower { get; set; } = true;
    }

    // ---------------------------------------------------------------- tables

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["times"] = "\u00D7", ["cdot"] = "\u00B7", ["div"] = "\u00F7", ["pm"] = "\u00B1", ["mp"] = "\u2213",
        ["le"] = "\u2264", ["leq"] = "\u2264", ["ge"] = "\u2265", ["geq"] = "\u2265", ["ne"] = "\u2260", ["neq"] = "\u2260",
        ["lt"] = "<", ["gt"] = ">", ["approx"] = "\u2248", ["equiv"] = "\u2261", ["sim"] = "\u223C", ["simeq"] = "\u2243", ["cong"] = "\u2245",
        ["propto"] = "\u221D", ["infty"] = "\u221E", ["angle"] = "\u2220", ["triangle"] = "\u25B3", ["perp"] = "\u22A5", ["parallel"] = "\u2225",
        ["because"] = "\u2235", ["therefore"] = "\u2234", ["in"] = "\u2208", ["notin"] = "\u2209", ["ni"] = "\u220B",
        ["subset"] = "\u2282", ["subseteq"] = "\u2286", ["supset"] = "\u2283", ["supseteq"] = "\u2287", ["cup"] = "\u222A", ["cap"] = "\u2229",
        ["emptyset"] = "\u2205", ["varnothing"] = "\u2205", ["forall"] = "\u2200", ["exists"] = "\u2203", ["neg"] = "\u00AC", ["lnot"] = "\u00AC",
        ["land"] = "\u2227", ["wedge"] = "\u2227", ["lor"] = "\u2228", ["vee"] = "\u2228",
        ["to"] = "\u2192", ["rightarrow"] = "\u2192", ["leftarrow"] = "\u2190", ["gets"] = "\u2190", ["leftrightarrow"] = "\u2194",
        ["Rightarrow"] = "\u21D2", ["Leftarrow"] = "\u21D0", ["Leftrightarrow"] = "\u21D4", ["implies"] = "\u21D2", ["iff"] = "\u21D4",
        ["uparrow"] = "\u2191", ["downarrow"] = "\u2193", ["mapsto"] = "\u21A6", ["longrightarrow"] = "\u27F6", ["longleftarrow"] = "\u27F5",
        ["partial"] = "\u2202", ["nabla"] = "\u2207", ["dots"] = "\u2026", ["ldots"] = "\u2026", ["cdots"] = "\u22EF", ["vdots"] = "\u22EE", ["ddots"] = "\u22F1",
        ["circ"] = "\u2218", ["degree"] = "\u00B0", ["prime"] = "\u2032", ["star"] = "\u22C6", ["ast"] = "\u2217", ["bullet"] = "\u2022",
        ["oplus"] = "\u2295", ["otimes"] = "\u2297", ["mid"] = "|", ["vert"] = "|", ["Vert"] = "\u2016", ["lvert"] = "|", ["rvert"] = "|",
        ["lVert"] = "\u2016", ["rVert"] = "\u2016", ["left|"] = "|", ["backslash"] = "\\",
        ["alpha"] = "\u03B1", ["beta"] = "\u03B2", ["gamma"] = "\u03B3", ["delta"] = "\u03B4", ["epsilon"] = "\u03B5", ["varepsilon"] = "\u03B5",
        ["zeta"] = "\u03B6", ["eta"] = "\u03B7", ["theta"] = "\u03B8", ["vartheta"] = "\u03D1", ["iota"] = "\u03B9", ["kappa"] = "\u03BA",
        ["lambda"] = "\u03BB", ["mu"] = "\u03BC", ["nu"] = "\u03BD", ["xi"] = "\u03BE", ["omicron"] = "\u03BF", ["pi"] = "\u03C0", ["varpi"] = "\u03D6",
        ["rho"] = "\u03C1", ["varrho"] = "\u03F1", ["sigma"] = "\u03C3", ["varsigma"] = "\u03C2", ["tau"] = "\u03C4", ["upsilon"] = "\u03C5",
        ["phi"] = "\u03C6", ["varphi"] = "\u03C6", ["chi"] = "\u03C7", ["psi"] = "\u03C8", ["omega"] = "\u03C9",
        ["Gamma"] = "\u0393", ["Delta"] = "\u0394", ["Theta"] = "\u0398", ["Lambda"] = "\u039B", ["Xi"] = "\u039E", ["Pi"] = "\u03A0",
        ["Sigma"] = "\u03A3", ["Upsilon"] = "\u03A5", ["Phi"] = "\u03A6", ["Psi"] = "\u03A8", ["Omega"] = "\u03A9",
        ["langle"] = "\u27E8", ["rangle"] = "\u27E9", ["lfloor"] = "\u230A", ["rfloor"] = "\u230B", ["lceil"] = "\u2308", ["rceil"] = "\u2309",
        ["lbrace"] = "{", ["rbrace"] = "}", ["lbrack"] = "[", ["rbrack"] = "]",
        ["colon"] = ":", ["iff"] = "\u21D4", ["square"] = "\u25A1", ["blacksquare"] = "\u25A0", ["checkmark"] = "\u2713",
        ["ell"] = "\u2113", ["hbar"] = "\u210F", ["Re"] = "\u211C", ["Im"] = "\u2111", ["aleph"] = "\u2135",
    };

    private static readonly HashSet<string> FunctionNames = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "cot", "sec", "csc", "arcsin", "arccos", "arctan", "arccot",
        "sinh", "cosh", "tanh", "coth", "log", "ln", "lg", "exp", "det", "gcd", "dim", "ker", "arg", "deg", "hom", "Pr",
    };

    private static readonly HashSet<string> LimitFunctions = new(StringComparer.Ordinal)
    {
        "lim", "max", "min", "sup", "inf", "limsup", "liminf",
    };

    private static readonly Dictionary<string, (string Chr, string LimLoc)> NaryCommands = new(StringComparer.Ordinal)
    {
        ["sum"] = ("\u2211", "undOvr"), ["prod"] = ("\u220F", "undOvr"), ["coprod"] = ("\u2210", "undOvr"),
        ["int"] = ("\u222B", "subSup"), ["iint"] = ("\u222C", "subSup"), ["iiint"] = ("\u222D", "subSup"), ["oint"] = ("\u222E", "subSup"),
        ["bigcup"] = ("\u22C3", "undOvr"), ["bigcap"] = ("\u22C2", "undOvr"), ["bigvee"] = ("\u22C1", "undOvr"), ["bigwedge"] = ("\u22C0", "undOvr"),
        ["bigoplus"] = ("\u2A01", "undOvr"), ["bigotimes"] = ("\u2A02", "undOvr"),
    };

    private static readonly Dictionary<string, string> AccentCommands = new(StringComparer.Ordinal)
    {
        ["vec"] = "\u20D7", ["overrightarrow"] = "\u20D7", ["overleftarrow"] = "\u20D6",
        ["hat"] = "\u0302", ["widehat"] = "\u0302", ["bar"] = "\u0304", ["tilde"] = "\u0303", ["widetilde"] = "\u0303",
        ["dot"] = "\u0307", ["ddot"] = "\u0308", ["check"] = "\u030C", ["breve"] = "\u0306",
        ["acute"] = "\u0301", ["grave"] = "\u0300", ["mathring"] = "\u030A",
    };

    private static readonly Dictionary<string, string> Fences = new(StringComparer.Ordinal)
    {
        ["langle"] = "\u27E8", ["rangle"] = "\u27E9", ["lfloor"] = "\u230A", ["rfloor"] = "\u230B",
        ["lceil"] = "\u2308", ["rceil"] = "\u2309", ["vert"] = "|", ["Vert"] = "\u2016", ["lvert"] = "|", ["rvert"] = "|",
        ["lVert"] = "\u2016", ["rVert"] = "\u2016", ["lbrace"] = "{", ["rbrace"] = "}", ["lbrack"] = "[", ["rbrack"] = "]",
        ["backslash"] = "\\", ["uparrow"] = "\u2191", ["downarrow"] = "\u2193",
    };

    // ---------------------------------------------------------------- writers

    private static string Esc(string s)
    {
        var clean = StudyOffice.CleanXmlText(s);
        var sb = new StringBuilder(clean.Length + 8);
        foreach (var c in clean)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static void WriteMathBody(StringBuilder sb, List<Node> nodes)
    {
        sb.Append("<m:oMath>");
        if (nodes.Any(n => n is RowBreakNode))
        {
            var rows = SplitRows(nodes);
            var cols = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
            if (rows.Count == 0) { sb.Append("</m:oMath>"); return; }
            if (cols > 1) WriteMatrix(sb, rows, JustifyAlternating(cols), 0);
            else WriteEqArray(sb, rows.Select(r => r[0]).ToList(), 0);
        }
        else if (nodes.Any(n => n is AmpNode))
        {
            var cells = SplitCells(nodes);
            WriteMatrix(sb, new List<List<RowNode>> { cells }, JustifyAlternating(cells.Count), 0);
        }
        else
        {
            WriteRow(sb, nodes, 0);
        }
        sb.Append("</m:oMath>");
    }

    private static List<string> JustifyAlternating(int cols)
    {
        var list = new List<string>(cols);
        for (var i = 0; i < cols; i++) list.Add(i % 2 == 0 ? "right" : "left");
        return list;
    }

    private static List<List<RowNode>> SplitRows(List<Node> nodes)
    {
        var rows = new List<List<RowNode>>();
        var row = new List<RowNode>();
        var cell = new RowNode();
        foreach (var node in nodes)
        {
            if (node is AmpNode) { row.Add(cell); cell = new RowNode(); }
            else if (node is RowBreakNode) { row.Add(cell); rows.Add(row); row = new List<RowNode>(); cell = new RowNode(); }
            else cell.Items.Add(node);
        }
        row.Add(cell);
        rows.Add(row);
        // Drop leading/trailing rows that are completely empty (e.g. source ending with "\\").
        while (rows.Count > 1 && rows[^1].All(c => c.Items.All(i => i is EmptyNode))) rows.RemoveAt(rows.Count - 1);
        while (rows.Count > 1 && rows[0].All(c => c.Items.All(i => i is EmptyNode))) rows.RemoveAt(0);
        return rows;
    }

    private static List<RowNode> SplitCells(List<Node> nodes)
    {
        var cells = new List<RowNode>();
        var cell = new RowNode();
        foreach (var node in nodes)
        {
            if (node is AmpNode) { cells.Add(cell); cell = new RowNode(); }
            else if (node is not RowBreakNode) cell.Items.Add(node);
        }
        cells.Add(cell);
        return cells;
    }

    private static int NextDepth(int depth)
    {
        if (depth >= MaxDepth) throw new FormulaLimitException();
        return depth + 1;
    }

    private static void WriteRow(StringBuilder sb, IEnumerable<Node> items, int depth)
    {
        depth = NextDepth(depth);
        var buffer = new StringBuilder();
        var hasStyle = false;
        var style = default(RunStyle);

        void Flush()
        {
            if (buffer.Length > 0) WriteRun(sb, buffer.ToString(), style);
            buffer.Clear();
            hasStyle = false;
        }

        foreach (var node in items)
        {
            if (node is TextNode text)
            {
                if (text.Text.Length == 0) continue;
                if (hasStyle && style != text.Style) Flush();
                style = text.Style;
                hasStyle = true;
                buffer.Append(text.Text);
            }
            else
            {
                Flush();
                WriteNode(sb, node, depth);
            }
        }
        Flush();
    }

    private static void WriteNode(StringBuilder sb, Node node, int depth)
    {
        depth = NextDepth(depth);
        switch (node)
        {
            case TextNode text:
                WriteRun(sb, text.Text, text.Style);
                break;
            case RowNode row:
                WriteRow(sb, row.Items, depth);
                break;
            case FracNode frac:
                sb.Append("<m:f>");
                if (frac.Type != "bar")
                    sb.Append("<m:fPr><m:type m:val=\"").Append(frac.Type).Append("\"/></m:fPr>");
                WriteRowArg(sb, "m:num", frac.Num, depth);
                WriteRowArg(sb, "m:den", frac.Den, depth);
                sb.Append("</m:f>");
                break;
            case SqrtNode sqrt:
                sb.Append("<m:rad>");
                if (sqrt.Deg == null || !HasContent(sqrt.Deg.Items))
                {
                    sb.Append("<m:radPr><m:degHide m:val=\"1\"/></m:radPr><m:deg/>");
                }
                else
                {
                    sb.Append("<m:radPr/>");
                    WriteRowArg(sb, "m:deg", sqrt.Deg, depth);
                }
                WriteRowArg(sb, "m:e", sqrt.Body, depth);
                sb.Append("</m:rad>");
                break;
            case ScriptNode script:
                if (script.Sub != null && script.Sup != null)
                {
                    sb.Append("<m:sSubSup>");
                    WriteNodeArg(sb, "m:e", script.Base, depth);
                    WriteRowArg(sb, "m:sub", script.Sub, depth);
                    WriteRowArg(sb, "m:sup", script.Sup, depth);
                    sb.Append("</m:sSubSup>");
                }
                else if (script.Sub != null)
                {
                    sb.Append("<m:sSub>");
                    WriteNodeArg(sb, "m:e", script.Base, depth);
                    WriteRowArg(sb, "m:sub", script.Sub, depth);
                    sb.Append("</m:sSub>");
                }
                else
                {
                    sb.Append("<m:sSup>");
                    WriteNodeArg(sb, "m:e", script.Base, depth);
                    WriteRowArg(sb, "m:sup", script.Sup ?? new RowNode(), depth);
                    sb.Append("</m:sSup>");
                }
                break;
            case DelimNode delim:
                sb.Append("<m:d><m:dPr><m:begChr m:val=\"").Append(Esc(delim.Open)).Append("\"/>");
                if (delim.Bodies.Count > 1)
                    sb.Append("<m:sepChr m:val=\"").Append(Esc(delim.Sep ?? "|")).Append("\"/>");
                // An omitted right delimiter is valid for \left\{...\right. style
                // expressions; an empty m:val is not accepted by Word's OMML parser.
                if (!string.IsNullOrEmpty(delim.Close))
                    sb.Append("<m:endChr m:val=\"").Append(Esc(delim.Close)).Append("\"/>");
                sb.Append("</m:dPr>");
                foreach (var body in delim.Bodies) WriteRowArg(sb, "m:e", body, depth);
                sb.Append("</m:d>");
                break;
            case MatrixNode matrix:
                WriteMatrix(sb, matrix.Rows, matrix.Justify, depth);
                break;
            case EqArrayNode eqArray:
                WriteEqArray(sb, eqArray.Rows, depth);
                break;
            case NaryNode nary:
                sb.Append("<m:nary><m:naryPr><m:chr m:val=\"").Append(Esc(nary.Chr)).Append("\"/><m:limLoc m:val=\"").Append(nary.LimLoc).Append("\"/>");
                if (nary.Sub == null || !HasContent(nary.Sub.Items)) sb.Append("<m:subHide m:val=\"1\"/>");
                if (nary.Sup == null || !HasContent(nary.Sup.Items)) sb.Append("<m:supHide m:val=\"1\"/>");
                sb.Append("</m:naryPr>");
                WriteRowArg(sb, "m:sub", nary.Sub, depth);
                WriteRowArg(sb, "m:sup", nary.Sup, depth);
                WriteRowArg(sb, "m:e", nary.Body, depth);
                sb.Append("</m:nary>");
                break;
            case AccentNode accent:
                sb.Append("<m:acc><m:accPr><m:chr m:val=\"").Append(Esc(accent.Chr)).Append("\"/></m:accPr>");
                WriteRowArg(sb, "m:e", accent.Body, depth);
                sb.Append("</m:acc>");
                break;
            case BarNode bar:
                sb.Append("<m:bar><m:barPr><m:pos m:val=\"").Append(bar.Pos).Append("\"/></m:barPr>");
                WriteRowArg(sb, "m:e", bar.Body, depth);
                sb.Append("</m:bar>");
                break;
            case GroupChrNode group:
                sb.Append("<m:groupChr><m:groupChrPr><m:chr m:val=\"").Append(Esc(group.Chr)).Append("\"/><m:pos m:val=\"")
                    .Append(group.Pos).Append("\"/><m:vertJc m:val=\"").Append(group.VertJc).Append("\"/></m:groupChrPr>");
                WriteRowArg(sb, "m:e", group.Body, depth);
                sb.Append("</m:groupChr>");
                break;
            case LimNode lim:
                sb.Append(lim.Lower ? "<m:limLow>" : "<m:limUpp>");
                WriteRowArg(sb, "m:e", lim.Base, depth);
                WriteRowArg(sb, "m:lim", lim.Lim, depth);
                sb.Append(lim.Lower ? "</m:limLow>" : "</m:limUpp>");
                break;
            case EmptyNode:
            case AmpNode:
            case RowBreakNode:
                break;
        }
    }

    private static void WriteMatrix(StringBuilder sb, List<List<RowNode>> rows, IReadOnlyList<string> justify, int depth)
    {
        depth = NextDepth(depth);
        if (rows.Count == 0) return;
        var cols = rows.Max(r => r.Count);
        if (cols == 0) return;
        sb.Append("<m:m>");
        if (justify.Count > 0)
        {
            sb.Append("<m:mPr><m:mcs>");
            for (var i = 0; i < cols; i++)
            {
                var jc = i < justify.Count ? justify[i] : "center";
                sb.Append("<m:mc><m:mcPr><m:count m:val=\"1\"/><m:mcJc m:val=\"").Append(jc).Append("\"/></m:mcPr></m:mc>");
            }
            sb.Append("</m:mcs></m:mPr>");
        }
        foreach (var row in rows)
        {
            if (row.Count == 0) continue;
            sb.Append("<m:mr>");
            foreach (var cell in row) WriteRowArg(sb, "m:e", cell, depth);
            sb.Append("</m:mr>");
        }
        sb.Append("</m:m>");
    }

    private static void WriteEqArray(StringBuilder sb, List<RowNode> rows, int depth)
    {
        depth = NextDepth(depth);
        if (rows.Count == 0) return;
        sb.Append("<m:eqArr>");
        foreach (var row in rows) WriteRowArg(sb, "m:e", row, depth);
        sb.Append("</m:eqArr>");
    }

    private static void WriteRowArg(StringBuilder sb, string name, RowNode? row, int depth)
    {
        depth = NextDepth(depth);
        if (row == null || !HasContent(row.Items))
        {
            sb.Append('<').Append(name).Append("/>");
            return;
        }
        sb.Append('<').Append(name).Append('>');
        WriteRow(sb, row.Items, depth);
        sb.Append("</").Append(name).Append('>');
    }

    private static void WriteNodeArg(StringBuilder sb, string name, Node? node, int depth)
    {
        depth = NextDepth(depth);
        if (node == null)
        {
            sb.Append('<').Append(name).Append("/>");
            return;
        }
        sb.Append('<').Append(name).Append('>');
        WriteNode(sb, node, depth);
        sb.Append("</").Append(name).Append('>');
    }

    private static void WriteRun(StringBuilder sb, string text, RunStyle style)
    {
        if (text.Length == 0) return;
        sb.Append("<m:r>");
        if (style.Normal)
        {
            var font = style.Font ?? "Cambria Math";
            sb.Append("<m:rPr><m:nor/></m:rPr><w:rPr><w:rFonts w:ascii=\"").Append(font).Append("\" w:hAnsi=\"").Append(font)
                .Append("\" w:eastAsia=\"Microsoft YaHei\"/>");
            if (style.Bold) sb.Append("<w:b/>");
            if (style.Italic) sb.Append("<w:i/>");
            sb.Append("</w:rPr>");
        }
        else if (style.Script != null || style.Upright || style.Bold || style.Italic)
        {
            sb.Append("<m:rPr>");
            if (style.Script != null) sb.Append("<m:scr m:val=\"").Append(style.Script).Append("\"/>");
            var sty = style.Bold && style.Italic ? "bi" : style.Bold ? "b" : style.Italic ? "i" : "p";
            sb.Append("<m:sty m:val=\"").Append(sty).Append("\"/></m:rPr>");
        }
        sb.Append("<m:t xml:space=\"preserve\">").Append(Esc(text)).Append("</m:t></m:r>");
    }

    // ---------------------------------------------------------------- parser

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        private int _depth;

        public Parser(string source, int depth = 0) { _s = source; _depth = depth; }

        private bool Eof => _i >= _s.Length;

        private DepthScope Enter()
        {
            if (++_depth > MaxDepth)
            {
                _depth--;
                throw new FormulaLimitException();
            }
            return new DepthScope(this);
        }

        private readonly struct DepthScope : IDisposable
        {
            private readonly Parser _parser;
            public DepthScope(Parser parser) => _parser = parser;
            public void Dispose() => _parser._depth--;
        }

        private void SkipWs()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }

        public List<Node> ParseAll()
        {
            using var scope = Enter();
            var nodes = ParseSeq(stopAmp: false, stopRow: false, stopRight: false, stopMiddle: false, stopEnd: false);
            return nodes;
        }

        private List<Node> ParseSeq(bool stopAmp, bool stopRow, bool stopRight, bool stopMiddle, bool stopEnd)
        {
            using var scope = Enter();
            var nodes = new List<Node>();
            while (true)
            {
                SkipWs();
                if (Eof) break;
                var c = _s[_i];
                if (c == '}') break;
                if (c == '&')
                {
                    if (stopAmp) break;
                    _i++;
                    nodes.Add(AmpNode.Instance);
                    continue;
                }
                if (c == '\\')
                {
                    var name = PeekCommandName();
                    if (name == "\\")
                    {
                        if (stopRow) break;
                        ConsumeCommandName();
                        SkipRowSpacing();
                        nodes.Add(RowBreakNode.Instance);
                        continue;
                    }
                    if (name == "right" && stopRight) break;
                    if (name == "middle" && stopMiddle) break;
                    if (name == "end" && stopEnd) break;
                    if (NaryCommands.TryGetValue(name, out var naryInfo))
                    {
                        ConsumeCommandName();
                        var nary = ParseNary(naryInfo);
                        var rest = ParseSeq(stopAmp, stopRow, stopRight, stopMiddle, stopEnd);
                        nary.Body = new RowNode(rest);
                        nodes.Add(nary);
                        break;
                    }
                }
                var atom = ParseAtomWithScripts();
                if (atom == null) { _i++; continue; }
                nodes.Add(atom);
            }
            return nodes;
        }

        private NaryNode ParseNary((string Chr, string LimLoc) info)
        {
            using var scope = Enter();
            var nary = new NaryNode { Chr = info.Chr, LimLoc = info.LimLoc };
            for (var k = 0; k < 6; k++)
            {
                SkipWs();
                if (Eof) break;
                var c = _s[_i];
                if (c == '_' && nary.Sub == null)
                {
                    _i++;
                    nary.Sub = ParseArgRow();
                }
                else if (c == '^' && nary.Sup == null)
                {
                    _i++;
                    nary.Sup = ParseArgRow();
                }
                else if (c == '\\')
                {
                    var name = PeekCommandName();
                    if (name is "limits" or "nolimits" or "displaystyle" or "textstyle")
                    {
                        ConsumeCommandName();
                        continue;
                    }
                    break;
                }
                else break;
            }
            return nary;
        }

        private Node? ParseAtomWithScripts()
        {
            using var scope = Enter();
            SkipWs();
            if (Eof) return null;
            var c = _s[_i];
            if (c == '^' || c == '_')
            {
                _i++;
                var arg = ParseArgRow();
                return c == '^'
                    ? new ScriptNode { Base = new RowNode(), Sup = arg }
                    : new ScriptNode { Base = new RowNode(), Sub = arg };
            }
            var atom = ParseAtom();
            if (atom == null) return null;
            if (atom is NaryNode) return atom;
            RowNode? sub = null;
            RowNode? sup = null;
            while (true)
            {
                SkipWs();
                if (Eof) break;
                var k = _s[_i];
                if (k == '^' || k == '_')
                {
                    _i++;
                    var arg = ParseArgRow();
                    if (k == '^') sup = arg;
                    else sub = arg;
                }
                else if (k == '\'')
                {
                    _i++;
                    var prime = new RowNode();
                    prime.Items.Add(new TextNode("\u2032"));
                    sup = MergePrime(sup, prime);
                }
                else break;
            }
            if (sub == null && sup == null) return atom;
            return new ScriptNode { Base = atom, Sub = sub, Sup = sup };
        }

        private static RowNode MergePrime(RowNode? existing, RowNode prime)
        {
            if (existing == null) return prime;
            existing.Items.AddRange(prime.Items);
            return existing;
        }

        private RowNode ParseArgRow()
        {
            using var scope = Enter();
            SkipWs();
            var row = new RowNode();
            if (Eof) return row;
            if (_s[_i] == '{')
            {
                _i++;
                var items = ParseSeq(stopAmp: false, stopRow: false, stopRight: false, stopMiddle: false, stopEnd: false);
                if (!Eof && _s[_i] == '}') _i++;
                row.Items.AddRange(items);
                return row;
            }
            var atom = ParseAtomWithScripts();
            if (atom != null) row.Items.Add(atom);
            return row;
        }

        private string PeekCommandName()
        {
            if (_i >= _s.Length || _s[_i] != '\\') return "";
            var j = _i + 1;
            if (j >= _s.Length) return "";
            if (!char.IsLetter(_s[j])) return j < _s.Length ? _s[j].ToString() : "";
            var st = j;
            while (j < _s.Length && char.IsLetter(_s[j])) j++;
            return _s[st..j];
        }

        private void ConsumeCommandName()
        {
            if (_i >= _s.Length || _s[_i] != '\\') return;
            _i++;
            if (_i >= _s.Length) return;
            if (!char.IsLetter(_s[_i])) { _i++; return; }
            while (_i < _s.Length && char.IsLetter(_s[_i])) _i++;
        }

        private void SkipRowSpacing()
        {
            if (!Eof && _s[_i] == '*') _i++;
            if (!Eof && _s[_i] == '[')
            {
                var end = _s.IndexOf(']', _i + 1);
                if (end > 0) _i = end + 1;
            }
        }

        private bool IsCommand(string name) => !Eof && _s[_i] == '\\' && PeekCommandName() == name;

        private Node? ParseAtom()
        {
            using var scope = Enter();
            SkipWs();
            if (Eof) return null;
            var c = _s[_i];
            if (c == '{')
            {
                _i++;
                var items = ParseSeq(stopAmp: false, stopRow: false, stopRight: false, stopMiddle: false, stopEnd: false);
                if (!Eof && _s[_i] == '}') _i++;
                return new RowNode(items);
            }
            if (c == '\\') return ParseCommand();
            _i++;
            switch (c)
            {
                case '-': return new TextNode("\u2212");
                case '*': return new TextNode("\u2217");
                case '\'': return new TextNode("\u2032");
                case '~': return new TextNode("\u00A0");
                case '$': return EmptyNode.Instance;
                case '%':
                    while (!Eof && _s[_i] != '\n') _i++;
                    return EmptyNode.Instance;
            }
            if (IsWide(c))
            {
                var sb = new StringBuilder();
                sb.Append(c);
                while (!Eof && IsWide(_s[_i])) { sb.Append(_s[_i]); _i++; }
                return new TextNode(sb.ToString(), new RunStyle(Normal: true));
            }
            if (char.IsLetterOrDigit(c)) return new TextNode(c.ToString());
            if (c < 128) return new TextNode(c.ToString());
            return new TextNode(c.ToString());
        }

        private static bool IsWide(char c) =>
            (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFF00 && c <= 0xFFEF) ||
            (c >= 0x3000 && c <= 0x303F) || (c >= 0x20000 && c <= 0x2FFFF) || (c >= 0x2018 && c <= 0x201F) ||
            (c >= 0x2010 && c <= 0x2015) || c == 0x2026 || c == 0x00B7;

        private Node ParseCommand()
        {
            using var scope = Enter();
            var name = PeekCommandName();
            if (name.Length == 0)
            {
                _i++;
                return EmptyNode.Instance;
            }
            if (name == "\\")
            {
                ConsumeCommandName();
                SkipRowSpacing();
                return RowBreakNode.Instance;
            }
            ConsumeCommandName();

            switch (name)
            {
                case "left":
                    return ParseLeft();
                case "right":
                case "middle":
                {
                    SkipWs();
                    var d = ReadDelimiter();
                    return new TextNode(d);
                }
                case "begin":
                    return ParseEnvironment();
                case "end":
                    ReadRawGroup();
                    return EmptyNode.Instance;
                case "frac":
                case "dfrac":
                case "tfrac":
                case "cfrac":
                {
                    var a = ParseArgRow();
                    var b = ParseArgRow();
                    return new FracNode { Num = a, Den = b };
                }
                case "binom":
                case "dbinom":
                case "tbinom":
                {
                    var n = ParseArgRow();
                    var k = ParseArgRow();
                    var frac = new FracNode { Num = n, Den = k, Type = "noBar" };
                    var body = new RowNode();
                    body.Items.Add(frac);
                    var delim = new DelimNode { Open = "(", Close = ")" };
                    delim.Bodies.Add(body);
                    return delim;
                }
                case "sqrt":
                {
                    SkipWs();
                    var sqrt = new SqrtNode();
                    if (!Eof && _s[_i] == '[')
                    {
                        var end = _s.IndexOf(']', _i + 1);
                        if (end > 0)
                        {
                            var inner = _s[(_i + 1)..end];
                            _i = end + 1;
                            sqrt.Deg = new RowNode(new Parser(inner, _depth).ParseAll());
                        }
                    }
                    sqrt.Body = ParseArgRow();
                    return sqrt;
                }
                case "overset":
                {
                    var lim = ParseArgRow();
                    var target = ParseArgRow();
                    return new LimNode { Base = target, Lim = lim, Lower = false };
                }
                case "underset":
                {
                    var lim = ParseArgRow();
                    var target = ParseArgRow();
                    return new LimNode { Base = target, Lim = lim, Lower = true };
                }
                case "overline":
                    return new BarNode { Pos = "top", Body = ParseArgRow() };
                case "underline":
                    return new BarNode { Pos = "bot", Body = ParseArgRow() };
                case "overbrace":
                    return new GroupChrNode { Chr = "\u23DE", Pos = "top", VertJc = "bot", Body = ParseArgRow() };
                case "underbrace":
                    return new GroupChrNode { Chr = "\u23DF", Pos = "bot", VertJc = "top", Body = ParseArgRow() };
                case "vec":
                case "overrightarrow":
                    return new AccentNode { Chr = "\u20D7", Body = ParseArgRow() };
                case "overleftarrow":
                    return new AccentNode { Chr = "\u20D6", Body = ParseArgRow() };
                case "hat":
                case "widehat":
                    return new AccentNode { Chr = "\u0302", Body = ParseArgRow() };
                case "bar":
                    return new AccentNode { Chr = "\u0304", Body = ParseArgRow() };
                case "tilde":
                case "widetilde":
                    return new AccentNode { Chr = "\u0303", Body = ParseArgRow() };
                case "dot":
                    return new AccentNode { Chr = "\u0307", Body = ParseArgRow() };
                case "ddot":
                    return new AccentNode { Chr = "\u0308", Body = ParseArgRow() };
                case "check":
                case "widecheck":
                    return new AccentNode { Chr = "\u030C", Body = ParseArgRow() };
                case "breve":
                    return new AccentNode { Chr = "\u0306", Body = ParseArgRow() };
                case "acute":
                    return new AccentNode { Chr = "\u0301", Body = ParseArgRow() };
                case "grave":
                    return new AccentNode { Chr = "\u0300", Body = ParseArgRow() };
                case "mathring":
                    return new AccentNode { Chr = "\u030A", Body = ParseArgRow() };
                case "text":
                case "textrm":
                case "textnormal":
                case "mbox":
                case "hbox":
                case "textsf":
                case "textcircled":
                {
                    var raw = NormalizeText(ReadRawGroup());
                    if (raw.Length == 0) return EmptyNode.Instance;
                    return new TextNode(raw, new RunStyle(Normal: true));
                }
                case "textbf":
                {
                    var raw = NormalizeText(ReadRawGroup());
                    if (raw.Length == 0) return EmptyNode.Instance;
                    return new TextNode(raw, new RunStyle(Normal: true, Bold: true));
                }
                case "textit":
                {
                    var raw = NormalizeText(ReadRawGroup());
                    if (raw.Length == 0) return EmptyNode.Instance;
                    return new TextNode(raw, new RunStyle(Normal: true, Italic: true));
                }
                case "texttt":
                {
                    var raw = NormalizeText(ReadRawGroup());
                    if (raw.Length == 0) return EmptyNode.Instance;
                    return new TextNode(raw, new RunStyle(Normal: true, Font: "Consolas"));
                }
                case "mathrm":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true);
                    return row;
                }
                case "mathnormal":
                    return ParseArgRow();
                case "mathbf":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, bold: true);
                    return row;
                }
                case "mathit":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, italic: true);
                    return row;
                }
                case "boldsymbol":
                case "bm":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, bold: true, italic: true);
                    return row;
                }
                case "mathbb":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true, script: "double-struck");
                    return row;
                }
                case "mathcal":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true, script: "script");
                    return row;
                }
                case "mathfrak":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true, script: "fraktur");
                    return row;
                }
                case "mathsf":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true, script: "sans-serif");
                    return row;
                }
                case "mathtt":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true, script: "monospace");
                    return row;
                }
                case "operatorname":
                {
                    var row = ParseArgRow();
                    ApplyStyle(row, upright: true);
                    return row;
                }
                case "boxed":
                case "fbox":
                case "cancel":
                {
                    return ParseArgRow();
                }
                case "phantom":
                case "hphantom":
                case "vphantom":
                {
                    ReadRawGroup();
                    return new TextNode("\u2009");
                }
                case "color":
                {
                    ReadRawGroup();
                    return EmptyNode.Instance;
                }
                case "textcolor":
                {
                    ReadRawGroup();
                    return ParseArgRow();
                }
                case "tag":
                {
                    var tag = NormalizeText(ReadRawGroup());
                    var row = new RowNode();
                    row.Items.Add(new TextNode("\u2003"));
                    row.Items.Add(new TextNode("(" + tag + ")", new RunStyle(Upright: true)));
                    return row;
                }
                case "label":
                case "ref":
                case "eqref":
                case "vspace":
                case "hspace":
                case "rule":
                case "raisebox":
                case "nonumber":
                case "notag":
                case "hline":
                case "hfill":
                case "allowbreak":
                case "mathstrut":
                case "strut":
                case "limits":
                case "nolimits":
                case "displaystyle":
                case "textstyle":
                case "scriptstyle":
                case "scriptscriptstyle":
                case "big":
                case "Big":
                case "bigg":
                case "Bigg":
                case "bigl":
                case "bigr":
                case "Bigl":
                case "Bigr":
                case "biggl":
                case "biggr":
                {
                    if (name is "label" or "ref" or "eqref" or "vspace" or "hspace" or "rule") ReadRawGroup();
                    if (name is "raisebox") { ReadRawGroup(); _ = ParseArgRow(); }
                    return EmptyNode.Instance;
                }
                case "not":
                {
                    SkipWs();
                    if (Eof) return EmptyNode.Instance;
                    if (_s[_i] == '=')
                    {
                        _i++;
                        return new TextNode("\u2260");
                    }
                    if (_s[_i] == '\\')
                    {
                        var next = PeekCommandName();
                        switch (next)
                        {
                            case "in": ConsumeCommandName(); return new TextNode("\u2209");
                            case "subset": ConsumeCommandName(); return new TextNode("\u2284");
                            case "equiv": ConsumeCommandName(); return new TextNode("\u2262");
                            case "le": case "leq": ConsumeCommandName(); return new TextNode("\u2270");
                            case "ge": case "geq": ConsumeCommandName(); return new TextNode("\u2271");
                        }
                    }
                    try
                    {
                        var nextAtom = ParseAtomWithScripts();
                        if (nextAtom is TextNode tn && tn.Text.Length > 0)
                        {
                            tn.Text += "\u0338";
                            return tn;
                        }
                    }
                    catch { /* fall through */ }
                    return new TextNode("\u00AC");
                }
                case "mod":
                case "bmod":
                {
                    var row = new RowNode();
                    row.Items.Add(new TextNode("\u2009"));
                    row.Items.Add(new TextNode("mod", new RunStyle(Upright: true)));
                    row.Items.Add(new TextNode("\u2009"));
                    return row;
                }
                case "pmod":
                {
                    var arg = ParseArgRow();
                    var row = new RowNode();
                    row.Items.Add(new TextNode("\u2009", new RunStyle(Upright: true)));
                    row.Items.Add(new TextNode("(", new RunStyle(Upright: true)));
                    row.Items.Add(new TextNode("mod", new RunStyle(Upright: true)));
                    row.Items.Add(new TextNode("\u2009", new RunStyle(Upright: true)));
                    row.Items.AddRange(arg.Items);
                    row.Items.Add(new TextNode(")", new RunStyle(Upright: true)));
                    return row;
                }
                case "quad":
                    return new TextNode("\u2003");
                case "qquad":
                    return new TextNode("\u2003\u2003");
                case "enspace":
                    return new TextNode("\u2002");
                case "thinspace":
                    return new TextNode("\u2009");
                case "space":
                    return new TextNode("\u00A0");
            }

            if (LimitFunctions.Contains(name))
            {
                var baseRow = new RowNode();
                baseRow.Items.Add(new TextNode(name, new RunStyle(Upright: true)));
                SkipWs();
                if (!Eof && _s[_i] == '_')
                {
                    _i++;
                    return new LimNode { Base = baseRow, Lim = ParseArgRow(), Lower = true };
                }
                if (!Eof && _s[_i] == '^')
                {
                    _i++;
                    return new LimNode { Base = baseRow, Lim = ParseArgRow(), Lower = false };
                }
                return baseRow;
            }

            if (FunctionNames.Contains(name))
            {
                var fn = new TextNode(name, new RunStyle(Upright: true));
                Node node = fn;
                SkipWs();
                if (!Eof && (_s[_i] == '^' || _s[_i] == '_'))
                {
                    RowNode? sub = null;
                    RowNode? sup = null;
                    while (!Eof && (_s[_i] == '^' || _s[_i] == '_'))
                    {
                        var k = _s[_i];
                        _i++;
                        var arg = ParseArgRow();
                        if (k == '^') sup = arg;
                        else sub = arg;
                        SkipWs();
                    }
                    node = new ScriptNode { Base = fn, Sub = sub, Sup = sup };
                }
                if (NeedsFunctionSpace())
                {
                    var row = new RowNode();
                    row.Items.Add(node);
                    row.Items.Add(new TextNode("\u2009", new RunStyle(Upright: true)));
                    return row;
                }
                return node;
            }

            if (name == "quad" || name == "qquad")
                return new TextNode(name == "qquad" ? "\u2003\u2003" : "\u2003");

            if (Symbols.TryGetValue(name, out var symbol))
            {
                if (symbol.Length == 0) return EmptyNode.Instance;
                return new TextNode(symbol);
            }

            // Unknown command: keep its name as upright text instead of dropping it.
            return new TextNode(name, new RunStyle(Upright: true));
        }

        private bool NeedsFunctionSpace()
        {
            SkipWs();
            if (Eof) return false;
            var c = _s[_i];
            if (c == '(' || c == '[' || c == '|' || c == ')' || c == ']' || c == ',' || c == ';' || c == ':' ||
                c == '=' || c == '+' || c == '-' || c == '<' || c == '>' || c == '^' || c == '_' || c == '&' || c == '}' ||
                c == '\'' || c == '!' || c == '?' || c == '.' || c == '/')
                return false;
            if (c == '\\')
            {
                var next = PeekCommandName();
                if (next is "right" or "end" or "middle" or "\\" or "quad" or "qquad" or "limits" or "nolimits" or "displaystyle" or "textstyle")
                    return false;
                return true;
            }
            if (c == '{') return true;
            if (char.IsLetterOrDigit(c) || IsWide(c)) return true;
            return true;
        }

        private Node ParseLeft()
        {
            using var scope = Enter();
            SkipWs();
            var open = ReadDelimiter();
            var delim = new DelimNode { Open = open };
            string? sep = null;
            var close = "";
            while (true)
            {
                var items = ParseSeq(stopAmp: false, stopRow: false, stopRight: true, stopMiddle: true, stopEnd: false);
                delim.Bodies.Add(new RowNode(items));
                SkipWs();
                if (IsCommand("middle"))
                {
                    ConsumeCommandName();
                    SkipWs();
                    var d = ReadDelimiter();
                    if (sep == null) sep = d;
                    continue;
                }
                if (IsCommand("right"))
                {
                    ConsumeCommandName();
                    SkipWs();
                    close = ReadDelimiter();
                    break;
                }
                break;
            }
            delim.Close = close;
            delim.Sep = sep;
            return delim;
        }

        private string ReadDelimiter()
        {
            SkipWs();
            if (Eof) return "";
            if (_s[_i] == '\\')
            {
                var name = PeekCommandName();
                if (name.Length == 0)
                {
                    _i++;
                    return "";
                }
                ConsumeCommandName();
                if (name == ".") return "";
                if (Fences.TryGetValue(name, out var fence)) return fence;
                if (Symbols.TryGetValue(name, out var sym)) return sym;
                return "";
            }
            var c = _s[_i++];
            if (c == '.') return "";
            return c.ToString();
        }

        private string ReadRawGroup()
        {
            SkipWs();
            if (Eof) return "";
            if (_s[_i] != '{')
            {
                var c = _s[_i++];
                return c.ToString();
            }
            _i++;
            var sb = new StringBuilder();
            var depth = 1;
            while (!Eof)
            {
                var c = _s[_i];
                if (c == '\\')
                {
                    _i++;
                    if (Eof) break;
                    var n = _s[_i];
                    if (!char.IsLetter(n))
                    {
                        _i++;
                        sb.Append(n switch
                        {
                            '{' => "{", '}' => "}", '%' => "%", '$' => "$", '&' => "&", '_' => "_", '#' => "#",
                            ' ' => " ", ',' => " ", ';' => " ", ':' => " ", '\\' => " ", '|' => "\u2016",
                            _ => n.ToString(),
                        });
                    }
                    else
                    {
                        var st = _i;
                        while (!Eof && char.IsLetter(_s[_i])) _i++;
                        var cmd = _s[st.._i];
                        sb.Append(cmd switch
                        {
                            "quad" => " ", "qquad" => "  ", "enspace" => " ", "thinspace" => " ",
                            " " => " ", "textbackslash" => "\\", _ => "",
                        });
                    }
                }
                else if (c == '{') { depth++; _i++; }
                else if (c == '}') { depth--; _i++; if (depth == 0) break; }
                else { sb.Append(c); _i++; }
            }
            return sb.ToString();
        }

        private static string NormalizeText(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            var lastSpace = false;
            foreach (var ch in raw)
            {
                if (ch == '\r' || ch == '\n' || ch == '\t' || ch == ' ')
                {
                    if (!lastSpace) sb.Append(' ');
                    lastSpace = true;
                }
                else
                {
                    sb.Append(ch);
                    lastSpace = false;
                }
            }
            return sb.ToString();
        }

        private Node ParseEnvironment()
        {
            using var scope = Enter();
            var env = ReadRawGroup().Trim();
            var spec = "";
            if (env == "array")
            {
                SkipWs();
                spec = ReadRawGroup();
            }

            var rows = new List<List<RowNode>>();
            var row = new List<RowNode>();
            while (!Eof)
            {
                SkipWs();
                if (IsCommand("end")) { ConsumeCommandName(); SkipWs(); ReadRawGroup(); break; }
                var cell = new RowNode(ParseSeq(stopAmp: true, stopRow: true, stopRight: false, stopMiddle: false, stopEnd: true));
                row.Add(cell);
                SkipWs();
                if (Eof) break;
                if (_s[_i] == '&') { _i++; continue; }
                if (IsCommand("\\"))
                {
                    ConsumeCommandName();
                    SkipRowSpacing();
                    rows.Add(row);
                    row = new List<RowNode>();
                    continue;
                }
                if (IsCommand("end")) { ConsumeCommandName(); SkipWs(); ReadRawGroup(); break; }
                break;
            }
            if (row.Count > 0) rows.Add(row);
            rows.RemoveAll(r => r.Count == 0 || r.All(c => c.Items.All(i => i is EmptyNode)));
            if (rows.Count == 0) return EmptyNode.Instance;

            var envName = env;
            if (envName is "gathered" or "gather" or "gather*")
            {
                var eq = new EqArrayNode();
                foreach (var r in rows) eq.Rows.Add(JoinCells(r));
                return eq;
            }

            var maxCols = rows.Max(r => r.Count);
            List<string>? justify = null;
            var open = "";
            var close = "";
            switch (envName)
            {
                case "pmatrix": open = "("; close = ")"; break;
                case "bmatrix": open = "["; close = "]"; break;
                case "Bmatrix": open = "{"; close = "}"; break;
                case "vmatrix": open = "|"; close = "|"; break;
                case "Vmatrix": open = "\u2016"; close = "\u2016"; break;
                case "cases":
                    open = "{";
                    close = "";
                    justify = new List<string>();
                    for (var i = 0; i < Math.Max(2, maxCols); i++) justify.Add("left");
                    break;
                case "aligned":
                case "align":
                case "align*":
                case "alignat":
                case "alignat*":
                case "split":
                    justify = JustifyAlternating(maxCols);
                    break;
                case "array":
                {
                    justify = new List<string>();
                    foreach (var ch in spec)
                    {
                        if (ch == 'l') justify.Add("left");
                        else if (ch == 'r') justify.Add("right");
                        else if (ch == 'c') justify.Add("center");
                    }
                    while (justify.Count < maxCols) justify.Add("center");
                    break;
                }
                case "matrix":
                case "smallmatrix":
                    break;
                default:
                    justify = JustifyAlternating(maxCols);
                    break;
            }

            var matrix = new MatrixNode { Justify = justify ?? new List<string>() };
            foreach (var r in rows)
            {
                var cells = new List<RowNode>(r);
                while (cells.Count < maxCols) cells.Add(new RowNode());
                matrix.Rows.Add(cells);
            }
            if (open.Length == 0 && close.Length == 0) return matrix;
            var delim = new DelimNode { Open = open, Close = close };
            var holder = new RowNode();
            holder.Items.Add(matrix);
            delim.Bodies.Add(holder);
            return delim;
        }

        private static RowNode JoinCells(List<RowNode> cells)
        {
            if (cells.Count == 1) return cells[0];
            var row = new RowNode();
            for (var i = 0; i < cells.Count; i++)
            {
                if (i > 0) row.Items.Add(new TextNode("\u2009"));
                row.Items.AddRange(cells[i].Items);
            }
            return row;
        }

        private void ApplyStyle(Node? node, bool upright = false, bool bold = false, bool italic = false, string? script = null)
        {
            using var scope = Enter();
            switch (node)
            {
                case TextNode text:
                {
                    var st = text.Style;
                    if (st.Normal)
                    {
                        text.Style = st with { Bold = st.Bold || bold, Italic = st.Italic || italic };
                    }
                    else
                    {
                        text.Style = st with
                        {
                            Upright = st.Upright || upright,
                            Bold = st.Bold || bold,
                            Italic = st.Italic || italic,
                            Script = st.Script ?? script,
                        };
                    }
                    break;
                }
                case RowNode row:
                    foreach (var item in row.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case ScriptNode sc:
                    ApplyStyle(sc.Base, upright, bold, italic, script);
                    foreach (var item in sc.Sub?.Items ?? Enumerable.Empty<Node>()) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in sc.Sup?.Items ?? Enumerable.Empty<Node>()) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case FracNode fr:
                    foreach (var item in fr.Num.Items) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in fr.Den.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case SqrtNode sq:
                    if (sq.Deg != null) foreach (var item in sq.Deg.Items) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in sq.Body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case DelimNode d:
                    foreach (var body in d.Bodies) foreach (var item in body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case MatrixNode m:
                    foreach (var r in m.Rows) foreach (var c in r) foreach (var item in c.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case EqArrayNode ea:
                    foreach (var r in ea.Rows) foreach (var item in r.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case NaryNode n:
                    foreach (var item in n.Sub?.Items ?? Enumerable.Empty<Node>()) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in n.Sup?.Items ?? Enumerable.Empty<Node>()) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in n.Body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case AccentNode a:
                    foreach (var item in a.Body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case BarNode b:
                    foreach (var item in b.Body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case GroupChrNode g:
                    foreach (var item in g.Body.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
                case LimNode l:
                    foreach (var item in l.Base.Items) ApplyStyle(item, upright, bold, italic, script);
                    foreach (var item in l.Lim.Items) ApplyStyle(item, upright, bold, italic, script);
                    break;
            }
        }
    }
}
