using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FinEduApp;

internal enum MultimodalKind { Image, File }

/// <summary>Availability of each attachment kind for the current session and selected model.</summary>
internal sealed record MultimodalAvailability(bool Images, bool Files, string ImageReason, string FileReason,
    string Notice, bool Offline);

/// <summary>
/// Desktop-side multimodal seam. The online implementation forwards uploads to the local backend,
/// which validates the file, stores it in memory and lets the API decide via its model metadata.
/// Offline mode uses <see cref="OfflineLocalMultimodalGateway"/>; a future offline local LLM
/// adapter only needs to implement this interface and be returned by <see cref="MainWindow.Multimodal"/>.
/// </summary>
internal interface IMultimodalGateway
{
    MultimodalAvailability Availability(ModelInfo? model, bool signedIn);
    Task<AttachmentInfo> UploadAsync(Backend service, string name, byte[] data, MultimodalKind kind, CancellationToken ct);
}

internal sealed class ApiMultimodalGateway : IMultimodalGateway
{
    public MultimodalAvailability Availability(ModelInfo? model, bool signedIn)
    {
        if (!signedIn)
            return new(false, false, "请先登录。", "请先登录。", "请先登录。", false);
        if (model == null)
            return new(false, false, "请先配置密钥并加载模型。", "请先配置密钥并加载模型。",
                "请先配置密钥并加载模型。", false);
        var images = model.Capabilities?.Images == true;
        var files = model.Capabilities?.Files == true;
        var imageReason = images ? "" : "当前模型不支持图片输入（以 API 回报能力为准）。";
        var fileReason = files ? "" : "当前模型不支持文件上传（以 API 回报能力为准）。";
        var notice = !images && !files ? "当前模型未声明图片或文件输入能力。" : "";
        return new(images, files, imageReason, fileReason, notice, false);
    }

    public Task<AttachmentInfo> UploadAsync(Backend service, string name, byte[] data, MultimodalKind kind,
        CancellationToken ct) => service.UploadAttachment(name, data, ct);
}

/// <summary>
/// Offline placeholder: multimodal is disabled with an explicit reason and uploads are refused.
/// When an offline local model with vision/file support is added later, replace this gateway
/// (or extend it) without touching the composer, job submission or UI strings.
/// </summary>
internal sealed class OfflineLocalMultimodalGateway : IMultimodalGateway
{
    internal const string DisabledReason = "离线状态下不可用多模态。";

    public MultimodalAvailability Availability(ModelInfo? model, bool signedIn) =>
        new(false, false, DisabledReason, DisabledReason, DisabledReason, true);

    public Task<AttachmentInfo> UploadAsync(Backend service, string name, byte[] data, MultimodalKind kind,
        CancellationToken ct) => throw new ServiceError(DisabledReason);
}

/// <summary>A local attachment selected in the composer, before/after upload to the backend.</summary>
internal sealed class PendingAttachment : INotifyPropertyChanged
{
    private string? remoteId;

    internal PendingAttachment(string name, MultimodalKind kind, byte[] data)
    {
        Name = name;
        Kind = kind;
        Data = data;
    }

    // WPF bindings only see public properties; the chip template binds Glyph/Name/Detail/Summary/RemoveName.
    public string Name { get; }
    internal MultimodalKind Kind { get; }
    internal byte[] Data { get; }
    internal long Size => Data.LongLength;
    internal string? RemoteId
    {
        get => remoteId;
        set { if (remoteId == value) return; remoteId = value; Changed(nameof(Detail)); }
    }
    public string Glyph => Kind == MultimodalKind.Image ? "\uE91B" : "\uE8A5";
    public string KindLabel => Kind == MultimodalKind.Image ? "图片" : "文件";
    public string Detail => $"{KindLabel} · {FormatSize(Size)}";
    public string Summary => $"{KindLabel}：{Name}";
    public string RemoveName => $"移除附件 {Name}";

    private static string FormatSize(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new(name));
}
