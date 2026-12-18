using System.IO;
using System.IO.Compression;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using FinEduApp;

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
}

static SecureString SecretOf(string value)
{
    var secret = new SecureString();
    foreach (var c in value) secret.AppendChar(c);
    return secret;
}

static void Validate(OpenXmlPackage package)
{
    var errors = new OpenXmlValidator().Validate(package).Take(8).ToArray();
    Check(errors.Length == 0, string.Join("\n", errors.Select(e => $"{e.Path?.XPath}: {e.Description}")));
}

static void EnsureWritableTempPath()
{
    try
    {
        var probe = Path.Combine(Path.GetTempPath(), "finedu-temp-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probe);
        Directory.Delete(probe);
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
        // Some locked-down Windows profiles deny .NET processes write access to %TEMP%.
        // OpenXml SDK and CreateTempSubdirectory both need a writable temp directory, so
        // point TEMP/TMP at a folder next to the test binary (under git-ignored bin/).
        var fallback = Path.Combine(AppContext.BaseDirectory, "temp");
        Directory.CreateDirectory(fallback);
        Environment.SetEnvironmentVariable("TEMP", fallback);
        Environment.SetEnvironmentVariable("TMP", fallback);
    }
}

static string ReadZipText(byte[] bytes, string entryName)
{
    using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
    var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException("Missing entry " + entryName);
    using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false, true));
    return reader.ReadToEnd();
}

static bool HasXmlIllegalChars(string text)
{
    for (var i = 0; i < text.Length; i++)
    {
        var c = text[i];
        if (char.IsHighSurrogate(c))
        {
            if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            return true;
        }
        if (char.IsLowSurrogate(c)) return true;
        if ((c <= '\u001F' && c != '\t' && c != '\n' && c != '\r') || c == '\uFFFE' || c == '\uFFFF') return true;
    }
    return false;
}

static void CheckPackageXmlClean(byte[] bytes, string label)
{
    using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
    foreach (var entry in zip.Entries)
    {
        if (!entry.Name.EndsWith(".xml", StringComparison.Ordinal) && !entry.Name.EndsWith(".rels", StringComparison.Ordinal)) continue;
        using var reader = new StreamReader(entry.Open(), new UTF8Encoding(false, true));
        var text = reader.ReadToEnd();
        Check(!HasXmlIllegalChars(text), label + ": illegal XML character in " + entry.FullName);
        Check(XDocument.Parse(text).Root != null, label + ": malformed XML in " + entry.FullName);
    }
}

EnsureWritableTempPath();
var sunday = new DateOnly(2027, 1, 3);
var state = new StudyReminders(true, sunday.AddDays(-1), sunday.AddDays(-7));
var evening = sunday.ToDateTime(new TimeOnly(20, 0));
Check(state.Due(evening.AddSeconds(-1)) == default, "early delivery");
Check(state.Due(evening) == (sunday, sunday), "Sunday double delivery");
Check(state.Due(evening.AddHours(13)) == (sunday, sunday), "catch up");
Check((state with { Enabled = false }).Due(evening) == default, "disabled");
Check((state with { WeeklyRead = sunday, DailyRead = sunday }).Due(evening) == default, "duplicate");
Check(StudyReminders.Week(sunday) == "2026-W53", "ISO week year");
var actualLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
var isolated = Directory.CreateTempSubdirectory("FinEdu-reminder-");
try
{
    Environment.SetEnvironmentVariable("LOCALAPPDATA", isolated.FullName);
    var first = StudyReminders.Load(evening.AddMinutes(-1));
    Check(first.Due(evening.AddMinutes(-1)) == default, "no initial backlog");
    var restarted = StudyReminders.Load(evening.AddHours(13));
    Check(restarted.Due(evening.AddHours(13)) == (sunday, sunday), "restart after missed reminder");
    (restarted with { DailyRead = sunday, WeeklyRead = sunday }).Save();
    Check(StudyReminders.Load(evening).Due(evening) == default, "read state persisted");
    (restarted with { Enabled = false }).Save();
    Check(!StudyReminders.Load(evening).Enabled, "preference persisted");
}
finally
{
    Environment.SetEnvironmentVariable("LOCALAPPDATA", actualLocal);
    File.Delete(Path.Combine(isolated.FullName, "FinEduApp", "student-reminders.json"));
    Directory.Delete(Path.Combine(isolated.FullName, "FinEduApp"));
    isolated.Delete();
}
var progress = new StudyProgress("2026-W53", 5, [new("2026-12-31", "=1+1", "done", 85.5),
    new("2027-01-04", "下周任务", "todo", null)], new() { ["图形"] = .73 });
