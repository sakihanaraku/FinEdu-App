using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FinEduApp;

/// <summary>One choice for the mastery dropdowns.</summary>
internal sealed class MasteryChoice
{
    public string Value { get; }
    public string Label { get; }
    public MasteryChoice(string value, string label)
    {
        Value = value;
        Label = label;
    }
    public override string ToString() => Label;
}

/// <summary>Small helpers shared by the in-window notebook views (validation, labels, safe error text, image decoding).</summary>
internal static class NotebookShared
{
    public const int MaxBlocks = 40;
    public const int MaxTextLength = 20000;
    public const int MaxNoteLength = 2000;
    public const int MaxMetaLength = 40;
    public const int MaxTagNameLength = 20;
    public const int MaxImageNameLength = 120;
    public const int MaxImageBytes = 6 * 1024 * 1024;

    public static readonly IReadOnlyList<MasteryChoice> MasteryChoices = new List<MasteryChoice>
    {
        new("unfamiliar", "不熟"),
        new("fuzzy", "模糊"),
        new("understood", "懂了"),
        new("unmarked", "未标记"),
    };

    public static string MasteryLabel(string? value)
    {
        foreach (var choice in MasteryChoices)
        {
            if (choice.Value == value) return choice.Label;
        }
        return "未标记";
    }

    public static SolidColorBrush Brush(string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Safe Chinese message for the UI: server-provided messages pass through; transport errors get a fixed hint.</summary>
    public static string ErrorText(Exception ex, string fallback)
    {
        switch (ex)
        {
            case AuthRequired auth:
                return string.IsNullOrWhiteSpace(auth.Message) ? "登录已失效，请重新登录后再试。" : auth.Message;
            case ServiceError service:
                return string.IsNullOrWhiteSpace(service.Message) ? fallback : service.Message;
            case StudioRuleException rule:
                return string.IsNullOrWhiteSpace(rule.Message) ? fallback : rule.Message;
            case OperationCanceledException:
                return "请求超时，请稍后重试。";
            case HttpRequestException:
                return "无法连接本地服务，请稍后重试。";
            case IOException:
                return "读取本地文件失败，请稍后重试。";
            default:
                return fallback;
        }
    }

    public static string FormatTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim();
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return text.Length > 32 ? text[..32] : text;
    }

    public static string QuestionSummary(string? question, int max = 60)
        => string.IsNullOrWhiteSpace(question) ? "" : StudioExcerpt.SingleLine(question, max);

    /// <summary>Returns null when valid, otherwise a Chinese message. Input is trimmed before validation.</summary>
    public static string? ValidateTagName(string? raw)
    {
        var name = (raw ?? "").Trim();
        if (name.Length == 0) return "标签名不能为空。";
        if (name.Length > MaxTagNameLength) return "标签名不能超过 20 个字符。";
        return null;
    }

    /// <summary>Validates a file name (never a path) for the image asset rules: non-empty, &lt;= 120 chars, no path components.</summary>
    public static string? ValidateImageName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "图片文件名不能为空。";
        var name = fileName.Trim();
        if (name.Length > MaxImageNameLength) return "图片文件名不能超过 120 个字符。";
        if (name == "." || name == "..") return "图片文件名无效。";
        if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "图片文件名包含非法字符。";
        return null;
    }

    public static string? ImageMime(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => null,
        };
    }

    /// <summary>Decodes image bytes for preview/display, bounding the decoded size for very large photos.</summary>
    public static BitmapSource DecodeImage(byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0) throw new InvalidDataException("图片数据为空。");
        int width;
        int height;
        using (var probe = new MemoryStream(bytes))
        {
            var decoder = BitmapDecoder.Create(probe, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("图片数据无效。");
            var frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
        }
        if (width <= 0 || height <= 0) throw new InvalidDataException("图片尺寸无效。");

        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (width > 1400) bitmap.DecodePixelWidth = 1400;
        else if (height > 1400) bitmap.DecodePixelHeight = 1400;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
