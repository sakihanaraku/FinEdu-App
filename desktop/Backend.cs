using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinEduApp;

internal record Status(bool Configured, bool LoadError, bool Stored, string? Masked = null, string? Source = null,
    string? UpdatedAt = null, bool Demo = false, string? Active = null, CustomProviderStatus? Custom = null)
{
    /// <summary>The provider every model request of this account goes to.</summary>
    public string Provider => Active == "custom" ? "custom" : "deepseek";

    /// <summary>True when the selected provider can actually generate.</summary>
    public bool Usable => Provider == "custom"
        ? Custom is { Configured: true, LoadError: false }
        : Configured && !LoadError;
}

/// <summary>One model of a custom provider with the input modalities the user declared.</summary>
internal record CustomModelInfo(string Id, string Name, string[]? Input = null);

internal record CustomProviderStatus(bool Configured, bool LoadError, bool Stored, string? Name = null,
    string? BaseUrl = null, string? Masked = null, string? Source = null, string? UpdatedAt = null,
    CustomModelInfo[]? Models = null);

internal record CustomModelList(bool Ok, string Message, CustomModelInfo[]? Models = null);
internal record KeyTestResult(bool Ok, string Message, int Models = 0);
internal record AuthState(bool Initialized, bool Authenticated, bool LoadError, string[]? Accounts = null);
internal record AuthSession(string Token, string Username, string? Profile,
    bool Offline = false, long? OfflineExpiresAt = null, bool RemoteSharing = false);
internal record ModelCapabilities(bool Images = false, bool Files = false);
internal record ModelInfo(string Id, string Name, string[] Levels, string? DefaultLevel, int? Limit, int? ContextWindow,
    ModelCapabilities? Capabilities = null)
{
    public string ResolveEffort(string? preferred = null)
    {
        if (preferred != null && Levels.Contains(preferred)) return preferred;
        if (DefaultLevel != null && Levels.Contains(DefaultLevel)) return DefaultLevel;
        return Levels.FirstOrDefault() ?? "none";
    }
}
internal record WorkflowStep(string Role, string State, string Result, string Task, int[]? DependsOn = null)
{
    public string Title => Role switch
    {
        "main" => "主对话决策", "summary" => "主对话汇总", _ => Role
    };
    public string Status => State switch
    {
        "running" => "进行中", "completed" => "已完成", "cancelled" => "已取消",
        "failed" => "失败", "skipped" => "已跳过", _ => "等待中"
    };
}
internal record ArchiveDraft(string Kind, string Week, string Text);
internal record AttachmentInfo(string Id, string Name, string Kind, long Size, string MediaType);
internal record AttachmentRemoved(bool Removed);
internal record MultimodalState(string Provider, bool Online, bool Available, string[] Kinds, string Reason);
internal record InferenceProfile(string Backend, int Context, int MaxOutput, int Threads, int GpuLayers);
internal record JobUsage(long Steps = 0, long PromptTokens = 0, long CompletionTokens = 0,
    long TotalTokens = 0, long CacheHitTokens = 0, long CacheMissTokens = 0, bool CacheReported = false,
    long ReasoningTokens = 0, long LastPromptTokens = 0, int? ContextWindow = null)
{
    public static JobUsage Sum(JobUsage? earlier, JobUsage? current)
    {
        earlier ??= new();
        current ??= new();
        var hasCurrent = current.Steps > 0 || current.TotalTokens > 0 || current.LastPromptTokens > 0;
        return new(
            earlier.Steps + current.Steps,
            earlier.PromptTokens + current.PromptTokens,
            earlier.CompletionTokens + current.CompletionTokens,
            earlier.TotalTokens + current.TotalTokens,
            earlier.CacheHitTokens + current.CacheHitTokens,
            earlier.CacheMissTokens + current.CacheMissTokens,
            earlier.CacheReported || current.CacheReported,
            earlier.ReasoningTokens + current.ReasoningTokens,
            hasCurrent ? current.LastPromptTokens : earlier.LastPromptTokens,
            hasCurrent ? current.ContextWindow : earlier.ContextWindow);
    }
    public long CacheInputTokens => CacheHitTokens + CacheMissTokens;
    public double? CacheHitRate => CacheReported && CacheInputTokens > 0
        ? (double)CacheHitTokens / CacheInputTokens
        : null;
}
internal record ToolCallInfo(string Id, string RequestId, int Round, string Tool, string ArgumentsPreview,
    bool Ok, bool Verified, string Summary, double DurationMs, string? ErrorCode = null, string? VerificationMethod = null);
