using System.IO;
using System.Text;
using System.Text.Json;

namespace FinEduApp;

/// <summary>
/// One teaching project links three distinct workbench pages: lesson plan (design),
/// worksheet (exercise) and homework feedback (review). Each stage keeps its own inputs,
/// AI draft and confirmation state; confirmed outputs flow into the next stage.
/// Stored only in the local teacher account directory.
/// </summary>
internal sealed class TeachingProject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Duration { get; set; } = "45 分钟";
    public string LearnerNote { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    /// <summary>"exercise"/"review" for standalone generator records; empty for 备课设计 workbench projects.</summary>
    public string GeneratorKind { get; set; } = "";
    /// <summary>备课讨论 turn that routed this record (empty for manually created records).</summary>
    public string SourceTurnId { get; set; } = "";
    public string SourceSessionId { get; set; } = "";

    // Stage 1 — 备课设计 (lesson plan)
    public string DesignLessonType { get; set; } = "新授课";
    public string DesignDuration { get; set; } = "";
    public string DesignGoal { get; set; } = "";
    public string DesignActivity { get; set; } = "";
    public string DesignRef { get; set; } = "";
    public string DesignFeedback { get; set; } = "";
    public string DesignDraft { get; set; } = "";
    public bool DesignConfirmed { get; set; }
    public string DesignStamp { get; set; } = "";
    public string DesignError { get; set; } = "";

    // Stage 2 — 练习生成 (worksheet)
    public bool ExerciseUseDesign { get; set; } = true;
    public string ExerciseScope { get; set; } = "";
    public string ExerciseFormat { get; set; } = "5 道题：基础题为主，搭配 1–2 道中档应用题";
    public string ExerciseDifficulty { get; set; } = "难度递进，覆盖常见易错点；题目与参考答案、解析分开排版";
    public string ExerciseFeedback { get; set; } = "";
    /// <summary>Optional weak-point summary carried back from the review stage.</summary>
    public string ExerciseWeakRef { get; set; } = "";
    public string ExerciseDraft { get; set; } = "";
    public bool ExerciseConfirmed { get; set; }
    public string ExerciseStamp { get; set; } = "";
    public string ExerciseError { get; set; } = "";
    public string ExerciseDeliveryFolder { get; set; } = "";

    // Stage 3 — 作业点评 (feedback)
    public string ReviewQuestion { get; set; } = "";
    public string StudentWork { get; set; } = "";
    public string ReviewNotes { get; set; } = "逐步检查作答，指出正确之处和首个错误步骤，给出评分要点、错因分析与改进建议。";
    public string ReviewFeedback { get; set; } = "";
    public string ReviewDraft { get; set; } = "";
    public bool ReviewConfirmed { get; set; }
    public string ReviewStamp { get; set; } = "";
    public string ReviewError { get; set; } = "";

    public string DisplayTitle => string.IsNullOrWhiteSpace(Topic) ? (Title.Length > 0 ? Title : "未命名课题") : Topic;
    public string MetaLine => string.Join(" · ", new[] { Subject, Grade, Duration }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public int ConfirmedCount => (DesignConfirmed ? 1 : 0) + (ExerciseConfirmed ? 1 : 0) + (ReviewConfirmed ? 1 : 0);
    public string StageSummary => $"{ConfirmedCount}/3 阶段已确认";
    /// <summary>Row subtitle in the history list: standalone generators show their own stage state.</summary>
    public string ListSummary => GeneratorKind.Length > 0 ? StateLabel(GeneratorKind, false) : StageSummary;

    public string StateLabel(string stageKey, bool running) => stageKey switch
    {
        "design" => running ? "生成中…" : DesignConfirmed ? "已确认" : DesignDraft.Length > 0 ? "草稿待确认" : DesignError.Length > 0 ? "生成失败" : "未开始",
        "exercise" => running ? "生成中…" : ExerciseConfirmed ? "已确认" : ExerciseDraft.Length > 0 ? "草稿待确认" : ExerciseError.Length > 0 ? "生成失败" : "未开始",
        _ => running ? "生成中…" : ReviewConfirmed ? "已确认" : ReviewDraft.Length > 0 ? "草稿待确认" : ReviewError.Length > 0 ? "生成失败" : "未开始",
    };

    public void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
    }

    /// <summary>Keep the prompt within /jobs' 8,000-char field limit by trimming long reference blocks.</summary>
    internal static string FitPrompt(string prompt, int maxChars = 7800)
    {
        var clean = prompt.Trim();
        return clean.Length <= maxChars ? clean : clean[..(maxChars - 20)] + "\n…（内容过长已截断）";
    }

    internal static string Clip(string text, int maxChars)
    {
        var clean = (text ?? "").Trim();
        return clean.Length <= maxChars ? clean : clean[..maxChars] + "\n…（节选过长已截断）";
    }

    // 有效背景（Round2 已确认的课题背景或仅本次生效的快照背景）优先于本地保存的学情说明；
    // 只影响本次生成的原始 prompt，不改写任何持久字段（m11578：原始 prompt 与追加块必须同源）。
    private string BaseBrief(string? effectiveBackground = null)
    {
        var note = effectiveBackground != null ? effectiveBackground.Trim() : LearnerNote.Trim();
        return string.Join("\n", new[]
        {
            $"学科：{Clip(Subject, 60)}",
            $"年级/学段：{Clip(Grade, 60)}",
            $"课题：{Clip(Topic, 200)}",
            $"学情说明：{Clip(note.Length > 0 ? note : "常规班级，请兼顾不同基础学生", 600)}",
        });
    }

    // 从「课时与课型」原文本中取出课型部分（如「新授课」），供有效课时改写时沿用。
    private string LessonTypeLabel()
    {
        var raw = DesignDuration.Trim().Length > 0 ? DesignDuration.Trim() : Duration.Trim() + " · " + DesignLessonType.Trim();
        var idx = raw.IndexOf('·');
        if (idx >= 0)
        {
            var tail = raw[(idx + 1)..].Trim();
            if (tail.Length > 0) return tail;
        }
        return DesignLessonType.Trim().Length > 0 ? DesignLessonType.Trim() : "新授课";
    }

    public string BuildDesignPrompt(bool revise, int? effectiveDurationMin = null, string? effectiveBackground = null, int maxChars = 7800)
    {
        var lessonLine = DesignDuration.Trim().Length > 0 ? DesignDuration.Trim() : Duration.Trim() + " · " + DesignLessonType.Trim();
        if (effectiveDurationMin is { } minutes && minutes >= 5 && minutes <= 600)
            lessonLine = $"{minutes} 分钟 · {LessonTypeLabel()}";
        var parts = new List<string>
        {
            "请按以下结构化要求产出一份可直接用于课堂实施的完整教学设计（教案）。",
            "【基本信息】\n" + BaseBrief(effectiveBackground),
            $"【课时与课型】{lessonLine}",
            $"【教学目标与重难点要求】\n{(DesignGoal.Trim().Length > 0 ? Clip(DesignGoal, 1200) : "请依据课程标准与学情拟定核心教学目标、教学重点与难点")}",
        };
        if (DesignActivity.Trim().Length > 0)
            parts.Add("【课堂活动与设计偏好】\n" + Clip(DesignActivity, 800));
        if (DesignRef.Trim().Length > 0)
            parts.Add("【参考材料 / 备课讨论纪要】（作为设计依据，不要照抄无关内容）\n" + Clip(DesignRef, revise ? 2200 : 3600));
        parts.Add("【输出结构】请依次给出：教学目标（可观测）、教学重点与难点、课前准备、分环节教学流程（标注每环节时长，总和等于课时）、课堂评价方式与课后作业建议。");
        if (revise && DesignDraft.Trim().Length > 0)
        {
            parts.Add("【上一版教案草稿】\n" + Clip(DesignDraft, 3000));
            parts.Add("【本次修改意见】\n" + (DesignFeedback.Trim().Length > 0 ? DesignFeedback.Trim() : "请整体优化并精简可执行。") + "\n请输出修改后的完整教案全文。");
        }
        return FitPrompt(string.Join("\n\n", parts), maxChars);
    }

    public string BuildExercisePrompt(bool revise, string? linkedDesign = null, string? effectiveBackground = null, int maxChars = 7800)
    {
        var parts = new List<string>
        {
            "请命制一套与教学进度匹配的练习卷，先完整列出所有题目，再单独列出「参考答案与解析」部分，并标注每题考察知识点。",
            "【命题基本信息】\n" + BaseBrief(effectiveBackground),
            $"【练习范围】{(ExerciseScope.Trim().Length > 0 ? ExerciseScope.Trim() : Topic.Trim())}",
            $"【题型与数量】{Clip(ExerciseFormat, 600)}",
            $"【难度与排版要求】{Clip(ExerciseDifficulty, 600)}",
        };
        var design = linkedDesign ?? DesignDraft;
        if (ExerciseUseDesign && !string.IsNullOrWhiteSpace(design))
            parts.Add("【配套教学设计（据此命题，保持目标一致）】\n" + Clip(design, revise ? 1800 : 2800));
        if (ExerciseWeakRef.Trim().Length > 0)
            parts.Add("【学情薄弱点（来自作业点评，请针对性命题巩固）】\n" + Clip(ExerciseWeakRef, 1600));
        if (revise && ExerciseDraft.Trim().Length > 0)
        {
            parts.Add("【上一版练习草稿】\n" + Clip(ExerciseDraft, 2600));
            parts.Add("【本次修改意见】\n" + (ExerciseFeedback.Trim().Length > 0 ? ExerciseFeedback.Trim() : "请优化题目梯度与表述。") + "\n请输出修改后的完整练习卷（含单独参考答案）。");
        }
        return FitPrompt(string.Join("\n\n", parts), maxChars);
    }

    public string BuildReviewPrompt(bool revise, bool hasAttachments)
    {
        var answer = StudentWork.Trim();
        if (hasAttachments)
            answer = (answer.Length > 0 ? answer + "\n" : "") + "（部分或全部学生作答见随本轮上传的作业图片/文件，请一并识别批改）";
        var parts = new List<string>
        {
            "请按教师视角批改以下学生作业，面向教师给出清晰、可执行的批改结果。",
            $"【原题与参考答案】\n{(ReviewQuestion.Trim().Length > 0 ? Clip(ReviewQuestion, 2400) : "未单独填写原题；请从学生作答推断题目，无法确定的处注明「需核对原题」")}",
            $"【学生作答】\n{(answer.Length > 0 ? Clip(answer, 2600) : "见上传图片")}",
            $"【批改要求】\n{(ReviewNotes.Trim().Length > 0 ? ReviewNotes.Trim() : "指出错误步骤与原因，给出评分要点与改进建议。")}",
            "【输出结构】请依次给出：一、逐题批改结论与得分建议；二、关键错误步骤与错因归因（概念不清/运算失误/审题偏差等）；三、给学生的具体订正建议；四、需要回补的教学环节与易错点小结。",
        };
        if (revise && ReviewDraft.Trim().Length > 0)
        {
            parts.Add("【上一版点评报告】\n" + Clip(ReviewDraft, 2000));
            parts.Add("【本次修改意见】\n" + (ReviewFeedback.Trim().Length > 0 ? ReviewFeedback.Trim() : "请调整点评粒度与措辞。") + "\n请输出修改后的完整点评报告。");
        }
        return FitPrompt(string.Join("\n\n", parts));
    }

    /// <summary>
    /// Student-facing variant of <see cref="BuildReviewPrompt"/>: the same review input, but the
    /// report is written for the student who did the work. The backend still appends its own
    /// grading protocol to review jobs, so the score, weak points and mistake archive keep working.
    /// </summary>
    public string BuildStudentReviewPrompt(bool revise, bool hasAttachments)
    {
        var answer = StudentWork.Trim();
        if (hasAttachments)
            answer = (answer.Length > 0 ? answer + "\n" : "") + "（部分或全部作答见随本轮上传的作业图片/文件，请一并识别批改）";
        var parts = new List<string>
        {
            "请以学习教练的身份批改我的这份作业，直接对我本人说话：先指出做对的地方，再指出第一个出错步骤和原因，最后给出我可以照做的订正建议。",
            $"【题目与参考答案】\n{(ReviewQuestion.Trim().Length > 0 ? Clip(ReviewQuestion, 2400) : "未单独填写题目；请从我的作答推断题目，无法确定的处注明「需核对原题」")}",
            $"【我的作答】\n{(answer.Length > 0 ? Clip(answer, 2600) : "见上传图片")}",
            $"【点评要求】\n{(ReviewNotes.Trim().Length > 0 ? ReviewNotes.Trim() : "指出错误步骤与原因，给出得分、错因分析与订正建议。")}",
            "【输出结构】请依次给出：一、逐题批改结论与得分；二、关键错误步骤与错因归因（概念不清/运算失误/审题偏差等）；三、我的订正建议（给出正确解法与关键步骤）；四、本次薄弱知识点小结（供后续练习参考）。",
        };
        if (revise && ReviewDraft.Trim().Length > 0)
        {
            parts.Add("【上一版点评】\n" + Clip(ReviewDraft, 2000));
            parts.Add("【本次修改意见】\n" + (ReviewFeedback.Trim().Length > 0 ? ReviewFeedback.Trim() : "请把点评写得更具体、更适合我自己订正。") + "\n请输出修改后的完整点评。");
        }
        return FitPrompt(string.Join("\n\n", parts));
    }

    /// <summary>Short, safe prompt label used for exercise worksheet file naming.</summary>
    public string DeliveryTitle => $"{(Subject.Length > 0 ? Subject : "练习")}_{(Topic.Length > 0 ? Topic : DisplayTitle)}练习";

    internal static string SafeFileName(string raw)
    {
        var chars = raw.Where(ch => Array.IndexOf(Path.GetInvalidFileNameChars(), ch) < 0).ToArray();
        var clean = new string(chars).Trim().TrimEnd('.');
        return clean.Length > 60 ? clean[..60] : clean.Length == 0 ? "教学文档" : clean;
    }
}

internal sealed class TeachingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string path;

    public TeachingStore(string accountRoot, string fileName = "teaching-projects.json")
    {
        path = Path.Combine(accountRoot, fileName);
    }

    public List<TeachingProject> Load()
    {
        try
        {
            if (!File.Exists(path)) return [];
            var items = JsonSerializer.Deserialize<List<TeachingProject>>(File.ReadAllText(path, Encoding.UTF8)) ?? [];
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

    /// <summary>
    /// Strict read for recycle-bin restore: never treats an unreadable project file as empty,
    /// otherwise a later Save could overwrite unrelated projects during a failed restore.
    /// </summary>
    public List<TeachingProject> LoadStrict()
    {
        if (!File.Exists(path)) return [];
        var items = JsonSerializer.Deserialize<List<TeachingProject>>(File.ReadAllText(path, Encoding.UTF8));
        if (items == null) throw new InvalidDataException("本地项目文件内容为空或格式不正确。");
        return items.Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .OrderByDescending(p => p.UpdatedAt, StringComparer.Ordinal).ToList();
    }

    public void Save(IEnumerable<TeachingProject> items)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items.ToList(), JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
