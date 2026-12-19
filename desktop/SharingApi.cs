using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace FinEduApp;

internal sealed record SharedResource(string Id, string Kind, string Title, string Description, string FileName,
    int Size, string Sha256, string Author, string Role, DateTimeOffset CreatedAt, bool Mine)
{
    public string Category => Kind == "skill" ? "技能" : "文档";
    public string Icon => Kind == "skill" ? "\uE945" : "\uE8A5";
    public string Byline => $"{Author} · {(Role == "teacher" ? "教师" : "学生")}    /    {CreatedAt.LocalDateTime:yyyy-MM-dd}    /    {Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant()} · {Math.Ceiling(Size / 1024d):N0} KB";
    internal bool ReadOnly { get; init; }
    public Visibility OwnerActions => Mine && !ReadOnly ? Visibility.Visible : Visibility.Collapsed;
}

internal sealed record SharedPage(SharedResource[] Items, string? NextCursor);

internal interface ISharingService
{
    Task<SharedPage> Browse(string kind, string query, bool mine, string? cursor, CancellationToken ct);
    Task Publish(string kind, string title, string description, string fileName, byte[] data, CancellationToken ct);
    Task<byte[]> Download(SharedResource item, CancellationToken ct);
    Task Withdraw(string id, CancellationToken ct);
}

internal sealed partial class Backend : ISharingService
{
    internal const int ShareLimit = 20 * 1024 * 1024;
    private const int PartSize = 192_000;
    private static readonly JsonSerializerOptions ShareJson = new(JsonSerializerDefaults.Web);
    private sealed record UploadTicket(string UploadId);
    private sealed class RestartUpload() : ServiceError("上传授权已过期，请重新发布。");