// Student practice loop (POST /practice/generate | diagnose | coach). The backend validates every
// step and recomputes score, distribution and mastery, so the desktop only maps the result.
internal record PracticeQuestionInfo(int Id, string Type, string Stem, string[]? Options, string Knowledge,
    string Difficulty, string Answer, string Explanation);
internal record PracticeItemInfo(int Id, string Verdict, string VerdictLabel, double Score, double Max,
    string Knowledge, string ErrorType, string Comment, string Answer);
internal record PracticeDistributionInfo(string Key, string Label, int Count, double Percent);
internal record PracticeMasteryInfo(string Knowledge, double Mastery, string Level, int Correct, int Total);
internal record PracticeHandoffInfo(int Mistakes, int Mastery, int Memories, int Tasks, string[]? Notes);
internal record PracticeResult(string? Title = null, PracticeQuestionInfo[]? Questions = null,
    int Score = 0, int Correct = 0, int Partial = 0, int Wrong = 0,
    PracticeDistributionInfo[]? Distribution = null, PracticeMasteryInfo[]? Mastery = null,
    string? Diagnosis = null, PracticeItemInfo[]? Items = null, PracticeHandoffInfo? Handoff = null,
    string? Analysis = null);
internal record PracticeJobInfo(string Kind, PracticeResult? Result, CoachVariantSession? Variant = null,
    CoachGradeResult? Grade = null);
internal record JobInfo(string Id, string State, string Answer, string Error, string? Reasoning = null,
    WorkflowStep[]? Steps = null, ArchiveDraft[]? Drafts = null, string? Suggestion = null,
    InferenceProfile? LocalProfile = null, JobUsage? Usage = null, StudioJobMeta? Meta = null,
    StudioJobStatus? Studio = null, string? StudioError = null, StudioSubagent? Subagent = null,
    ToolCallInfo[]? ToolCalls = null, PracticeJobInfo? Practice = null);
internal sealed record StudioJobMeta(string? Subject = null, string? Stage = null, string? Topic = null);
internal sealed record StudioJobStatus(string SessionId, string TurnId, bool Saved = false);
internal record StudyRound(int Number, double Score, DateTimeOffset Time, string[] Topics, string[] Mistakes, string Feedback);
internal record StudySnapshot(int Total, StudyRound[] Rounds, int ReportEnd, string Report, bool Generating);
internal record MemoryEntry(string Id, string Kind, string KindLabel, string Content, string Subject,
    string[] Tags, string Evidence, string Source, string CreatedAt, string UpdatedAt);
internal record MemoryList(MemoryEntry[] Entries, int Total, Dictionary<string, int> ByKind,
    Dictionary<string, string> ByKindLabels, Dictionary<string, int> BySubject);
internal record MemoryDeleteResult(bool Ok, MemoryEntry? Removed, string Message);
internal record StudySkill(string Name, string Description, string Markdown);
internal record StudyTask(string Date, string Topic, string Status, double? Score);
internal record StudyProgress(string? Week, int Streak, List<StudyTask>? Tasks, Dictionary<string, double>? Mastery);
internal record StudyMistake(string Id, string Date, string Topic, string Question,
    [property: JsonPropertyName("my_answer")] string MyAnswer,
    [property: JsonPropertyName("correct_answer")] string CorrectAnswer,
    [property: JsonPropertyName("error_type")] string ErrorType, int Stage,
    [property: JsonPropertyName("next_review")] string NextReview,
    [property: JsonPropertyName("source")] string? Source = null,
    [property: JsonPropertyName("analysis")] string? Analysis = null);
internal record StudyReport(string Week, string Markdown);
internal record StudyArchiveSnapshot(StudySkill Skill, string Profile, string Plan, StudyProgress Progress,
    List<StudyMistake> Mistakes, List<StudyReport> Reports, string UpdatedAt);
