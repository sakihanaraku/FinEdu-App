using System.IO;
using System.Net.Http;
using System.Text.Json.Serialization;

namespace FinEduApp;

// DTOs mirror docs/studio-api.md. Responses are deserialized by Backend.Send with the
// web defaults (case-insensitive), requests are written with explicit JSON names.

internal sealed class StudioTag
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Builtin { get; set; }
    public override string ToString() => Name;
}

internal sealed class StudioSource
{
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = "";
    [JsonPropertyName("turnId")] public string TurnId { get; set; } = "";
    [JsonPropertyName("messageId")] public string MessageId { get; set; } = "";
    [JsonPropertyName("question")] public string? Question { get; set; }
    [JsonPropertyName("at")] public string? At { get; set; }
}

internal sealed class StudioContextItem
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("excerpt")] public string Excerpt { get; set; } = "";
}

internal sealed class StudioAttachmentInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Size { get; set; }
    public string Display => $"{Name}（{KindLabel(Kind)} · {FormatSize(Size)}）";
    internal static string KindLabel(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "image" or "img" => "图片",
        "document" or "doc" => "文档",
        "file" => "文件",
        "" => "附件",
        _ => kind!.Trim()
    };
    private static string FormatSize(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";
}

/// <summary>Attachment name/kind/size only; the persisted Studio history never keeps file bytes.</summary>
internal sealed class StudioAttachmentRef
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>One-shot sub-agent routing emitted by 备课讨论 (hidden FINEDU_SUBAGENT protocol).</summary>
internal sealed class StudioSubagent
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("subject")] public string? Subject { get; set; }
    [JsonPropertyName("grade")] public string? Grade { get; set; }
    [JsonPropertyName("topic")] public string? Topic { get; set; }
    [JsonPropertyName("brief")] public string? Brief { get; set; }
    [JsonPropertyName("question")] public string? Question { get; set; }
    [JsonPropertyName("work")] public string? Work { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

internal sealed class StudioMessage
{
    public string Id { get; set; } = "";
    public string TurnId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public int Ordinal { get; set; }
    public string Role { get; set; } = "";
    public string Action { get; set; } = "";
    public string ActionLabel { get; set; } = "";
    public string Content { get; set; } = "";
    public string? Quote { get; set; }
    public List<StudioContextItem>? ContextSources { get; set; }
    public List<StudioAttachmentRef>? Attachments { get; set; }
    public string? Suggestion { get; set; }
    public StudioSubagent? Subagent { get; set; }
    public string CreatedAt { get; set; } = "";
    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
}

internal sealed class StudioTurn
{
    public string Id { get; set; } = "";
    public string SessionId { get; set; } = "";
    public int Ordinal { get; set; }
    public string Action { get; set; } = "";
    public string ActionLabel { get; set; } = "";
    public string State { get; set; } = "queued";
    public bool IsFollowUp { get; set; }
    public string? TargetTurnId { get; set; }
    public string? Quote { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CompletedAt { get; set; }
    public string? Error { get; set; }
    public StudioMessage? UserMessage { get; set; }
    public StudioMessage? AssistantMessage { get; set; }
}

internal sealed class StudioSessionSummary
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Stage { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Kind { get; set; } = "student";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public int TurnCount { get; set; }
    public int MessageCount { get; set; }
    public string? LastAction { get; set; }
    public string LastActionLabel { get; set; } = "";
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "未命名" : Title;
    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Subject)) parts.Add(Subject);
            if (!string.IsNullOrWhiteSpace(Stage)) parts.Add(Stage);
            if (!string.IsNullOrWhiteSpace(Topic)) parts.Add(Topic);
            return string.Join(" · ", parts);
        }
    }
}