    internal static bool AllowedFile(string kind, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            Regex.IsMatch(name, @"^(CON|NUL|PRN|AUX|COM\d|LPT\d)\s*\.", RegexOptions.IgnoreCase)) return false;
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return kind == "skill" ? ext == ".md" : kind == "document" &&
            ext is ".md" or ".txt" or ".pdf" or ".docx" or ".pptx" or ".xlsx";
    }

    private static string CheckedId(string id) => id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,80}\z")
        ? id : throw new ServiceError("共享服务返回了无效的资源编号。");

    // Only the existing authenticated loopback client can issue sharing requests. No server-supplied URLs.
    private async Task<byte[]> ShareRequest(HttpMethod method, string route, CancellationToken ct,
        HttpContent? content = null, HttpStatusCode expected = HttpStatusCode.OK, int limit = 256 * 1024,
        string? uploadSession = null)
    {
        if (origin == null || Username == null || AuthLost) throw new AuthRequired("请点击左下角账户重新登录。");
        using var request = new HttpRequestMessage(method, new Uri(origin, "sharing/v1/" + route)) { Content = content };
        if (uploadSession != null)
        {
            if (!http.DefaultRequestHeaders.TryGetValues("X-FinEdu-Auth", out var current) ||
                current.SingleOrDefault() != uploadSession)
                throw new ServiceError("账户已更换，上传已停止。");
            request.Headers.Add("X-FinEdu-Auth", uploadSession);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        ct.ThrowIfCancellationRequested();
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (request.Headers.TryGetValues("X-FinEdu-Auth", out var sent) &&
                http.DefaultRequestHeaders.TryGetValues("X-FinEdu-Auth", out var active) && sent.SequenceEqual(active))
                authLost = true;
            throw new AuthRequired("登录已失效，请点击左下角账户重新登录。");
        }
        if (uploadSession != null && response.StatusCode == HttpStatusCode.Conflict &&
            response.Headers.TryGetValues("X-FinEdu-Restart-Upload", out var restart) && restart.Contains("1"))
            throw new RestartUpload();
        if (response.StatusCode != expected)
            throw new ServiceError(response.StatusCode switch
            {
                HttpStatusCode.Forbidden => "当前账户没有执行此操作的权限。",
                HttpStatusCode.NotFound when route.StartsWith("resources?", StringComparison.Ordinal) => "共享服务尚未接入",
                HttpStatusCode.NotImplemented => "共享服务尚未接入",
                HttpStatusCode.NotFound => "资源不存在或已撤回，请刷新列表。",
                HttpStatusCode.Conflict => "资源已变化，请刷新后重试。",
                HttpStatusCode.RequestEntityTooLarge => "文件超过服务端大小限制。",
                HttpStatusCode.UnprocessableEntity => "请检查资源信息或文件格式。",
                HttpStatusCode.TooManyRequests => "请求频繁，请稍后再试。",
                _ => $"共享服务暂不可用（{(int)response.StatusCode}）。"
            });
        if (expected == HttpStatusCode.NoContent) return [];
        if (response.Content.Headers.ContentLength > limit) throw new ServiceError("共享响应超出大小限制。");
        try { return await ReadShareResponse(response.Content, limit, deadline.Token); }
        catch (IOException) { throw new ServiceError("共享服务传输中断，请刷新重试。"); }
    }

    private static async Task<byte[]> ReadShareResponse(HttpContent content, int limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var block = new byte[64 * 1024];
        int count;
        while ((count = await stream.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + count > limit) throw new ServiceError("共享响应超出大小限制。");
            buffer.Write(block, 0, count);
        }
        return buffer.ToArray();
    }

    public async Task<SharedPage> Browse(string kind, string query, bool mine, string? cursor, CancellationToken ct)
    {
        var route = $"resources?limit=20&mine={(mine ? "true" : "false")}&q={Uri.EscapeDataString(query)}";
        if (kind.Length > 0) route += "&kind=" + Uri.EscapeDataString(kind);
        if (!string.IsNullOrEmpty(cursor)) route += "&cursor=" + Uri.EscapeDataString(cursor);
        var page = JsonSerializer.Deserialize<SharedPage>(await ShareRequest(HttpMethod.Get, route, ct), ShareJson);
        if (page?.Items is not { Length: <= 20 } || page.NextCursor?.Length > 512)
            throw new ServiceError("无法读取共享列表。");
        foreach (var item in page.Items)
        {
            if (item == null || !AllowedFile(item.Kind, item.FileName) || item.Size is <= 0 or > ShareLimit ||
                item.Title is not { Length: > 0 and <= 80 } || item.Description is not { Length: <= 500 } ||
                item.Author is not { Length: > 0 and <= 80 } || item.Role is not ("teacher" or "student") ||
                item.Sha256 == null || !Regex.IsMatch(item.Sha256, @"\A[0-9a-fA-F]{64}\z"))
                throw new ServiceError("共享资源信息不完整或文件格式不受支持。");
            CheckedId(item.Id);
        }
        return page;
    }

    public async Task Publish(string kind, string title, string description, string fileName, byte[] data, CancellationToken ct)
    {
        if (!AllowedFile(kind, fileName) || data.Length is <= 0 or > ShareLimit)
            throw new ServiceError("文件格式不支持、为空或超过 20 MB。");
        if (!http.DefaultRequestHeaders.TryGetValues("X-FinEdu-Auth", out var values) ||
            values.SingleOrDefault() is not string session)
            throw new AuthRequired("请点击左下角账户重新登录。");
        var meta = new { kind, title, description, fileName, size = data.Length, sha256 = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant() };
        var json = JsonSerializer.SerializeToUtf8Bytes(meta);
        try { await UploadOnce(json, data, session, ct); }
        catch (RestartUpload)
        {
            // Only a definite rejection before commit warrants one replay with a fresh ticket.
            ct.ThrowIfCancellationRequested();
            await UploadOnce(json, data, session, ct);
        }
    }

    private async Task UploadOnce(byte[] json, byte[] data, string session, CancellationToken ct)
    {
        var payload = new ByteArrayContent(json)
            { Headers = { ContentType = new("application/json") } };
        var ticket = JsonSerializer.Deserialize<UploadTicket>(
            await ShareRequest(HttpMethod.Post, "uploads", ct, payload, HttpStatusCode.Created, uploadSession: session), ShareJson);
        var path = "uploads/" + CheckedId(ticket?.UploadId ?? "");
        for (int offset = 0; offset < data.Length; offset += PartSize)
        {
            ct.ThrowIfCancellationRequested();
            var part = new ByteArrayContent(data, offset, Math.Min(PartSize, data.Length - offset))
                { Headers = { ContentType = new("application/octet-stream") } };
            await ShareRequest(HttpMethod.Post, $"{path}/parts/{offset / PartSize}", ct, part, HttpStatusCode.NoContent, uploadSession: session);
        }
        await ShareRequest(HttpMethod.Post, path + "/complete", ct, new ByteArrayContent([]), HttpStatusCode.NoContent, uploadSession: session);
    }

    public async Task<byte[]> Download(SharedResource item, CancellationToken ct)
    {
        var data = await ShareRequest(HttpMethod.Get, $"resources/{CheckedId(item.Id)}/content", ct, limit: item.Size);
        if (data.Length != item.Size || !Convert.ToHexString(SHA256.HashData(data)).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ServiceError("文件校验未通过，未保存。请刷新后重试。");
        return data;
    }

    public async Task Withdraw(string id, CancellationToken ct) =>
        await ShareRequest(HttpMethod.Delete, "resources/" + CheckedId(id), ct, expected: HttpStatusCode.NoContent);
}
