using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace FinEduApp;

/// <summary>导出用的一条对话消息（只含可见内容；Quote 为被引用的原文）。</summary>
public sealed class ExportMessage
{
    public string Role { get; set; } = "";
    public string Content { get; set; } = "";
    public string? Quote { get; set; }
    public string At { get; set; } = "";
    /// <summary>仅附件名称/类型/大小，不含原文件或内容。</summary>
    public List<string>? Attachments { get; set; }
}

/// <summary>导出用的一轮动作（对话轮次或生成结果条目）。</summary>
public sealed class ExportTurn
{
    public string ActionLabel { get; set; } = "";
    public bool IsFollowUp { get; set; }
    public string At { get; set; } = "";
    public List<ExportMessage> Messages { get; set; } = new();

    /// <summary>
    /// 可选：追问对象（例如动作名/结果名）。提供的导出数据结构未要求该字段，
    /// 调用方可留空；非空时会在“本轮为追问”的元信息中显示“对象：…”。
    /// </summary>
    public string? TargetLabel { get; set; }
}

/// <summary>一次 Studio 会话的离线导出快照。调用方负责先按 IncludeResults 传入 Results。</summary>
public sealed class ExportDocument
{
    public string Title { get; set; } = "";
    public string Role { get; set; } = "";
    public string ExportedAt { get; set; } = "";
    public bool IncludeResults { get; set; }
    public List<ExportTurn> Dialogue { get; set; } = new();
    public List<ExportTurn> Results { get; set; } = new();
}