var archive = new StudyArchiveSnapshot(new("", "", ""), "", "", progress,
    [new("001", "2026-12-31", "图形", "题干", "作答", "不显示答案", "失误", 1, "2027-01-03")], [], "");
Check(StudyReminders.Weekly(archive, sunday).Contains("1 / 1"), "week filter");
Check(!StudyReminders.Review(archive, sunday.AddDays(-1)).Contains("题干"), "future mistake");
var review = StudyReminders.Review(archive, sunday);
Check(review.Contains("题干") && !review.Contains("不显示答案"), "active recall");
var report = new StudyReport("2026-W53", "# 总结\n\n" + new string('学', 1800) + "结尾");
archive.Reports.Add(report);
Check(StudyReminders.Weekly(archive, sunday) == report.Markdown, "published weekly report");
using (var deck = PresentationDocument.Open(new MemoryStream(StudyOffice.Slides(report)), false))
{
    Validate(deck);
    var pages = deck.PresentationPart!.SlideParts.ToArray();
    Check(pages.Length > 1 && pages.Any(p => p.Slide.InnerText.Contains("结尾")), "pagination");
}
using (var book = SpreadsheetDocument.Open(new MemoryStream(StudyOffice.Progress(progress)), false))
{
    Validate(book);
    var sheets = book.WorkbookPart!.WorksheetParts.ToArray();
    Check(sheets.Length == 3 && sheets.Any(p => p.Worksheet.InnerText.Contains("=1+1")), "workbook data");
    Check(!sheets.Any(p => p.Worksheet.Descendants<DocumentFormat.OpenXml.Spreadsheet.CellFormula>().Any()), "formula");
}
// ---------------------------------------------------------------- P2-007: LaTeX -> OMML limits
static string NestedBraces(int n) => new string('{', n) + "x" + new string('}', n);
static string NestedFrac(int n)
{
    var sb = new StringBuilder();
    for (var i = 0; i < n; i++) sb.Append("\\frac{");
    sb.Append('x');
    for (var i = 0; i < n; i++) sb.Append("}{1}");
    return sb.ToString();
}

foreach (var n in new[] { 1000, 5000, 20000 })
{
    var braces = NestedBraces(n);
    Check(LatexOmml.BuildDisplay(braces) == null, $"nested braces display n={n}");
    Check(LatexOmml.BuildInline(braces) == null, $"nested braces inline n={n}");
    var frac = NestedFrac(n);
    Check(LatexOmml.BuildDisplay(frac) == null, $"nested frac display n={n}");
    Check(LatexOmml.BuildInline(frac) == null, $"nested frac inline n={n}");
}
Check(LatexOmml.BuildDisplay(new string('{', 200) + "x" + new string('}', 200)) == null, "depth limit within length cap");
Check(LatexOmml.BuildInline(string.Concat(Enumerable.Repeat("\\frac{", 200))) == null, "truncated nested frac fallback");
var truncatedBraces = new string('{', 500);
Check(LatexOmml.BuildDisplay(truncatedBraces) == null, "truncated braces display fallback");
Check(LatexOmml.BuildInline(truncatedBraces) == null, "truncated braces inline fallback");

