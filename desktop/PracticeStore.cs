using System.IO;
using System.Text;
using System.Text.Json;

namespace FinEduApp;

/// <summary>One question of a generated practice set. The reference answer stays hidden until diagnosis.</summary>
internal sealed class PracticeQuestion
{
    public int Id { get; set; }
    public string Type { get; set; } = "solve";
    public string Stem { get; set; } = "";
    public List<string> Options { get; set; } = [];
    public string Knowledge { get; set; } = "";
    public string Difficulty { get; set; } = "";
    public string Answer { get; set; } = "";
    public string Explanation { get; set; } = "";

    public string TypeLabel => Type switch
    {
        "choice" => "选择题",
        "fill" => "填空题",
        "judge" => "判断题",
        _ => "解答题",
    };
}

/// <summary>Per-question verdict returned by the diagnosis step.</summary>
internal sealed class PracticeItem
{
    public int Id { get; set; }
    public string Verdict { get; set; } = "partial";
    public string VerdictLabel { get; set; } = "";
    public double Score { get; set; }
    public double Max { get; set; }
    public string Knowledge { get; set; } = "";
    public string ErrorType { get; set; } = "";
    public string Comment { get; set; } = "";
    public string Answer { get; set; } = "";
}

internal sealed class PracticeDistributionRow
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Count { get; set; }
    public double Percent { get; set; }
}

internal sealed class PracticeMasteryRow
{
    public string Knowledge { get; set; } = "";
    public double Mastery { get; set; }
    public string Level { get; set; } = "";
    public int Correct { get; set; }
    public int Total { get; set; }
}

internal sealed class PracticeDiagnosis
{
    public int Score { get; set; }
    public int Correct { get; set; }
    public int Partial { get; set; }
    public int Wrong { get; set; }
    public List<PracticeDistributionRow> Distribution { get; set; } = [];
    public List<PracticeMasteryRow> Mastery { get; set; } = [];
    /// <summary>The model's one-sentence diagnosis.</summary>
    public string Diagnosis { get; set; } = "";
    public List<PracticeItem> Items { get; set; } = [];
}

/// <summary>What the hand-off wrote into the coach archive and the learning memory.</summary>
internal sealed class PracticeHandoff
{
    public int Mistakes { get; set; }
    public int Mastery { get; set; }
    public int Memories { get; set; }
    public int Tasks { get; set; }
    public List<string> Notes { get; set; } = [];
}

/// <summary>
/// One practice loop: 生成 → 提交 → 诊断 → 教练记忆分析. Inputs, questions, answers, diagnosis and
/// the coach analysis are kept in the local student account directory.
/// </summary>
internal sealed class PracticeRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Format { get; set; } = "选择题、填空题与解答题搭配";
    public string Difficulty { get; set; } = "由易到难，基础题为主";
    public string Notes { get; set; } = "";
    public int Count { get; set; } = 5;
    public string UpdatedAt { get; set; } = "";

    public List<PracticeQuestion> Questions { get; set; } = [];
    public List<string> Answers { get; set; } = [];
    /// <summary>
    /// 第 9 阶段：逐题“是否使用了本题提示”的真实记录。旧记录/其他入口没有该字段时保持 null（未记录），
    /// 绝不把它当成“未使用提示”；学生在本次作答界面打开过提示就记 true，新界面提交时把
    /// “打开过=true / 本次界面未打开=false”的明确布尔值随作答上报，未提交的旧数据仍未知。
    /// </summary>
    public List<bool?> HintUsed { get; set; } = [];
    public PracticeDiagnosis? Diagnosis { get; set; }
    public PracticeHandoff? Handoff { get; set; }
    public string Analysis { get; set; } = "";

    public string GenerateError { get; set; } = "";
    public string DiagnoseError { get; set; } = "";
    public string CoachError { get; set; } = "";

    public bool HasQuestions => Questions.Count > 0;
    public bool HasDiagnosis => Diagnosis != null;
    public bool HandedOff => Handoff != null && Analysis.Length > 0;
    public int AnsweredCount => Answers.Count(a => !string.IsNullOrWhiteSpace(a));

    public string DisplayTitle => Title.Length > 0 ? Title : "未命名练习";
    public string MetaLine => string.Join(" · ", new[] { Subject, Grade }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public string ListSummary => HasDiagnosis
        ? $"{Diagnosis!.Score} 分 · " + (HandedOff ? "已交给教练" : "待交给教练")
        : HasQuestions ? $"已出 {Questions.Count} 题" + (AnsweredCount > 0 ? $" · 已答 {AnsweredCount}" : "") : "未开始";

    public string StateLabel(string stage, bool running) => stage switch
    {
        "generate" => running ? "生成中…" : HasQuestions ? $"已出 {Questions.Count} 题" : GenerateError.Length > 0 ? "生成失败" : "未开始",
        "submit" => running ? "诊断中…" : HasDiagnosis ? "已提交" : HasQuestions ? AnsweredCount > 0 ? $"已答 {AnsweredCount}/{Questions.Count}" : "待作答" : "未开始",
        "diagnose" => running ? "诊断中…" : HasDiagnosis ? $"{Diagnosis!.Score} 分" : DiagnoseError.Length > 0 ? "诊断失败" : "未诊断",
        _ => running ? "分析中…" : HandedOff ? "已交接" : CoachError.Length > 0 ? "交接失败" : HasDiagnosis ? "待交接" : "未开始",
    };

    public string StageError(string stage) => stage switch
    {
        "generate" => GenerateError,
        "diagnose" => DiagnoseError,
        "coach" => CoachError,
        _ => "",
    };

    public void SetStageError(string stage, string value)
    {
        switch (stage)
        {
            case "generate": GenerateError = value; break;
            case "diagnose": DiagnoseError = value; break;
            case "coach": CoachError = value; break;
        }
    }

    public void Touch() => UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
}

internal sealed class PracticeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;

    public PracticeStore(string accountRoot, string fileName = "practice-loops.json")
    {
        path = Path.Combine(accountRoot, fileName);
    }

    public List<PracticeRecord> Load()
    {
        try
        {
            if (!File.Exists(path)) return [];
            var items = JsonSerializer.Deserialize<List<PracticeRecord>>(File.ReadAllText(path, Encoding.UTF8)) ?? [];
            return items.Where(p => !string.IsNullOrWhiteSpace(p.Id))
                .OrderByDescending(p => p.UpdatedAt, StringComparer.Ordinal).ToList();
        }
        catch (Exception)
        {
            // Corrupted or half-written file: keep a copy and start clean rather than crash startup.
            try { File.Copy(path, path + ".corrupt", overwrite: true); } catch { }
            return [];
        }
    }

    public void Save(IEnumerable<PracticeRecord> items)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items.ToList(), JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
