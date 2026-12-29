using System.Text;
using System.Text.RegularExpressions;

namespace FinEduApp;

/// <summary>Where an automatically or explicitly attached conversation reference came from.</summary>
internal enum ChatReferenceKind
{
    ManualQuote,
    PracticeItem,
    PracticeSummary,
    TeachingResult,
    OutcomeDocument,
}

/// <summary>
/// One concrete, source-labelled reference that can be attached to the next coach question.
/// <see cref="Text"/> is the frozen payload sent with the question; it names its source so two
/// practice sets sharing a question number can never be confused in the transcript.
/// </summary>
internal sealed class ChatReference
{
    public ChatReferenceKind Kind { get; init; }
    public string Key { get; init; } = "";
    public string SourceId { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public int QuestionNo { get; init; }
    public string Title { get; init; } = "";
    public string Preview { get; init; } = "";
    public string Text { get; init; } = "";
    public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();
    public bool CurrentSource { get; init; }

    public bool IsSummary => Kind is ChatReferenceKind.PracticeSummary or ChatReferenceKind.TeachingResult or ChatReferenceKind.OutcomeDocument;
    public bool IsManual => Kind == ChatReferenceKind.ManualQuote;

    public static ChatReference FromPractice(PracticeCoachReference src) => new()
    {
        Kind = src.IsSummary ? ChatReferenceKind.PracticeSummary : ChatReferenceKind.PracticeItem,
        Key = src.Key,
        SourceId = src.RecordId,
        SourceLabel = src.SourceLabel,
        QuestionNo = src.QuestionNo,
        Title = src.Title,
        Preview = src.Preview,
        Text = src.Text,
        Keywords = src.Keywords,
        CurrentSource = src.Current,
    };
}

/// <summary>Outcome of deciding which reference the current question should carry.</summary>
internal sealed class ChatReferenceResolution
{
    public ChatReference? Chosen { get; init; }
    public IReadOnlyList<ChatReference> Alternatives { get; init; } = Array.Empty<ChatReference>();
    public string Notice { get; init; } = "";
    public bool NeedsChoice => Chosen == null && Alternatives.Count > 1;
    public static readonly ChatReferenceResolution None = new();
}

/// <summary>
/// Deterministic reference resolution shared by the composer bar and the send path:
/// manual text selection (pending quote) beats an explicitly picked item/version, which beats a
/// task-related summary. A question number present in two different practice sets must be
/// disambiguated by the user instead of silently picking one set. Unrelated questions never
/// carry practice material.
/// </summary>
internal static class ChatReferenceRules
{
    private static readonly string[] PracticeKeywords =
    [
        "刚才", "刚刚", "上面", "这道", "这题", "这几", "这个题", "这些题", "错题", "练习", "作答",
        "诊断", "我的答案", "我写", "我答", "不会做", "做错", "做对", "批改", "得分", "失分", "扣分",
        "知识点", "考点", "题目", "解析", "标准答案", "错因", "这问", "这道题",
    ];

    private static readonly string[] TeachingKeywords =
    [
        "教案", "教学设计", "设计", "环节", "活动", "目标", "导入", "小结", "讲稿", "课件", "课堂",
        "授课", "教学", "板书", "作业", "例题", "案例", "提问", "讨论", "重难点", "难点", "重点",
        "学情", "教材", "稿", "版本", "旧版", "上一版", "上一稿", "前一版", "这一版", "原版",
        "充实", "丰富", "扩展", "补充", "删减", "润色", "调整", "改写", "具体", "简洁", "难度", "评价",
    ];

    private static readonly string[] CurrentWords =
    [
        "刚才", "刚刚", "这次", "本次", "这份", "这套", "当前", "最近", "上面", "本份", "本套", "这一次", "这一份", "这一套",
    ];

    private static readonly HashSet<string> StopBigrams = new(StringComparer.Ordinal)
    {
        "怎么", "还是", "这个", "那个", "一下", "可以", "什么", "为什", "帮我", "我的", "的是", "不是", "不会",
        "有点", "没有", "一个", "这题", "题我", "我不", "请问", "告诉", "应该", "如何", "为什么", "可以吗",
        "老师", "麻烦", "你能", "这道", "道题", "题怎", "题该", "题为", "么做", "么办", "不懂", "明白", "搞懂",
    };

    // 6B：教师成果追问词。只有在问题确实指向正在编辑/已采用的教案内容时才带入来源，
    // 单独聊学生学情、天气、其他课题等无关问题不会携带整份草稿。
    private static readonly string[] OutcomeKeywords =
    [
        "教案", "教学设计", "课堂", "教学", "导入", "小结", "作业", "例题", "活动", "环节", "目标",
        "板书", "重难点", "课件", "学案", "讲稿", "草稿", "成果", "版本", "原版", "旧版", "上一版",
        "这份稿", "这一稿", "这版", "改一下", "改得", "修改", "改写", "润色", "删减", "补充",
        "调整", "具体", "丰富", "简洁", "精简", "压缩", "删掉", "去掉", "加上", "增加", "插入",
        "替换", "太长", "太短", "太难", "太简单", "难度", "评价", "练习", "复测",
    ];