var display = LatexOmml.BuildDisplay("\\frac{a+b}{c}");
Check(display != null && display.Contains("<m:oMathPara>") && display.Contains("<m:f>") && display.Contains("<m:num>") && display.Contains("<m:den>"), "display fraction OMML");
var inlineOmml = LatexOmml.BuildInline("x_{1}^{2} + y^{n+1}");
Check(inlineOmml != null && inlineOmml.StartsWith("<m:oMath>", StringComparison.Ordinal) && inlineOmml.Contains("<m:sSubSup>") && inlineOmml.Contains("<m:sSup>"), "inline scripts OMML");
var matrixOmml = LatexOmml.BuildDisplay("\\begin{pmatrix} a & b \\\\ c & d \\end{pmatrix}");
Check(matrixOmml != null && matrixOmml.Contains("<m:m>") && matrixOmml.Contains("<m:mr>"), "matrix OMML");
var sqrtOmml = LatexOmml.BuildInline("\\sqrt{x^2+y^2}");
Check(sqrtOmml != null && sqrtOmml.Contains("<m:rad>") && sqrtOmml.Contains("<m:deg") && sqrtOmml.Contains("<m:e>"), "sqrt OMML");

// Deeply nested formulas must also survive the full worksheet/fallback pipeline.
// (LatexText.ToPlain by itself still recurses; WorksheetDocx must not hand it these inputs.)
foreach (var deepLatex in new[] { NestedBraces(20000), NestedFrac(1000), NestedFrac(5000), NestedFrac(20000) })
{
    var deepFormula = WorksheetDocx.Build("练习题", "题干\n\n$$\n" + deepLatex + "\n$$\n", "深度公式练习");
    CheckPackageXmlClean(deepFormula, "deep formula docx");
    using var word = WordprocessingDocument.Open(new MemoryStream(deepFormula), false);
    Validate(word);
    Check(word.MainDocumentPart!.Document.InnerText.Contains(deepLatex), "deep formula fallback text retained");
}

// ---------------------------------------------------------------- P2-006: docx text sanitation
Check(StudyOffice.CleanXmlText("A\u0000\u000b\u001f\u007f\t\n\rB") == "A\u007f\t\n\rB", "CleanXmlText control set");
Check(StudyOffice.CleanXmlText("高\uD800低\uDC00对\U0001F600终\uFFFE\uFFFF") == "高\uFFFD低\uFFFD对\U0001F600终", "CleanXmlText lone surrogates and pairs");

var emoji = char.ConvertFromUtf32(0x1F600);
var dirtyTitle = "练习\u0000标题";
var dirtyPrompt = "生成要求\u000b" + emoji;
var dirtyBody = "正常中文" + emoji + "\uD800孤立高\uDC00孤立低\u0000\u000b\u001f\u007f制表\t保留\n下一行\n\n" +
    "公式结果：$\\text{公\u000b式\uD800" + emoji + "}$\n\n$$\n\\frac{a}{b}\n$$\n";
