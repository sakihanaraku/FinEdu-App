using System.Net.Http;
using System.Text.Json;

namespace FinEduApp;

// 第二轮（Round 2）后台任务与回收站接口的桌面客户端。所有字段由服务端决定：
// 接收方、发送范围、次数与费用提示都来自 /round2/tasks/variant/preview，桌面只展示与确认，不自行拼装。
internal record Round2Recipient(string Provider = "", string ProviderName = "", string Model = "", string ModelName = "",
    string Endpoint = "", bool Custom = false);

internal record Round2Field(string Key = "", string Label = "", string Value = "");

internal record Round2WaitingFor(string Kind = "", string TaskId = "", string JobId = "", int ItemId = 0,
    int Version = 0, string State = "", string Title = "");

internal record Round2VariantPreview(
    string Operation = "", string SourceKey = "", string InputVersion = "",
    bool AiSupported = true, bool UsesModel = false, bool RequiresAuthorization = false, bool RequiresConfirm = false,
    Round2Recipient? Recipient = null, Round2Field[]? Fields = null,
    int RequestLimit = 0, int MaxRequests = 0,
    string CostNotice = "", string DataNotice = "", string RetryNotice = "", string FallbackNotice = "",
    string Fingerprint = "", int ExpiresInSeconds = 0, string Model = "", string Effort = "",
    bool AlreadyReady = false, Round2WaitingFor? WaitingFor = null);

internal record Round2DependencyOption(
    string Id = "", string Mode = "", string Kind = "", string TaskId = "", int Version = 0, string VersionId = "",
    string JobId = "", int ItemId = 0, string State = "", string Title = "", string Label = "",
    bool Adopted = false, bool Current = false);

internal record Round2DependencyChoices(
    bool DependencyRequired = false, string Reason = "", Round2DependencyOption[]? Options = null,
    bool NoVersionAvailable = true);

internal record Round2AuthorizeResult(
    bool Authorized = false, bool RequiresAuthorization = false, string? AuthorizationId = null,
    string Operation = "", Round2Recipient? Recipient = null, Round2Field[]? Fields = null,
    int RequestLimit = 0, int RequestsUsed = 0, string CostNotice = "", string DataNotice = "",
    string RetryNotice = "", string ExpiresAt = "", string Message = "", Round2VariantPreview? Preview = null);

internal record Round2TaskView(
    string Id = "", string Operation = "", string Title = "", string State = "",
    string SourceKey = "", string InputVersion = "", int Version = 1, string SubmissionId = "", string JobId = "",
    string AuthorizationId = "", int RequestLimit = 0, int ModelCalls = 0, string Error = "",
    int QueuePosition = 0, bool Waiting = false, bool Current = true, bool Stale = false,
    bool Adoptable = false, bool Adopted = false, int AdoptedVersion = 0,
    string CreatedAt = "", string UpdatedAt = "", string FinishedAt = "", string StartedAt = "",
    string VariantSessionId = "", string WaiterId = "", bool ResultCurrent = false,
    bool Notified = false, int NotifyCount = 0, CoachVariantSession? Result = null);

internal record Round2WaiterView(
    string Id = "", string State = "", string Mode = "", string Title = "", string Reason = "",
    string TaskId = "", int Version = 0, string VersionId = "", bool ResultReady = false,
    bool ResultCurrent = false, bool Adopted = false, string SourceKey = "",
    string CreatedAt = "", string UpdatedAt = "", string ReleasedAt = "", string CancelledAt = "");

internal record Round2TaskSubmit(
    Round2TaskView? Task = null, JsonElement? Job = null, bool Reused = false, bool Waiting = false,
    Round2WaiterView? Waiter = null, JsonElement? Dependency = null);

internal record Round2TaskList(
    Round2TaskView[]? Items = null, Round2WaiterView[]? Waiters = null, int WaitingCount = 0,
    JsonElement? Counts = null, JsonElement? Limits = null, string[]? Unnotified = null);

internal record Round2DependencyList(Round2WaiterView[]? Items = null, JsonElement? Counts = null);

internal record Round2WaiterCancel(Round2WaiterView? Waiter = null, bool Cancelled = false);