internal sealed record ChatTurn(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);
internal class ServiceError(string message, int statusCode = 0) : Exception(message)
{
    /// <summary>HTTP status when the service answered; zero for local/transport failures.</summary>
    internal int StatusCode { get; } = statusCode;
}
internal sealed class AuthRequired(string message) : ServiceError(message, 401) { }

internal sealed partial class Backend : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(12) };
    private Process? child;
    private Uri? origin;
    private volatile bool disposed;
    private volatile bool authLost;

    /// <summary>True once a request came back 401: the account token no longer matches the backend.</summary>
    internal bool AuthLost => authLost;

    /// <summary>The account behind the current token, shown in the sidebar.</summary>
    internal string? Username { get; private set; }
    internal DateTimeOffset? OfflineUntil { get; private set; }
    internal bool Offline => OfflineUntil != null;
    internal bool RemoteSharing { get; private set; }
    internal DateTimeOffset? GrantedUntil { get; private set; }
    internal bool IsStudent => Username is not null and not "teacher";
    internal static string DataRoot => Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FinEduApp");
    internal string AccountRoot { get; private set; } = DataRoot;
    internal string OriginKey => origin?.ToString() ?? "";
    internal string Engine { get; private set; } = "auto";
    internal InferenceProfile? LastInference { get; private set; }
    private string EnginePath => Path.Combine(AccountRoot, Username switch
    {
        "student" => "inference-student.txt", "teacher" => "inference-teacher.txt", _ => "inference.txt"
    });
    internal void SaveEngine(string value)
    {
        if (Username == null || AuthLost || value is not ("auto" or "cpu" or "cuda" or "vulkan"))
            throw new InvalidOperationException();
        Directory.CreateDirectory(AccountRoot);
        var temp = EnginePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, EnginePath, true);
            Engine = value;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>Raised on a worker thread when the backend process exits unexpectedly.</summary>
    public event Action? Exited;

    public async Task<AuthState> StartAsync(CancellationToken ct)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "backend", "__main__.py")))
            dir = dir.Parent;
        if (dir == null) throw new ServiceError("未找到项目中的 Python 后端。");
        var python = Path.Combine(dir.FullName, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python)) throw new ServiceError("请先运行项目根目录的启动脚本，安装 Python 依赖。");
        var process = Process.Start(new ProcessStartInfo(python, "-E -s -m backend")
        {
            WorkingDirectory = dir.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new ServiceError("无法启动本地服务。");
        child = process;
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { if (!disposed) Exited?.Invoke(); };
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                var line = await process.StandardOutput.ReadLineAsync(startup.Token);
                if (line == null) throw new ServiceError("后端启动失败，请检查 Python 依赖。");
                using var hello = JsonDocument.Parse(line);
                var port = hello.RootElement.GetProperty("port").GetInt32();
                // HttpClient.BaseAddress is immutable once a request has been sent, and the
                // backend gets a new port whenever it is restarted, so keep the origin here.
                origin = new Uri($"http://127.0.0.1:{port}/");
                http.DefaultRequestHeaders.Remove("X-FinEdu-Session");
                http.DefaultRequestHeaders.Add("X-FinEdu-Session",
                    hello.RootElement.GetProperty("session").GetString());
                // A restarted backend mints new tokens, so the previous account token is void.
                http.DefaultRequestHeaders.Remove("X-FinEdu-Auth");
                authLost = false;
                Username = null;
                OfflineUntil = GrantedUntil = null;
                RemoteSharing = false;
                AccountRoot = DataRoot;
                return await Send<AuthState>(HttpMethod.Get, "auth/state", null, startup.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ServiceError("本地服务启动超时，请检查依赖后重启。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failed start must not leave a half-started backend behind for the next retry.
            StopChild(1500);
            throw;
        }
    }

    public Task<JobInfo> Submit(string mode, string prompt, string model, string effort, CancellationToken ct,
        IReadOnlyList<ChatTurn>? history = null, bool workflow = false, bool confirmSend = false,
        IReadOnlyList<string>? attachments = null)
    {
        // `history` is the already-completed turns of a tutor conversation, oldest first; it is
        // omitted entirely for one-shot tasks so their request body stays unchanged.
        var payload = new Dictionary<string, object>
        {
            ["mode"] = mode, ["prompt"] = prompt, ["model"] = model, ["effort"] = effort
        };
        if (history is { Count: > 0 }) payload["history"] = history;
        if (Offline)
        {
            if (mode is not ("coach" or "tutor") || model != "local-gguf" || workflow ||
                confirmSend || attachments is { Count: > 0 })
                throw new ServiceError("离线仅支持本机文字问答。");
            return Send<JobInfo>(HttpMethod.Post, "local/jobs",
                new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { prompt, history = history ?? [], backend = Engine }))
                { Headers = { ContentType = new("application/json") } }, ct);
        }
        if (workflow) payload["workflow"] = true;
        if (confirmSend) payload["confirmSend"] = true;
        if (attachments is { Count: > 0 })
            payload["attachments"] = attachments.Select(id => new Dictionary<string, string> { ["id"] = id }).ToArray();
        return Send<JobInfo>(HttpMethod.Post, "jobs", new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload))
        { Headers = { ContentType = new("application/json") } }, ct);
    }

    /// <summary>
    /// One step of the student practice loop (practice/generate, practice/diagnose, practice/coach).
    /// The returned job is polled and cancelled exactly like a /jobs task; its structured result
    /// arrives in <see cref="JobInfo.Practice"/>.
    /// </summary>
    public Task<JobInfo> PracticeSubmit(string path, Dictionary<string, object> payload, CancellationToken ct) =>
        Send<JobInfo>(HttpMethod.Post, path, JsonBody(payload), ct);

    public Task<AttachmentInfo> UploadAttachment(string name, byte[] data, CancellationToken ct) =>
        Send<AttachmentInfo>(HttpMethod.Post, "attachments", JsonBody(new Dictionary<string, object>
        {
            ["name"] = name, ["data"] = Convert.ToBase64String(data)
        }), ct);
    public Task<AttachmentRemoved> DiscardAttachment(string id, CancellationToken ct) =>
        Send<AttachmentRemoved>(HttpMethod.Delete, "attachments/" + Uri.EscapeDataString(id), null, ct);
    public Task<MultimodalState> Multimodal(CancellationToken ct) =>
        Send<MultimodalState>(HttpMethod.Get, "multimodal", null, ct);
    public async Task<ModelInfo[]> Models(CancellationToken ct) =>
        (await Send<ModelList>(HttpMethod.Get, Offline ? "local/models" : "models", null, ct)).Models;
    private string JobPath(string id) => Offline ? $"local/jobs/{id}" : $"jobs/{id}";
    public async Task<JobInfo> Poll(string id, CancellationToken ct)
    {
        var user = Username;
        var info = await Send<JobInfo>(HttpMethod.Get, JobPath(id), null, ct);
        if (Offline && Username == user && info.LocalProfile != null) LastInference = info.LocalProfile;
        return info;
    }
    public Task<JobInfo> DecideArchive(string id, bool approve, CancellationToken ct) =>
        Send<JobInfo>(HttpMethod.Post, $"jobs/{id}/archive/{(approve ? "approve" : "reject")}", new ByteArrayContent([]), ct);
    public Task<StudySnapshot> Workspace(int end, CancellationToken ct) =>
        Send<StudySnapshot>(HttpMethod.Get, $"workspace?end={end}", null, ct);
    public Task<MemoryList> Memories(CancellationToken ct) =>
        Send<MemoryList>(HttpMethod.Get, "workspace/memories", null, ct);
    public Task<MemoryDeleteResult> DeleteMemory(string id, CancellationToken ct) =>
        Send<MemoryDeleteResult>(HttpMethod.Delete, $"workspace/memories/{Uri.EscapeDataString(id)}", null, ct);
    public Task<StudyArchiveSnapshot> StudyArchive(CancellationToken ct) =>
        Send<StudyArchiveSnapshot>(HttpMethod.Get, "study/archive", null, ct);
    public Task<JobInfo> Cancel(string id, CancellationToken ct) => Send<JobInfo>(HttpMethod.Delete, JobPath(id), null, ct);
    public Task<Status> Status(CancellationToken ct) => Send<Status>(HttpMethod.Get, "status", null, ct);
    public Task<AuthState> AuthState(CancellationToken ct) => Send<AuthState>(HttpMethod.Get, "auth/state", null, ct);
    public Task<AuthState> Login(string username, SecureString password, CancellationToken ct, string mode = "local") =>
        Authenticate("auth/login?username=" + Uri.EscapeDataString(username) +
                     (mode == "local" ? "" : "&mode=" + Uri.EscapeDataString(mode)) +
                     (Username == null ? "" : "&replace=true"), password, ct, mode);

    /// <summary>Automatic login: the backend tests the online service and falls back to offline.</summary>
    public Task<AuthState> LoginAuto(string username, SecureString password, CancellationToken ct) =>
        Login(username, password, ct, "auto");

    public Task Register(string username, string email, SecureString password, SecureString? key, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>
        {
            ["username"] = username, ["email"] = email,
            ["password"] = Convert.ToBase64String(Protect(password))
        };
        // The key is optional: an omitted field keeps registrations without a key byte-for-byte compatible.
        if (key is { Length: > 0 }) payload["key"] = Convert.ToBase64String(ProtectKey(key));
        return Send<RegistrationResult>(HttpMethod.Post, "auth/register", JsonBody(payload), ct);
    }

    public Task<Status> SaveKey(SecureString password, SecureString key, CancellationToken ct) =>
        Send<Status>(HttpMethod.Put, "key", JsonBody(new Dictionary<string, object>
        {
            ["password"] = Convert.ToBase64String(Protect(password)),
            ["key"] = Convert.ToBase64String(ProtectKey(key))
        }), ct);

    public Task<Status> RemoveKey(SecureString password, CancellationToken ct) =>
        Send<Status>(HttpMethod.Delete, "key", JsonBody(new Dictionary<string, object>
        {
            ["password"] = Convert.ToBase64String(Protect(password))
        }), ct);

    public Task<KeyTestResult> TestKey(SecureString? key, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>();
        if (key is { Length: > 0 }) payload["key"] = Convert.ToBase64String(ProtectKey(key));
        return Send<KeyTestResult>(HttpMethod.Post, "key/test", JsonBody(payload), ct);
    }

    /// <summary>
    /// Saves a custom provider. An empty key keeps the saved one, so the enabled models can be
    /// edited without retyping the secret; the backend refuses that when the base URL changed.
    /// </summary>
    public Task<Status> SaveCustomProvider(SecureString password, string name, string baseUrl, SecureString? key,
        IReadOnlyList<CustomModelInfo> models, CancellationToken ct) =>
        Send<Status>(HttpMethod.Put, "provider/custom", JsonBody(new Dictionary<string, object>
        {
            ["password"] = Convert.ToBase64String(Protect(password)),
            ["name"] = name,
            ["baseUrl"] = baseUrl,
            ["key"] = key is { Length: > 0 } ? Convert.ToBase64String(ProtectSecret(key, 1)) : "",
            ["models"] = models.Select(model => new Dictionary<string, object>
            {
                ["id"] = model.Id, ["name"] = model.Name, ["input"] = model.Input ?? new[] { "text" }
            }).ToArray()
        }), ct);

    public Task<Status> RemoveCustomProvider(SecureString password, CancellationToken ct) =>
        Send<Status>(HttpMethod.Delete, "provider/custom", JsonBody(new Dictionary<string, object>
        {
            ["password"] = Convert.ToBase64String(Protect(password))
        }), ct);

    public Task<KeyTestResult> TestCustomProvider(CancellationToken ct) =>
        Send<KeyTestResult>(HttpMethod.Post, "provider/custom/test", JsonBody(new Dictionary<string, object>()), ct);

    /// <summary>Candidate models of a custom provider, from the typed credentials or the saved ones.</summary>
    public Task<CustomModelList> CustomModels(string? baseUrl, SecureString? key, CancellationToken ct)
    {
        var payload = new Dictionary<string, object>();
        if (key is { Length: > 0 })
        {
            payload["baseUrl"] = baseUrl ?? "";
            payload["key"] = Convert.ToBase64String(ProtectSecret(key, 1));
        }
        else if (!string.IsNullOrWhiteSpace(baseUrl)) payload["baseUrl"] = baseUrl;
        return Send<CustomModelList>(HttpMethod.Post, "provider/custom/models", JsonBody(payload), ct);
    }

    public Task<Status> SelectProvider(string provider, CancellationToken ct) =>
        Send<Status>(HttpMethod.Post, "provider/select", JsonBody(new Dictionary<string, object>
        {
            ["provider"] = provider
        }), ct);

    private static ByteArrayContent JsonBody(object payload) =>
        new(JsonSerializer.SerializeToUtf8Bytes(payload)) { Headers = { ContentType = new("application/json") } };

    /// <summary>JSON request for the independent Studio endpoints (session/turn/notebook/export).</summary>
    internal Task<T> StudioSend<T>(HttpMethod method, string path, object? payload, CancellationToken ct)
        where T : class => Send<T>(method, path, payload is null ? null : JsonBody(payload), ct);

    private async Task<AuthState> Authenticate(string path, SecureString password, CancellationToken ct, string mode)
    {
        var envelope = Protect(password);
        try
        {
            var session = await Send<AuthSession>(HttpMethod.Post, path, new ByteArrayContent(envelope), ct);
            if ((mode == "auto" ? false : session.Offline != (mode == "offline")) ||
                (mode is "offline" or "enable" or "auto" && session.OfflineExpiresAt == null))
                throw new ServiceError("本地服务未确认登录方式，请更新后重试。");
            DateTimeOffset? until = session.OfflineExpiresAt is long seconds
                ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            var root = DataRoot;
            if (session.Username is not ("teacher" or "student"))
            {
                if (session.Profile is not { Length: 32 } profile || !profile.All(char.IsAsciiHexDigit))
                    throw new ServiceError("本地服务返回的账户目录无效。");
                root = Path.Combine(root, "profiles", profile);
            }
            http.DefaultRequestHeaders.Remove("X-FinEdu-Auth");
            http.DefaultRequestHeaders.Add("X-FinEdu-Auth", session.Token);
            authLost = false;
            GrantedUntil = until;
            OfflineUntil = session.Offline ? until : null;
            RemoteSharing = session.RemoteSharing && !session.Offline;
            AccountRoot = root;
            Username = session.Username;
            LastInference = null;
            Engine = "auto";
            try
            {
                var saved = File.Exists(EnginePath) ? File.ReadAllText(EnginePath).Trim() : null;
                if (saved is "cpu" or "cuda" or "vulkan") Engine = saved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new AuthState(true, true, false);
        }
        finally { CryptographicOperations.ZeroMemory(envelope); }
    }

    public async Task Logout(CancellationToken ct)
    {
        await Send<LoggedOut>(HttpMethod.Delete, "auth/logout", null, ct);
        http.DefaultRequestHeaders.Remove("X-FinEdu-Auth");
        Username = null;
        OfflineUntil = GrantedUntil = null;
        RemoteSharing = false;
        AccountRoot = DataRoot;
    }

    /// <summary>Copies the UTF-16 code units out of a SecureString; the caller wipes the array.</summary>
    private static byte[] ToBytes(SecureString secret)
    {
        var bytes = new byte[secret.Length * 2];
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(secret);
        try { for (int i = 0; i < bytes.Length; i++) bytes[i] = Marshal.ReadByte(ptr, i); }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
        return bytes;
    }

    /// <summary>Wraps a secret with DPAPI (CurrentUser) so it never crosses the loopback socket in the clear.</summary>
    private static byte[] Protect(SecureString secret)
    {
        var plain = ToBytes(secret);
        try { return ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>
    /// Wraps an API key with DPAPI. Passwords travel as UTF-16LE, but the backend expects key bytes
    /// to be 8–512 printable ASCII bytes, so the SecureString is narrowed character by character
    /// without ever creating a managed string. Intermediate buffers are wiped immediately.
    /// </summary>
    internal static byte[] ProtectKey(SecureString key) => ProtectSecret(key, 8);

    /// <summary>
    /// Same envelope as <see cref="ProtectKey"/>, with a caller-chosen minimum length: a custom
    /// provider key may be shorter than a DeepSeek key.
    /// </summary>
    internal static byte[] ProtectSecret(SecureString key, int minLength)
    {
        if (key.Length < minLength || key.Length > 512) throw new ServiceError("密钥格式不正确，请检查后重试。");
        var raw = ToBytes(key);
        var ascii = new byte[key.Length];
        try
        {
            for (var i = 0; i < ascii.Length; i++)
            {
                var lo = raw[i * 2];
                if (raw[i * 2 + 1] != 0 || lo is < 33 or > 126)
                    throw new ServiceError("密钥格式不正确，请检查后重试。");
                ascii[i] = lo;
            }
            return ProtectedData.Protect(ascii, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            CryptographicOperations.ZeroMemory(ascii);
        }
    }

    internal static bool PasswordsMatch(SecureString left, SecureString right)
    {
        if (left.Length != right.Length) return false;
        var a = ToBytes(left);
        var b = ToBytes(right);
        try { return CryptographicOperations.FixedTimeEquals(a, b); }
        finally { CryptographicOperations.ZeroMemory(a); CryptographicOperations.ZeroMemory(b); }
    }

    private async Task<T> Send<T>(HttpMethod method, string path, HttpContent? body, CancellationToken ct) where T : class
    {
        if (origin == null) throw new ServiceError("本地服务尚未启动。");
        using var request = new HttpRequestMessage(method, new Uri(origin!, path)) { Content = body };
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        // A wrong password on /auth/login is an ordinary 401; anywhere else it means the token is gone.
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // Changing or removing a key re-checks the current password with 401. Only the
            // middleware's "not signed in" detail means the session itself was lost.
            if ((path == "key" || path.StartsWith("provider/", StringComparison.Ordinal))
                && method != HttpMethod.Get)
            {
                var keyDenied = await ReadDetail(response, ct).ConfigureAwait(false);
                if (keyDenied is not null && keyDenied != "请先登录。") throw new ServiceError(keyDenied);
            }
            if (!path.StartsWith("auth/login", StringComparison.Ordinal))
            {
                if (request.Headers.TryGetValues("X-FinEdu-Auth", out var sent) &&
                    http.DefaultRequestHeaders.TryGetValues("X-FinEdu-Auth", out var active) && sent.SequenceEqual(active))
                    authLost = true;
                throw new AuthRequired("登录已失效，请点击左下角账户重新登录。");
            }
        }
        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadDetail(response, ct).ConfigureAwait(false)
                ?? $"本地服务错误（{(int)response.StatusCode}）。";
            throw new ServiceError(message, (int)response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false) ?? throw new ServiceError("本地服务响应为空。");
    }

    private static async Task<string?> ReadDetail(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            if (problem.ValueKind == JsonValueKind.Object
                && problem.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String)
                return detail.GetString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return null;
    }

    private sealed record ModelList(ModelInfo[] Models);
    private sealed record RegistrationResult(string Username);
    private sealed record LoggedOut(bool Authenticated);

    private void StopChild(int graceMs)
    {
        var process = Interlocked.Exchange(ref child, null);
        if (process == null) return;
        try { process.StandardInput.Close(); } catch { }
        try
        {
            // EOF is the normal handshake; force-kill only when the child or its launcher hangs.
            if (!process.HasExited && !process.WaitForExit(graceMs))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(1000);
            }
        }
        catch { }
        process.Dispose();
    }

    /// <summary>Stops the child and forgets the session; the next StartAsync negotiates a new one.</summary>
    public void Stop()
    {
        http.DefaultRequestHeaders.Remove("X-FinEdu-Auth");
        http.DefaultRequestHeaders.Remove("X-FinEdu-Session");
        origin = null;
        authLost = false;
        Username = null;
        OfflineUntil = GrantedUntil = null;
        RemoteSharing = false;
        AccountRoot = DataRoot;
        StopChild(1500);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
        StopChild(1500);
    }
}