var worksheetBytes = WorksheetDocx.Build(dirtyPrompt, dirtyBody, dirtyTitle);
CheckPackageXmlClean(worksheetBytes, "worksheet docx");
using (var word = WordprocessingDocument.Open(new MemoryStream(worksheetBytes), false))
{
    Validate(word);
}
var worksheetXml = ReadZipText(worksheetBytes, "word/document.xml");
Check(!HasXmlIllegalChars(worksheetXml), "worksheet document.xml XML 1.0 legal");
var worksheetDoc = XDocument.Parse(worksheetXml);
XNamespace wns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
var worksheetText = string.Concat(worksheetDoc.Descendants(wns + "t").Select(e => e.Value));
Check(worksheetText.Contains("正常中文"), "worksheet Chinese retained");
Check(worksheetText.Contains(emoji), "worksheet emoji retained");
Check(worksheetText.Contains("\uFFFD"), "worksheet lone surrogate replaced");
Check(!worksheetText.Contains('\uD800') && !worksheetText.Contains('\uDC00'), "worksheet no lone surrogate");
Check(worksheetText.Contains('\u007f'), "worksheet DEL preserved");
Check(worksheetText.Contains('\t'), "worksheet tab preserved");
Check(worksheetDoc.Descendants(wns + "br").Any(), "worksheet newline preserved as break");
Check(worksheetText.Contains("下一行"), "worksheet line content retained");
Check(worksheetText.Contains("生成要求"), "worksheet prompt retained");
Check(worksheetText.Contains("练习标题"), "worksheet title cleaned and retained");
Check(!worksheetText.Contains("练习\u0000标题"), "worksheet raw control title removed");
Check(worksheetXml.Contains("<m:oMath", StringComparison.Ordinal) && worksheetXml.Contains("<m:f>", StringComparison.Ordinal), "worksheet normal formula still OMML");
var ommlText = string.Concat(worksheetDoc.Descendants(XNamespace.Get(LatexOmml.M) + "t").Select(e => e.Value));
Check(ommlText.Contains("公式") && ommlText.Contains(emoji), "worksheet OMML text cleaned and retained");

var coreXml = ReadZipText(worksheetBytes, "docProps/core.xml");
Check(!HasXmlIllegalChars(coreXml) && XDocument.Parse(coreXml).Root != null, "core props XML legal");
Check(coreXml.Contains("练习标题"), "core title cleaned and retained");

var reportMarkdown = "周报标题\u0000\n\n周报正文" + emoji + "\u000b\u001f\uD800孤立结尾\n\n$$\n" + NestedBraces(200) + "\n$$\n";
var reportBytes = WorksheetDocx.BuildReport("2026-W\u000053", reportMarkdown);
CheckPackageXmlClean(reportBytes, "report docx");
using (var word = WordprocessingDocument.Open(new MemoryStream(reportBytes), false))
{
    Validate(word);
    var reportText = word.MainDocumentPart!.Document.InnerText;
    Check(reportText.Contains("2026-W53 学习周报"), "report week title cleaned and retained");
    Check(reportText.Contains("周报标题") && reportText.Contains("周报正文") && reportText.Contains("结尾"), "report content retained");
    Check(reportText.Contains(emoji), "report emoji retained");
    Check(reportText.Contains('\uFFFD'), "report lone surrogate replaced");
}