    public static IReadOnlyList<int> ParseQuestionNumbers(string? question)
    {
        var numbers = new List<int>();
        if (string.IsNullOrWhiteSpace(question)) return numbers;
        foreach (Match match in Regex.Matches(question, @"第\s*([0-9]+|[一二两三四五六七八九十]+)\s*(?:大)?(?:小)?(?:道)?题"))
        {
            var value = ParseNumber(match.Groups[1].Value);
            if (value > 0 && !numbers.Contains(value)) numbers.Add(value);
        }
        return numbers;
    }

    private static int ParseNumber(string token)
    {
        if (int.TryParse(token, out var digits)) return digits;
        var total = 0;
        var current = 0;
        foreach (var ch in token)
        {
            var digit = ch switch
            {
                '一' => 1, '二' => 2, '两' => 2, '三' => 3, '四' => 4, '五' => 5,
                '六' => 6, '七' => 7, '八' => 8, '九' => 9, _ => 0,
            };
            if (ch == '十')
            {
                total += (current == 0 ? 1 : current) * 10;
                current = 0;
                continue;
            }
            if (digit == 0) return 0;
            current = digit;
        }
        return total + current;
    }

    public static ChatReferenceResolution Resolve(string? question, ChatReference? pinned,
        IReadOnlyList<ChatReference>? candidates, bool suppressed)
    {
        if (pinned != null)
        {
            // 显式选择的成果来源也受“相关性”约束：随后聊无关话题时不携带整份草稿；问题重新
            // 指向成果时同一个选择自动恢复，不需要重新点选。
            if (pinned.Kind == ChatReferenceKind.OutcomeDocument && !IsOutcomeRelated(question ?? "", [pinned]))
                return ChatReferenceResolution.None;
            return new ChatReferenceResolution { Chosen = pinned, Alternatives = [pinned] };
        }
        if (suppressed || candidates == null || candidates.Count == 0 || string.IsNullOrWhiteSpace(question))
            return ChatReferenceResolution.None;

        var q = question.Trim();
        var practice = candidates.Where(c => c.Kind is ChatReferenceKind.PracticeItem or ChatReferenceKind.PracticeSummary).ToList();
        var teaching = candidates.Where(c => c.Kind == ChatReferenceKind.TeachingResult).ToList();
        var outcomes = candidates.Where(c => c.Kind == ChatReferenceKind.OutcomeDocument).ToList();
        var currentSource = candidates.FirstOrDefault(c => c.CurrentSource)?.SourceId ?? "";
        var currentWords = ContainsAny(q, CurrentWords);

        var numbers = ParseQuestionNumbers(q);
        if (numbers.Count > 0)
        {
            var matched = practice.Where(c => c.Kind == ChatReferenceKind.PracticeItem && numbers.Contains(c.QuestionNo)).ToList();
            if (matched.Count > 0)
            {
                if (currentWords && currentSource.Length > 0 && matched.Any(c => c.SourceId == currentSource))
                    matched = matched.Where(c => c.SourceId == currentSource).ToList();
                var sourceCount = matched.Select(c => c.SourceId).Distinct().Count();
                if (sourceCount == 1) return new ChatReferenceResolution { Chosen = matched[0], Alternatives = [matched[0]] };
                var first = matched.OrderByDescending(c => c.CurrentSource).ToList();
                return new ChatReferenceResolution
                {
                    Alternatives = first,
                    Notice = $"第 {string.Join("、", numbers)} 题出现在多份练习中，请选择要引用的来源。",
                };
            }
            // A specific question number that does not exist in any loaded practice must not pull
            // in an unrelated set or the whole practice summary.
            return ChatReferenceResolution.None;
        }

        // 6B：教师正在写或已采用的教案成果。当前草稿优先于已采用版本；切到旧版后仍保持旧版，
        // 直到教师再次切换或切回课题。多个成果版本只作为同一课题的可切换来源，绝不跨课题取稿。
        if (outcomes.Count > 0 && IsOutcomeRelated(q, outcomes))
        {
            var chosen = outcomes.FirstOrDefault(c => c.CurrentSource) ?? outcomes[0];
            return new ChatReferenceResolution { Chosen = chosen, Alternatives = [chosen] };
        }

        // Teaching follow-up: the only candidate is the result chosen as the directed follow-up
        // target (an older version stays the source even after the workbench produces a new draft).
        if (teaching.Count > 0 && IsTeachingRelated(q, teaching))
        {
            var chosen = teaching.FirstOrDefault(c => c.CurrentSource) ?? teaching[0];
            return new ChatReferenceResolution { Chosen = chosen, Alternatives = [chosen] };
        }

        if (practice.Count > 0 && IsPracticeRelated(q, practice))
        {
            var summaries = practice.Where(c => c.Kind == ChatReferenceKind.PracticeSummary).ToList();
            if (currentSource.Length > 0)
            {
                var summary = summaries.FirstOrDefault(c => c.SourceId == currentSource);
                if (summary != null) return new ChatReferenceResolution { Chosen = summary, Alternatives = [summary] };
            }
            if (summaries.Count == 1) return new ChatReferenceResolution { Chosen = summaries[0], Alternatives = [summaries[0]] };
            if (summaries.Count > 1)
            {
                return new ChatReferenceResolution
                {
                    Alternatives = summaries,
                    Notice = "有多份练习都可能与这个问题相关，请选择要引用的来源。",
                };
            }
        }
        return ChatReferenceResolution.None;
    }

