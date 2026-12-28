using System.Text;

namespace FinEduApp;

/// <summary>
/// One source-labelled snapshot of a practice record (whole set or a single question) that the
/// student may reference in the 学习教练 conversation. Built locally from the active account's
/// practice store only; nothing here calls the network.
/// </summary>
internal sealed class PracticeCoachReference
{
    public string Key { get; init; } = "";
    public string RecordId { get; init; } = "";
    public string RecordTitle { get; init; } = "";
    public string Subject { get; init; } = "";
    public int QuestionNo { get; init; }
    public string Title { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public string Preview { get; init; } = "";
    public string Text { get; init; } = "";
    public IReadOnlyList<string> Keywords { get; init; } = Array.Empty<string>();
    public bool Current { get; init; }
    public bool IsSummary => QuestionNo <= 0;
}

internal sealed class PracticeCoachReferenceSet
{
    public string CurrentRecordId { get; init; } = "";
    public IReadOnlyList<PracticeCoachReference> Entries { get; init; } = Array.Empty<PracticeCoachReference>();

    public static readonly PracticeCoachReferenceSet Empty = new();
}

/// <summary>
/// Turns the local practice records into reference payloads. Every payload names the practice
/// set (title, time, record id) and, for a single question, its number and question id, so two
/// sets that both contain a 第 3 题 remain distinguishable in the transcript and in the request.
/// </summary>
internal static class PracticeReferenceBuilder
{
    public const int MaxTextLength = 1600;

    public static PracticeCoachReferenceSet Build(IReadOnlyList<PracticeRecord>? records, string? currentId)
    {
        if (records == null || records.Count == 0) return PracticeCoachReferenceSet.Empty;
        var current = currentId ?? "";
        var ordered = records.Where(r => r.Questions.Count > 0)
            .OrderByDescending(r => r.Id == current).ToList();
        if (ordered.Count == 0) return PracticeCoachReferenceSet.Empty;

        var entries = new List<PracticeCoachReference>();
        foreach (var record in ordered)
        {
            var isCurrent = record.Id == current;
            entries.Add(SummaryReference(record, isCurrent));
        }
        foreach (var record in ordered)
        {
            var isCurrent = record.Id == current;
            for (var i = 0; i < record.Questions.Count; i++)
                entries.Add(ItemReference(record, record.Questions[i], i + 1, isCurrent));
        }
        return new PracticeCoachReferenceSet
        {
            CurrentRecordId = current,
            Entries = entries,
        };
    }

    public static string RecordStamp(PracticeRecord record)
    {
        var stamp = (record.UpdatedAt ?? "").Trim();
        if (stamp.Length == 0) return "";
        return DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
            ? when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : stamp;
    }

    private static string RecordLabel(PracticeRecord record)
    {
        var stamp = RecordStamp(record);
        return stamp.Length == 0 ? $"《{record.DisplayTitle}》" : $"《{record.DisplayTitle}》（{stamp}）";
    }

    private static IReadOnlyList<string> KeywordsOf(PracticeRecord record, PracticeQuestion? question)
    {
        var words = new List<string>();
        void Add(string? value)
        {
            var clean = (value ?? "").Trim();
            if (clean.Length >= 2 && !words.Contains(clean)) words.Add(clean);
        }
        Add(question?.Knowledge);
        Add(record.Subject);
        Add(record.Title);
        Add(record.Scope);
        if (question == null)
        {
            foreach (var q in record.Questions) Add(q.Knowledge);
        }
        return words;
    }

    private static PracticeCoachReference SummaryReference(PracticeRecord record, bool isCurrent)
    {
        var label = RecordLabel(record);
        var diagnosis = record.Diagnosis;
        var builder = new StringBuilder();
        builder.Append("【引用 · 练习").Append(label).Append(" · 来源ID：").Append(record.Id).Append("】\n");
        builder.Append("练习：").Append(record.DisplayTitle);
        if (record.Subject.Length > 0) builder.Append(" · 学科：").Append(record.Subject);
        if (record.Scope.Length > 0) builder.Append(" · 范围：").Append(record.Scope);
        var stamp = RecordStamp(record);
        if (stamp.Length > 0) builder.Append(" · 更新时间：").Append(stamp);
        builder.Append(" · 已答 ").Append(record.AnsweredCount).Append('/').Append(record.Questions.Count).Append(" 题\n");
        if (diagnosis != null)
        {
            builder.Append("诊断得分：").Append(diagnosis.Score).Append(" 分（正确 ").Append(diagnosis.Correct)
                .Append(" · 部分正确 ").Append(diagnosis.Partial).Append(" · 错误 ").Append(diagnosis.Wrong).Append("）\n");
            if (diagnosis.Diagnosis.Length > 0) builder.Append("诊断语：").Append(diagnosis.Diagnosis).Append('\n');
            builder.Append("逐题情况：\n");
            for (var i = 0; i < record.Questions.Count; i++)
            {
                var q = record.Questions[i];
                var item = diagnosis.Items.FirstOrDefault(x => x.Id == q.Id);
                var answer = AnswerAt(record, i);
                builder.Append("- 第 ").Append(i + 1).Append(" 题");
                if (q.Knowledge.Length > 0) builder.Append("（").Append(q.Knowledge).Append("）");
                if (item != null)
                {
                    builder.Append("：").Append(item.VerdictLabel.Length > 0 ? item.VerdictLabel : VerdictName(item.Verdict));
                    if (item.ErrorType.Length > 0) builder.Append("，错因：").Append(item.ErrorType);
                    if (item.Comment.Length > 0) builder.Append("，点评：").Append(item.Comment);
                }
                else
                {
                    builder.Append("：未诊断");
                }
                builder.Append("；我的作答：").Append(answer.Length > 0 ? Shorten(answer, 80) : "（未作答）").Append('\n');
            }
        }
        else
        {
            builder.Append("诊断：尚未提交诊断。\n");
            for (var i = 0; i < record.Questions.Count; i++)
            {
                var q = record.Questions[i];
                var answer = AnswerAt(record, i);
                builder.Append("- 第 ").Append(i + 1).Append(" 题");
                if (q.Knowledge.Length > 0) builder.Append("（").Append(q.Knowledge).Append("）");
                builder.Append("：").Append(Shorten(q.Stem, 120)).Append('\n');
                builder.Append("  我的作答：").Append(answer.Length > 0 ? Shorten(answer, 80) : "（未作答）").Append('\n');
            }
        }
        var preview = diagnosis != null
            ? $"{diagnosis.Score} 分诊断 · 已答 {record.AnsweredCount}/{record.Questions.Count} 题"
            : $"已出 {record.Questions.Count} 题 · 已答 {record.AnsweredCount} 题";
        return new PracticeCoachReference
        {
            Key = $"practice:{record.Id}:summary",
            RecordId = record.Id,
            RecordTitle = record.DisplayTitle,
            Subject = record.Subject,
            QuestionNo = 0,
            Title = "练习" + label,
            SourceLabel = "练习" + label,
            Preview = preview,
            Text = Fit(builder.ToString()),
            Keywords = KeywordsOf(record, null),
            Current = isCurrent,
        };
    }