if (args.Length == 1)
{
    using var slides = PresentationDocument.Open(Path.Combine(args[0], "2026-W51.pptx"), false);
    using var workbook = SpreadsheetDocument.Open(Path.Combine(args[0], "progress.xlsx"), false);
    Validate(slides);
    Validate(workbook);
    Check(slides.PresentationPart!.SlideParts.Any(s => s.Slide.InnerText.Contains("下周建议")), "fixture slides");
    Check(workbook.WorkbookPart!.WorksheetParts.Any(s => s.Worksheet.InnerText.Contains("分配律专项练习")), "fixture workbook");
}
// ---------------------------------------------------------------- Smart input suggestions
Check(SuggestionText.Normalize(null) == null, "suggestion null");
Check(SuggestionText.Normalize("") == null, "suggestion empty");
Check(SuggestionText.Normalize("   ") == null, "suggestion blank");
Check(SuggestionText.Normalize("  继续解释一下这道题  ") == "继续解释一下这道题", "suggestion trim valid");
Check(SuggestionText.Normalize("请再给我出一道类似题") == "请再给我出一道类似题", "suggestion valid");
Check(SuggestionText.Normalize(new string('问', SuggestionText.MaxLength)) == new string('问', SuggestionText.MaxLength), "suggestion max length");
Check(SuggestionText.Normalize(" " + new string('问', SuggestionText.MaxLength) + " ") == new string('问', SuggestionText.MaxLength), "suggestion trim then length");
Check(SuggestionText.Normalize(new string('问', SuggestionText.MaxLength + 1)) == null, "suggestion overlong");
Check(SuggestionText.Normalize("第一行\n第二行") == null, "suggestion newline");
Check(SuggestionText.Normalize("第一行\r第二行") == null, "suggestion carriage return");
Check(SuggestionText.Normalize("第一行\u2028第二行") == null, "suggestion line separator");
Check(SuggestionText.Normalize("a\u0000b") == null, "suggestion NUL control");
Check(SuggestionText.Normalize("a\tb") == null, "suggestion tab control");
Check(SuggestionText.Normalize("a\u000bb") == null, "suggestion vertical tab control");
Check(SuggestionText.Normalize("**加粗**") == null, "suggestion markdown bold");
Check(SuggestionText.Normalize("`code`") == null, "suggestion markdown code");
Check(SuggestionText.Normalize("# 标题") == null, "suggestion markdown heading");
Check(SuggestionText.Normalize("> 引用") == null, "suggestion markdown quote");
Check(SuggestionText.Normalize("a_b") == null, "suggestion markdown underscore");
Check(SuggestionText.Normalize("a|b") == null, "suggestion markdown pipe");
Check(SuggestionText.Normalize("a[1]") == null, "suggestion markdown bracket");
Check(SuggestionText.Normalize("a{b}") == null && SuggestionText.Normalize("x<y") == null, "suggestion markdown braces and angle");
Check(SuggestionText.Normalize("高\uD800低") == null && SuggestionText.Normalize("\uDC00") == null, "suggestion lone surrogate");
var smile = char.ConvertFromUtf32(0x1F600);
Check(SuggestionText.Normalize("继续" + smile) == "继续" + smile, "suggestion emoji pair");

Check(SuggestionText.Fit("短建议") == "短建议", "fit short");
Check(SuggestionText.Fit(null) == "" && SuggestionText.Fit("") == "", "fit empty");
var exactFit = new string('学', SuggestionText.MaxDisplayUnits);
Check(SuggestionText.Fit(exactFit) == exactFit, "fit exact limit");
var longFit = SuggestionText.Fit(new string('学', SuggestionText.MaxDisplayUnits + 12));
Check(longFit == new string('学', SuggestionText.MaxDisplayUnits - 1) + "…", "fit truncates with ellipsis");
Check(SuggestionText.Fit("abcdef", 4) == "abc…" && SuggestionText.Fit("abcd", 4) == "abcd", "fit custom max");
Check(SuggestionText.Fit("abc", 1) == "…" && SuggestionText.Fit("abc", 0) == "", "fit tiny limits");
var emojiFit = SuggestionText.Fit(string.Concat(Enumerable.Repeat(smile, SuggestionText.MaxDisplayUnits + 3)));
Check(emojiFit == string.Concat(Enumerable.Repeat(smile, SuggestionText.MaxDisplayUnits - 1)) + "…", "fit keeps surrogate pairs");

var actualSuggestionLocal = Environment.GetEnvironmentVariable("LOCALAPPDATA");
var isolatedSuggestion = Directory.CreateTempSubdirectory("FinEdu-suggestion-");
try
{
    Environment.SetEnvironmentVariable("LOCALAPPDATA", isolatedSuggestion.FullName);
    Check(SuggestionSettings.Load().Enabled, "suggestion default enabled");
    new SuggestionSettings(false).Save();
    Check(!SuggestionSettings.Load().Enabled, "suggestion disabled persisted");
    new SuggestionSettings(true).Save();
    Check(SuggestionSettings.Load().Enabled, "suggestion enabled persisted");
    var suggestionFile = Path.Combine(isolatedSuggestion.FullName, "FinEduApp", SuggestionSettings.FileName);
    File.WriteAllText(suggestionFile, "{bad json");
    Check(SuggestionSettings.Load().Enabled, "suggestion corrupt file defaults enabled");
}
finally
{
    Environment.SetEnvironmentVariable("LOCALAPPDATA", actualSuggestionLocal);
    var appDir = Path.Combine(isolatedSuggestion.FullName, "FinEduApp");
    if (File.Exists(Path.Combine(appDir, SuggestionSettings.FileName))) File.Delete(Path.Combine(appDir, SuggestionSettings.FileName));
    if (Directory.Exists(appDir)) Directory.Delete(appDir);
    isolatedSuggestion.Delete();
}