/// <summary>
/// Studio 对话/生成结果的纯本地导出：Word（.docx，主格式）+ Markdown。
/// 不调用模型、不联网、不读取文件；只使用 BCL（System.IO.Compression + WordprocessingML），
/// 不依赖桌面主项目未引用的包。所有输出文本都会再次过滤隐藏协议内容。
/// </summary>
public static class StudioExport
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private const string Dc = "http://purl.org/dc/elements/1.1/";
    private const string Dcterms = "http://purl.org/dc/terms/";
    private const string Dcmitype = "http://purl.org/dc/dcmitype/";
    private const string Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    private const int ContentWidthTwips = 9412;
    private const int MaxFileTitleLength = 40;

    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // ---------------------------------------------------------------- 公开 API

    /// <summary>生成保留 Markdown 结构的可读文本导出（隐藏协议行已过滤）。</summary>
    public static string BuildMarkdown(ExportDocument doc)
    {
        var p = Prepare(doc);
        var sb = new StringBuilder();
        sb.Append("# ").Append(p.Title).Append("\n\n");
        sb.Append("- 角色：").Append(p.RoleLabel).Append('\n');
        sb.Append("- 导出时间：").Append(p.ExportedAt).Append('\n');
        sb.Append("- 导出方式：本机离线导出（不调用模型、不上传服务器）\n\n");
        AppendMarkdownQuote(sb, p.Privacy);
        sb.Append("\n---\n\n");
        sb.Append("## 对话记录\n\n");
        if (p.Dialogue.Count == 0)
        {
            sb.Append("（暂无可导出的对话内容）\n\n");
        }
        else
        {
            for (var i = 0; i < p.Dialogue.Count; i++)
            {
                AppendTurnMarkdown(sb, p.Dialogue[i], i, result: false);
            }
        }

        if (p.Results.Count > 0)
        {
            sb.Append("---\n\n");
            sb.Append("## 生成结果\n\n");
            for (var i = 0; i < p.Results.Count; i++)
            {
                AppendTurnMarkdown(sb, p.Results[i], i, result: true);
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    /// <summary>生成结构有效的 WordprocessingML 文档（.docx 字节；零新增依赖）。</summary>
    public static byte[] BuildDocx(ExportDocument doc)
    {
        var p = Prepare(doc);
        var ctx = new WordBuildContext();
        var documentXml = Serialize(w => WriteDocument(w, p, ctx));
        var parts = new List<(string Name, byte[] Data)>
        {
            ("[Content_Types].xml", Utf8(ContentTypes)),
            ("_rels/.rels", Utf8(RootRels)),
            ("docProps/core.xml", Serialize(w => WriteCore(w, p.Title))),
            ("docProps/app.xml", Utf8(AppProps)),
            ("word/document.xml", documentXml),
            ("word/styles.xml", Utf8(Styles)),
            ("word/numbering.xml", Utf8(BuildNumberingXml(ctx.OrderedLists))),
            ("word/_rels/document.xml.rels", Utf8(DocumentRels)),
        };

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (var part in parts)
            {
                var entry = zip.CreateEntry(part.Name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(part.Data, 0, part.Data.Length);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>保存为 .docx（自动创建父目录；覆盖同名文件）。</summary>
    public static void SaveDocx(ExportDocument doc, string path)
    {
        var target = RequirePath(path);
        var bytes = BuildDocx(doc);
        EnsureDirectory(target);
        File.WriteAllBytes(target, bytes);
    }

    /// <summary>保存为 UTF-8（无 BOM）Markdown（自动创建父目录；覆盖同名文件）。</summary>
    public static void SaveMarkdown(ExportDocument doc, string path)
    {
        var target = RequirePath(path);
        var text = BuildMarkdown(doc);
        EnsureDirectory(target);
        File.WriteAllText(target, text, new UTF8Encoding(false));
    }

    /// <summary>
    /// 建议的安全文件名：FinEdu-对话-&lt;安全标题&gt;-yyyyMMdd-HHmm.&lt;ext&gt;。
    /// 不含用户名/学生姓名；非法字符、控制字符、格式化字符被清理，标题最长 40 字符。
    /// </summary>
    public static string SuggestFileName(ExportDocument doc, string extension, DateTimeOffset? now = null)
    {
        var title = SafeFileTitle(doc?.Title);
        var ext = NormalizeExtension(extension);
        var stamp = (now ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        return "FinEdu-对话-" + title + "-" + stamp + ext;
    }

    /// <summary>导出文件离开应用加密环境后的隐私提醒（不包含标题、姓名等会话内容）。</summary>
    public static string PrivacyNotice(ExportDocument doc)
    {
        var role = ResolveUserRole(doc);
        if (role == "学生")
        {
            return "隐私提醒：导出文件将离开 FinEdu 的本地加密环境，以明文形式保存在你选择的位置。文件包含你与 AI 的对话内容；如涉及你本人或他人的姓名、学校等个人信息，请妥善保管，避免在公共设备上打开或分享给不信任的人。";
        }

        if (role == "教师")
        {
            return "隐私提醒：导出文件将离开 FinEdu 的本地加密环境，以明文形式保存在你选择的位置。文件包含备课与教学讨论内容；如涉及学生作答、姓名、学校等个人信息，请遵守学校与当地隐私要求，谨慎保管和分享。";
        }

        return "隐私提醒：导出文件将离开 FinEdu 的本地加密环境，以明文形式保存在你选择的位置。文件可能包含个人或教学信息，请妥善保管，避免分享给无关人员。";
    }

    // ---------------------------------------------------------------- 预处理（净化 + 结构）

    private sealed record VisibleMessage(string Label, string At, string Content, string Quote, List<string> Attachments);

    private sealed record VisibleTurn(string Action, bool IsFollowUp, string TargetLabel, string At, List<VisibleMessage> Messages);

    private sealed class PreparedDocument
    {
        public PreparedDocument(string title, string roleLabel, string exportedAt, string privacy, List<VisibleTurn> dialogue, List<VisibleTurn> results)
        {
            Title = title;
            RoleLabel = roleLabel;
            ExportedAt = exportedAt;
            Privacy = privacy;
            Dialogue = dialogue;
            Results = results;
        }

        public string Title { get; }
        public string RoleLabel { get; }
        public string ExportedAt { get; }
        public string Privacy { get; }
        public List<VisibleTurn> Dialogue { get; }
        public List<VisibleTurn> Results { get; }
    }

    private static PreparedDocument Prepare(ExportDocument? doc)
    {
        var roleLabel = ResolveUserRole(doc);
        var title = CleanSingleLine(doc?.Title);
        if (title.Length == 0)
        {
            title = "未命名会话";
        }

        var exportedAt = CleanSingleLine(doc?.ExportedAt);
        if (exportedAt.Length == 0)
        {
            exportedAt = "未记录";
        }

        var privacy = PrivacyNotice(doc!);
        var dialogue = PrepareTurns(doc?.Dialogue, roleLabel);
        // IncludeResults=false 时完全不处理 Results，保证结果内容不会进入任何输出。
        var results = doc?.IncludeResults == true ? PrepareTurns(doc.Results, roleLabel) : new List<VisibleTurn>();
        return new PreparedDocument(title, roleLabel, exportedAt, privacy, dialogue, results);
    }

    private static List<VisibleTurn> PrepareTurns(IEnumerable<ExportTurn>? turns, string userRoleLabel)
    {
        var list = new List<VisibleTurn>();
        if (turns == null)
        {
            return list;
        }

        foreach (var turn in turns)
        {
            if (turn == null)
            {
                continue;
            }

            var messages = new List<VisibleMessage>();
            var sourceMessages = turn.Messages ?? new List<ExportMessage>();
            foreach (var message in sourceMessages)
            {
                if (message == null || IsInternalRole(message.Role))
                {
                    continue;
                }

                var content = CleanVisible(message.Content).Trim('\n');
                var quote = CleanVisible(message.Quote).Trim('\n');
                var attachments = (message.Attachments ?? new List<string>())
                    .Select(item => CleanSingleLine(item))
                    .Where(item => item.Length > 0)
                    .ToList();
                if (content.Trim().Length == 0 && quote.Trim().Length == 0 && attachments.Count == 0)
                {
                    continue;
                }

                var at = CleanSingleLine(message.At);
                if (at.Length == 0)
                {
                    at = "未记录";
                }

                messages.Add(new VisibleMessage(MessageAuthorLabel(message.Role, userRoleLabel), at, content, quote, attachments));
            }

            if (messages.Count == 0)
            {
                continue;
            }

            var action = CleanSingleLine(turn.ActionLabel);
            if (action.Length == 0)
            {
                action = "未命名动作";
            }

            var turnAt = CleanSingleLine(turn.At);
            if (turnAt.Length == 0)
            {
                turnAt = "未记录";
            }

            list.Add(new VisibleTurn(action, turn.IsFollowUp, CleanSingleLine(turn.TargetLabel), turnAt, messages));
        }

        return list;
    }

    private static string FollowUpText(VisibleTurn turn)
    {
        if (!turn.IsFollowUp)
        {
            return "否";
        }

        return turn.TargetLabel.Length > 0 ? "是（本轮为追问，对象：" + turn.TargetLabel + "）" : "是（本轮为追问）";
    }

    private static string ResolveUserRole(ExportDocument? doc)
    {
        var raw = CleanSingleLine(doc?.Role);
        if (raw.Length == 0)
        {
            return "用户";
        }

        var key = NormalizeToken(raw);
        if (key is "student" or "学生" or "学员" or "studentrole" or "学生端")
        {
            return "学生";
        }

        if (key is "teacher" or "教师" or "老师" or "teacherrole" or "教师端")
        {
            return "教师";
        }

        return raw;
    }

    private static readonly HashSet<string> AssistantRoles = new(StringComparer.Ordinal)
    {
        "assistant", "ai", "aiassistant", "bot", "model", "chatbot", "aibot", "助手", "ai助手", "智能助手", "模型", "ai模型", "人工智能助手",
    };

    private static readonly HashSet<string> InternalRoles = new(StringComparer.Ordinal)
    {
        "system", "developer", "tool", "function", "系统", "系统提示", "开发者",
    };

    private static string MessageAuthorLabel(string? role, string userRoleLabel)
    {
        var normalized = NormalizeToken(role);
        return AssistantRoles.Contains(normalized) ? "AI 助手" : userRoleLabel;
    }

    private static bool IsInternalRole(string? role)
    {
        return InternalRoles.Contains(NormalizeToken(role));
    }

    private static string NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || c is '_' or '-' or '·' or '/' or '\\')
            {
                continue;
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------- 隐藏内容过滤

    private static readonly Regex ThinkBlock = new(
        @"<\s*(think|thinking|reasoning|analysis|thought|reflection)\b[^>]*>.*?<\s*/\s*\1\s*>", Rx);

    private static readonly Regex ThinkOpen = new(
        @"<\s*(?:think|thinking|reasoning|analysis|thought|reflection)\b[^>]*>.*\z", Rx);

    private static readonly Regex SquareThinkBlock = new(
        @"\[\s*(think|thinking|reasoning|analysis|thought|reflection)\s*\].*?\[\s*/\s*\1\s*\]", Rx);

    private static readonly Regex SquareThinkOpen = new(
        @"\[\s*(?:think|thinking|reasoning|analysis|thought|reflection)\s*\].*\z", Rx);

    private static readonly Regex ScriptStyleBlock = new(
        @"<\s*(script|style)\b[^>]*>.*?<\s*/\s*\1\s*>", Rx);

    private static readonly Regex HtmlCommentBlock = new(@"<!--.*?-->", Rx);
    private static readonly Regex HtmlCommentOpen = new(@"<!--.*\z", Rx);

    private static readonly Regex SpecialToken = new(
        "<[｜|][^<>｜|\\r\\n]{0,80}[｜|]>", Rx);

    private static readonly Regex ResidualThinkTag = new(
        @"<\s*/?\s*(?:think|thinking|reasoning|analysis|thought|reflection)\b[^>]*>", Rx);

    private static readonly Regex ResidualProtocolBang = new(
        @"^[ \t]*(?:(?:[-*+>]|#{1,6})[ \t]+)?(?:\*{1,2}|_{1,2})?(?:<<<|\[\[|\{\{|<\|)[ \t]*(?:FINEDU_[A-Za-z0-9_]+|SUGGESTION|MEMORY|STUDY|GRADE|DELEGATE|STUDIO_META|THINKING|REASONING|THOUGHT)\b.*$", Rx);

    private static readonly Regex ResidualProtocolNamed = new(
        @"^[ \t]*(?:(?:[-*+>]|#{1,6})[ \t]+)?(?:\*{1,2}|_{1,2})?(?:FINEDU_[A-Za-z0-9_]+|SUGGESTION|MEMORY|STUDY|GRADE|DELEGATE|STUDIO_META|THINKING|REASONING|THOUGHT|THINK)[ \t]*(?::|：)", Rx);

    private static readonly Regex ResidualProtocolBracket = new(
        @"^[ \t]*(?:(?:[-*+>]|#{1,6})[ \t]+)?(?:\[|【)[ \t]*(?:FINEDU_[A-Za-z0-9_]+|SUGGESTION|MEMORY|STUDY|GRADE|DELEGATE|STUDIO_META|THINKING|REASONING|THOUGHT|THINK)[ \t]*(?:\]|】)", Rx);

    private static readonly Regex ResidualProtocolBare = new(
        @"^[ \t]*(?:(?:[-*+>]|#{1,6})[ \t]+)?(?:\*{1,2}|_{1,2})?(?:FINEDU_[A-Za-z0-9_]+|SUGGESTION|MEMORY|STUDY|GRADE|DELEGATE|STUDIO_META|THINKING|REASONING|THOUGHT|THINK)(?:\*{1,2}|_{1,2})?[ \t]*$", Rx);

    private static readonly Regex WhitespaceRun = new(@"[ \t\u00A0\u3000]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 净化任意可见文本：去思考块/注释/特殊 token/残留协议行（含其多行 JSON 负载）及任何含 FINEDU_ 的行。
    /// 保留正常 Markdown（含代码块、公式、表格、引用）。
    /// </summary>
    private static string CleanVisible(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length > 0 && normalized[0] == '\uFEFF')
        {
            normalized = normalized[1..];
        }

        normalized = ThinkBlock.Replace(normalized, "");
        normalized = ThinkOpen.Replace(normalized, "");
        normalized = SquareThinkBlock.Replace(normalized, "");
        normalized = SquareThinkOpen.Replace(normalized, "");
        normalized = ScriptStyleBlock.Replace(normalized, "");
        normalized = HtmlCommentBlock.Replace(normalized, "");
        normalized = HtmlCommentOpen.Replace(normalized, "");
        normalized = SpecialToken.Replace(normalized, "");
        normalized = ResidualThinkTag.Replace(normalized, "");
        return FilterHiddenLines(normalized);
    }

    private static string CleanSingleLine(string? text)
    {
        var cleaned = CleanVisible(text);
        // 单行字段（标题/动作/时间/角色/追问对象）：所有空白（含换行）折叠为一个空格，
        // 避免被过滤掉的隐藏行在标题或元信息里留下换行或空行。
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.CultureInvariant);
        return cleaned.Trim();
    }

    private sealed class HiddenBlockState
    {
        public int Depth;
        public string? Seal;
    }

    private static string FilterHiddenLines(string text)
    {
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        var state = new HiddenBlockState();
        var awaitingJson = false;
        foreach (var line in lines)
        {
            if (state.Seal != null)
            {
                if (line.Contains(state.Seal, StringComparison.Ordinal))
                {
                    state.Seal = null;
                }

                continue;
            }

            if (state.Depth > 0)
            {
                ScanHiddenJson(line, state);
                continue;
            }

            if (awaitingJson)
            {
                if (line.Trim().Length == 0)
                {
                    continue;
                }

                var probe = line.TrimStart();
                if (probe.Length > 0 && (probe[0] == '{' || probe[0] == '['))
                {
                    ScanHiddenJson(line, state);
                    awaitingJson = false;
                    continue;
                }

                awaitingJson = false;
            }

            if (TryHiddenLine(line, out var bare, out var opensHeredoc))
            {
                if (opensHeredoc)
                {
                    state.Seal = ">>>";
                }
                else
                {
                    ScanHiddenJson(line, state);
                }

                if (bare)
                {
                    awaitingJson = true;
                }

                continue;
            }

            kept.Add(line);
        }

        return string.Join("\n", kept);
    }

    private static bool TryHiddenLine(string line, out bool bare, out bool opensHeredoc)
    {
        bare = false;
        opensHeredoc = false;

        // 任何含 FINEDU_ 标记的行一律整行丢弃（包括出现在代码块/引用/表格里的情况）。
        var idx = line.IndexOf("FINEDU_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var tail = line[(idx + 7)..];
            var nameEnd = 0;
            while (nameEnd < tail.Length && (char.IsLetterOrDigit(tail[nameEnd]) || tail[nameEnd] == '_'))
            {
                nameEnd++;
            }

            var rest = tail[nameEnd..].Trim(' ', '\t', ':', '：', '*', '_', '>', '#');
            bare = rest.Length == 0;
            return true;
        }

        if (ResidualProtocolBang.IsMatch(line))
        {
            var hasOpen = line.Contains("<<<", StringComparison.Ordinal);
            var hasClose = line.Contains(">>>", StringComparison.Ordinal);
            opensHeredoc = hasOpen && !hasClose;
            return true;
        }

        var named = ResidualProtocolNamed.Match(line);
        if (named.Success)
        {
            var rest = line[named.Length..].Trim(' ', '\t', '*', '_', '>', '#');
            bare = rest.Length == 0;
            return true;
        }

        var bracket = ResidualProtocolBracket.Match(line);
        if (bracket.Success)
        {
            var rest = line[bracket.Length..].Trim(' ', '\t', '*', '_', '>', '#', ':');
            bare = rest.Length == 0;
            return true;
        }

        return ResidualProtocolBare.IsMatch(line);
    }

    private static void ScanHiddenJson(string line, HiddenBlockState state)
    {
        var inString = false;
        var escape = false;
        foreach (var c in line)
        {
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '{' || c == '[')
            {
                state.Depth++;
            }
            else if ((c == '}' || c == ']') && state.Depth > 0)
            {
                state.Depth--;
            }
        }
    }

    // ---------------------------------------------------------------- Markdown 导出

    private static void AppendMarkdownQuote(StringBuilder sb, string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            sb.Append(line.Length == 0 ? ">" : "> " + line).Append('\n');
        }
    }

    private static void AppendTurnMarkdown(StringBuilder sb, VisibleTurn turn, int index, bool result)
    {
        if (result)
        {
            sb.Append("### 结果 ").Append(index + 1).Append(" · ").Append(turn.Action).Append("\n\n");
        }
        else
        {
            sb.Append("### 第 ").Append(index + 1).Append(" 轮 · ").Append(turn.Action).Append("\n\n");
        }

        sb.Append("- 动作：").Append(turn.Action).Append('\n');
        sb.Append("- 时间：").Append(turn.At).Append('\n');
        sb.Append("- 追问：").Append(FollowUpText(turn)).Append("\n\n");

        foreach (var message in turn.Messages)
        {
            sb.Append("#### ").Append(message.Label).Append(" · ").Append(message.At).Append("\n\n");
            if (message.Quote.Length > 0)
            {
                sb.Append("**引用**\n\n");
                AppendMarkdownQuote(sb, message.Quote);
                sb.Append('\n');
            }

            if (message.Attachments.Count > 0)
            {
                sb.Append("**附件（仅保留名称，不保存原文件）**：").Append(string.Join("；", message.Attachments)).Append("\n\n");
            }

            if (message.Content.Length > 0)
            {
                sb.Append(message.Content).Append("\n\n");
            }
        }
    }

    // ---------------------------------------------------------------- WordprocessingML：打包与文档

    private sealed class WordBuildContext
    {
        private int _nextNumId = 2;

        public List<(int NumId, int Start)> OrderedLists { get; } = new();

        public int NewOrderedList(int start)
        {
            var id = _nextNumId++;
            OrderedLists.Add((id, start));
            return id;
        }
    }

    private static byte[] Serialize(Action<XmlWriter> write)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            CheckCharacters = false,
            CloseOutput = false,
        };
        using (var writer = XmlWriter.Create(ms, settings))
        {
            writer.WriteStartDocument(true);
            write(writer);
            writer.WriteEndDocument();
        }

        return ms.ToArray();
    }

    private static byte[] Utf8(string text)
    {
        return new UTF8Encoding(false).GetBytes(text);
    }

    private static string RequirePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("导出路径不能为空。", nameof(path));
        }

        return Path.GetFullPath(path);
    }

    private static void EnsureDirectory(string fullPath)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static void WriteCore(XmlWriter w, string title)
    {
        w.WriteStartElement("cp", "coreProperties", Cp);
        w.WriteAttributeString("xmlns", "dc", null, Dc);
        w.WriteAttributeString("xmlns", "dcterms", null, Dcterms);
        w.WriteAttributeString("xmlns", "dcmitype", null, Dcmitype);
        w.WriteAttributeString("xmlns", "xsi", null, Xsi);
        w.WriteElementString("dc", "title", Dc, CleanXmlText(title));
        w.WriteElementString("dc", "subject", Dc, "FinEdu 对话导出");
        w.WriteElementString("dc", "creator", Dc, "FinEdu");
        w.WriteElementString("cp", "keywords", Cp, "FinEdu; 对话导出");
        w.WriteElementString("dc", "description", Dc, "由 FinEdu 桌面端在本机离线导出的对话文档。");
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        w.WriteStartElement("dcterms", "created", Dcterms);
        w.WriteAttributeString("xsi", "type", Xsi, "dcterms:W3CDTF");
        w.WriteString(stamp);
        w.WriteEndElement();
        w.WriteStartElement("dcterms", "modified", Dcterms);
        w.WriteAttributeString("xsi", "type", Xsi, "dcterms:W3CDTF");
        w.WriteString(stamp);
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteDocument(XmlWriter w, PreparedDocument doc, WordBuildContext ctx)
    {
        w.WriteStartElement("w", "document", W);
        w.WriteAttributeString("xmlns", "r", null, R);
        w.WriteStartElement("w", "body", W);

        StartParagraph(w, style: "Title");
        WriteRun(w, doc.Title, new Fmt());
        EndParagraph(w);

        StartParagraph(w, style: "Subtitle");
        WriteRun(w, "角色：" + doc.RoleLabel + "　·　导出时间：" + doc.ExportedAt, new Fmt());
        EndParagraph(w);

        StartParagraph(w, style: "FinMeta");
        WriteRun(w, "导出方式：本机离线导出（不调用模型、不上传服务器）", new Fmt());
        EndParagraph(w);

        StartParagraph(w, style: "FinPrivacy");
        WriteRun(w, doc.Privacy, new Fmt());
        EndParagraph(w);

        WriteHeadingParagraph(w, 1, "对话记录", pageBreakBefore: false);
        if (doc.Dialogue.Count == 0)
        {
            StartParagraph(w, style: "FinMeta");
            WriteRun(w, "（暂无可导出的对话内容）", new Fmt());
            EndParagraph(w);
        }
        else
        {
            for (var i = 0; i < doc.Dialogue.Count; i++)
            {
                WriteTurn(w, ctx, doc.Dialogue[i], i, result: false);
            }
        }

        if (doc.Results.Count > 0)
        {
            WriteHeadingParagraph(w, 1, "生成结果", pageBreakBefore: true);
            for (var i = 0; i < doc.Results.Count; i++)
            {
                WriteTurn(w, ctx, doc.Results[i], i, result: true);
            }
        }

        w.WriteStartElement("w", "sectPr", W);
        w.WriteStartElement("w", "pgSz", W);
        w.WriteAttributeString("w", "w", W, "11906");
        w.WriteAttributeString("w", "h", W, "16838");
        w.WriteEndElement();
        w.WriteStartElement("w", "pgMar", W);
        w.WriteAttributeString("w", "top", W, "1134");
        w.WriteAttributeString("w", "right", W, "1247");
        w.WriteAttributeString("w", "bottom", W, "1134");
        w.WriteAttributeString("w", "left", W, "1247");
        w.WriteAttributeString("w", "header", W, "680");
        w.WriteAttributeString("w", "footer", W, "680");
        w.WriteAttributeString("w", "gutter", W, "0");
        w.WriteEndElement();
        w.WriteEndElement(); // sectPr

        w.WriteEndElement(); // body
        w.WriteEndElement(); // document
    }

    private static void WriteTurn(XmlWriter w, WordBuildContext ctx, VisibleTurn turn, int index, bool result)
    {
        var heading = result
            ? "结果 " + (index + 1).ToString(CultureInfo.InvariantCulture) + " · " + turn.Action
            : "第 " + (index + 1).ToString(CultureInfo.InvariantCulture) + " 轮 · " + turn.Action;
        WriteHeadingParagraph(w, 2, heading, pageBreakBefore: false);

        StartParagraph(w, style: "FinMeta", before: 0, after: 140);
        WriteRun(w, "动作：" + turn.Action + "　·　时间：" + turn.At + "　·　追问：" + FollowUpText(turn), new Fmt());
        EndParagraph(w);

        foreach (var message in turn.Messages)
        {
            StartParagraph(w, style: "FinMessage");
            WriteRun(w, message.Label + " · " + message.At, new Fmt());
            EndParagraph(w);

            if (message.Quote.Length > 0)
            {
                StartParagraph(w, style: "FinQuoteLabel");
                WriteRun(w, "引用", new Fmt());
                EndParagraph(w);

                foreach (var qline in message.Quote.Split('\n'))
                {
                    StartParagraph(w, style: "FinQuote");
                    if (qline.Length > 0)
                    {
                        WriteRun(w, qline, new Fmt());
                    }

                    EndParagraph(w);
                }
            }

            if (message.Attachments.Count > 0)
            {
                StartParagraph(w, style: "FinMeta", before: 0, after: 120);
                WriteRun(w, "附件（仅保留名称，不保存原文件）：" + string.Join("；", message.Attachments), new Fmt());
                EndParagraph(w);
            }

            if (message.Content.Length > 0)
            {
                WriteMarkdownBlocks(w, ctx, message.Content);
            }
        }
    }

    // ---------------------------------------------------------------- WordprocessingML：段落/文本

    private static void StartParagraph(
        XmlWriter w,
        string? style = null,
        string? align = null,
        bool keepNext = false,
        bool keepLines = false,
        bool pageBreakBefore = false,
        int? before = null,
        int? after = null,
        int? line = null,
        string? lineRule = "auto",
        int? left = null,
        int? hanging = null,
        string? shade = null)
    {
        w.WriteStartElement("w", "p", W);
        var hasPPr = style != null || align != null || keepNext || keepLines || pageBreakBefore
                     || before != null || after != null || line != null || left != null || hanging != null || shade != null;
        if (!hasPPr)
        {
            return;
        }

        w.WriteStartElement("w", "pPr", W);
        if (style != null)
        {
            WriteVal(w, "pStyle", style);
        }

        if (keepNext)
        {
            WriteEmpty(w, "keepNext");
        }

        if (keepLines)
        {
            WriteEmpty(w, "keepLines");
        }

        if (pageBreakBefore)
        {
            WriteEmpty(w, "pageBreakBefore");
        }

        if (shade != null)
        {
            WriteShade(w, shade);
        }

        if (before != null || after != null || line != null)
        {
            w.WriteStartElement("w", "spacing", W);
            if (before != null)
            {
                w.WriteAttributeString("w", "before", W, before.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (after != null)
            {
                w.WriteAttributeString("w", "after", W, after.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (line != null)
            {
                w.WriteAttributeString("w", "line", W, line.Value.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "lineRule", W, lineRule ?? "auto");
            }

            w.WriteEndElement();
        }

        if (left != null || hanging != null)
        {
            w.WriteStartElement("w", "ind", W);
            if (left != null)
            {
                w.WriteAttributeString("w", "left", W, left.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (hanging != null)
            {
                w.WriteAttributeString("w", "hanging", W, hanging.Value.ToString(CultureInfo.InvariantCulture));
            }

            w.WriteEndElement();
        }

        if (align != null)
        {
            WriteVal(w, "jc", align);
        }

        w.WriteEndElement(); // pPr
    }

    private static void EndParagraph(XmlWriter w)
    {
        w.WriteEndElement();
    }

    private static void WriteVal(XmlWriter w, string elementName, string value)
    {
        w.WriteStartElement("w", elementName, W);
        w.WriteAttributeString("w", "val", W, value);
        w.WriteEndElement();
    }

    private static void WriteEmpty(XmlWriter w, string elementName)
    {
        w.WriteStartElement("w", elementName, W);
        w.WriteEndElement();
    }

    private static void WriteShade(XmlWriter w, string fill)
    {
        w.WriteStartElement("w", "shd", W);
        w.WriteAttributeString("w", "val", W, "clear");
        w.WriteAttributeString("w", "color", W, "auto");
        w.WriteAttributeString("w", "fill", W, fill);
        w.WriteEndElement();
    }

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

    private static void WriteRun(XmlWriter w, string? text, Fmt fmt)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var normalized = CleanXmlText(text).Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length == 0)
        {
            return;
        }

        w.WriteStartElement("w", "r", W);
        w.WriteStartElement("w", "rPr", W);
        if (fmt.Code)
        {
            w.WriteStartElement("w", "rFonts", W);
            w.WriteAttributeString("w", "ascii", W, "Consolas");
            w.WriteAttributeString("w", "hAnsi", W, "Consolas");
            w.WriteAttributeString("w", "eastAsia", W, "Microsoft YaHei");
            w.WriteAttributeString("w", "cs", W, "Consolas");
            w.WriteEndElement();
        }
        else if (fmt.Math)
        {
            w.WriteStartElement("w", "rFonts", W);
            w.WriteAttributeString("w", "ascii", W, "Cambria Math");
            w.WriteAttributeString("w", "hAnsi", W, "Cambria Math");
            w.WriteAttributeString("w", "eastAsia", W, "Microsoft YaHei");
            w.WriteAttributeString("w", "cs", W, "Cambria Math");
            w.WriteEndElement();
        }

        if (fmt.Bold)
        {
            WriteEmpty(w, "b");
        }

        if (fmt.Italic)
        {
            WriteEmpty(w, "i");
        }

        if (fmt.Strike)
        {
            WriteEmpty(w, "strike");
        }

        var color = fmt.Color ?? (fmt.Code ? "0D4F49" : null);
        if (color != null)
        {
            WriteVal(w, "color", color);
        }

        if (fmt.Code)
        {
            WriteVal(w, "sz", "18");
            WriteVal(w, "szCs", "18");
        }
        else if (fmt.Math)
        {
            WriteVal(w, "sz", "21");
            WriteVal(w, "szCs", "21");
        }
        else if (fmt.Underline)
        {
            WriteVal(w, "sz", "20");
            WriteVal(w, "szCs", "20");
        }

        if (fmt.Underline)
        {
            WriteVal(w, "u", "single");
        }

        if (fmt.Code)
        {
            WriteShade(w, "EEF4F4");
        }

        w.WriteEndElement(); // rPr

        var pieces = normalized.Split('\n');
        for (var p = 0; p < pieces.Length; p++)
        {
            if (p > 0)
            {
                WriteEmpty(w, "br");
            }

            var piece = pieces[p];
            if (piece.Length == 0)
            {
                continue;
            }

            // 单个 w:t 过长时拆分到同一 run 的多个 w:t，规避部分实现的长文本限制。
            var offset = 0;
            while (offset < piece.Length)
            {
                var length = Math.Min(8000, piece.Length - offset);
                if (offset + length < piece.Length && char.IsHighSurrogate(piece[offset + length - 1]))
                {
                    length--;
                    if (length <= 0)
                    {
                        length = Math.Min(8000, piece.Length - offset);
                    }
                }

                w.WriteStartElement("w", "t", W);
                w.WriteAttributeString("xml", "space", null, "preserve");
                w.WriteString(piece.Substring(offset, length));
                w.WriteEndElement();
                offset += length;
            }
        }

        w.WriteEndElement(); // r
    }

    // ---------------------------------------------------------------- 行内 Markdown 解析

    private const string Escapable = "\\`*_{}[]()#+-.!|~<>$";

    private static readonly Regex HtmlTagLike = new(@"^/?[a-zA-Z][a-zA-Z0-9:-]*(\s[^<>]*)?/?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LinkUrl = new(@"^(?:https?://|mailto:)\S+$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static void WriteInline(XmlWriter w, string? text, Fmt fmt, int depth = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (depth > 16)
        {
            WriteRun(w, text, fmt);
            return;
        }

        var s = text;
        var buffer = new StringBuilder();
        void Flush()
        {
            if (buffer.Length == 0)
            {
                return;
            }

            WriteRun(w, buffer.ToString(), fmt);
            buffer.Clear();
        }

        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];

            if (c == '\\' && i + 1 < s.Length)
            {
                var n = s[i + 1];
                if (n == '(')
                {
                    var end = s.IndexOf("\\)", i + 2, StringComparison.Ordinal);
                    if (end > i + 2)
                    {
                        Flush();
                        WriteRun(w, s.Substring(i, end + 2 - i), fmt with { Math = true });
                        i = end + 2;
                        continue;
                    }
                }
                else if (n == '[')
                {
                    var end = s.IndexOf("\\]", i + 2, StringComparison.Ordinal);
                    if (end > i + 2)
                    {
                        Flush();
                        WriteRun(w, s.Substring(i, end + 2 - i), fmt with { Math = true });
                        i = end + 2;
                        continue;
                    }
                }

                if (Escapable.IndexOf(n) >= 0)
                {
                    buffer.Append(n);
                    i += 2;
                    continue;
                }

                buffer.Append(c);
                i++;
                continue;
            }

            if (c == '`')
            {
                var ticks = 0;
                while (i + ticks < s.Length && s[i + ticks] == '`')
                {
                    ticks++;
                }

                var fence = new string('`', ticks);
                var end = s.IndexOf(fence, i + ticks, StringComparison.Ordinal);
                if (end > i + ticks)
                {
                    var code = s.Substring(i + ticks, end - (i + ticks));
                    if (code.Length > 1 && code.StartsWith(" ", StringComparison.Ordinal) && code.EndsWith(" ", StringComparison.Ordinal) && code.Trim().Length > 0)
                    {
                        code = code[1..^1];
                    }

                    Flush();
                    WriteRun(w, code, fmt with { Code = true });
                    i = end + ticks;
                    continue;
                }

                buffer.Append(fence);
                i += ticks;
                continue;
            }

            if (c == '$')
            {
                var doubleDollar = i + 1 < s.Length && s[i + 1] == '$';
                var open = doubleDollar ? 2 : 1;
                var start = i + open;
                var close = s.IndexOf(doubleDollar ? "$$" : "$", start, StringComparison.Ordinal);
                if (close > start)
                {
                    var content = s.Substring(start, close - start);
                    if (content.Trim().Length > 0 && !(doubleDollar && content.Contains('\n')))
                    {
                        Flush();
                        WriteRun(w, s.Substring(i, close + open - i), fmt with { Math = true });
                        i = close + open;
                        continue;
                    }
                }

                buffer.Append(c);
                i++;
                continue;
            }

            if (c == '!' && i + 1 < s.Length && s[i + 1] == '[')
            {
                var closeBracket = s.IndexOf(']', i + 2);
                if (closeBracket > i + 1 && closeBracket + 1 < s.Length && s[closeBracket + 1] == '(')
                {
                    var closeParen = s.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 1)
                    {
                        var alt = s.Substring(i + 2, closeBracket - (i + 2));
                        Flush();
                        WriteRun(w, alt.Length > 0 ? "[图片：" + alt + "]" : "[图片]", fmt);
                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            if (c == '[')
            {
                var closeBracket = s.IndexOf(']', i + 1);
                if (closeBracket > i && closeBracket + 1 < s.Length && s[closeBracket + 1] == '(')
                {
                    var closeParen = s.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 1)
                    {
                        var label = s.Substring(i + 1, closeBracket - i - 1);
                        var url = s.Substring(closeBracket + 2, closeParen - (closeBracket + 2)).Trim();
                        Flush();
                        WriteInline(w, label, fmt with { Underline = true, Color = fmt.Color ?? "12726A" }, depth + 1);
                        // Word 中不创建外部超链接关系（离线、零依赖）；把链接地址作为可见文本保留，避免丢信息。
                        if (url.Length > 0 && !url.StartsWith("#", StringComparison.Ordinal) && !string.Equals(url, label, StringComparison.OrdinalIgnoreCase))
                        {
                            WriteRun(w, "（" + url + "）", fmt with { Underline = true, Color = fmt.Color ?? "12726A" });
                        }

                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            if (c == '<')
            {
                var close = s.IndexOf('>', i + 1);
                if (close > i + 1 && close - i <= 200)
                {
                    var inside = s.Substring(i + 1, close - i - 1);
                    if (inside.StartsWith("br", StringComparison.OrdinalIgnoreCase)
                        && (inside.Length == 2 || inside[2] == ' ' || inside[2] == '/'))
                    {
                        buffer.Append('\n');
                        i = close + 1;
                        continue;
                    }

                    if (HtmlTagLike.IsMatch(inside))
                    {
                        i = close + 1;
                        continue;
                    }

                    if (LinkUrl.IsMatch(inside))
                    {
                        Flush();
                        WriteRun(w, inside, fmt with { Underline = true, Color = fmt.Color ?? "12726A" });
                        i = close + 1;
                        continue;
                    }
                }

                buffer.Append(c);
                i++;
                continue;
            }

            if (c == '*' || c == '_')
            {
                if (c == '_' && i > 0 && char.IsLetterOrDigit(s[i - 1]))
                {
                    buffer.Append(c);
                    i++;
                    continue;
                }

                var doubleMarker = i + 1 < s.Length && s[i + 1] == c;
                var marker = doubleMarker ? new string(c, 2) : c.ToString();
                var start = i + marker.Length;
                var end = FindEmphasisClose(s, marker, start, c == '_');
                if (end > start)
                {
                    var inner = s.Substring(start, end - start);
                    if (inner.Length > 0 && !char.IsWhiteSpace(inner[0]) && !char.IsWhiteSpace(inner[^1]))
                    {
                        Flush();
                        WriteInline(w, inner, doubleMarker ? fmt with { Bold = true } : fmt with { Italic = true }, depth + 1);
                        i = end + marker.Length;
                        continue;
                    }
                }

                buffer.Append(marker);
                i += marker.Length;
                continue;
            }

            if (c == '~' && i + 1 < s.Length && s[i + 1] == '~')
            {
                var end = s.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    var inner = s.Substring(i + 2, end - i - 2);
                    if (inner.Length > 0 && !char.IsWhiteSpace(inner[0]) && !char.IsWhiteSpace(inner[^1]))
                    {
                        Flush();
                        WriteInline(w, inner, fmt with { Strike = true }, depth + 1);
                        i = end + 2;
                        continue;
                    }
                }

                buffer.Append(c);
                i++;
                continue;
            }

            buffer.Append(c);
            i++;
        }

        Flush();
    }

    private static int FindEmphasisClose(string s, string marker, int start, bool underscore)
    {
        var from = start;
        while (from <= s.Length - marker.Length)
        {
            var idx = s.IndexOf(marker, from, StringComparison.Ordinal);
            if (idx < 0)
            {
                return -1;
            }

            if (idx == start)
            {
                from = idx + marker.Length;
                continue;
            }

            var after = idx + marker.Length;
            if (underscore && after < s.Length && char.IsLetterOrDigit(s[after]))
            {
                from = after;
                continue;
            }

            if (marker.Length == 1 && after < s.Length && s[after] == marker[0])
            {
                from = after + 1;
                continue;
            }

            return idx;
        }

        return -1;
    }

    // ---------------------------------------------------------------- 块级 Markdown 解析

    private static readonly Regex HeadingRegex = new(
        @"^[ \t]{0,3}(#{1,6})[ \t]+(.*?)(?:[ \t]+#+)?[ \t]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RuleRegex = new(
        @"^[ \t]{0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 独立的 LaTeX 显示环境（可不带 $$ 包裹）：常见的 amsmath / amssymb 环境。
    // 只匹配以 \begin{...} 开头的行，由对应的 \end{...} 结束。
    private static readonly Regex MathEnvOpen = new(
        @"^\\begin\{((?:equation|align|alignat|gather|multline|eqnarray|flalign|split|aligned|alignedat|gathered|cases|dcases|matrix|pmatrix|bmatrix|Bmatrix|vmatrix|Vmatrix|smallmatrix|subarray|displaymath|math)\*?)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TaskMarker = new(@"^\[([ xX])\](?:[ \t]+|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool TryFenceOpen(string line, out char fenceChar, out int fenceLen)
    {
        fenceChar = '\0';
        fenceLen = 0;
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ')
        {
            indent++;
        }

        if (indent >= 4 || indent >= line.Length)
        {
            return false;
        }

        var c = line[indent];
        if (c != '`' && c != '~')
        {
            return false;
        }

        var end = indent;
        while (end < line.Length && line[end] == c)
        {
            end++;
        }

        var len = end - indent;
        if (len < 3)
        {
            return false;
        }

        if (c == '`' && line.IndexOf('`', end) >= 0)
        {
            return false;
        }

        fenceChar = c;
        fenceLen = len;
        return true;
    }

    private static bool IsFenceClose(string line, char fenceChar, int fenceLen)
    {
        var t = line.Trim();
        if (t.Length < fenceLen)
        {
            return false;
        }

        foreach (var c in t)
        {
            if (c != fenceChar)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsBlockStart(string[] lines, int index)
    {
        var line = lines[index];
        var t = line.Trim();
        if (t.Length == 0)
        {
            return false;
        }

        if (TryFenceOpen(line, out _, out _))
        {
            return true;
        }

        if (t.StartsWith("$$", StringComparison.Ordinal) || t.StartsWith("\\[", StringComparison.Ordinal))
        {
            return true;
        }

        if (t.StartsWith(">", StringComparison.Ordinal))
        {
            return true;
        }

        if (HeadingRegex.IsMatch(line) || RuleRegex.IsMatch(line))
        {
            return true;
        }

        if (TryParseListItem(line, out _, out _, out _, out _, out _))
        {
            return true;
        }

        return IsTableStart(lines, index);
    }

    private static void WriteMarkdownBlocks(XmlWriter w, WordBuildContext ctx, string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                i++;
                continue;
            }

            // 围栏代码块
            if (TryFenceOpen(line, out var fenceChar, out var fenceLen))
            {
                i++;
                var code = new List<string>();
                while (i < lines.Length)
                {
                    if (IsFenceClose(lines[i], fenceChar, fenceLen))
                    {
                        i++;
                        break;
                    }

                    code.Add(lines[i]);
                    i++;
                }

                WriteCodeBlock(w, code);
                continue;
            }

            // 独立公式：$$ ... $$（单行或多行）
            if (trimmed.StartsWith("$$", StringComparison.Ordinal))
            {
                var mathLines = ReadDollarDisplayMath(lines, ref i);
                WriteMathBlock(w, mathLines);
                continue;
            }

            // 独立公式：\[ ... \] 与 LaTeX 环境
            if (trimmed.StartsWith("\\[", StringComparison.Ordinal))
            {
                var mathLines = ReadBackslashDisplayMath(lines, ref i);
                WriteMathBlock(w, mathLines);
                continue;
            }

            var envMatch = MathEnvOpen.Match(trimmed);
            if (envMatch.Success)
            {
                var mathLines = ReadEnvDisplayMath(lines, ref i, envMatch.Groups[1].Value);
                WriteMathBlock(w, mathLines);
                continue;
            }

            // 标题
            var heading = HeadingRegex.Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[1].Value.Length;
                var text = heading.Groups[2].Value.Trim();
                i++;
                WriteHeadingParagraph(w, level, text, pageBreakBefore: false, inline: true);
                continue;
            }

            // 分隔线
            if (RuleRegex.IsMatch(line))
            {
                i++;
                continue;
            }

            // 引用块
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith(">", StringComparison.Ordinal))
                {
                    var q = lines[i].TrimStart();
                    while (q.StartsWith(">", StringComparison.Ordinal))
                    {
                        q = q[1..];
                        if (q.StartsWith(" ", StringComparison.Ordinal))
                        {
                            q = q[1..];
                        }
                    }

                    quoteLines.Add(q.TrimEnd());
                    i++;
                }

                foreach (var ql in quoteLines)
                {
                    StartParagraph(w, style: "FinQuote");
                    if (ql.Length > 0)
                    {
                        WriteInline(w, ql, new Fmt { Italic = true });
                    }

                    EndParagraph(w);
                }

                continue;
            }

            // 表格
            if (IsTableStart(lines, i))
            {
                var rows = new List<List<string>>();
                var hasHeader = false;
                var leadingPipe = lines[i].TrimStart().StartsWith("|", StringComparison.Ordinal);
                while (i < lines.Length)
                {
                    var t = lines[i].Trim();
                    if (t.Length == 0)
                    {
                        break;
                    }

                    if (leadingPipe ? !t.StartsWith("|", StringComparison.Ordinal) : !ContainsUnescapedPipe(t))
                    {
                        break;
                    }

                    if (IsTableSeparator(t))
                    {
                        if (rows.Count == 1)
                        {
                            hasHeader = true;
                        }

                        i++;
                        continue;
                    }

                    rows.Add(SplitTableCells(t));
                    i++;
                }

                if (rows.Count > 0)
                {
                    WriteTable(w, rows, hasHeader);
                }

                continue;
            }

            // 列表（含嵌套、任务列表、续行）
            if (TryParseListItem(line, out _, out _, out _, out _, out _))
            {
                i = WriteList(w, ctx, lines, i);
                continue;
            }

            // 普通段落：合并连续正文行
            var paragraph = new StringBuilder(line.Trim());
            i++;
            while (i < lines.Length)
            {
                var next = lines[i];
                if (next.Trim().Length == 0 || IsBlockStart(lines, i))
                {
                    break;
                }

                paragraph.Append('\n').Append(next.Trim());
                i++;
            }

            StartParagraph(w);
            WriteInline(w, paragraph.ToString(), new Fmt());
            EndParagraph(w);
        }
    }

    private static List<string> ReadDollarDisplayMath(string[] lines, ref int i)
    {
        var result = new List<string>();
        var first = lines[i].Trim();
        i++;
        if (first.Length > 4 && first.EndsWith("$$", StringComparison.Ordinal)
            && first.IndexOf("$$", 2, StringComparison.Ordinal) == first.Length - 2)
        {
            result.Add(first);
            return result;
        }

        result.Add(first);
        while (i < lines.Length)
        {
            var raw = lines[i];
            i++;
            var t = raw.Trim();
            result.Add(raw.TrimEnd());
            if (t == "$$" || (t.Length >= 2 && t.EndsWith("$$", StringComparison.Ordinal) && !t.StartsWith("$$", StringComparison.Ordinal)))
            {
                break;
            }
        }

        return result;
    }

    private static List<string> ReadBackslashDisplayMath(string[] lines, ref int i)
    {
        var result = new List<string>();
        var first = lines[i].Trim();
        i++;
        result.Add(first);
        if (first.IndexOf("\\]", 2, StringComparison.Ordinal) >= 0)
        {
            return result;
        }

        while (i < lines.Length)
        {
            var raw = lines[i];
            i++;
            result.Add(raw.TrimEnd());
            if (raw.IndexOf("\\]", StringComparison.Ordinal) >= 0)
            {
                break;
            }
        }

        return result;
    }

    private static List<string> ReadEnvDisplayMath(string[] lines, ref int i, string envName)
    {
        var endTag = "\\end{" + envName + "}";
        var result = new List<string>();
        var first = lines[i].Trim();
        i++;
        result.Add(first);
        if (first.IndexOf(endTag, StringComparison.Ordinal) >= 0)
        {
            return result;
        }

        while (i < lines.Length)
        {
            var raw = lines[i];
            i++;
            result.Add(raw.TrimEnd());
            if (raw.IndexOf(endTag, StringComparison.Ordinal) >= 0)
            {
                break;
            }
        }

        return result;
    }

    private static void WriteCodeBlock(XmlWriter w, List<string> code)
    {
        if (code.Count == 0)
        {
            StartParagraph(w, style: "FinCode", before: 100, after: 120);
            EndParagraph(w);
            return;
        }

        for (var k = 0; k < code.Count; k++)
        {
            StartParagraph(w, style: "FinCode", before: k == 0 ? 100 : 0, after: k == code.Count - 1 ? 120 : 0);
            if (code[k].Length > 0)
            {
                WriteRun(w, code[k], new Fmt { Code = true });
            }

            EndParagraph(w);
        }
    }

    private static void WriteMathBlock(XmlWriter w, List<string> mathLines)
    {
        StartParagraph(w, align: "center", before: 100, after: 120, line: 280, keepLines: true);
        WriteRun(w, string.Join("\n", mathLines), new Fmt { Math = true });
        EndParagraph(w);
    }

    private static void WriteHeadingParagraph(XmlWriter w, int level, string text, bool pageBreakBefore, bool inline = false)
    {
        level = Math.Clamp(level, 1, 6);
        StartParagraph(w, style: "Heading" + level.ToString(CultureInfo.InvariantCulture), keepNext: true, pageBreakBefore: pageBreakBefore);
        if (inline)
        {
            WriteInline(w, text, new Fmt());
        }
        else
        {
            WriteRun(w, text, new Fmt());
        }

        EndParagraph(w);
    }

    // ---------------------------------------------------------------- 表格

    private static bool ContainsUnescapedPipe(string text)
    {
        var inCode = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            if (c == '`')
            {
                inCode = !inCode;
                continue;
            }

            if (c == '|' && !inCode)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTableSeparator(string line)
    {
        var t = line.Trim();
        if (t.Length == 0 || t.IndexOf('|') < 0)
        {
            return false;
        }

        var cells = SplitTableCells(t);
        if (cells.Count == 0)
        {
            return false;
        }

        foreach (var cell in cells)
        {
            var c = cell.Trim();
            if (c.Length == 0)
            {
                return false;
            }

            if (c.StartsWith(":", StringComparison.Ordinal))
            {
                c = c[1..];
            }

            if (c.EndsWith(":", StringComparison.Ordinal))
            {
                c = c[..^1];
            }

            if (c.Length == 0)
            {
                return false;
            }

            foreach (var ch in c)
            {
                if (ch != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsTableStart(string[] lines, int i)
    {
        var t = lines[i].Trim();
        if (t.Length == 0)
        {
            return false;
        }

        if (t.StartsWith("|", StringComparison.Ordinal))
        {
            return true;
        }

        if (!ContainsUnescapedPipe(t))
        {
            return false;
        }

        return i + 1 < lines.Length && IsTableSeparator(lines[i + 1]);
    }

    private static List<string> SplitTableCells(string row)
    {
        var text = row.Trim();
        if (text.StartsWith("|", StringComparison.Ordinal))
        {
            text = text[1..];
        }

        if (text.EndsWith("|", StringComparison.Ordinal) && !text.EndsWith("\\|", StringComparison.Ordinal))
        {
            text = text[..^1];
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        var inCode = false;
        var inMath = false;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '|')
            {
                current.Append('|');
                i += 2;
                continue;
            }

            if (c == '`' && !inMath)
            {
                inCode = !inCode;
                current.Append(c);
                i++;
                continue;
            }

            if (c == '$' && !inCode)
            {
                if (i + 1 < text.Length && text[i + 1] == '$')
                {
                    current.Append("$$");
                    i += 2;
                    continue;
                }

                inMath = !inMath;
                current.Append(c);
                i++;
                continue;
            }

            if (c == '|' && !inCode && !inMath)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
                i++;
                continue;
            }

            current.Append(c);
            i++;
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static int DisplayWidth(string s)
    {
        var n = 0;
        foreach (var c in s)
        {
            n += c > 0x2E7F ? 2 : 1;
        }

        return n;
    }

    private static void WriteTable(XmlWriter w, List<List<string>> rows, bool hasHeader)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var colCount = 1;
        foreach (var r in rows)
        {
            colCount = Math.Max(colCount, r.Count);
        }

        var weights = new double[colCount];
        for (var c = 0; c < colCount; c++)
        {
            weights[c] = 6;
        }

        foreach (var r in rows)
        {
            for (var c = 0; c < r.Count && c < colCount; c++)
            {
                weights[c] = Math.Max(weights[c], Math.Clamp(DisplayWidth(r[c]), 4, 36));
            }
        }

        var total = weights.Sum();
        if (total <= 0)
        {
            total = 1;
        }

        var minWidth = Math.Min(600, ContentWidthTwips / colCount);
        var widths = new int[colCount];
        var sum = 0;
        for (var c = 0; c < colCount; c++)
        {
            widths[c] = Math.Max(minWidth, (int)Math.Round(ContentWidthTwips * weights[c] / total, MidpointRounding.AwayFromZero));
            sum += widths[c];
        }

        var diff = ContentWidthTwips - sum;
        var adjusted = widths[colCount - 1] + diff;
        widths[colCount - 1] = adjusted >= minWidth ? adjusted : minWidth;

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
            w.WriteAttributeString("w", "sz", W, "6");
            w.WriteAttributeString("w", "space", W, "0");
            w.WriteAttributeString("w", "color", W, "B9CDCC");
            w.WriteEndElement();
        }

        w.WriteEndElement(); // tblBorders
        w.WriteStartElement("w", "tblLayout", W);
        w.WriteAttributeString("w", "type", W, "fixed");
        w.WriteEndElement();
        w.WriteStartElement("w", "tblCellMar", W);
        foreach (var (edge, width) in new[] { ("top", 70), ("left", 110), ("bottom", 70), ("right", 110) })
        {
            w.WriteStartElement("w", edge, W);
            w.WriteAttributeString("w", "w", W, width.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "type", W, "dxa");
            w.WriteEndElement();
        }

        w.WriteEndElement(); // tblCellMar
        w.WriteEndElement(); // tblPr

        w.WriteStartElement("w", "tblGrid", W);
        for (var c = 0; c < colCount; c++)
        {
            w.WriteStartElement("w", "gridCol", W);
            w.WriteAttributeString("w", "w", W, widths[c].ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }

        w.WriteEndElement(); // tblGrid

        for (var r = 0; r < rows.Count; r++)
        {
            var isHeader = hasHeader && r == 0;
            w.WriteStartElement("w", "tr", W);
            if (isHeader)
            {
                w.WriteStartElement("w", "trPr", W);
                WriteEmpty(w, "tblHeader");
                w.WriteEndElement();
            }

            var row = rows[r];
            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < row.Count ? row[c] : "";
                w.WriteStartElement("w", "tc", W);
                w.WriteStartElement("w", "tcPr", W);
                w.WriteStartElement("w", "tcW", W);
                w.WriteAttributeString("w", "w", W, widths[c].ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "type", W, "dxa");
                w.WriteEndElement();
                if (isHeader)
                {
                    WriteShade(w, "EDF5F4");
                }

                WriteVal(w, "vAlign", "center");
                w.WriteEndElement(); // tcPr
                StartParagraph(w, style: "FinTableText", before: 20, after: 20, line: 280);
                WriteInline(w, cellText, isHeader ? new Fmt { Bold = true } : new Fmt());
                EndParagraph(w);
                w.WriteEndElement(); // tc
            }

            w.WriteEndElement(); // tr
        }

        w.WriteEndElement(); // tbl

        // 表后空段：保证表格后仍有段落（Word 对“表格结尾/连续表格”更稳妥）并留出间距。
        StartParagraph(w, before: 0, after: 80, line: 240);
        EndParagraph(w);
    }

    // ---------------------------------------------------------------- 列表

    private static bool TryParseListItem(string line, out bool ordered, out int number, out int level, out string content, out char marker)
    {
        ordered = false;
        number = 0;
        level = 0;
        content = "";
        marker = '\0';

        var indent = 0;
        var p = 0;
        while (p < line.Length && (line[p] == ' ' || line[p] == '\t'))
        {
            indent += line[p] == '\t' ? 4 : 1;
            p++;
        }

        if (p >= line.Length)
        {
            return false;
        }

        var rest = line[p..];
        if ((rest[0] == '-' || rest[0] == '*' || rest[0] == '+') && rest.Length > 1 && (rest[1] == ' ' || rest[1] == '\t'))
        {
            ordered = false;
            level = IndentLevel(indent);
            content = rest[2..].Trim();
            marker = rest[0];
            return true;
        }

        var q = 0;
        while (q < rest.Length && q < 9 && rest[q] >= '0' && rest[q] <= '9')
        {
            q++;
        }

        if (q > 0 && q + 1 < rest.Length
            && (rest[q] == '.' || rest[q] == ')' || rest[q] == '、' || rest[q] == '．')
            && (rest[q + 1] == ' ' || rest[q + 1] == '\t'))
        {
            ordered = true;
            number = int.Parse(rest[..q], CultureInfo.InvariantCulture);
            level = IndentLevel(indent);
            content = rest[(q + 1)..].Trim();
            marker = rest[q];
            return true;
        }

        return false;
    }

    private static int IndentLevel(int indent)
    {
        if (indent <= 1)
        {
            return 0;
        }

        return Math.Min(8, (indent + 1) / 3);
    }

    private static string ApplyTaskMarker(string content)
    {
        var m = TaskMarker.Match(content);
        if (!m.Success)
        {
            return content;
        }

        var glyph = m.Groups[1].Value == " " ? "☐ " : "☑ ";
        return glyph + content[m.Length..];
    }

    private static int WriteList(XmlWriter w, WordBuildContext ctx, string[] lines, int i)
    {
        if (!TryParseListItem(lines[i], out var ordered, out var number, out _, out _, out _))
        {
            return i + 1;
        }

        var numId = ordered ? ctx.NewOrderedList(number) : 1;
        while (i < lines.Length)
        {
            if (!TryParseListItem(lines[i], out var itemOrdered, out _, out var level, out var content, out _))
            {
                break;
            }

            if (itemOrdered != ordered)
            {
                break;
            }

            i++;
            var text = new StringBuilder(ApplyTaskMarker(content));
            var itemDone = false;
            while (i < lines.Length && !itemDone)
            {
                var l = lines[i];
                if (l.Trim().Length == 0)
                {
                    var j = i;
                    while (j < lines.Length && lines[j].Trim().Length == 0)
                    {
                        j++;
                    }

                    if (j >= lines.Length)
                    {
                        i = j;
                        itemDone = true;
                        break;
                    }

                    if (TryParseListItem(lines[j], out _, out _, out _, out _, out _))
                    {
                        i = j;
                        itemDone = true;
                        break;
                    }

                    var lead = lines[j].Length - lines[j].TrimStart().Length;
                    if (lead >= 2 && !IsBlockStart(lines, j))
                    {
                        text.Append("\n\n").Append(lines[j].Trim());
                        i = j + 1;
                        continue;
                    }

                    i = j;
                    itemDone = true;
                    break;
                }

                if (TryParseListItem(l, out _, out _, out _, out _, out _) || IsBlockStart(lines, i))
                {
                    itemDone = true;
                    break;
                }

                text.Append('\n').Append(l.Trim());
                i++;
            }

            WriteListItem(w, numId, level, text.ToString());

            if (i < lines.Length && lines[i].Trim().Length == 0)
            {
                var j = i;
                while (j < lines.Length && lines[j].Trim().Length == 0)
                {
                    j++;
                }

                if (j < lines.Length && TryParseListItem(lines[j], out var nextOrdered, out _, out _, out _, out _) && nextOrdered == ordered)
                {
                    i = j;
                    continue;
                }

                i = j;
                break;
            }

            if (i < lines.Length && TryParseListItem(lines[i], out var nextOrdered2, out _, out _, out _, out _) && nextOrdered2 == ordered)
            {
                continue;
            }

            break;
        }

        return i;
    }

    private static void WriteListItem(XmlWriter w, int numId, int level, string text)
    {
        w.WriteStartElement("w", "p", W);
        w.WriteStartElement("w", "pPr", W);
        w.WriteStartElement("w", "numPr", W);
        WriteVal(w, "ilvl", level.ToString(CultureInfo.InvariantCulture));
        WriteVal(w, "numId", numId.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement(); // numPr
        w.WriteStartElement("w", "spacing", W);
        w.WriteAttributeString("w", "before", W, "20");
        w.WriteAttributeString("w", "after", W, "50");
        w.WriteAttributeString("w", "line", W, "300");
        w.WriteAttributeString("w", "lineRule", W, "auto");
        w.WriteEndElement();
        w.WriteEndElement(); // pPr
        WriteInline(w, text, new Fmt());
        w.WriteEndElement(); // p
    }

    // ---------------------------------------------------------------- 编号定义

    private static string BuildNumberingXml(List<(int NumId, int Start)> orderedLists)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<w:numbering xmlns:w=\"").Append(W).Append("\">");

        string[] glyphs = { "•", "◦", "▪" };
        sb.Append("<w:abstractNum w:abstractNumId=\"0\"><w:multiLevelType w:val=\"hybridMultilevel\"/>");
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var left = 420 + lvl * 360;
            sb.Append("<w:lvl w:ilvl=\"").Append(lvl).Append("\">")
                .Append("<w:start w:val=\"1\"/>")
                .Append("<w:numFmt w:val=\"bullet\"/>")
                .Append("<w:lvlText w:val=\"").Append(glyphs[lvl % 3]).Append("\"/>")
                .Append("<w:lvlJc w:val=\"left\"/>")
                .Append("<w:pPr><w:ind w:left=\"").Append(left).Append("\" w:hanging=\"300\"/></w:pPr>")
                .Append("<w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:hint=\"default\"/></w:rPr>")
                .Append("</w:lvl>");
        }

        sb.Append("</w:abstractNum>");

        sb.Append("<w:abstractNum w:abstractNumId=\"1\"><w:multiLevelType w:val=\"hybridMultilevel\"/>");
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var left = 420 + lvl * 360;
            sb.Append("<w:lvl w:ilvl=\"").Append(lvl).Append("\">")
                .Append("<w:start w:val=\"1\"/>")
                .Append("<w:numFmt w:val=\"decimal\"/>")
                .Append("<w:lvlText w:val=\"%").Append(lvl + 1).Append(".\"/>")
                .Append("<w:lvlJc w:val=\"left\"/>")
                .Append("<w:pPr><w:ind w:left=\"").Append(left + 60).Append("\" w:hanging=\"360\"/></w:pPr>")
                .Append("<w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:hint=\"default\"/></w:rPr>")
                .Append("</w:lvl>");
        }

        sb.Append("</w:abstractNum>");

        sb.Append("<w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>");
        foreach (var item in orderedLists)
        {
            sb.Append("<w:num w:numId=\"").Append(item.NumId).Append("\"><w:abstractNumId w:val=\"1\"/>");
            if (item.Start != 1)
            {
                var start = Math.Clamp(item.Start, 0, 999999999);
                sb.Append("<w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"").Append(start).Append("\"/></w:lvlOverride>");
            }

            sb.Append("</w:num>");
        }

        sb.Append("</w:numbering>");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 文件名

    private static string SafeFileTitle(string? rawTitle)
    {
        var single = CleanSingleLine(rawTitle);
        var sb = new StringBuilder(single.Length);
        foreach (var c in single)
        {
            if (char.IsControl(c))
            {
                continue;
            }

            if (char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                continue;
            }

            sb.Append(c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : c);
        }

        var safe = WhitespaceRun.Replace(sb.ToString(), " ");
        safe = Regex.Replace(safe, "_{2,}", "_", RegexOptions.CultureInvariant);
        safe = safe.Trim().Trim('.', '_', ' ');
        if (safe.Length > MaxFileTitleLength)
        {
            var cut = MaxFileTitleLength;
            if (cut > 0 && char.IsHighSurrogate(safe[cut - 1]))
            {
                cut--;
            }

            safe = safe[..cut];
        }

        safe = safe.Trim().Trim('.', '_', ' ');
        return safe.Length > 0 ? safe : "未命名会话";
    }

    private static string NormalizeExtension(string? extension)
    {
        var ext = (extension ?? "").Trim().TrimStart('.');
        var sb = new StringBuilder();
        foreach (var c in ext)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        var clean = sb.ToString();
        if (clean.Length == 0)
        {
            clean = "docx";
        }

        if (clean.Length > 10)
        {
            clean = clean[..10];
        }

        return "." + clean;
    }

    // ---------------------------------------------------------------- XML 文本净化（与 StudyOffice 同规则）

    private static string CleanXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c).Append(value[i + 1]);
                    i++;
                }
                else
                {
                    sb.Append('\uFFFD');
                }

                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                sb.Append('\uFFFD');
                continue;
            }

            if (c == '\t' || c == '\n' || c == '\r')
            {
                sb.Append(c);
                continue;
            }

            if (c < 0x20 || c == '\uFFFE' || c == '\uFFFF')
            {
                continue;
            }

            if (c == '\u007F')
            {
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------- 静态 OOXML 部件（零依赖、无外部关系）

    private const string ContentTypes = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
        <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
        <Default Extension="xml" ContentType="application/xml"/>
        <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
        <Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/>
        <Override PartName="/word/numbering.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml"/>
        <Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>
        <Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/>
        </Types>
        """;

    private const string RootRels = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
        <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
        <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/>
        <Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/>
        </Relationships>
        """;

    private const string DocumentRels = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
        <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
        <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering" Target="numbering.xml"/>
        </Relationships>
        """;

    private const string AppProps = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties" xmlns:vt="http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes">
        <Application>FinEdu</Application>
        <DocSecurity>0</DocSecurity>
        <ScaleCrop>false</ScaleCrop>
        <Company></Company>
        <LinksUpToDate>false</LinksUpToDate>
        <SharedDoc>false</SharedDoc>
        <HyperlinksChanged>false</HyperlinksChanged>
        <AppVersion>1.0</AppVersion>
        </Properties>
        """;

    private const string Styles = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
        <w:docDefaults>
        <w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:eastAsia="Microsoft YaHei" w:cs="Calibri"/><w:color w:val="1F2A2A"/><w:sz w:val="21"/><w:szCs w:val="21"/><w:lang w:val="en-US" w:eastAsia="zh-CN"/></w:rPr></w:rPrDefault>
        <w:pPrDefault><w:pPr><w:spacing w:before="0" w:after="60" w:line="300" w:lineRule="auto"/></w:pPr></w:pPrDefault>
        </w:docDefaults>
        <w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style>
        <w:style w:type="paragraph" w:styleId="Title"><w:name w:val="Title"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="0" w:after="80" w:line="360" w:lineRule="auto"/></w:pPr><w:rPr><w:b/><w:color w:val="146C63"/><w:sz w:val="44"/><w:szCs w:val="44"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Subtitle"><w:name w:val="Subtitle"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:spacing w:before="0" w:after="80" w:line="280" w:lineRule="auto"/></w:pPr><w:rPr><w:color w:val="5F6B6A"/><w:sz w:val="20"/><w:szCs w:val="20"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinMeta"><w:name w:val="FinEdu Meta"/><w:basedOn w:val="Normal"/><w:next w:val="FinMeta"/><w:pPr><w:spacing w:before="0" w:after="80" w:line="280" w:lineRule="auto"/></w:pPr><w:rPr><w:color w:val="5F6B6A"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinPrivacy"><w:name w:val="FinEdu Privacy"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:pPr><w:pBdr><w:top w:val="single" w:sz="4" w:space="4" w:color="E4B363"/><w:left w:val="single" w:sz="18" w:space="6" w:color="E4B363"/><w:bottom w:val="single" w:sz="4" w:space="4" w:color="E4B363"/><w:right w:val="single" w:sz="4" w:space="4" w:color="E4B363"/></w:pBdr><w:shd w:val="clear" w:color="auto" w:fill="FDF8EC"/><w:spacing w:before="140" w:after="220" w:line="280" w:lineRule="auto"/><w:ind w:left="80" w:right="80"/></w:pPr><w:rPr><w:color w:val="6B5320"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinMessage"><w:name w:val="FinEdu Message"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:pPr><w:keepNext/><w:spacing w:before="180" w:after="40" w:line="280" w:lineRule="auto"/></w:pPr><w:rPr><w:b/><w:color w:val="146C63"/><w:sz w:val="21"/><w:szCs w:val="21"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinQuoteLabel"><w:name w:val="FinEdu Quote Label"/><w:basedOn w:val="Normal"/><w:next w:val="FinQuote"/><w:pPr><w:keepNext/><w:spacing w:before="60" w:after="20" w:line="260" w:lineRule="auto"/><w:ind w:left="260"/></w:pPr><w:rPr><w:b/><w:color w:val="5F6B6A"/><w:sz w:val="18"/><w:szCs w:val="18"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinQuote"><w:name w:val="FinEdu Quote"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:pPr><w:pBdr><w:left w:val="single" w:sz="18" w:space="8" w:color="9BC4C0"/></w:pBdr><w:shd w:val="clear" w:color="auto" w:fill="F2F7F7"/><w:spacing w:before="0" w:after="0" w:line="280" w:lineRule="auto"/><w:ind w:left="320" w:right="120"/></w:pPr><w:rPr><w:i/><w:color w:val="4B5B5A"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinCode"><w:name w:val="FinEdu Code"/><w:basedOn w:val="Normal"/><w:next w:val="FinCode"/><w:pPr><w:keepLines/><w:pBdr><w:top w:val="single" w:sz="4" w:space="3" w:color="DCE5E5"/><w:left w:val="single" w:sz="4" w:space="3" w:color="DCE5E5"/><w:bottom w:val="single" w:sz="4" w:space="3" w:color="DCE5E5"/><w:right w:val="single" w:sz="4" w:space="3" w:color="DCE5E5"/></w:pBdr><w:shd w:val="clear" w:color="auto" w:fill="F4F7F7"/><w:spacing w:before="100" w:after="120" w:line="260" w:lineRule="auto"/><w:ind w:left="140" w:right="100"/></w:pPr><w:rPr><w:rFonts w:ascii="Consolas" w:hAnsi="Consolas" w:eastAsia="Microsoft YaHei" w:cs="Consolas"/><w:color w:val="0D4F49"/><w:sz w:val="18"/><w:szCs w:val="18"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="FinTableText"><w:name w:val="FinEdu Table Text"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:before="20" w:after="20" w:line="280" w:lineRule="auto"/></w:pPr><w:rPr><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="heading 1"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="320" w:after="140" w:line="320" w:lineRule="auto"/><w:outlineLvl w:val="0"/></w:pPr><w:rPr><w:b/><w:color w:val="146C63"/><w:sz w:val="32"/><w:szCs w:val="32"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="260" w:after="100" w:line="300" w:lineRule="auto"/><w:outlineLvl w:val="1"/></w:pPr><w:rPr><w:b/><w:color w:val="146C63"/><w:sz w:val="26"/><w:szCs w:val="26"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading3"><w:name w:val="heading 3"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="200" w:after="80" w:line="300" w:lineRule="auto"/><w:outlineLvl w:val="2"/></w:pPr><w:rPr><w:b/><w:color w:val="1F2A2A"/><w:sz w:val="23"/><w:szCs w:val="23"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading4"><w:name w:val="heading 4"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="160" w:after="60" w:line="290" w:lineRule="auto"/><w:outlineLvl w:val="3"/></w:pPr><w:rPr><w:b/><w:color w:val="1F2A2A"/><w:sz w:val="21"/><w:szCs w:val="21"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading5"><w:name w:val="heading 5"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="140" w:after="50" w:line="280" w:lineRule="auto"/><w:outlineLvl w:val="4"/></w:pPr><w:rPr><w:b/><w:color w:val="5F6B6A"/><w:sz w:val="20"/><w:szCs w:val="20"/></w:rPr></w:style>
        <w:style w:type="paragraph" w:styleId="Heading6"><w:name w:val="heading 6"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="120" w:after="40" w:line="280" w:lineRule="auto"/><w:outlineLvl w:val="5"/></w:pPr><w:rPr><w:b/><w:color w:val="5F6B6A"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style>
        </w:styles>
        """;
}