    private static PracticeCoachReference ItemReference(PracticeRecord record, PracticeQuestion question, int number, bool isCurrent)
    {
        var label = RecordLabel(record);
        var diagnosis = record.Diagnosis;
        var item = diagnosis?.Items.FirstOrDefault(x => x.Id == question.Id);
        var answer = number - 1 < record.Answers.Count ? (record.Answers[number - 1] ?? "").Trim() : "";
        var builder = new StringBuilder();
        builder.Append("【引用 · 练习").Append(label).Append("第 ").Append(number).Append(" 题 · 来源ID：")
            .Append(record.Id).Append(" · 题目ID：").Append(question.Id).Append("】\n");
        builder.Append("练习：").Append(record.DisplayTitle);
        if (record.Subject.Length > 0) builder.Append(" · 学科：").Append(record.Subject);
        builder.Append(" · 第 ").Append(number).Append(" 题（共 ").Append(record.Questions.Count).Append(" 题）\n");
        if (question.Knowledge.Length > 0) builder.Append("知识点：").Append(question.Knowledge).Append('\n');
        builder.Append("题干：").Append(question.Stem).Append('\n');
        builder.Append("我的作答：").Append(answer.Length > 0 ? answer : "（未作答）").Append('\n');
        if (item != null)
        {
            builder.Append("诊断：").Append(item.VerdictLabel.Length > 0 ? item.VerdictLabel : VerdictName(item.Verdict))
                .Append("（").Append(item.Score.ToString("0.#")).Append('/').Append(item.Max.ToString("0.#")).Append(" 分）");
            if (item.ErrorType.Length > 0) builder.Append(" · 错因：").Append(item.ErrorType);
            if (item.Knowledge.Length > 0) builder.Append(" · 诊断知识点：").Append(item.Knowledge);
            builder.Append('\n');
            if (item.Comment.Length > 0) builder.Append("点评：").Append(item.Comment).Append('\n');
        }
        else
        {
            builder.Append("诊断：尚未提交诊断。\n");
        }
        if (question.Answer.Length > 0) builder.Append("参考答案：").Append(question.Answer).Append('\n');
        if (question.Explanation.Length > 0) builder.Append("解析：").Append(question.Explanation).Append('\n');

        var title = $"练习{label}第 {number} 题";
        var preview = $"第 {number} 题";
        if (question.Knowledge.Length > 0) preview += $" · {question.Knowledge}";
        preview += " · " + Shorten(question.Stem, 36);
        return new PracticeCoachReference
        {
            Key = $"practice:{record.Id}:q{question.Id}:{number}",
            RecordId = record.Id,
            RecordTitle = record.DisplayTitle,
            Subject = record.Subject,
            QuestionNo = number,
            Title = title,
            SourceLabel = title,
            Preview = preview,
            Text = Fit(builder.ToString()),
            Keywords = KeywordsOf(record, question),
            Current = isCurrent,
        };
    }

    private static string AnswerAt(PracticeRecord record, int index) =>
        index >= 0 && index < record.Answers.Count ? (record.Answers[index] ?? "").Trim() : "";

    private static string VerdictName(string verdict) => verdict switch
    {
        "correct" => "正确",
        "partial" => "部分正确",
        "wrong" => "错误",
        _ => "已诊断",
    };

    private static string Shorten(string? text, int max)
    {
        var flat = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (flat.Length <= max) return flat;
        return flat[..Math.Max(1, max - 1)] + "…";
    }

    private static string Fit(string text)
    {
        if (text.Length <= MaxTextLength) return text;
        const string suffix = "\n…（内容较长，已截取）";
        return text[..(MaxTextLength - suffix.Length)] + suffix;
    }
}