internal record Round2AdoptResult(Round2TaskView? Task = null, string AdoptedTaskId = "", int AdoptedVersion = 0);

internal record Round2AckResult(bool Notified = false, bool NewlyNotified = false, int NotifyCount = 0,
    Round2TaskView? Task = null);

// 回收站（1B 后端 /round2/trash/*）：列表、恢复、彻底删除、到期清理与提醒文案。
internal record Round2TrashItem(
    string Id = "", string SourceKind = "", string SourceId = "", string Title = "", string MovedAt = "",
    string ExpiresAt = "", int RetentionDays = 30, double? DaysRemaining = null, bool ExpiringSoon = false,
    string RestoreKind = "", bool Legacy = false, long ApproxBytes = 0, string State = "active",
    bool HasClientPayload = false, string ClientKind = "", string DesktopFile = "", string DesktopProjectId = "");

internal record Round2TrashSettings(int RetentionDays = 30, int ExpiringSoonDays = 3);

internal record Round2TrashList(
    Round2TrashItem[]? Items = null, int Total = 0, JsonElement? ExpiredNow = null,
    Round2TrashSettings? Settings = null, int RetentionDays = 30, string Note = "");

internal record Round2TrashStats(int Total = 0, int Restored = 0, int Purged = 0, string Now = "",
    int RetentionDays = 30);

internal record Round2TrashGet(Round2TrashItem? Item = null, JsonElement? ClientPayload = null);

internal record Round2TrashRestore(
    bool Restored = false, string TrashId = "", string SourceKind = "", string SourceId = "",
    string RestoreKind = "", string RestoredId = "", bool Editable = false, bool Scored = false,
    bool Notified = false, int CopiesRevived = 0);

internal record Round2TrashPurge(
    string TrashId = "", bool Purged = false, int RemovedCopies = 0, int RemovedLegacyCopies = 0,
    string Reason = "");

internal record Round2TrashMove(Round2TrashItem? Item = null, bool AlreadyTrashed = false);

internal record Round2TrashCleanup(IReadOnlyList<Round2TrashPurge>? Cleaned = null);

internal sealed partial class Backend
{
    // ------------------------------------------------------------ 变式任务：预览 / 授权 / 提交 / 取消 / 查询

    public Task<Round2VariantPreview> TaskVariantPreview(IDictionary<string, object?> body, CancellationToken ct) =>
        Send<Round2VariantPreview>(HttpMethod.Post, "round2/tasks/variant/preview", JsonBody(body), ct);

    public Task<Round2AuthorizeResult> TaskVariantAuthorize(IDictionary<string, object?> body, CancellationToken ct) =>
        Send<Round2AuthorizeResult>(HttpMethod.Post, "round2/tasks/variant/authorize", JsonBody(body), ct);

    public Task<Round2TaskSubmit> TaskVariantSubmit(IDictionary<string, object?> body, CancellationToken ct) =>
        Send<Round2TaskSubmit>(HttpMethod.Post, "round2/tasks/variant", JsonBody(body), ct);

    public Task<Round2TaskView> TaskGet(string taskId, CancellationToken ct) =>
        Send<Round2TaskView>(HttpMethod.Get, "round2/tasks/" + Uri.EscapeDataString(taskId), null, ct);