    public static bool IsPracticeRelated(string question, IReadOnlyList<ChatReference> candidates)
    {
        if (ContainsAny(question, PracticeKeywords)) return true;
        return candidates.Any(c => KeywordOverlap(question, c.Keywords));
    }

    public static bool IsTeachingRelated(string question, IReadOnlyList<ChatReference> candidates)
    {
        if (ContainsAny(question, TeachingKeywords)) return true;
        // The follow-up target already names the result being discussed; a question that repeats
        // its distinctive wording (e.g. a lesson title) is still related.
        foreach (var candidate in candidates)
        {
            if (candidate.CurrentSource && KeywordOverlap(question, candidate.Keywords)) return true;
        }
        return false;
    }

    public static bool IsOutcomeRelated(string question, IReadOnlyList<ChatReference> candidates)
    {
        if (ContainsAny(question, OutcomeKeywords)) return true;
        // 只按完整课题名/去尾缀的课题词匹配，不用“函数”这类通用二字词，避免同名或同学科
        // 课题之间只因共享两个字就被误关联。完整标题最长优先，全部由 TitleKeywords 提供。
        foreach (var candidate in candidates)
        {
            foreach (var keyword in candidate.Keywords)
            {
                var clean = (keyword ?? "").Trim();
                if (clean.Length >= 2 && question.Contains(clean, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    private static bool KeywordOverlap(string question, IReadOnlyList<string>? keywords)
    {
        if (keywords == null || keywords.Count == 0) return false;
        foreach (var keyword in keywords)
        {
            if (string.IsNullOrWhiteSpace(keyword)) continue;
            var clean = keyword.Trim();
            if (clean.Length >= 2 && question.Contains(clean, StringComparison.Ordinal)) return true;
            foreach (var part in SplitTerms(clean))
            {
                if (part.Length >= 2 && question.Contains(part, StringComparison.Ordinal)) return true;
            }
            if (clean.Length >= 3)
            {
                foreach (var bigram in CjkBigrams(clean))
                {
                    if (bigram.Length == 2 && question.Contains(bigram, StringComparison.Ordinal)) return true;
                }
            }
        }
        return false;
    }

    private static IEnumerable<string> SplitTerms(string text)
    {
        var buffer = new StringBuilder();
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch) || ch > 0x2E80)
            {
                buffer.Append(ch);
                continue;
            }
            if (buffer.Length > 0)
            {
                yield return buffer.ToString();
                buffer.Clear();
            }
        }
        if (buffer.Length > 0) yield return buffer.ToString();
    }

    private static IEnumerable<string> CjkBigrams(string text)
    {
        for (var i = 0; i + 1 < text.Length; i++)
        {
            var a = text[i];
            var b = text[i + 1];
            if (a < 0x4E00 || a > 0x9FFF || b < 0x4E00 || b > 0x9FFF) continue;
            var pair = text.Substring(i, 2);
            if (!StopBigrams.Contains(pair)) yield return pair;
        }
    }

    private static bool ContainsAny(string text, string[] words) => words.Any(w => text.Contains(w, StringComparison.Ordinal));

    /// <summary>
    /// Ordered switch targets for the reference bar. Explicit picks keep their position first and
    /// then cycle through the other sources; ambiguous questions cycle through every alternative.
    /// </summary>
    public static IReadOnlyList<ChatReference> SwitchOptions(ChatReference? pinned, ChatReferenceResolution resolution,
        IReadOnlyList<ChatReference> candidates)
    {
        if (pinned != null)
        {
            var list = new List<ChatReference> { pinned };
            list.AddRange(candidates.Where(c => c.Key != pinned.Key).OrderByDescending(c => c.CurrentSource)
                .ThenBy(c => c.IsSummary ? 0 : 1).ThenBy(c => c.QuestionNo));
            return list;
        }
        if (resolution.Alternatives.Count > 1) return resolution.Alternatives;
        if (resolution.Chosen is { } chosen)
        {
            var equivalents = candidates.Where(c => c.Kind == chosen.Kind && c.Key != chosen.Key)
                .OrderByDescending(c => c.CurrentSource).ThenBy(c => c.QuestionNo).ToList();
            var list = new List<ChatReference> { chosen };
            list.AddRange(equivalents);
            return list;
        }
        return Array.Empty<ChatReference>();
    }

    public static string Shorten(string? text, int max)
    {
        var flat = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        if (max <= 0) return "";
        if (flat.Length <= max) return flat;
        return flat[..Math.Max(1, max - 1)].TrimEnd() + "…";
    }
}