internal sealed class StudioSessionList
{
    public string Role { get; set; } = "";
    public List<StudioSessionSummary> Items { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Total { get; set; }
    public bool HasMore { get; set; }
}

internal sealed class StudioSessionDetail
{
    public StudioSessionSummary Session { get; set; } = new();
    public List<StudioTurn> Turns { get; set; } = new();
    public int TurnTotal { get; set; }
    public bool HasOlder => TurnTotal > Turns.Count;
}

internal sealed class StudioTurnList
{
    public List<StudioTurn> Items { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Total { get; set; }
    public bool HasMore { get; set; }
}

internal sealed class StudioSessionEnvelope
{
    public StudioSessionSummary Session { get; set; } = new();
}

internal sealed class StudioTurnEnvelope
{
    public StudioTurn Turn { get; set; } = new();
    public StudioSessionSummary? Session { get; set; }
}

internal sealed class StudioDeleted
{
    public bool Deleted { get; set; }
    public string Id { get; set; } = "";
}

internal sealed class StudioTagList
{
    public List<StudioTag> Items { get; set; } = new();
    public List<string> Builtin { get; set; } = new();
}

internal sealed class StudioTagEnvelope
{
    public StudioTag Tag { get; set; } = new();
}

internal sealed class StudioBlock
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";
    [JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Text { get; set; }
    [JsonPropertyName("latex"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Latex { get; set; }
    [JsonPropertyName("fallback"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Fallback { get; set; }
    [JsonPropertyName("rows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<List<string>>? Rows { get; set; }
    [JsonPropertyName("language"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Language { get; set; }
    [JsonPropertyName("ordered"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ordered { get; set; }
    [JsonPropertyName("items"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Items { get; set; }
    [JsonPropertyName("assetId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AssetId { get; set; }
    [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; set; }
    [JsonPropertyName("alt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Alt { get; set; }

    public StudioBlock Clone() => new()
    {
        Type = Type, Text = Text, Latex = Latex, Fallback = Fallback,
        Rows = Rows?.Select(r => new List<string>(r)).ToList(), Language = Language,
        Ordered = Ordered, Items = Items is null ? null : new List<string>(Items),
        AssetId = AssetId, Name = Name, Alt = Alt
    };

    public static StudioBlock MakeText(string text) => new() { Type = "text", Text = text };
    public static StudioBlock MakeFormula(string latex, string fallback) => new() { Type = "formula", Latex = latex, Fallback = fallback };
    public static StudioBlock MakeCode(string language, string text) => new() { Type = "code", Language = language, Text = text };
    public static StudioBlock MakeList(bool ordered, IEnumerable<string> items) => new() { Type = "list", Ordered = ordered, Items = items.ToList() };
    public static StudioBlock MakeQuote(string text) => new() { Type = "quote", Text = text };
    public static StudioBlock MakeTable(List<List<string>> rows) => new() { Type = "table", Rows = rows, Text = "" };
    public static StudioBlock MakeImage(string assetId, string name, string alt) => new() { Type = "image", AssetId = assetId, Name = name, Alt = alt };
}

internal sealed class StudioEntry
{
    public string Id { get; set; } = "";
    public List<StudioBlock> Blocks { get; set; } = new();
    public string PlainText { get; set; } = "";
    public string Note { get; set; } = "";
    public string Subject { get; set; } = "未分类";
    public string Topic { get; set; } = "未分类";
    public List<StudioTag> Tags { get; set; } = new();
    public string Mastery { get; set; } = "unmarked";
    public string MasteryLabel { get; set; } = "未标记";
    public StudioSource? Source { get; set; }
    public string SourceState { get; set; } = "none";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

internal sealed class StudioEntryList
{
    public List<StudioEntry> Items { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Total { get; set; }
    public bool HasMore { get; set; }
    public string Sort { get; set; } = "subject";
}

internal sealed class StudioEntryEnvelope
{
    public StudioEntry Entry { get; set; } = new();
    public bool Duplicate { get; set; }
    public string? Message { get; set; }
}

internal sealed class StudioMeta
{
    public int Total { get; set; }
    public List<string> Subjects { get; set; } = new();
    public List<StudioTag> Tags { get; set; } = new();
    public Dictionary<string, int> ByMastery { get; set; } = new();
    public int Uncategorized { get; set; }
}

internal sealed class StudioAsset
{
    public string AssetId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Mime { get; set; } = "";
    public string? Data { get; set; }
}

internal sealed class StudioExportMessage
{
    public string Role { get; set; } = "";
    public string RoleLabel { get; set; } = "";
    public string Content { get; set; } = "";
    public string At { get; set; } = "";
    public string? Quote { get; set; }
    public List<StudioAttachmentRef>? Attachments { get; set; }
}

internal sealed class StudioExportTurn
{
    public string TurnId { get; set; } = "";
    public string Action { get; set; } = "";
    public string ActionLabel { get; set; } = "";
    public bool IsFollowUp { get; set; }
    public string? TargetTurnId { get; set; }
    public string At { get; set; } = "";
    public List<StudioExportMessage> Messages { get; set; } = new();
}

internal sealed class StudioExportData
{
    public string Title { get; set; } = "";
    public string Role { get; set; } = "";
    public string ExportedAt { get; set; } = "";
    public bool IncludeResults { get; set; }
    public List<StudioExportTurn> Dialogue { get; set; } = new();
    public List<StudioExportTurn> Results { get; set; } = new();
}

/// <summary>A student excerpt draft handed from the conversation window to the notebook editor.</summary>
internal sealed class StudioNotebookDraft
{
    public List<StudioBlock> Blocks { get; init; } = new();
    public StudioSource? Source { get; init; }
    public string? Question { get; init; }
}

/// <summary>Typed HTTP facade for the independent Studio + Notebook + export endpoints.</summary>
internal sealed class StudioApi
{
    private readonly Backend _backend;
    public StudioApi(Backend backend) => _backend = backend;

    public bool IsStudent => _backend.IsStudent;
    public bool IsOffline => _backend.Offline;
    public string? Username => _backend.Username;
    public string AccountRoot => _backend.AccountRoot;

    private static string Seg(string value) => Uri.EscapeDataString(value);
    private static string Query(string key, string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : $"&{key}={Uri.EscapeDataString(value)}";

    // ---------- generation target ----------
    public async Task<ModelInfo[]> ModelsAsync(CancellationToken ct = default) =>
        await _backend.Models(ct).ConfigureAwait(false);

    // ---------- sessions / turns ----------
    public Task<StudioSessionList> ListSessionsAsync(int page = 1, int pageSize = 30, string? query = null,
        CancellationToken ct = default) =>
        _backend.StudioSend<StudioSessionList>(HttpMethod.Get,
            $"studio/sessions?page={page}&pageSize={pageSize}{Query("query", query)}", null, ct);

    public Task<StudioSessionDetail> CreateSessionAsync(string? title = null, string? subject = null,
        string? stage = null, string? topic = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(title)) body["title"] = title.Trim();
        if (!string.IsNullOrWhiteSpace(subject)) body["subject"] = subject.Trim();
        if (!string.IsNullOrWhiteSpace(stage)) body["stage"] = stage.Trim();
        if (!string.IsNullOrWhiteSpace(topic)) body["topic"] = topic.Trim();
        return _backend.StudioSend<StudioSessionDetail>(HttpMethod.Post, "studio/sessions", body, ct);
    }

    public Task<StudioSessionDetail> GetSessionAsync(string sessionId, CancellationToken ct = default) =>
        _backend.StudioSend<StudioSessionDetail>(HttpMethod.Get, $"studio/sessions/{Seg(sessionId)}", null, ct);

    public Task<StudioTurnList> GetTurnsAsync(string sessionId, int page = 1, int pageSize = 50,
        CancellationToken ct = default) =>
        _backend.StudioSend<StudioTurnList>(HttpMethod.Get,
            $"studio/sessions/{Seg(sessionId)}/turns?page={page}&pageSize={pageSize}", null, ct);

    public Task<StudioSessionEnvelope> PatchSessionAsync(string sessionId, IReadOnlyDictionary<string, object?> fields,
        CancellationToken ct = default) =>
        _backend.StudioSend<StudioSessionEnvelope>(HttpMethod.Patch, $"studio/sessions/{Seg(sessionId)}",
            new Dictionary<string, object?>(fields), ct);

    public async Task DeleteSessionAsync(string sessionId, CancellationToken ct = default) =>
        await _backend.StudioSend<StudioDeleted>(HttpMethod.Delete, $"studio/sessions/{Seg(sessionId)}", null, ct).ConfigureAwait(false);

    public Task<StudioTurnEnvelope> BeginTurnAsync(string sessionId, string action, string prompt, string? quote,
        IReadOnlyList<StudioContextItem>? context, bool followUp = false, string? targetTurnId = null,
        IReadOnlyList<string>? attachmentIds = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["action"] = action, ["prompt"] = prompt
        };
        if (!string.IsNullOrWhiteSpace(quote)) body["quote"] = quote.Trim();
        if (context is { Count: > 0 })
            body["context"] = context.Select(c => new { kind = c.Kind, label = c.Label, excerpt = c.Excerpt }).ToArray();
        if (followUp) body["followUp"] = true;
        if (!string.IsNullOrWhiteSpace(targetTurnId)) body["targetTurnId"] = targetTurnId;
        if (attachmentIds is { Count: > 0 }) body["attachmentIds"] = attachmentIds.ToArray();
        return _backend.StudioSend<StudioTurnEnvelope>(HttpMethod.Post, $"studio/sessions/{Seg(sessionId)}/turns", body, ct);
    }

    public Task<StudioTurnEnvelope> ImportTurnAsync(string sessionId, string action, string prompt, string answer,
        string? suggestion = null, IReadOnlyList<string>? attachmentIds = null,
        IReadOnlyList<StudioAttachmentRef>? attachments = null, string? quote = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["action"] = action, ["prompt"] = prompt, ["answer"] = answer
        };
        if (!string.IsNullOrWhiteSpace(suggestion)) body["suggestion"] = suggestion.Trim();
        if (!string.IsNullOrWhiteSpace(quote)) body["quote"] = quote.Trim();
        if (attachmentIds is { Count: > 0 }) body["attachmentIds"] = attachmentIds.ToArray();
        if (attachments is { Count: > 0 })
            body["attachments"] = attachments.Select(a => new { name = a.Name, kind = a.Kind, size = a.Size }).ToArray();
        return _backend.StudioSend<StudioTurnEnvelope>(HttpMethod.Post, $"studio/sessions/{Seg(sessionId)}/import", body, ct);
    }

    /// <summary>
    /// Import a completed classic/offline answer into Studio history. Omitting a session id lets the
    /// backend create one and apply its normal automatic title rules.
    /// </summary>
    public Task<StudioTurnEnvelope> ImportAnyAsync(string action, string prompt, string answer,
        string? suggestion = null, IReadOnlyList<StudioAttachmentRef>? attachments = null,
        string? quote = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["action"] = action, ["prompt"] = prompt, ["answer"] = answer
        };
        if (!string.IsNullOrWhiteSpace(suggestion)) body["suggestion"] = suggestion.Trim();
        if (!string.IsNullOrWhiteSpace(quote)) body["quote"] = quote.Trim();
        if (attachments is { Count: > 0 })
            body["attachments"] = attachments.Select(a => new { name = a.Name, kind = a.Kind, size = a.Size }).ToArray();
        return _backend.StudioSend<StudioTurnEnvelope>(HttpMethod.Post, "studio/import", body, ct);
    }

    public Task<StudioTurnEnvelope> FailTurnAsync(string turnId, string? error, string state = "failed",
        CancellationToken ct = default) =>
        _backend.StudioSend<StudioTurnEnvelope>(HttpMethod.Post, $"studio/turns/{Seg(turnId)}/fail",
            new Dictionary<string, object?> { ["error"] = error ?? "生成失败，请稍后重试。", ["state"] = state }, ct);

    public Task<StudioTurnEnvelope> GetTurnAsync(string turnId, CancellationToken ct = default) =>
        _backend.StudioSend<StudioTurnEnvelope>(HttpMethod.Get, $"studio/turns/{Seg(turnId)}", null, ct);

    public static string ModeForAction(string action) => action switch
    {
        "coach" => "coach", "practice" => "quiz", "review" => "review",
        "discussion" => "tutor", "design" => "lesson", "exercise" => "quiz", "feedback" => "review",
        _ => throw new StudioRuleException("不支持的会话动作。")
    };

    /// <summary>Submit a studio job using the existing /jobs endpoint plus the optional studio reference.</summary>
    public Task<JobInfo> SubmitStudioJobAsync(StudioTurn turn, string model, string effort,
        IReadOnlyList<string>? attachmentIds = null, CancellationToken ct = default)
    {
        if (turn.UserMessage is null) throw new StudioRuleException("该轮次缺少用户问题，无法生成。");
        var ids = attachmentIds ?? Array.Empty<string>();
        var body = new Dictionary<string, object?>
        {
            ["mode"] = ModeForAction(turn.Action), ["prompt"] = turn.UserMessage.Content,
            ["model"] = model, ["effort"] = effort,
            ["history"] = Array.Empty<object>(), ["workflow"] = false,
            ["attachments"] = ids.Select(id => new Dictionary<string, string> { ["id"] = id }).ToArray(),
            ["confirmSend"] = true,
            ["studio"] = new Dictionary<string, string> { ["sessionId"] = turn.SessionId, ["turnId"] = turn.Id }
        };
        return _backend.StudioSend<JobInfo>(HttpMethod.Post, "jobs", body, ct);
    }

    public Task<JobInfo> DecideArchiveAsync(string jobId, bool approve, CancellationToken ct = default) =>
        _backend.DecideArchive(jobId, approve, ct);

    public Task<AttachmentInfo> UploadAttachmentAsync(string name, byte[] data, CancellationToken ct = default) =>
        _backend.UploadAttachment(name, data, ct);

    public Task<AttachmentRemoved> DiscardAttachmentAsync(string id, CancellationToken ct = default) =>
        _backend.DiscardAttachment(id, ct);

    public Task<JobInfo> PollJobAsync(string jobId, CancellationToken ct = default) =>
        _backend.StudioSend<JobInfo>(HttpMethod.Get, $"jobs/{Seg(jobId)}", null, ct);

    public Task<JobInfo> CancelJobAsync(string jobId, CancellationToken ct = default) =>
        _backend.StudioSend<JobInfo>(HttpMethod.Delete, $"jobs/{Seg(jobId)}", null, ct);

    public Task<StudioExportData> ExportSessionAsync(string sessionId, bool includeResults, CancellationToken ct = default) =>
        _backend.StudioSend<StudioExportData>(HttpMethod.Get,
            $"studio/sessions/{Seg(sessionId)}/export?includeResults={(includeResults ? "true" : "false")}", null, ct);

    // ---------- optional, explicitly selected context for one request only ----------

    public Task<StudyArchiveSnapshot> StudyArchiveAsync(CancellationToken ct = default) =>
        _backend.StudyArchive(ct);

    public Task<MemoryList> MemoriesAsync(CancellationToken ct = default) =>
        _backend.Memories(ct);

    // ---------- notebook: entries ----------
    public Task<StudioEntryList> ListEntriesAsync(int page = 1, int pageSize = 20, string? query = null,
        string? subject = null, string? mastery = null, string? tag = null, string sort = "subject",
        CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryList>(HttpMethod.Get,
            $"studio/notebook/entries?page={page}&pageSize={pageSize}{Query("query", query)}{Query("subject", subject)}{Query("mastery", mastery)}{Query("tag", tag)}{Query("sort", sort)}",
            null, ct);

    public Task<StudioEntryEnvelope> CreateEntryAsync(IReadOnlyList<StudioBlock> blocks, string? note,
        string? subject, string? topic, IReadOnlyList<string>? tags, string mastery, StudioSource? source,
        CancellationToken ct = default)
    {
        var body = EntryBody(blocks, note, subject, topic, tags, mastery);
        if (source is not null) body["source"] = source;
        return _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Post, "studio/notebook/entries", body, ct);
    }

    public Task<StudioEntryEnvelope> UpdateEntryAsync(string id, IReadOnlyList<StudioBlock> blocks, string? note,
        string? subject, string? topic, IReadOnlyList<string>? tags, string mastery, CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Patch, $"studio/notebook/entries/{Seg(id)}",
            EntryBody(blocks, note, subject, topic, tags, mastery), ct);

    private static Dictionary<string, object?> EntryBody(IReadOnlyList<StudioBlock> blocks, string? note,
        string? subject, string? topic, IReadOnlyList<string>? tags, string mastery) => new()
    {
        ["blocks"] = blocks, ["note"] = note ?? "", ["subject"] = subject ?? "", ["topic"] = topic ?? "",
        ["tags"] = (tags ?? Array.Empty<string>()).ToArray(), ["mastery"] = mastery
    };

    public async Task DeleteEntryAsync(string id, CancellationToken ct = default) =>
        await _backend.StudioSend<StudioDeleted>(HttpMethod.Delete, $"studio/notebook/entries/{Seg(id)}", null, ct).ConfigureAwait(false);

    public Task<StudioEntryEnvelope> SetMasteryAsync(string id, string mastery, CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Patch, $"studio/notebook/entries/{Seg(id)}/mastery",
            new Dictionary<string, object?> { ["mastery"] = mastery }, ct);

    public Task<StudioEntryEnvelope> CheckSourceAsync(string id, CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Post, $"studio/notebook/entries/{Seg(id)}/source",
            new Dictionary<string, object?> { ["action"] = "check" }, ct);

    public Task<StudioEntryEnvelope> ClearSourceAsync(string id, CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Post, $"studio/notebook/entries/{Seg(id)}/source",
            new Dictionary<string, object?> { ["action"] = "clear" }, ct);

    public Task<StudioEntryEnvelope> GetEntryAsync(string id, CancellationToken ct = default) =>
        _backend.StudioSend<StudioEntryEnvelope>(HttpMethod.Get, $"studio/notebook/entries/{Seg(id)}", null, ct);

    public Task<StudioMeta> GetNotebookMetaAsync(CancellationToken ct = default) =>
        _backend.StudioSend<StudioMeta>(HttpMethod.Get, "studio/notebook/meta", null, ct);

    // ---------- notebook: tags ----------
    public Task<StudioTagList> ListTagsAsync(CancellationToken ct = default) =>
        _backend.StudioSend<StudioTagList>(HttpMethod.Get, "studio/notebook/tags", null, ct);

    public Task<StudioTagEnvelope> CreateTagAsync(string name, CancellationToken ct = default) =>
        _backend.StudioSend<StudioTagEnvelope>(HttpMethod.Post, "studio/notebook/tags",
            new Dictionary<string, object?> { ["name"] = name }, ct);

    public Task<StudioTagEnvelope> RenameTagAsync(string id, string name, CancellationToken ct = default) =>
        _backend.StudioSend<StudioTagEnvelope>(HttpMethod.Patch, $"studio/notebook/tags/{Seg(id)}",
            new Dictionary<string, object?> { ["name"] = name }, ct);

    public async Task DeleteTagAsync(string id, CancellationToken ct = default) =>
        await _backend.StudioSend<StudioDeleted>(HttpMethod.Delete, $"studio/notebook/tags/{Seg(id)}", null, ct).ConfigureAwait(false);

    // ---------- notebook: assets ----------
    public Task<StudioAsset> UploadAssetAsync(string name, string mime, byte[] data, CancellationToken ct = default) =>
        _backend.StudioSend<StudioAsset>(HttpMethod.Post, "studio/notebook/assets",
            new Dictionary<string, object?>
            {
                ["name"] = name, ["mime"] = mime, ["data"] = Convert.ToBase64String(data)
            }, ct);

    public async Task<byte[]> DownloadAssetAsync(string assetId, CancellationToken ct = default)
    {
        var asset = await _backend.StudioSend<StudioAsset>(HttpMethod.Get,
            $"studio/notebook/assets/{Seg(assetId)}", null, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(asset.Data) ? Array.Empty<byte>() : Convert.FromBase64String(asset.Data);
    }

    public async Task DeleteAssetAsync(string assetId, CancellationToken ct = default) =>
        await _backend.StudioSend<StudioDeleted>(HttpMethod.Delete, $"studio/notebook/assets/{Seg(assetId)}", null, ct).ConfigureAwait(false);
}

/// <summary>Validation rule rejection produced before or during a Studio request.</summary>
internal sealed class StudioRuleException : Exception
{
    public StudioRuleException(string message) : base(message) { }
}
