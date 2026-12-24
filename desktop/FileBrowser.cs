using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Xml.Linq;

namespace FinEduApp;

/// <summary>One folder or file row shown in the right-side file drawer.</summary>
internal sealed class FileEntry
{
    private static readonly SolidColorBrush FolderBg = Freeze(231, 245, 241);
    private static readonly SolidColorBrush FolderFg = Freeze(0, 108, 99);
    private static readonly SolidColorBrush MdFg = Freeze(0, 108, 99);
    private static readonly SolidColorBrush DocBg = Freeze(232, 240, 254);
    private static readonly SolidColorBrush DocFg = Freeze(26, 86, 219);
    private static readonly SolidColorBrush ImageBg = Freeze(243, 232, 255);
    private static readonly SolidColorBrush ImageFg = Freeze(126, 34, 206);
    private static readonly SolidColorBrush PdfBg = Freeze(254, 226, 226);
    private static readonly SolidColorBrush PdfFg = Freeze(185, 28, 28);
    private static readonly SolidColorBrush SheetBg = Freeze(220, 252, 231);
    private static readonly SolidColorBrush SheetFg = Freeze(21, 128, 61);
    private static readonly SolidColorBrush SlideBg = Freeze(255, 237, 213);
    private static readonly SolidColorBrush SlideFg = Freeze(194, 65, 12);
    private static readonly SolidColorBrush DataBg = Freeze(254, 243, 199);
    private static readonly SolidColorBrush DataFg = Freeze(146, 64, 14);
    private static readonly SolidColorBrush NeutralBg = Freeze(238, 242, 244);
    private static readonly SolidColorBrush NeutralFg = Freeze(71, 85, 105);

    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public string RelativeFolder { get; init; } = "";
    public string Extension => IsFolder ? "" : Path.GetExtension(Name).ToLowerInvariant();

    public string BadgeText
    {
        get
        {
            if (IsFolder) return "\uE8B7";
            var ext = Extension.TrimStart('.').ToUpperInvariant();
            if (ext.Length == 0) return "FILE";
            return ext.Length > 4 ? ext[..4] : ext;
        }
    }

    public string BadgeFontFamily => IsFolder ? "Segoe MDL2 Assets" : "Segoe UI";
    public double BadgeFontSize => IsFolder ? 16 : 9.5;
    public string KindLabel => IsFolder ? "文件夹" : FileBrowser.KindLabel(Extension);
    public string SizeLabel => IsFolder ? "" : FileBrowser.FormatSize(Size);
    public string ModifiedLabel => Modified.ToString("yyyy-MM-dd HH:mm");
    public string RelativeTime => FileBrowser.RelativeTime(Modified);

    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (RelativeFolder.Length > 0) parts.Add(RelativeFolder);
            if (!IsFolder) parts.Add(KindLabel);
            parts.Add(RelativeTime);
            if (!IsFolder && SizeLabel.Length > 0) parts.Add(SizeLabel);
            return string.Join(" · ", parts);
        }
    }

    public Brush BadgeBackground
    {
        get
        {
            if (IsFolder) return FolderBg;
            return Extension switch
            {
                ".md" or ".markdown" => FolderBg,
                ".docx" or ".doc" => DocBg,
                ".xlsx" or ".xls" or ".csv" or ".tsv" => SheetBg,
                ".pptx" or ".ppt" => SlideBg,
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".svg" => ImageBg,
                ".pdf" => PdfBg,
                ".json" or ".xml" or ".yaml" or ".yml" or ".ini" or ".toml" or ".config" => DataBg,
                _ => NeutralBg,
            };
        }
    }

    public Brush BadgeForeground
    {
        get
        {
            if (IsFolder) return FolderFg;
            return Extension switch
            {
                ".md" or ".markdown" => MdFg,
                ".docx" or ".doc" => DocFg,
                ".xlsx" or ".xls" or ".csv" or ".tsv" => SheetFg,
                ".pptx" or ".ppt" => SlideFg,
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff" or ".svg" => ImageFg,
                ".pdf" => PdfFg,
                ".json" or ".xml" or ".yaml" or ".yml" or ".ini" or ".toml" or ".config" => DataFg,
                _ => NeutralFg,
            };
        }
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

internal enum FilePreviewKind { Markdown, Latex, Image, Office, Text, Pdf, Unsupported }

internal sealed class FilePreview
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public FilePreviewKind Kind { get; init; }
    public string KindLabel { get; init; } = "";
    public string MetaLabel { get; init; } = "";
    /// <summary>Markdown/plain text ready for MarkdownView rendering (LaTeX is converted first).</summary>
    public string Text { get; init; } = "";
    /// <summary>Original file text for the "源文" toggle (Markdown / LaTeX).</summary>
    public string SourceText { get; init; } = "";
    public byte[]? ImageBytes { get; init; }
    public string? Error { get; init; }
}

