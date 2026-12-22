using System.Text.Json.Serialization;

namespace FinEduApp;

internal sealed class TextbookProject
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Audience { get; init; } = "";
    public string Requirements { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string Stage { get; init; } = "materials";
    public TextbookMaterial[] Materials { get; init; } = [];
    public TextbookDraft Analysis { get; init; } = new();
    public TextbookDraft Outline { get; init; } = new();
    public TextbookDraft Sample { get; init; } = new();
    public TextbookChapter[] Chapters { get; init; } = [];
    public TextbookApproval[] Approvals { get; init; } = [];
    public TextbookExport[] Exports { get; init; } = [];
    public TextbookBusy? Busy { get; init; }
    public TextbookStage[] Stages { get; init; } = [];
    [JsonPropertyName("lastExport")] public TextbookExport? LastExport { get; init; }

    [JsonIgnore] public bool IsBusy => Busy != null;
    [JsonIgnore] public string StageText => TextbookText.Title(Stage);
    [JsonIgnore] public string UpdatedShort => TextbookText.Time(UpdatedAt);
    [JsonIgnore] public string? CurrentStageState => Stages.FirstOrDefault(s => s.Key == Stage)?.State;
}

internal sealed class TextbookStage
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    public string State { get; init; } = "pending";
}

internal sealed class TextbookDraft
{
    public string State { get; init; } = "idle";
    public string Draft { get; init; } = "";
    public string Approved { get; init; } = "";
    public string Feedback { get; init; } = "";
    public string Error { get; init; } = "";
}

internal sealed class TextbookMaterial
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Extension { get; init; } = "";
    public long Size { get; init; }
    public int Chars { get; init; }
    public string CreatedAt { get; init; } = "";
    public string File { get; init; } = "";
    public string Parsed { get; init; } = "";

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        "markdown" => "Markdown",
        "pdf" => "PDF",
        _ => "文本",
    };

    [JsonIgnore]
    public string SizeLabel => Size >= 1024 * 1024
        ? $"{Size / 1048576.0:0.0} MB"
        : Size >= 1024 ? $"{Size / 1024.0:0.0} KB" : $"{Size} B";

    [JsonIgnore] public string Detail => $"{KindLabel} · {SizeLabel} · {Chars:N0} 字";
}

internal sealed class TextbookChapter
{
    public string Id { get; init; } = "";
    public int Index { get; init; }
    public string Title { get; init; } = "";
    public string Summary { get; init; } = "";
    public string State { get; init; } = "pending";
    public string Draft { get; init; } = "";
    public string Approved { get; init; } = "";
    public string Feedback { get; init; } = "";
    public string Error { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
}

internal sealed class TextbookApproval
{
    public string Id { get; init; } = "";
    public string Stage { get; init; } = "";
    public string? ChapterId { get; init; }
    public string Decision { get; init; } = "";
    public string Note { get; init; } = "";
    public string At { get; init; } = "";
}

internal sealed class TextbookExport
{
    public string Id { get; init; } = "";
    public string FileName { get; init; } = "";
    public string Path { get; init; } = "";
    public long Bytes { get; init; }
    public string CreatedAt { get; init; } = "";

    [JsonIgnore]
    public string Detail
    {
        get
        {
            var size = Bytes >= 1024 * 1024 ? $"{Bytes / 1048576.0:0.0} MB"
                : Bytes >= 1024 ? $"{Bytes / 1024.0:0.0} KB" : $"{Bytes} B";
            return $"{FileName} · {size} · {TextbookText.Time(CreatedAt)}";
        }
    }
}

internal sealed class TextbookBusy
{
    public string Kind { get; init; } = "";
    public string Stage { get; init; } = "";
    public string StartedAt { get; init; } = "";
    public string? Token { get; init; }
    public string? ChapterId { get; init; }
}

internal sealed class TextbookProjectList
{
    public TextbookProject[] Projects { get; init; } = [];
}

internal static class TextbookText
{
    public static readonly string[] Keys = ["materials", "analysis", "outline", "sample", "chapters", "export"];

    public static string Title(string key) => key switch
    {
        "materials" => "材料导入",
        "analysis" => "内容分析",
        "outline" => "大纲确认",
        "sample" => "样章确认",
        "chapters" => "章节编写",
        "export" => "Markdown 导出",
        _ => "教材工作台",
    };

    public static string State(string state) => state switch
    {
        "idle" => "未开始",
        "pending" => "待生成",
        "ready" => "可开始",
        "running" => "生成中…",
        "review" => "待确认",
        "approved" => "已确认",
        "rejected" => "已驳回",
        "error" => "生成失败",
        _ => state,
    };

    public static string Time(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (!DateTimeOffset.TryParse(value, out var parsed)) return value;
        return parsed.ToLocalTime().ToString("MM-dd HH:mm");
    }
}
