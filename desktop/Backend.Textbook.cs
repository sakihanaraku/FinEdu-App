using System.Net.Http;

namespace FinEduApp;

internal sealed partial class Backend
{
    private static string TextbookPath(string id, string tail = "")
    {
        var path = "textbook/projects/" + Uri.EscapeDataString(id);
        return tail.Length == 0 ? path : path + "/" + tail;
    }

    internal async Task<TextbookProject[]> TextbookProjects(CancellationToken ct)
    {
        var list = await Send<TextbookProjectList>(HttpMethod.Get, "textbook/projects", null, ct);
        return list.Projects ?? [];
    }

    internal Task<TextbookProject> TextbookProject(string id, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Get, TextbookPath(id), null, ct);

    internal Task<TextbookProject> TextbookCreate(string title, string subject, string audience, string requirements, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, "textbook/projects", JsonBody(new Dictionary<string, object>
        {
            ["title"] = title, ["subject"] = subject, ["audience"] = audience, ["requirements"] = requirements,
        }), ct);

    internal Task<TextbookProject> TextbookUpload(string id, string name, byte[] bytes, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, "materials"), JsonBody(new Dictionary<string, object>
        {
            ["name"] = name, ["data"] = Convert.ToBase64String(bytes),
        }), ct);

    internal Task<TextbookProject> TextbookStartStage(string id, string stage, string model, string effort, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, $"stages/{Uri.EscapeDataString(stage)}/start"),
            JsonBody(new Dictionary<string, object> { ["model"] = model, ["effort"] = effort }), ct);

    internal Task<TextbookProject> TextbookDecideStage(string id, string stage, string decision, string note, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, $"stages/{Uri.EscapeDataString(stage)}/decision"),
            JsonBody(new Dictionary<string, object> { ["decision"] = decision, ["note"] = note }), ct);

    internal Task<TextbookProject> TextbookStartChapters(string id, string model, string effort, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, "chapters/start"),
            JsonBody(new Dictionary<string, object> { ["model"] = model, ["effort"] = effort }), ct);

    internal Task<TextbookProject> TextbookStartChapter(string id, string chapterId, string model, string effort, string feedback, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, $"chapters/{Uri.EscapeDataString(chapterId)}/start"),
            JsonBody(new Dictionary<string, object> { ["model"] = model, ["effort"] = effort, ["feedback"] = feedback }), ct);

    internal Task<TextbookProject> TextbookDecideChapter(string id, string chapterId, string decision, string note, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, $"chapters/{Uri.EscapeDataString(chapterId)}/decision"),
            JsonBody(new Dictionary<string, object> { ["decision"] = decision, ["note"] = note }), ct);

    internal Task<TextbookProject> TextbookExport(string id, CancellationToken ct) =>
        Send<TextbookProject>(HttpMethod.Post, TextbookPath(id, "export"), JsonBody(new Dictionary<string, object>()), ct);
}
