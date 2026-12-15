using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinEduApp;

internal record Status(bool Configured, bool Remembered, bool LoadError);
internal record ModelInfo(string Id, string Name, string[] Levels, string? DefaultLevel, int? Limit, int? ContextWindow);
internal record JobInfo(string Id, string State, string Answer, string Error);
internal sealed record ChatTurn(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);
internal class ServiceError(string message) : Exception(message) { }

internal sealed class Backend : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(12) };
    private Process? child;
    private Uri? origin;
    private volatile bool disposed;

    /// <summary>Raised on a worker thread when the backend process exits unexpectedly.</summary>
    public event Action? Exited;

    public async Task<Status> StartAsync(CancellationToken ct)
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
                return await Send<Status>(HttpMethod.Get, "status", null, startup.Token);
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
        IReadOnlyList<ChatTurn>? history = null)
    {
        // `history` is the already-completed turns of a tutor conversation, oldest first; it is
        // omitted entirely for one-shot tasks so their request body stays unchanged.
        object payload = history is { Count: > 0 }
            ? new { mode, prompt, model, effort, history }
            : new { mode, prompt, model, effort };
        return Send<JobInfo>(HttpMethod.Post, "jobs", new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload))
        { Headers = { ContentType = new("application/json") } }, ct);
    }
    public async Task<ModelInfo[]> Models(CancellationToken ct) =>
        (await Send<ModelList>(HttpMethod.Get, "models", null, ct)).Models;
    public Task<JobInfo> Poll(string id, CancellationToken ct) => Send<JobInfo>(HttpMethod.Get, $"jobs/{id}", null, ct);
    public Task<JobInfo> Cancel(string id, CancellationToken ct) => Send<JobInfo>(HttpMethod.Delete, $"jobs/{id}", null, ct);
    public Task<Status> Forget(CancellationToken ct) => Send<Status>(HttpMethod.Delete, "credential", null, ct);

    public async Task<Status> Configure(SecureString secret, bool remember, CancellationToken ct)
    {
        // Avoid PasswordBox.Password and immutable managed strings for the API key.
        var bytes = new byte[secret.Length];
        byte[] envelope;
        try
        {
            var ptr = Marshal.SecureStringToGlobalAllocUnicode(secret);
            try
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    short c = Marshal.ReadInt16(ptr, 2 * i);
                    if (c is < 33 or > 126) throw new ServiceError("密钥不能包含空格或非英文字符。");
                    bytes[i] = (byte)c;
                }
            }
            finally { Marshal.ZeroFreeGlobalAllocUnicode(ptr); }
            envelope = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return await Send<Status>(HttpMethod.Put, $"credential?remember={remember}", new ByteArrayContent(envelope), ct);
    }

    private async Task<T> Send<T>(HttpMethod method, string path, HttpContent? body, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(origin!, path)) { Content = body };
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var message = $"本地服务错误（{(int)response.StatusCode}）。";
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                if (problem.ValueKind == JsonValueKind.Object
                    && problem.TryGetProperty("detail", out var detail)
                    && detail.ValueKind == JsonValueKind.String)
                    message = detail.GetString() ?? message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            throw new ServiceError(message);
        }
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false) ?? throw new ServiceError("本地服务响应为空。");
    }

    private sealed record ModelList(ModelInfo[] Models);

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

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
        StopChild(1500);
    }
}