internal sealed record TerminalLaunch(string FileName, string Arguments);

/// <summary>
/// Local file exploration/preview/management service behind the right-side drawer.
/// Everything operates on the signed-in account's data directory or a folder the user
/// explicitly picked; deletions go through the Windows Recycle Bin.
/// </summary>
internal static class FileBrowser
{
    internal const string PreviewCacheFolder = "preview-cache";
    private const int TextPreviewLimit = 200_000;
    private const long ImagePreviewLimit = 24L * 1024 * 1024;

    internal static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".tif", ".tiff",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".json", ".log", ".xml", ".html", ".htm", ".cs", ".py", ".js", ".ts",
        ".css", ".yaml", ".yml", ".ini", ".toml", ".config", ".sql", ".sh", ".bat", ".ps1", ".svg",
    };

    public static string KindLabel(string extension) => extension switch
    {
        ".md" or ".markdown" or ".mdown" => "Markdown",
        ".tex" or ".latex" => "LaTeX",
        ".docx" or ".doc" => "Word 文档",
        ".xlsx" or ".xls" => "Excel 表格",
        ".pptx" or ".ppt" => "PowerPoint 演示文稿",
        ".csv" or ".tsv" => "表格文本",
        ".pdf" => "PDF",
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".svg" => "图片",
        ".json" => "JSON",
        ".txt" or ".log" => "文本",
        ".html" or ".htm" => "网页",
        ".zip" => "压缩包",
        "" => "文件",
        _ => extension.TrimStart('.').ToUpperInvariant() + " 文件",
    };

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB";
    }

    public static string RelativeTime(DateTime modified, DateTime? now = null)
    {
        var current = now ?? DateTime.Now;
        var delta = current - modified;
        if (delta.TotalSeconds < 60) return "刚刚";
        if (delta.TotalMinutes < 60) return $"{Math.Max(1, (int)delta.TotalMinutes)} 分钟前";
        if (delta.TotalHours < 24) return $"{Math.Max(1, (int)delta.TotalHours)} 小时前";
        if (delta.TotalDays < 2) return "昨天";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays} 天前";
        return modified.ToString("yyyy-MM-dd");
    }

    // ---------------------------------------------------------------- listing

    public static List<FileEntry> ListFolder(string folder, string? search = null, int maxResults = 300, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(folder);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("文件夹不存在或已被移除：" + full);
        var query = (search ?? "").Trim();
        var results = new List<FileEntry>();
        if (query.Length == 0)
        {
            foreach (var dir in SafeDirectories(full))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsHiddenCache(dir)) continue;
                results.Add(EntryFor(dir, isFolder: true, full));
            }
            foreach (var file in SafeFiles(full))
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(EntryFor(file, isFolder: false, full));
            }
            return results
                .OrderByDescending(e => e.IsFolder)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Recursive search within the current folder; skip our preview cache and unreadable branches.
        var pending = new Stack<string>();
        pending.Push(full);
        while (pending.Count > 0 && results.Count < maxResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            foreach (var sub in SafeDirectories(dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsHiddenCache(sub)) continue;
                var name = Path.GetFileName(sub);
                if (name.Contains(query, StringComparison.OrdinalIgnoreCase) || Relative(full, sub).Contains(query, StringComparison.OrdinalIgnoreCase))
                    results.Add(EntryFor(sub, isFolder: true, full));
                pending.Push(sub);
            }
            foreach (var file in SafeFiles(dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (name.Contains(query, StringComparison.OrdinalIgnoreCase) || Relative(full, file).Contains(query, StringComparison.OrdinalIgnoreCase))
                    results.Add(EntryFor(file, isFolder: false, full));
                if (results.Count >= maxResults) break;
            }
        }
        return results
            .OrderByDescending(e => e.IsFolder)
            .ThenBy(e => e.RelativeFolder.Length > 0 ? e.RelativeFolder : e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    public static List<FileEntry> RecentFiles(string root, int days = 30, int limit = 200, DateTime? now = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = Path.GetFullPath(root);
        if (!Directory.Exists(full)) return [];
        var cutoff = (now ?? DateTime.Now).AddDays(-Math.Max(1, days));
        var results = new List<FileEntry>();
        var pending = new Stack<string>();
        pending.Push(full);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            foreach (var sub in SafeDirectories(dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsHiddenCache(sub)) continue;
                pending.Push(sub);
            }
            foreach (var file in SafeFiles(dir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTime < cutoff) continue;
                    results.Add(EntryFor(file, isFolder: false, full, info.Length, info.LastWriteTime));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return results
            .OrderByDescending(e => e.Modified)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    private static FileEntry EntryFor(string path, bool isFolder, string root, long? size = null, DateTime? modified = null)
    {
        var info = new FileInfo(path);
        var stamp = modified ?? (isFolder ? Directory.GetLastWriteTime(path) : info.LastWriteTime);
        return new FileEntry
        {
            Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            FullPath = path,
            IsFolder = isFolder,
            Size = isFolder ? 0 : size ?? info.Length,
            Modified = stamp,
            RelativeFolder = Relative(root, isFolder ? Path.GetDirectoryName(path) ?? root : Path.GetDirectoryName(path) ?? root),
        };
    }

    private static string Relative(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path);
        if (rel == "." || rel.StartsWith("..", StringComparison.Ordinal)) return "";
        return rel.Replace('\\', '/');
    }

    private static bool IsHiddenCache(string directory) =>
        string.Equals(Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            PreviewCacheFolder, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SafeDirectories(string folder)
    {
        try { return Directory.EnumerateDirectories(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeFiles(string folder)
    {
        try { return Directory.EnumerateFiles(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // ---------------------------------------------------------------- preview

    public static FilePreview LoadPreview(string path, int maxChars = TextPreviewLimit)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("文件不存在或已被移除。", full);
        var info = new FileInfo(full);
        var ext = info.Extension.ToLowerInvariant();
        var meta = $"{KindLabel(ext)} · {FormatSize(info.Length)} · {info.LastWriteTime:yyyy-MM-dd HH:mm}";
        try
        {
            if (ext is ".md" or ".markdown" or ".mdown")
            {
                var text = ClipText(File.ReadAllText(full, Encoding.UTF8), maxChars);
                return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Markdown, KindLabel = "Markdown", MetaLabel = meta + " · 支持 LaTeX 公式", Text = text, SourceText = text };
            }
            if (ext is ".tex" or ".latex")
            {
                var raw = File.ReadAllText(full, Encoding.UTF8);
                var converted = LatexPreview.ToMarkdown(raw);
                return new FilePreview
                {
                    Path = full, Name = info.Name, Kind = FilePreviewKind.Latex, KindLabel = "LaTeX",
                    MetaLabel = meta + " · 支持公式渲染", Text = ClipText(converted, maxChars), SourceText = ClipText(raw, maxChars),
                };
            }
            if (ImageExtensions.Contains(ext))
            {
                if (info.Length > ImagePreviewLimit)
                    return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Unsupported, KindLabel = "图片", MetaLabel = meta, Error = "图片超过 24 MB，请用默认程序打开查看。" };
                return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Image, KindLabel = "图片", MetaLabel = meta, ImageBytes = File.ReadAllBytes(full) };
            }
            if (OfficePreview.IsModernOffice(ext) || ext is ".csv" or ".tsv")
            {
                try
                {
                    var markdown = OfficePreview.Render(full, out var summary);
                    return new FilePreview
                    {
                        Path = full, Name = info.Name, Kind = FilePreviewKind.Office,
                        KindLabel = OfficePreview.KindLabel(ext), MetaLabel = meta + " · " + summary, Text = markdown,
                    };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or NotSupportedException)
                {
                    return new FilePreview
                    {
                        Path = full, Name = info.Name, Kind = FilePreviewKind.Office,
                        KindLabel = OfficePreview.KindLabel(ext), MetaLabel = meta, Error = "无法解析此 Office 文档：" + ex.Message,
                    };
                }
            }
            if (OfficePreview.IsLegacyOffice(ext))
                return new FilePreview
                {
                    Path = full, Name = info.Name, Kind = FilePreviewKind.Office, KindLabel = OfficePreview.KindLabel(ext), MetaLabel = meta,
                    Error = "旧版 Office 二进制格式（.doc / .xls / .ppt）暂不支持内嵌预览，请点击「打开」用系统默认程序查看。",
                };
            if (ext == ".pdf")
                return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Pdf, KindLabel = "PDF", MetaLabel = meta };
            if (TextExtensions.Contains(ext))
                return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Text, KindLabel = KindLabel(ext), MetaLabel = meta, Text = ClipText(File.ReadAllText(full, Encoding.UTF8), maxChars) };
            return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Unsupported, KindLabel = KindLabel(ext), MetaLabel = meta };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
        {
            return new FilePreview { Path = full, Name = info.Name, Kind = FilePreviewKind.Unsupported, KindLabel = KindLabel(ext), MetaLabel = meta, Error = "无法读取预览：" + ex.Message };
        }
    }

    private static string ClipText(string text, int maxChars)
    {
        var clean = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        return clean.Length <= maxChars ? clean : clean[..maxChars] + "\n\n…（内容较长，预览已截断）";
    }

    // ---------------------------------------------------------------- file management

    public static void ValidateName(string name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) throw new ArgumentException("名称不能为空。");
        if (clean is "." or ".." || clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("名称包含不允许的字符。");
        if (clean.EndsWith('.') || clean.EndsWith(' '))
            throw new ArgumentException("名称不能以空格或句点结尾。");
        if (clean.Length > 120) throw new ArgumentException("名称过长（最多 120 个字符）。");
    }

    public static string CreateFolder(string parent, string name)
    {
        ValidateName(name);
        var full = Path.GetFullPath(parent);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("当前文件夹不存在。");
        var clean = name.Trim();
        var target = Path.Combine(full, clean);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("同名文件或文件夹已存在。");
        Directory.CreateDirectory(target);
        return target;
    }

    public static string Rename(string path, string newName)
    {
        ValidateName(newName);
        var clean = newName.Trim();
        var full = Path.GetFullPath(path);
        var isFolder = Directory.Exists(full);
        if (!isFolder && !File.Exists(full)) throw new FileNotFoundException("文件不存在或已被移除。", full);
        var dir = Path.GetDirectoryName(full) ?? throw new IOException("无法确定所在文件夹。");
        if (string.Equals(Path.GetFileName(full), clean, StringComparison.Ordinal)) return full;
        var target = Path.Combine(dir, clean);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("同名文件或文件夹已存在。");
        if (isFolder) Directory.Move(full, target);
        else File.Move(full, target);
        return target;
    }

    public static List<string> ImportFiles(string folder, IEnumerable<string> sources)
    {
        var full = Path.GetFullPath(folder);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("当前文件夹不存在。");
        var copied = new List<string>();
        foreach (var source in sources)
        {
            var src = Path.GetFullPath(source);
            if (!File.Exists(src)) continue;
            var target = UniqueTarget(full, Path.GetFileName(src));
            File.Copy(src, target);
            copied.Add(target);
        }
        return copied;
    }

    private static string UniqueTarget(string folder, string fileName)
    {
        var target = Path.Combine(folder, fileName);
        if (!File.Exists(target) && !Directory.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 10_000; i++)
        {
            target = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(target) && !Directory.Exists(target)) return target;
        }
        return Path.Combine(folder, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    /// <summary>Sends a file or folder to the Windows Recycle Bin. Returns a short status text.</summary>
    public static string Delete(string path, bool permanentFallback = false)
    {
        var full = Path.GetFullPath(path);
        var isFolder = Directory.Exists(full);
        if (!isFolder && !File.Exists(full)) throw new FileNotFoundException("文件不存在或已被移除。", full);
        var op = new ShFileOp
        {
            wFunc = 3, // FO_DELETE
            pFrom = full + "\0\0",
            fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400, // ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI
        };
        var recycleCode = -1;
        try
        {
            recycleCode = SHFileOperationW(ref op);
            if (recycleCode == 0 && op.fAnyOperationsAborted == 0)
            {
                for (var i = 0; i < 15 && (Directory.Exists(full) || File.Exists(full)); i++)
                    System.Threading.Thread.Sleep(30);
                if (!Directory.Exists(full) && !File.Exists(full)) return "已移到回收站";
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

        if (!permanentFallback)
            throw new IOException($"无法移到回收站（错误码 {recycleCode}，文件可能正被占用或位于不受支持的路径）。");
        try
        {
            if (isFolder) Directory.Delete(full, recursive: true);
            else File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            throw new IOException($"无法删除「{name}」：{ex.Message}", ex);
        }
        return "已删除";
    }

    // ---------------------------------------------------------------- launching helpers

    public static TerminalLaunch TerminalSpec(string folder)
    {
        var full = Path.GetFullPath(folder);
        var wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (File.Exists(wt))
            return new TerminalLaunch(wt, $"-d \"{full}\"");
        var escaped = full.Replace("'", "''");
        return new TerminalLaunch("powershell.exe", $"-NoExit -Command \"Set-Location -LiteralPath '{escaped}'\"");
    }

    public static string RevealArguments(string path)
    {
        var full = Path.GetFullPath(path);
        return Directory.Exists(full) ? $"\"{full}\"" : $"/select,\"{full}\"";
    }

    public static ProcessStartInfo ExplorerRevealStart(string path)
    {
        // ShellExecute with the full explorer path lets Windows hand the request to the
        // running desktop shell instead of spawning a fresh explorer from our process block.
        // Do not touch start.Environment: UseShellExecute=true rejects a custom environment
        // dictionary, and keeping default env avoids duplicate case-variant key issues.
        var windowsDir = Environment.GetEnvironmentVariable("SystemRoot");
        var explorer = string.IsNullOrEmpty(windowsDir) ? "explorer.exe" : Path.Combine(windowsDir, "explorer.exe");
        return new ProcessStartInfo(explorer, RevealArguments(path)) { UseShellExecute = true };
    }

    public static ProcessStartInfo ShellLaunch(string fileName, string arguments, string? workingDirectory = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cwd = workingDirectory != null && Directory.Exists(workingDirectory) ? workingDirectory : home;
        var start = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
        };
        SanitizeShellEnvironment(start);
        return start;
    }

    // Explorer.exe cannot initialize at Low Integrity Level (exits with 0xc0000142).
    public static string ProcessIntegrityLabel()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 8, out var token)) return "未知级别";
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
            if (length <= 0) return "未知级别";
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return "未知级别";
                var sid = Marshal.ReadIntPtr(buffer);
                if (!ConvertSidToStringSidW(sid, out var sidText)) return "未知级别";
                return sidText switch
                {
                    "S-1-16-4096" => "低完整性级别（受限/沙箱环境）",
                    "S-1-16-8192" => "中等完整性级别（普通桌面环境）",
                    "S-1-16-12288" => "高完整性级别（管理员）",
                    _ => sidText,
                };
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    public static bool IsLowIntegrityProcess()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 8, out var token)) return false;
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
            if (length <= 0) return false;
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return false;
                var label = Marshal.ReadIntPtr(buffer);
                if (!ConvertSidToStringSidW(label, out var text) ||
                    !uint.TryParse(text.Substring(text.LastIndexOf('-') + 1), out var level)) return false;
                return level < 0x2000; // below Medium (0x2000 = 8192)
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    private const int TokenIntegrityLevel = 25;

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int infoClass, IntPtr info, int infoLength, out int returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out string stringSid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // Start.cmd redirects LOCALAPPDATA into .runtime\localappdata so account data stays local to
    // the checkout. Passing that environment to explorer.exe or a terminal breaks shell startup
    // (e.g. explorer.exe 0xc0000142), so external shell processes get the real profile folders.
    public static void SanitizeShellEnvironment(ProcessStartInfo start)
    {
        RestoreFolder(start, "USERPROFILE", Environment.SpecialFolder.UserProfile);
        RestoreFolder(start, "APPDATA", Environment.SpecialFolder.ApplicationData);
        RestoreFolder(start, "LOCALAPPDATA", Environment.SpecialFolder.LocalApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0)
        {
            var temp = Path.Combine(local, "Temp");
            if (Directory.Exists(temp))
            {
                start.Environment["TEMP"] = temp;
                start.Environment["TMP"] = temp;
            }
        }
        start.Environment.Remove("__COMPAT_LAYER");
    }

    private static void RestoreFolder(ProcessStartInfo start, string key, Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder);
        if (path.Length > 0 && Directory.Exists(path)) start.Environment[key] = path;
    }

    // ---------------------------------------------------------------- Win32 recycle bin

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOp
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperationW(ref ShFileOp lpFileOp);
}
