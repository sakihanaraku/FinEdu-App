using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace FinEduApp;

internal record Status(bool Configured, bool Remembered, bool LoadError, string Model);
internal record JobInfo(string Id, string State, string Answer, string Error);
internal class ServiceError(string message) : Exception(message) { }

internal sealed class Backend : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(12) };
    private Process? child;

    public async Task<Status> StartAsync(CancellationToken ct)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "backend", "__main__.py")))
            dir = dir.Parent;
        if (dir == null) throw new ServiceError("未找到项目中的 Python 后端。");
        var python = Path.Combine(dir.FullName, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python)) throw new ServiceError("请先运行项目根目录的启动脚本，安装 Python 依赖。");
        child = Process.Start(new ProcessStartInfo(python, "-E -s -m backend")
        {
            WorkingDirectory = dir.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new ServiceError("无法启动本地服务。");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(25));
        var line = await child.StandardOutput.ReadLineAsync(startup.Token);
        if (line == null) throw new ServiceError("后端启动失败，请检查 Python 依赖。");
        using var hello = JsonDocument.Parse(line);
        var port = hello.RootElement.GetProperty("port").GetInt32();
        http.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        http.DefaultRequestHeaders.Add("X-FinEdu-Session", hello.RootElement.GetProperty("session").GetString());
        return await Send<Status>(HttpMethod.Get, "status", null, startup.Token);
    }

    public Task<JobInfo> Submit(string mode, string prompt, CancellationToken ct) =>
        Send<JobInfo>(HttpMethod.Post, "jobs", new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { mode, prompt }))
        { Headers = { ContentType = new("application/json") } }, ct);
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
        using var request = new HttpRequestMessage(method, path) { Content = body };
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            throw new ServiceError(problem.GetProperty("detail").GetString() ?? "操作失败。");
        }
        return await response.Content.ReadFromJsonAsync<T>(ct).ConfigureAwait(false) ?? throw new ServiceError("本地服务响应为空。");
    }

    public void Dispose()
    {
        http.Dispose();
        if (child == null) return;
        child.StandardInput.Close(); // EOF tells the child to drain and exit, even after a parent crash.
        child.Dispose();
    }
}
