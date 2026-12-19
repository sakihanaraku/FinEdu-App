using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace FinEduApp;

// Only linked into this test executable. No network, stored account or production server.
internal sealed partial class Backend
{
    internal Backend(HttpMessageHandler handler)
    {
        http.Dispose();
        http = new HttpClient(handler);
        origin = new Uri("http://127.0.0.1:12345/");
        Username = "student";
        http.DefaultRequestHeaders.Add("X-FinEdu-Session", "test-session");
        http.DefaultRequestHeaders.Add("X-FinEdu-Auth", "test-account");
    }
}

internal sealed class SharingChecks : HttpMessageHandler
{
    private byte[] file = [];
    private int offset;
    private int restarts, tickets;
    private HttpStatusCode completion = HttpStatusCode.NoContent;
    private string Hash => Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("Sharing contract mismatch");
    }

    private static async Task MustFail(Task operation)
    {
        try { await operation; }
        catch (ServiceError) { return; }
        throw new InvalidOperationException("Accepted invalid sharing operation");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Check(request.Headers.GetValues("X-FinEdu-Session").Single() == "test-session");
        Check(request.Headers.GetValues("X-FinEdu-Auth").Single() == "test-account");
        var uri = request.RequestUri!;
        Check(uri.IsLoopback);
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/sharing/v1/resources/doc_1/content")
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };
        Check(request.Method == HttpMethod.Post);
        var content = request.Content!;
        var body = await content.ReadAsByteArrayAsync(ct);
        Check(content.Headers.ContentLength == body.Length && body.Length <= 200000);
        if (uri.AbsolutePath == "/sharing/v1/uploads")
        {
            tickets++;
            using var doc = JsonDocument.Parse(body);
            var meta = doc.RootElement;
            Check(meta.EnumerateObject().Count() == 6 && meta.GetProperty("fileName").GetString() == "example.txt");
            Check(meta.GetProperty("size").GetInt32() == file.Length && meta.GetProperty("sha256").GetString() == Hash);
            offset = 0;
            return new(HttpStatusCode.Created) { Content = new StringContent("""{"uploadId":"up_1"}""") };
        }
        if (uri.AbsolutePath == "/sharing/v1/uploads/up_1/complete")
        {
            Check(offset == file.Length && body.Length == 0);
            if (restarts > 0)
            {
                restarts--;
                var rejected = new HttpResponseMessage(HttpStatusCode.Conflict);
                rejected.Headers.Add("X-FinEdu-Restart-Upload", "1");
                return rejected;
            }
            return new(completion);
        }
        Check(uri.AbsolutePath == $"/sharing/v1/uploads/up_1/parts/{offset / 192000}");
        Check(content.Headers.ContentType?.MediaType == "application/octet-stream");
        Check(body.Length == Math.Min(file.Length - offset, 192000) && body.AsSpan().SequenceEqual(file.AsSpan(offset, body.Length)));
        offset += body.Length;
        return new(HttpStatusCode.NoContent);
    }

    internal static async Task Run()
    {
        var mock = new SharingChecks();
        using var service = new Backend(mock);
        Task Publish() => service.Publish("document", "example", "", "example.txt", mock.file, default);
        Check(!Backend.AllowedFile("skill", "script.exe") && !Backend.AllowedFile("document", "../test.pdf"));
        Check(Backend.AllowedFile("skill", "SKILL.md") && !Backend.AllowedFile("skill", "archive.zip"));
        await MustFail(Publish());
        foreach (var size in new[] { 3, 192000, 192001, Backend.ShareLimit })
        {
            mock.file = RandomNumberGenerator.GetBytes(size);
            await Publish();
            Check(mock.offset == size);
            var item = new SharedResource("doc_1", "document", "example", "", "example.txt", size,
                mock.Hash, "student", "student", DateTimeOffset.UtcNow, true);
            Check((await service.Download(item, default)).SequenceEqual(mock.file));
            if (size != 3) continue;
            await MustFail(service.Download(item with { Size = 2 }, default));
            await MustFail(service.Download(item with { Size = 4 }, default));
            mock.file[0] ^= 1;
            await MustFail(service.Download(item, default));
        }
        mock.file = [1];
        var before = mock.tickets;
        mock.restarts = 1;
        await Publish();
        Check(mock.tickets == before + 2);
        mock.restarts = 2;
        await MustFail(Publish());
        Check(mock.tickets == before + 4);
        mock.completion = HttpStatusCode.Conflict;
        await MustFail(Publish());
        Check(mock.tickets == before + 5);
        mock.completion = HttpStatusCode.Accepted;
        await MustFail(Publish());
        Check(!service.AuthLost);
        mock.completion = HttpStatusCode.Unauthorized;
        await MustFail(Publish());
        Check(service.AuthLost);
        Console.WriteLine("Sharing transport checks passed.");
    }
}