// ---------------------------------------------------------------- DeepSeek key masking
Check(KeyMask.Preview(null) == null && KeyMask.Preview("") == null && KeyMask.Preview("   ") == null, "keymask empty");
Check(KeyMask.Clean("  sk-abc  ") == "sk-abc" && KeyMask.Clean("   ") == null && KeyMask.Clean(null) == null, "keymask clean");
Check(KeyMask.Preview("abc") == "abc", "keymask short keeps at most its own characters");
Check(KeyMask.Preview("  abc  ") == "abc", "keymask short trims");
Check(KeyMask.Preview("abcdef") == "abcdef", "keymask six visible");
var keyMasked = KeyMask.Preview("  sk-abc-unit-test-only-111  ");
var keyMaskExpected = "sk-abc" + new string(KeyMask.MaskChar, KeyMask.MaskLength);
Check(keyMasked == keyMaskExpected, "keymask prefix and mask");
Check(KeyMask.Preview("sk-abcX2345678901234567890") == keyMaskExpected, "keymask fixed mask length hides real length");
Check(KeyMask.Preview("sk-abcX2345678901234567890")!.Length == KeyMask.VisiblePrefix + KeyMask.MaskLength, "keymask total length fixed");
Check(!keyMasked!.Contains("unit-test") && !keyMasked.Contains('1'), "keymask hides everything after six");
Check(KeyMask.Preview(0, _ => 'x') == null && KeyMask.Preview(-1, _ => 'x') == null, "keymask accessor empty");
var keyMaskCalls = 0;
var keyMaskedAccessor = KeyMask.Preview(40, i => { keyMaskCalls++; return (char)('a' + i); });
Check(keyMaskCalls == KeyMask.VisiblePrefix, "keymask reads only the visible prefix");
Check(keyMaskedAccessor == "abcdef" + new string(KeyMask.MaskChar, KeyMask.MaskLength), "keymask accessor preview");

// ---------------------------------------------------------------- DeepSeek key envelope encoding
// The backend unprotects the key and requires 8-512 printable ASCII bytes, not UTF-16LE like passwords.
var envelopeKeyText = "sk-abc-unit-test-only-1";
var keyEnvelope = Backend.ProtectKey(SecretOf(envelopeKeyText));
var keyEnvelopeBytes = ProtectedData.Unprotect(keyEnvelope, null, DataProtectionScope.CurrentUser);
Check(keyEnvelopeBytes.Length == envelopeKeyText.Length, "key envelope length is characters, not UTF-16 code units");
Check(!keyEnvelopeBytes.Contains((byte)0), "key envelope has no UTF-16 NUL bytes");
Check(Encoding.ASCII.GetString(keyEnvelopeBytes) == envelopeKeyText, "key envelope carries printable ASCII bytes");
Check(keyEnvelopeBytes.All(b => b is >= 33 and <= 126), "key envelope bytes are 33..126");
foreach (var invalidKey in new[] { "short", "sk-abc unit-test-only-1", "sk-abc\u00e9-unit-test-only-1", "sk-abc\t-unit-test-only-1", new string('a', 513) })
{
    var rejected = false;
    try { Backend.ProtectKey(SecretOf(invalidKey)); }
    catch (ServiceError) { rejected = true; }
    Check(rejected, "invalid key rejected before sending (" + invalidKey.Length + ")");
}
Check(Backend.ProtectKey(SecretOf("sk-abc-unit-test-only-1")).Length > 0, "valid key accepted");

Console.WriteLine("Study reminder and Open XML checks passed.");
await SharingChecks.Run();