    public Task<Round2TaskSubmit> TaskCancel(string taskId, CancellationToken ct) =>
        Send<Round2TaskSubmit>(HttpMethod.Post, "round2/tasks/" + Uri.EscapeDataString(taskId) + "/cancel",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2TaskList> TaskList(string? sourceKey, CancellationToken ct)
    {
        var path = "round2/tasks";
        if (!string.IsNullOrWhiteSpace(sourceKey)) path += "?sourceKey=" + Uri.EscapeDataString(sourceKey);
        return Send<Round2TaskList>(HttpMethod.Get, path, null, ct);
    }

    public Task<Round2AdoptResult> TaskAdopt(string taskId, CancellationToken ct) =>
        Send<Round2AdoptResult>(HttpMethod.Post, "round2/tasks/" + Uri.EscapeDataString(taskId) + "/adopt",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2AckResult> TaskAcknowledge(string taskId, CancellationToken ct) =>
        Send<Round2AckResult>(HttpMethod.Post, "round2/tasks/" + Uri.EscapeDataString(taskId) + "/acknowledge",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2DependencyChoices> TaskDependencyChoices(IDictionary<string, object?> body, CancellationToken ct) =>
        Send<Round2DependencyChoices>(HttpMethod.Post, "round2/tasks/dependencies/choices", JsonBody(body), ct);

    public Task<Round2DependencyList> TaskDependencies(string? sourceKey, CancellationToken ct)
    {
        var path = "round2/tasks/dependencies";
        if (!string.IsNullOrWhiteSpace(sourceKey)) path += "?sourceKey=" + Uri.EscapeDataString(sourceKey);
        return Send<Round2DependencyList>(HttpMethod.Get, path, null, ct);
    }

    public Task<Round2WaiterCancel> TaskCancelWaiter(string waiterId, CancellationToken ct) =>
        Send<Round2WaiterCancel>(HttpMethod.Post,
            "round2/tasks/waiters/" + Uri.EscapeDataString(waiterId) + "/cancel",
            JsonBody(new Dictionary<string, object?>()), ct);

    // ------------------------------------------------------------ 回收站

    public Task<Round2TrashList> TrashList(CancellationToken ct) =>
        Send<Round2TrashList>(HttpMethod.Get, "round2/trash", null, ct);

    public Task<Round2TrashGet> TrashGet(string trashId, CancellationToken ct) =>
        Send<Round2TrashGet>(HttpMethod.Get, "round2/trash/" + Uri.EscapeDataString(trashId), null, ct);

    public Task<Round2TrashStats> TrashStats(CancellationToken ct) =>
        Send<Round2TrashStats>(HttpMethod.Get, "round2/trash/stats", null, ct);

    public Task<Round2TrashRestore> TrashRestore(string trashId, CancellationToken ct) =>
        Send<Round2TrashRestore>(HttpMethod.Post, "round2/trash/" + Uri.EscapeDataString(trashId) + "/restore",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2TrashPurge> TrashPurge(string trashId, CancellationToken ct) =>
        Send<Round2TrashPurge>(HttpMethod.Post, "round2/trash/" + Uri.EscapeDataString(trashId) + "/purge",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2TrashCleanup> TrashCleanup(CancellationToken ct) =>
        Send<Round2TrashCleanup>(HttpMethod.Post, "round2/trash/cleanup",
            JsonBody(new Dictionary<string, object?>()), ct);

    public Task<Round2TrashSettings> TrashSetRetention(int days, CancellationToken ct) =>
        Send<Round2TrashSettings>(HttpMethod.Post, "round2/trash/settings",
            JsonBody(new Dictionary<string, object?> { ["retentionDays"] = days }), ct);

    // ------------------------------------------------------------ 学习服务（4A–9B）
    // 第二轮的课题/偏好/版本/收藏/证据/成长接口统一经此转发；服务端负责角色校验与字段校验，
    // 桌面端只展示服务端返回的结果，不在本地推算证据、掌握程度或采用状态。
    public async Task<JsonElement> Round2Request(HttpMethod method, string path, IDictionary<string, object?>? body, CancellationToken ct)
    {
        if (origin == null) throw new ServiceError("本地服务尚未启动。");
        using var request = new HttpRequestMessage(method, new Uri(origin, path)) { Content = body is null ? null : JsonBody(body) };
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new AuthRequired("登录已失效，请点击左下角账户重新登录。");
        if (!response.IsSuccessStatusCode)
        {
            var detail = await ReadDetail(response, ct).ConfigureAwait(false);
            throw new ServiceError(detail ?? $"本地服务错误（{(int)response.StatusCode}）。", (int)response.StatusCode);
        }
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return default;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    public async Task<byte[]> Round2DownloadAsync(string exportId, string format, CancellationToken ct)
    {
        if (origin == null) throw new ServiceError("本地服务尚未启动。");
        var path = "round2/library/exports/" + Uri.EscapeDataString(exportId) + "/download?format=" + Uri.EscapeDataString(format);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadDetail(response, ct).ConfigureAwait(false) ?? $"本地服务错误（{(int)response.StatusCode}）。";
            throw new ServiceError(message);
        }
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }
}
