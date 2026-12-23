using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace FinEduApp;

/// <summary>
/// Independent Word writer for quiz delivery. It has its own worksheet layout (title block,
/// name/class/date line, section banners, answer page break, running header/footer with page
/// numbers) and its own lightweight content scanner; it does not use the Markdown AST or the
/// in-app Markdown renderer. Formulas are converted to native Office Math (OMML) through <see cref="LatexOmml"/>,
/// while the Markdown file keeps the original LaTeX untouched.
/// </summary>
internal static class WorksheetDocx
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const int ContentWidthTwips = 9412; // A4 (11906) minus two 1247 twip margins
    private const string Brand = "0F5A50";
    private const string Ink = "14343D";

    public static byte[] Build(string prompt, string answer, string? title = null) =>
        Build(prompt, answer, title, report: false, brandLabel: null);

    /// <summary>
    /// Clean document layout (title + rule, no worksheet prompt/name line) with a caller-supplied
    /// brand label, used for teacher lesson plans and homework feedback reports.
    /// </summary>
    public static byte[] BuildDoc(string brandLabel, string title, string markdown) =>
        Build("", markdown, title, report: true, brandLabel: brandLabel);

    /// <summary>
    /// Weekly study report layout: same scanner / typography / OMML as the worksheet, but branded
    /// for the study coach and without the worksheet prompt block, name/class/date line or 练习生成 labels.
    /// </summary>
    public static byte[] BuildReport(string week, string markdown) =>
        Build("", markdown, week + " 学习周报", report: true, brandLabel: null);

    private static byte[] Build(string prompt, string answer, string? title, bool report, string? brandLabel = null)
    {
        // XML 1.0 sanitisation at the input boundary: illegal control characters are dropped
        // and unpaired UTF-16 surrogates become U+FFFD, so every package part stays valid
        // even though XmlWriter runs with CheckCharacters = false.
        prompt = StudyOffice.CleanXmlText(prompt);
        answer = StudyOffice.CleanXmlText(answer);
        title = title == null ? null : StudyOffice.CleanXmlText(title);
        var brand = StudyOffice.CleanXmlText(brandLabel ?? (report ? "FinEdu · 学习教练 · 周报" : "FinEdu · 练习生成"));
        var scanner = new Scanner(answer, title);
        var blocks = scanner.Scan();
        var docTitle = scanner.DocumentTitle;
        var promptLine = prompt.Trim();

        var parts = new List<(string Name, byte[] Data)>
        {
            ("[Content_Types].xml", Utf8(ContentTypes)),
            ("_rels/.rels", Utf8(PackageRels)),
            ("docProps/core.xml", Serialize(w => WriteCore(w, docTitle))),
            ("docProps/app.xml", Utf8(AppProps)),
            ("word/_rels/document.xml.rels", Utf8(DocumentRels)),
            ("word/styles.xml", Utf8(Styles)),
            ("word/header1.xml", Serialize(w => WriteHeader(w, brand))),
            ("word/footer1.xml", Serialize(WriteFooter)),
            ("word/document.xml", Serialize(w => WriteDocument(w, docTitle, promptLine, blocks, report, brand))),
        };

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (var (name, data) in parts)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(data, 0, data.Length);
            }
        }
        return buffer.ToArray();
    }

    // ---------------------------------------------------------------- package plumbing

    private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

    private static byte[] Serialize(Action<XmlWriter> write)
    {
        using var stream = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            OmitXmlDeclaration = false,
            CheckCharacters = false,
            NewLineHandling = NewLineHandling.None,
        };
        using (var writer = XmlWriter.Create(stream, settings))
        {
            writer.WriteStartDocument();
            write(writer);
            writer.WriteEndDocument();
        }
        return stream.ToArray();
    }

    private static void WriteCore(XmlWriter w, string title)
    {
        const string cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        const string dc = "http://purl.org/dc/elements/1.1/";
        const string dcterms = "http://purl.org/dc/terms/";
        const string xsi = "http://www.w3.org/2001/XMLSchema-instance";
        w.WriteStartElement("cp", "coreProperties", cp);
        w.WriteAttributeString("xmlns", "dc", null, dc);
        w.WriteAttributeString("xmlns", "dcterms", null, dcterms);
        w.WriteAttributeString("xmlns", "xsi", null, xsi);
        w.WriteElementString("dc", "title", dc, StudyOffice.CleanXmlText(title));
        w.WriteElementString("dc", "creator", dc, "FinEdu");
        w.WriteElementString("cp", "lastModifiedBy", cp, "FinEdu");
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        foreach (var element in new[] { "created", "modified" })
        {
            w.WriteStartElement("dcterms", element, dcterms);
            w.WriteAttributeString("xsi", "type", xsi, "dcterms:W3CDTF");
            w.WriteString(now);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteHeader(XmlWriter w, string brand)
    {
        w.WriteStartElement("w", "hdr", W);
        w.WriteAttributeString("xmlns", "r", null, R);
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        w.WriteStartElement("w", "pStyle", W);
        w.WriteAttributeString("w", "val", W, "FinHeader");
        w.WriteEndElement();
        w.WriteEndElement();
        WritePlainTextRun(w, brand);
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "tab", W);
        w.WriteEndElement();
        w.WriteEndElement();
        WritePlainTextRun(w, "第 ");
        WriteField(w, " PAGE ");
        WritePlainTextRun(w, " 页 / 共 ");
        WriteField(w, " NUMPAGES ");
        WritePlainTextRun(w, " 页");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteFooter(XmlWriter w)
    {
        w.WriteStartElement("w", "ftr", W);
        w.WriteAttributeString("xmlns", "r", null, R);
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        w.WriteStartElement("w", "pStyle", W);
        w.WriteAttributeString("w", "val", W, "FinFooter");
        w.WriteEndElement();
        w.WriteEndElement();
        WritePlainTextRun(w, "内容由 AI 生成，请核对关键知识点。");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WritePlainTextRun(XmlWriter w, string text)
    {
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "t", W);
        w.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
        w.WriteString(StudyOffice.CleanXmlText(text));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteField(XmlWriter w, string instruction)
    {
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "fldChar", W);
        w.WriteAttributeString("w", "fldCharType", W, "begin");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "instrText", W);
        w.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
        w.WriteString(StudyOffice.CleanXmlText(instruction));
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "fldChar", W);
        w.WriteAttributeString("w", "fldCharType", W, "separate");
        w.WriteEndElement();
        w.WriteEndElement();
        WritePlainTextRun(w, "1");
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "fldChar", W);
        w.WriteAttributeString("w", "fldCharType", W, "end");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    // ---------------------------------------------------------------- document

    private static void WriteDocument(XmlWriter w, string title, string prompt, List<Block> blocks, bool report, string brand)
    {
        w.WriteStartElement("w", "document", W);
        w.WriteAttributeString("xmlns", "r", null, R);
        w.WriteAttributeString("xmlns", "m", null, LatexOmml.M);
        w.WriteStartElement("w", "body", W);

        if (report)
        {
            // Weekly report title block: coach eyebrow, report title and brand rule only.
            BeginParagraph(w, style: "FinEyebrow", after: 40, line: 260);
            WriteRun(w, brand, new Fmt());
            EndParagraph(w);

            BeginParagraph(w, style: "FinTitle", after: 80, line: 280);
            WriteRun(w, title, new Fmt());
            EndParagraph(w);

            WriteParagraphWithBorder(w, bottom: (12, Brand), before: 0, after: 160);
        }
        else
        {
            // Title block: eyebrow, title, prompt, brand rule, name/class/date line.
            BeginParagraph(w, style: "FinEyebrow", after: 40, line: 260);
            WriteRun(w, brand, new Fmt());
            EndParagraph(w);

            BeginParagraph(w, style: "FinTitle", after: 80, line: 280);
            WriteRun(w, title, new Fmt());
            EndParagraph(w);

            if (prompt.Length > 0 && !string.Equals(prompt, title, StringComparison.Ordinal))
            {
                BeginParagraph(w, before: 20, after: 100, line: 280);
                WriteRun(w, "生成要求：", new Fmt { Bold = true, Color = "5A6B6B" });
                WriteRun(w, prompt, new Fmt { Color = "5A6B6B" });
                EndParagraph(w);
            }

            WriteParagraphWithBorder(w, bottom: (12, Brand), before: 0, after: 120);
            BeginParagraph(w, before: 60, after: 240, line: 300);
            WriteRun(w, "姓名：________________　班级：________________　日期：________________", new Fmt { Color = "3B4B4B" });
            EndParagraph(w);
        }

        foreach (var block in blocks) WriteBlock(w, block);

        w.WriteStartElement("w", "sectPr", W);
        w.WriteStartElement("w", "headerReference", W);
        w.WriteAttributeString("w", "type", W, "default");
        w.WriteAttributeString("r", "id", R, "rId2");
        w.WriteEndElement();
        w.WriteStartElement("w", "footerReference", W);
        w.WriteAttributeString("w", "type", W, "default");
        w.WriteAttributeString("r", "id", R, "rId3");
        w.WriteEndElement();
        w.WriteStartElement("w", "pgSz", W);
        w.WriteAttributeString("w", "w", W, "11906");
        w.WriteAttributeString("w", "h", W, "16838");
        w.WriteEndElement();
        w.WriteStartElement("w", "pgMar", W);
        foreach (var (name, value) in new[]
                 {
                     ("top", "1134"), ("right", "1247"), ("bottom", "1134"), ("left", "1247"),
                     ("header", "680"), ("footer", "680"), ("gutter", "0"),
                 })
            w.WriteAttributeString("w", name, W, value);
        w.WriteEndElement();
        w.WriteEndElement(); // sectPr
        w.WriteEndElement(); // body
        w.WriteEndElement(); // document
    }

    private static void WriteBlock(XmlWriter w, Block block)
    {
        switch (block)
        {
            case SectionBlock section:
                WriteSection(w, section);
                break;
            case SubheadingBlock sub:
                WriteSubheading(w, sub);
                break;
            case NumberedBlock numbered:
                BeginParagraph(w, indent: 420, hanging: 420, before: numbered.First ? 140 : 60, after: 60, line: 320, keepNext: false);
                WriteRun(w, numbered.Marker, new Fmt { Bold = true, Color = Brand });
                WriteRun(w, " ", new Fmt { Bold = true, Color = Brand });
                WriteInlineText(w, numbered.Text, new Fmt());
                EndParagraph(w);
                break;
            case OptionBlock option:
                BeginParagraph(w, indent: 780, hanging: 360, before: 10, after: 40, line: 300);
                WriteRun(w, option.Marker, new Fmt { Color = "3B4B4B" });
                WriteRun(w, " ", new Fmt());
                WriteInlineText(w, option.Text, new Fmt());
                EndParagraph(w);
                break;
            case BulletBlock bullet:
                BeginParagraph(w, indent: 480 + bullet.Level * 300, hanging: 300, before: 20, after: 50, line: 310);
                WriteRun(w, "• ", new Fmt { Color = Brand });
                WriteInlineText(w, bullet.Text, new Fmt());
                EndParagraph(w);
                break;
            case QuoteBlock quote:
                BeginParagraph(w, indent: 280, before: 80, after: 120, line: 300,
                    shade: "EFF7F5", leftBorder: (18, "1E8A7E"));
                WriteInlineText(w, quote.Text, new Fmt());
                EndParagraph(w);
                break;
            case MathBlock math:
                WriteDisplayMath(w, math.Latex);
                break;
            case CodeBlock code:
                BeginParagraph(w, indent: 160, before: 80, after: 140, line: 280,
                    shade: "F5F9F9", boxBorder: (4, "D5E2E2"));
                WriteRun(w, string.Join("\n", code.Lines), new Fmt { Code = true });
                EndParagraph(w);
                break;
            case TableBlock table:
                WriteTable(w, table);
                break;
            case RuleBlock:
                WriteParagraphWithBorder(w, bottom: (8, "B9C9CA"), before: 100, after: 160);
                break;
            case ParagraphBlock paragraph:
                BeginParagraph(w, before: 40, after: 120, line: 320);
                WriteInlineText(w, paragraph.Text, new Fmt());
                EndParagraph(w);
                break;
        }
    }

    private static void WriteSection(XmlWriter w, SectionBlock section)
    {
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        w.WriteStartElement("w", "pStyle", W);
        w.WriteAttributeString("w", "val", W, "FinSection");
        w.WriteEndElement();
        if (section.PageBreakBefore)
        {
            w.WriteStartElement("w", "pageBreakBefore", W);
            w.WriteEndElement();
        }
        w.WriteEndElement();
        WriteInlineText(w, section.Text, new Fmt());
        w.WriteEndElement();
    }

    private static void WriteSubheading(XmlWriter w, SubheadingBlock sub)
    {
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        w.WriteStartElement("w", "pStyle", W);
        w.WriteAttributeString("w", "val", W, "FinSubheading");
        w.WriteEndElement();
        w.WriteEndElement();
        WriteInlineText(w, sub.Text, new Fmt());
        w.WriteEndElement();
    }

    private static void WriteDisplayMath(XmlWriter w, string latex)
    {
        var omml = LatexOmml.BuildDisplay(latex);
        if (omml != null)
        {
            BeginParagraph(w, align: "center", before: 100, after: 120, line: 280);
            w.WriteRaw(StudyOffice.CleanXmlText(omml));
            EndParagraph(w);
            return;
        }
        var text = FallbackMathText(latex);
        if (text.Length == 0) return;
        BeginParagraph(w, align: "center", before: 100, after: 120, line: 280);
        WriteRun(w, text, new Fmt { Math = true });
        EndParagraph(w);
    }

    // ---------------------------------------------------------------- table

    private static void WriteTable(XmlWriter w, TableBlock table)
    {
        if (table.Rows.Count == 0) return;
        var colCount = Math.Max(1, table.Rows.Max(r => r.Count));
        var weights = new double[colCount];
        for (var c = 0; c < colCount; c++) weights[c] = 8;
        foreach (var row in table.Rows)
        {
            for (var c = 0; c < colCount && c < row.Count; c++)
                weights[c] = Math.Max(weights[c], Math.Clamp(PlainLength(row[c]), 6, 44));
        }
        var total = weights.Sum();
        var widths = new int[colCount];
        var assigned = 0;
        for (var c = 0; c < colCount; c++)
        {
            widths[c] = Math.Max(900, (int)Math.Round(ContentWidthTwips * weights[c] / total));
            assigned += widths[c];
        }
        if (assigned != ContentWidthTwips) widths[^1] = Math.Max(900, widths[^1] + (ContentWidthTwips - assigned));

        w.WriteStartElement("w", "tbl", W);
        w.WriteStartElement("w", "tblPr", W);
        w.WriteStartElement("w", "tblW", W);
        w.WriteAttributeString("w", "w", W, "5000");
        w.WriteAttributeString("w", "type", W, "pct");
        w.WriteEndElement();
        w.WriteStartElement("w", "tblBorders", W);
        foreach (var edge in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            w.WriteStartElement("w", edge, W);
            w.WriteAttributeString("w", "val", W, "single");
            w.WriteAttributeString("w", "sz", W, "4");
            w.WriteAttributeString("w", "space", W, "0");
            w.WriteAttributeString("w", "color", W, "C8D8D9");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("w", "tblCellMar", W);
        foreach (var (edge, value) in new[] { ("top", "80"), ("left", "120"), ("bottom", "80"), ("right", "120") })
        {
            w.WriteStartElement("w", edge, W);
            w.WriteAttributeString("w", "w", W, value);
            w.WriteAttributeString("w", "type", W, "dxa");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement(); // tblPr

        w.WriteStartElement("w", "tblGrid", W);
        foreach (var width in widths)
        {
            w.WriteStartElement("w", "gridCol", W);
            w.WriteAttributeString("w", "w", W, width.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();

        for (var r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            var isHeader = table.HasHeader && r == 0;
            w.WriteStartElement("w", "tr", W);
            if (isHeader)
            {
                w.WriteStartElement("w", "trPr", W);
                w.WriteStartElement("w", "tblHeader", W);
                w.WriteEndElement();
                w.WriteEndElement();
            }
            for (var c = 0; c < colCount; c++)
            {
                var cell = c < row.Count ? row[c] : "";
                w.WriteStartElement("w", "tc", W);
                w.WriteStartElement("w", "tcPr", W);
                w.WriteStartElement("w", "tcW", W);
                w.WriteAttributeString("w", "w", W, widths[c].ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "type", W, "dxa");
                w.WriteEndElement();
                if (isHeader)
                {
                    w.WriteStartElement("w", "shd", W);
                    w.WriteAttributeString("w", "val", W, "clear");
                    w.WriteAttributeString("w", "color", W, "auto");
                    w.WriteAttributeString("w", "fill", W, "EDF5F4");
                    w.WriteEndElement();
                }
                w.WriteStartElement("w", "vAlign", W);
                w.WriteAttributeString("w", "val", W, "center");
                w.WriteEndElement();
                w.WriteEndElement(); // tcPr
                BeginParagraph(w, before: 10, after: 10, line: 280, cell: true);
                WriteInlineText(w, cell, new Fmt { Bold = isHeader });
                EndParagraph(w);
                w.WriteEndElement(); // tc
            }
            w.WriteEndElement(); // tr
        }
        w.WriteEndElement(); // tbl
        BeginParagraph(w, after: 60, line: 240);
        EndParagraph(w);
    }

    private static int PlainLength(string markdown)
    {
        var text = Regex.Replace(markdown, @"\$\$?([^$]*)\$\$?", m => m.Groups[1].Value);
        text = Regex.Replace(text, @"\\([a-zA-Z]+)", "");
        text = text.Replace("**", "").Replace("~~", "").Replace("`", "").Replace("*", "");
        return text.Trim().Length;
    }

    // ---------------------------------------------------------------- paragraph/run helpers

    private readonly struct Fmt
    {
        public bool Bold { get; init; }
        public bool Italic { get; init; }
        public bool Strike { get; init; }
        public bool Code { get; init; }
        public bool Underline { get; init; }
        public bool Math { get; init; }
        public string? Color { get; init; }
    }

    private static void BeginParagraph(XmlWriter w, string? style = null, string? align = null,
        int before = 0, int after = 120, int line = 300, int indent = 0, int hanging = 0,
        string? shade = null, (int Size, string Color)? leftBorder = null, (int Size, string Color)? bottom = null,
        (int Size, string Color)? boxBorder = null, bool cell = false, bool keepNext = false)
    {
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        if (style != null)
        {
            w.WriteStartElement("w", "pStyle", W);
            w.WriteAttributeString("w", "val", W, style);
            w.WriteEndElement();
        }
        if (keepNext)
        {
            w.WriteStartElement("w", "keepNext", W);
            w.WriteEndElement();
        }
        if (boxBorder != null)
        {
            w.WriteStartElement("w", "pBdr", W);
            foreach (var edge in new[] { "top", "left", "bottom", "right" })
            {
                w.WriteStartElement("w", edge, W);
                w.WriteAttributeString("w", "val", W, "single");
                w.WriteAttributeString("w", "sz", W, boxBorder.Value.Size.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "space", W, "4");
                w.WriteAttributeString("w", "color", W, boxBorder.Value.Color);
                w.WriteEndElement();
            }
            w.WriteEndElement();
        }
        if (leftBorder != null)
        {
            w.WriteStartElement("w", "pBdr", W);
            w.WriteStartElement("w", "left", W);
            w.WriteAttributeString("w", "val", W, "single");
            w.WriteAttributeString("w", "sz", W, leftBorder.Value.Size.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "space", W, "10");
            w.WriteAttributeString("w", "color", W, leftBorder.Value.Color);
            w.WriteEndElement();
            w.WriteEndElement();
        }
        if (bottom != null)
        {
            w.WriteStartElement("w", "pBdr", W);
            w.WriteStartElement("w", "bottom", W);
            w.WriteAttributeString("w", "val", W, "single");
            w.WriteAttributeString("w", "sz", W, bottom.Value.Size.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "space", W, "4");
            w.WriteAttributeString("w", "color", W, bottom.Value.Color);
            w.WriteEndElement();
            w.WriteEndElement();
        }
        if (shade != null)
        {
            w.WriteStartElement("w", "shd", W);
            w.WriteAttributeString("w", "val", W, "clear");
            w.WriteAttributeString("w", "color", W, "auto");
            w.WriteAttributeString("w", "fill", W, shade);
            w.WriteEndElement();
        }
        var spacing = new StringBuilder();
        spacing.Append("<w:spacing");
        if (before > 0) spacing.Append(" w:before=\"").Append(before.ToString(CultureInfo.InvariantCulture)).Append('"');
        spacing.Append(" w:after=\"").Append(after.ToString(CultureInfo.InvariantCulture)).Append('"');
        spacing.Append(" w:line=\"").Append(line.ToString(CultureInfo.InvariantCulture)).Append("\" w:lineRule=\"auto\"/>");
        w.WriteRaw(spacing.ToString());
        if (indent > 0 || hanging > 0)
        {
            w.WriteStartElement("w", "ind", W);
            if (indent > 0) w.WriteAttributeString("w", "left", W, indent.ToString(CultureInfo.InvariantCulture));
            if (hanging > 0) w.WriteAttributeString("w", "hanging", W, hanging.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        if (align != null)
        {
            w.WriteStartElement("w", "jc", W);
            w.WriteAttributeString("w", "val", W, align);
            w.WriteEndElement();
        }
        w.WriteEndElement(); // pPr
    }

    private static void WriteParagraphWithBorder(XmlWriter w, (int Sz, string Color) bottom, int before, int after)
    {
        BeginParagraph(w, before: before, after: after, line: 240, bottom: bottom);
        EndParagraph(w);
    }

    private static void EndParagraph(XmlWriter w) => w.WriteEndElement();

    // ---------------------------------------------------------------- inline parsing

    private static void WriteInlineText(XmlWriter w, string text, Fmt fmt)
    {
        if (string.IsNullOrEmpty(text)) return;
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var buffer = new StringBuilder();

        void Flush()
        {
            if (buffer.Length == 0) return;
            WriteRun(w, buffer.ToString(), fmt);
            buffer.Clear();
        }

        var i = 0;
        while (i < normalized.Length)
        {
            var c = normalized[i];
            if (c == '\\' && i + 1 < normalized.Length)
            {
                buffer.Append(normalized[i + 1]);
                i += 2;
                continue;
            }
            if (c == '`')
            {
                var end = normalized.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    WriteRun(w, normalized[(i + 1)..end], fmt with { Code = true });
                    i = end + 1;
                    continue;
                }
            }
            if (c == '$')
            {
                var doubleDollar = i + 1 < normalized.Length && normalized[i + 1] == '$';
                var open = doubleDollar ? 2 : 1;
                var start = i + open;
                var close = normalized.IndexOf(doubleDollar ? "$$" : "$", start, StringComparison.Ordinal);
                if (close > start)
                {
                    var content = normalized[start..close].Trim();
                    if (content.Length > 0)
                    {
                        Flush();
                        WriteInlineMath(w, content, fmt);
                        i = close + open;
                        continue;
                    }
                }
                buffer.Append(c);
                i++;
                continue;
            }
            if (c == '*' && i + 1 < normalized.Length && normalized[i + 1] == '*')
            {
                var end = normalized.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    WriteInlineText(w, normalized[(i + 2)..end], fmt with { Bold = true });
                    i = end + 2;
                    continue;
                }
            }
            if (c == '*')
            {
                var end = normalized.IndexOf('*', i + 1);
                if (end > i + 1)
                {
                    Flush();
                    WriteInlineText(w, normalized[(i + 1)..end], fmt with { Italic = true });
                    i = end + 1;
                    continue;
                }
            }
            if (c == '~' && i + 1 < normalized.Length && normalized[i + 1] == '~')
            {
                var end = normalized.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    WriteInlineText(w, normalized[(i + 2)..end], fmt with { Strike = true });
                    i = end + 2;
                    continue;
                }
            }
            if (c == '!' && i + 1 < normalized.Length && normalized[i + 1] == '[')
            {
                var closeBracket = normalized.IndexOf(']', i + 2);
                if (closeBracket > i + 2 && closeBracket + 1 < normalized.Length && normalized[closeBracket + 1] == '(')
                {
                    var closeParen = normalized.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 1)
                    {
                        Flush();
                        WriteRun(w, "[图片：" + normalized[(i + 2)..closeBracket] + "]", fmt);
                        i = closeParen + 1;
                        continue;
                    }
                }
            }
            if (c == '[')
            {
                var closeBracket = normalized.IndexOf(']', i + 1);
                if (closeBracket > i && closeBracket + 1 < normalized.Length && normalized[closeBracket + 1] == '(')
                {
                    var closeParen = normalized.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 1)
                    {
                        Flush();
                        WriteInlineText(w, normalized[(i + 1)..closeBracket], fmt with { Underline = true });
                        i = closeParen + 1;
                        continue;
                    }
                }
            }
            if (c == '<')
            {
                var close = normalized.IndexOf('>', i + 1);
                if (close > i + 1 && Regex.IsMatch(normalized[(i + 1)..close], @"^/?[a-zA-Z!][^>]*$"))
                {
                    if (normalized.AsSpan(i, close - i + 1).ToString().Equals("<br>", StringComparison.OrdinalIgnoreCase) ||
                        normalized.AsSpan(i, close - i + 1).ToString().Equals("<br/>", StringComparison.OrdinalIgnoreCase) ||
                        normalized.AsSpan(i, close - i + 1).ToString().Equals("<br />", StringComparison.OrdinalIgnoreCase))
                        buffer.Append('\n');
                    i = close + 1;
                    continue;
                }
            }
            buffer.Append(c);
            i++;
        }
        Flush();
    }

    private static void WriteInlineMath(XmlWriter w, string latex, Fmt fmt)
    {
        var omml = LatexOmml.BuildInline(latex);
        if (omml != null)
        {
            w.WriteRaw(StudyOffice.CleanXmlText(omml));
            return;
        }
        var text = FallbackMathText(latex);
        if (text.Length > 0) WriteRun(w, text, fmt with { Math = true });
    }

    private static string FallbackMathText(string latex)
    {
        var source = StudyOffice.CleanXmlText(latex);
        // LatexText has its own recursive brace parser; for oversized or deeply nested input
        // that LatexOmml already rejected, keep the plain source instead of risking a stack
        // overflow in the fallback path.
        if (source.Length > LatexOmml.MaxInputLength || BraceDepthExceeds(source, LatexOmml.MaxDepth))
            return source.Trim();
        return StudyOffice.CleanXmlText(LatexText.ToPlain(source));
    }

    private static bool BraceDepthExceeds(string text, int limit)
    {
        var depth = 0;
        foreach (var c in text)
        {
            if (c == '{')
            {
                if (++depth > limit) return true;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
            }
        }
        return false;
    }

    private static void WriteRun(XmlWriter w, string text, Fmt fmt)
    {
        if (string.IsNullOrEmpty(text)) return;
        var normalized = StudyOffice.CleanXmlText(text).Replace("\r\n", "\n").Replace('\r', '\n');
        var pieces = normalized.Split('\n');
        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "rPr", W);
        if (fmt.Code)
        {
            w.WriteStartElement("w", "rFonts", W);
            w.WriteAttributeString("w", "ascii", W, "Consolas");
            w.WriteAttributeString("w", "hAnsi", W, "Consolas");
            w.WriteAttributeString("w", "eastAsia", W, "Microsoft YaHei");
            w.WriteEndElement();
        }
        else if (fmt.Math)
        {
            w.WriteStartElement("w", "rFonts", W);
            w.WriteAttributeString("w", "ascii", W, "Cambria Math");
            w.WriteAttributeString("w", "hAnsi", W, "Cambria Math");
            w.WriteAttributeString("w", "eastAsia", W, "Microsoft YaHei");
            w.WriteEndElement();
        }
        if (fmt.Bold) WriteEmpty(w, "b");
        if (fmt.Italic) WriteEmpty(w, "i");
        if (fmt.Strike) WriteEmpty(w, "strike");
        var color = fmt.Color ?? (fmt.Code ? "0D4F49" : null);
        if (color != null)
        {
            w.WriteStartElement("w", "color", W);
            w.WriteAttributeString("w", "val", W, color);
            w.WriteEndElement();
        }
        if (fmt.Underline)
        {
            w.WriteStartElement("w", "u", W);
            w.WriteAttributeString("w", "val", W, "single");
            w.WriteEndElement();
        }
        if (fmt.Code)
        {
            w.WriteStartElement("w", "shd", W);
            w.WriteAttributeString("w", "val", W, "clear");
            w.WriteAttributeString("w", "color", W, "auto");
            w.WriteAttributeString("w", "fill", W, "EEF4F4");
            w.WriteEndElement();
        }
        w.WriteEndElement(); // rPr
        for (var i = 0; i < pieces.Length; i++)
        {
            if (i > 0) WriteEmpty(w, "br");
            if (pieces[i].Length == 0) continue;
            w.WriteStartElement("w", "t", W);
            w.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            w.WriteString(pieces[i]);
            w.WriteEndElement();
        }
        w.WriteEndElement(); // r
    }

    private static void WriteEmpty(XmlWriter w, string local)
    {
        w.WriteStartElement("w", local, W);
        w.WriteEndElement();
    }

    // ---------------------------------------------------------------- blocks

    private abstract record Block;

    private sealed record SectionBlock(string Text, bool PageBreakBefore) : Block;

    private sealed record SubheadingBlock(string Text) : Block;

    private sealed record NumberedBlock(string Marker, string Text, bool First) : Block;

    private sealed record OptionBlock(string Marker, string Text) : Block;

    private sealed record BulletBlock(string Text, int Level) : Block;

    private sealed record ParagraphBlock(string Text) : Block;

    private sealed record QuoteBlock(string Text) : Block;

    private sealed record MathBlock(string Latex) : Block;

    private sealed record CodeBlock(List<string> Lines) : Block;

    private sealed record TableBlock(List<List<string>> Rows, bool HasHeader) : Block;

    private sealed record RuleBlock : Block;

    // ---------------------------------------------------------------- scanner

    /// <summary>
    /// Lightweight Word-oriented scanner: turns the model's answer into worksheet blocks
    /// (title, sections, numbered questions, options, paragraphs, formulas, tables, code,
    /// notes) without building a Markdown AST.
    /// </summary>
    private sealed class Scanner
    {
        private readonly string[] _lines;
        private readonly string _fallbackTitle;
        private int _pos;

        public Scanner(string answer, string? fallbackTitle)
        {
            _lines = answer.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            _fallbackTitle = string.IsNullOrWhiteSpace(fallbackTitle) ? "练习生成" : fallbackTitle.Trim();
            DocumentTitle = _fallbackTitle;
        }

        public string DocumentTitle { get; private set; }

        private static readonly Regex Heading = new(@"^(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.Compiled);
        private static readonly Regex Numbered = new(@"^(\d+)([.、．])(?!\d)\s*(.*)$", RegexOptions.Compiled);
        private static readonly Regex Option = new(@"^([A-H])([.、．])(?!\d)\s*(.*)$", RegexOptions.Compiled);
        private static readonly Regex Bullet = new(@"^(\s*)[-*+]\s+(.*)$", RegexOptions.Compiled);
        private static readonly Regex ChineseSection = new(@"^([一二三四五六七八九十]+)、\s*(\S.*)$", RegexOptions.Compiled);
        private static readonly Regex ShortSection = new(@"^(参考答案(?:与解析)?|答案(?:与解析)?|解析|课堂小结|知识点小结|小结|附录|拓展练习|课后作业)$", RegexOptions.Compiled);
        private static readonly Regex Rule = new(@"^([-*_])\1{2,}\s*$", RegexOptions.Compiled);
        private static readonly Regex TableSeparator = new(@"^\s*\|?(\s*:?-{2,}:?\s*\|)+\s*:?-{2,}:?\s*\|?\s*$", RegexOptions.Compiled);

        public List<Block> Scan()
        {
            var blocks = new List<Block>();
            var seenContent = false;
            var titleConsumed = false;
            var numberedInGroup = 0;

            while (_pos < _lines.Length)
            {
                var raw = _lines[_pos];
                var line = raw.TrimEnd();
                if (line.Trim().Length == 0) { _pos++; continue; }

                // Fenced code
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))
                {
                    var fence = line.TrimStart()[0];
                    _pos++;
                    var code = new List<string>();
                    while (_pos < _lines.Length)
                    {
                        var current = _lines[_pos].TrimEnd();
                        if (current.TrimStart().StartsWith(new string(fence, 3), StringComparison.Ordinal)) { _pos++; break; }
                        code.Add(current);
                        _pos++;
                    }
                    blocks.Add(new CodeBlock(code));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Display math
                var trimmed = line.Trim();
                if (trimmed.StartsWith("$$", StringComparison.Ordinal))
                {
                    string latex;
                    if (trimmed.Length > 4 && trimmed.EndsWith("$$", StringComparison.Ordinal) && trimmed[2..^2].Trim().Length > 0)
                    {
                        latex = trimmed[2..^2].Trim();
                        _pos++;
                    }
                    else if (trimmed == "$$")
                    {
                        _pos++;
                        var mathLines = new List<string>();
                        while (_pos < _lines.Length && _lines[_pos].Trim() != "$$")
                        {
                            mathLines.Add(_lines[_pos].TrimEnd());
                            _pos++;
                        }
                        if (_pos < _lines.Length) _pos++;
                        latex = string.Join("\n", mathLines);
                    }
                    else
                    {
                        var mathLines = new List<string> { trimmed[2..] };
                        _pos++;
                        while (_pos < _lines.Length)
                        {
                            var current = _lines[_pos].TrimEnd();
                            if (current.Trim().EndsWith("$$", StringComparison.Ordinal))
                            {
                                mathLines.Add(current.Trim()[..^2]);
                                _pos++;
                                break;
                            }
                            mathLines.Add(current);
                            _pos++;
                        }
                        latex = string.Join("\n", mathLines);
                    }
                    if (latex.Trim().Length > 0) blocks.Add(new MathBlock(latex));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Heading (# / ## / ###)
                var heading = Heading.Match(line);
                if (heading.Success)
                {
                    var level = heading.Groups[1].Value.Length;
                    var text = heading.Groups[2].Value.Trim();
                    _pos++;
                    if (level == 1 && !seenContent && !titleConsumed && text.Length > 0)
                    {
                        DocumentTitle = text;
                        titleConsumed = true;
                        continue;
                    }
                    seenContent = true;
                    numberedInGroup = 0;
                    if (level >= 3) blocks.Add(new SubheadingBlock(text));
                    else blocks.Add(new SectionBlock(text, IsAnswerSection(text, blocks.Count)));
                    continue;
                }

                // Pipe table
                if (line.TrimStart().StartsWith("|", StringComparison.Ordinal))
                {
                    var rawRows = new List<string>();
                    while (_pos < _lines.Length && _lines[_pos].TrimStart().StartsWith("|", StringComparison.Ordinal))
                    {
                        rawRows.Add(_lines[_pos].TrimEnd());
                        _pos++;
                    }
                    var rows = new List<List<string>>();
                    var hasHeader = false;
                    foreach (var rawRow in rawRows)
                    {
                        if (TableSeparator.IsMatch(rawRow))
                        {
                            hasHeader = rows.Count > 0;
                            continue;
                        }
                        rows.Add(SplitCells(rawRow));
                    }
                    if (rows.Count > 0) blocks.Add(new TableBlock(rows, hasHeader));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Horizontal rule
                if (Rule.IsMatch(line.Trim()))
                {
                    _pos++;
                    blocks.Add(new RuleBlock());
                    numberedInGroup = 0;
                    continue;
                }

                // Blockquote / callout
                if (line.TrimStart().StartsWith(">", StringComparison.Ordinal))
                {
                    var quoteLines = new List<string>();
                    while (_pos < _lines.Length && _lines[_pos].TrimStart().StartsWith(">", StringComparison.Ordinal))
                    {
                        var q = _lines[_pos].TrimStart()[1..];
                        if (q.StartsWith(" ", StringComparison.Ordinal)) q = q[1..];
                        quoteLines.Add(q.TrimEnd());
                        _pos++;
                    }
                    blocks.Add(new QuoteBlock(string.Join("\n", quoteLines)));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Bullet item
                var bullet = Bullet.Match(line);
                if (bullet.Success)
                {
                    var text = bullet.Groups[2].Value.Trim();
                    _pos++;
                    text = ReadContinuation(text);
                    var level = bullet.Groups[1].Value.Length / 2;
                    blocks.Add(new BulletBlock(text, Math.Min(level, 3)));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Chinese numeral section heading without markdown marker ("一、选择题")
                var chinese = ChineseSection.Match(line);
                if (chinese.Success && chinese.Groups[2].Value.Trim().Length <= 24)
                {
                    _pos++;
                    blocks.Add(new SectionBlock(line.Trim(), IsAnswerSection(line, blocks.Count)));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Short standalone answer/summary heading without markers
                if (ShortSection.IsMatch(line.Trim()) && blocks.Count > 0)
                {
                    _pos++;
                    blocks.Add(new SectionBlock(line.Trim(), IsAnswerSection(line, blocks.Count)));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Numbered question / item
                var numbered = Numbered.Match(line);
                if (numbered.Success && numbered.Groups[3].Value.Trim().Length > 0)
                {
                    var marker = numbered.Groups[1].Value + numbered.Groups[2].Value;
                    var text = numbered.Groups[3].Value.Trim();
                    _pos++;
                    text = ReadContinuation(text);
                    var first = numberedInGroup == 0;
                    numberedInGroup++;
                    blocks.Add(new NumberedBlock(marker, text, first));
                    seenContent = true;
                    continue;
                }

                // Option line ("A. ...")
                var option = Option.Match(line);
                if (option.Success && option.Groups[3].Value.Trim().Length > 0)
                {
                    var marker = option.Groups[1].Value + option.Groups[2].Value;
                    var text = option.Groups[3].Value.Trim();
                    _pos++;
                    text = ReadContinuation(text);
                    blocks.Add(new OptionBlock(marker, text));
                    seenContent = true;
                    numberedInGroup = 0;
                    continue;
                }

                // Plain paragraph (with continuation lines)
                {
                    _pos++;
                    var text = ReadContinuation(line.Trim());
                    blocks.Add(new ParagraphBlock(text));
                    seenContent = true;
                    numberedInGroup = 0;
                }
            }
            return blocks;
        }

        private string ReadContinuation(string first)
        {
            var sb = new StringBuilder(first);
            while (_pos < _lines.Length)
            {
                var line = _lines[_pos].TrimEnd();
                if (line.Trim().Length == 0) break;
                if (IsBlockStart(line)) break;
                sb.Append('\n').Append(line.Trim());
                _pos++;
            }
            return sb.ToString();
        }

        private bool IsBlockStart(string line)
        {
            var t = line.TrimStart();
            if (t.Length == 0) return false;
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)) return true;
            if (t.StartsWith("$$", StringComparison.Ordinal)) return true;
            if (Heading.IsMatch(line)) return true;
            if (t.StartsWith("|", StringComparison.Ordinal)) return true;
            if (t.StartsWith(">", StringComparison.Ordinal)) return true;
            if (Rule.IsMatch(line.Trim())) return true;
            if (Bullet.IsMatch(line)) return true;
            var numbered = Numbered.Match(line);
            if (numbered.Success && numbered.Groups[3].Value.Trim().Length > 0) return true;
            var option = Option.Match(line);
            if (option.Success && option.Groups[3].Value.Trim().Length > 0) return true;
            var chinese = ChineseSection.Match(line);
            if (chinese.Success && chinese.Groups[2].Value.Trim().Length <= 24) return true;
            if (ShortSection.IsMatch(line.Trim())) return true;
            return false;
        }

        private static bool IsAnswerSection(string text, int index)
        {
            if (index == 0) return false;
            return text.Contains("答案", StringComparison.Ordinal) || text.Contains("解析", StringComparison.Ordinal);
        }

        private static List<string> SplitCells(string row)
        {
            var text = row.Trim();
            if (text.StartsWith("|", StringComparison.Ordinal)) text = text[1..];
            if (text.EndsWith("|", StringComparison.Ordinal)) text = text[..^1];
            var cells = new List<string>();
            var current = new StringBuilder();
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\\' && i + 1 < text.Length && text[i + 1] == '|')
                {
                    current.Append('|');
                    i++;
                }
                else if (c == '|')
                {
                    cells.Add(current.ToString().Trim());
                    current.Clear();
                }
                else current.Append(c);
            }
            cells.Add(current.ToString().Trim());
            return cells;
        }
    }

    // ---------------------------------------------------------------- package parts

    private const string ContentTypes = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/><Override PartName="/word/header1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"/><Override PartName="/word/footer1.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml"/><Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/><Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/></Types>
""";

    private const string PackageRels = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/></Relationships>
""";

    private const string DocumentRels = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/header" Target="header1.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footer" Target="footer1.xml"/></Relationships>
""";

    private const string AppProps = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties" xmlns:vt="http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes"><Application>FinEdu</Application></Properties>
""";

    private const string Styles = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:eastAsia="Microsoft YaHei" w:cs="Calibri"/><w:color w:val="172F39"/><w:sz w:val="21"/><w:szCs w:val="21"/><w:lang w:val="en-US" w:eastAsia="zh-CN"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after="120" w:line="300" w:lineRule="auto"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style><w:style w:type="paragraph" w:styleId="FinEyebrow"><w:name w:val="Fin Eyebrow"/><w:basedOn w:val="Normal"/><w:next w:val="FinTitle"/><w:qFormat/><w:pPr><w:keepNext/><w:spacing w:before="0" w:after="40" w:line="260" w:lineRule="auto"/></w:pPr><w:rPr><w:b/><w:color w:val="12726A"/><w:spacing w:val="30"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="FinTitle"><w:name w:val="Fin Title"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:spacing w:before="40" w:after="80" w:line="280" w:lineRule="auto"/><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:b/><w:color w:val="14343D"/><w:sz w:val="44"/><w:szCs w:val="44"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="FinSection"><w:name w:val="Fin Section"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:shd w:val="clear" w:color="auto" w:fill="0F5A50"/><w:spacing w:before="280" w:after="140" w:line="300" w:lineRule="auto"/><w:outlineLvl w:val="1"/></w:pPr><w:rPr><w:b/><w:color w:val="FFFFFF"/><w:sz w:val="28"/><w:szCs w:val="28"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="FinSubheading"><w:name w:val="Fin Subheading"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:spacing w:before="220" w:after="80" w:line="300" w:lineRule="auto"/><w:outlineLvl w:val="2"/></w:pPr><w:rPr><w:b/><w:color w:val="0F5A50"/><w:sz w:val="24"/><w:szCs w:val="24"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="FinHeader"><w:name w:val="Fin Header"/><w:basedOn w:val="Normal"/><w:pPr><w:pBdr><w:bottom w:val="single" w:sz="4" w:space="4" w:color="D7E5E4"/></w:pBdr><w:tabs><w:tab w:val="right" w:pos="9412"/></w:tabs><w:spacing w:before="0" w:after="0" w:line="240" w:lineRule="auto"/></w:pPr><w:rPr><w:color w:val="7C8C8C"/><w:sz w:val="16"/><w:szCs w:val="16"/></w:rPr></w:style><w:style w:type="paragraph" w:styleId="FinFooter"><w:name w:val="Fin Footer"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:before="0" w:after="0" w:line="240" w:lineRule="auto"/><w:jc w:val="center"/></w:pPr><w:rPr><w:color w:val="8A9A9A"/><w:sz w:val="17"/><w:szCs w:val="17"/></w:rPr></w:style></w:styles>
""";
}
