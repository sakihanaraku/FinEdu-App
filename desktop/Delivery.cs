using System.Diagnostics;
using System.IO;
using System.Text;

namespace FinEduApp;

/// <summary>One deliverable file shown under the result of a single-task (quiz) job.</summary>
internal sealed class DeliveryFile
{
    public required string Format { get; init; }
    public required string Label { get; init; }
    public required string Path { get; init; }
    public required string FileName { get; init; }
    public required string Detail { get; init; }
    public required string OpenName { get; init; }
    public required string AutomationId { get; init; }
    public required string Glyph { get; init; }
    public bool InApp { get; init; }
}

/// <summary>All files produced for one completed job.</summary>
internal sealed class DeliveryPackage
{
    public List<DeliveryFile> Files { get; init; } = new();
    public string Folder { get; init; } = "";
    public string? Error { get; init; }
}

/// <summary>
/// Builds the local "text + file delivery" package for a completed quiz job:
/// a Markdown document (previewed inside the app), a Word document and PNG page images
/// (opened with the system default programs).
/// </summary>
internal static class DeliveryBuilder
{
    // WPF pagination needs an STA. A single dispatcher serializes exports and reuses
    // font/renderer resources without ever blocking the window's dispatcher.
    private static readonly Lazy<Task<System.Windows.Threading.Dispatcher>> Worker = new(() => StartWorker("FinEdu document export"));

    internal static Task<System.Windows.Threading.Dispatcher> StartWorker(string name)
    {
        var ready = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            ready.SetResult(dispatcher);
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    internal static async Task WarmUpAsync()
    {
        try
        {
            var dispatcher = await Worker.Value.ConfigureAwait(false);
            await dispatcher.InvokeAsync(() =>
            {
                var sample = MarkdownRenderer.Parse("## 示例\n\n公式 $\\frac{x^2}{\\sqrt{x+1}}$\n\n- **提示**");
                var doc = MarkdownRenderer.BuildDocument(sample, MarkdownTheme.Light, 15, false);
                var paginator = ((System.Windows.Documents.IDocumentPaginatorSource)doc).DocumentPaginator;
                paginator.PageSize = new System.Windows.Size(640, 800);
                using var page = paginator.GetPage(0);
            }).Task.ConfigureAwait(false);
        }
        catch (Exception ex) { Debug.WriteLine($"Document warm-up skipped: {ex.Message}"); }
    }

    public static async Task<DeliveryPackage> BuildAsync(string prompt, string answer, string jobId,
        string accountRoot, CancellationToken cancellation)
    {
        var dispatcher = await Worker.Value.ConfigureAwait(false);
        return await dispatcher.InvokeAsync(() => Build(prompt, answer, jobId, accountRoot),
            System.Windows.Threading.DispatcherPriority.Normal, cancellation).Task.ConfigureAwait(false);
    }

    private static DeliveryPackage Build(string prompt, string answer, string jobId, string accountRoot)
    {
        var title = Title(prompt);
        var baseName = BaseName(title);
        var suffix = string.IsNullOrWhiteSpace(jobId) ? Guid.NewGuid().ToString("N")[..8] : jobId.Length <= 8 ? jobId : jobId[..8];
        var folder = Path.Combine(accountRoot, "deliveries", $"{baseName}_{suffix}");
        Directory.CreateDirectory(folder);

        var files = new List<DeliveryFile>();
        string? error = null;
        var body = answer.Trim();
        var markdown = $"# {title}\n\n{body}\n";
        var markdownPath = Path.Combine(folder, baseName + ".md");
        File.WriteAllText(markdownPath, markdown, new UTF8Encoding(false));
        files.Add(new DeliveryFile
        {
            Format = "markdown",
            Label = "Markdown 文档",
            Path = markdownPath,
            FileName = Path.GetFileName(markdownPath),
            Detail = Size(markdownPath),
            OpenName = "打开 Markdown 文档",
            AutomationId = "DeliveryOpen_markdown",
            Glyph = "\uE8A5",
            InApp = true,
        });

        var docxPath = Path.Combine(folder, baseName + ".docx");
        try
        {
            File.WriteAllBytes(docxPath, WorksheetDocx.Build(prompt, body, title));
            files.Add(new DeliveryFile
            {
                Format = "docx",
                Label = "Word 文档",
                Path = docxPath,
                FileName = Path.GetFileName(docxPath),
                Detail = Size(docxPath),
                OpenName = "打开 Word 文档",
                AutomationId = "DeliveryOpen_docx",
                Glyph = "\uE7C3",
            });
        }
        catch (Exception ex)
        {
            error = Append(error, "Word 文档生成失败：" + ex.Message);
        }

        try
        {
            var pages = PngDocumentRenderer.Render(body);
            for (var i = 0; i < pages.Count; i++)
            {
                var pngPath = Path.Combine(folder, $"{baseName}-page-{i + 1:00}.png");
                File.WriteAllBytes(pngPath, pages[i]);
                files.Add(new DeliveryFile
                {
                    Format = "png",
                    Label = pages.Count == 1 ? "图片" : $"图片 第 {i + 1} 页",
                    Path = pngPath,
                    FileName = Path.GetFileName(pngPath),
                    Detail = Size(pngPath),
                    OpenName = pages.Count == 1 ? "打开图片" : $"打开图片 第 {i + 1} 页",
                    AutomationId = $"DeliveryOpen_png_{i + 1}",
                    Glyph = "\uEB9F",
                });
            }
            if (pages.Count == 0) error = Append(error, "图片交付生成失败：没有可渲染的页面。");
        }
        catch (Exception ex)
        {
            error = Append(error, "图片交付生成失败：" + ex.Message);
        }

        return new DeliveryPackage { Files = files, Folder = folder, Error = error };
    }

    private static string? Append(string? current, string extra) => string.IsNullOrEmpty(current) ? extra : current + " " + extra;

    private static string Title(string prompt)
    {
        var line = prompt.Split('\n', '\r').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        if (line.Length == 0) return "练习生成";
        return line.Length > 40 ? line[..40] + "…" : line;
    }

    private static string BaseName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(title.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray());
        clean = clean.Trim('-', '.', ' ');
        if (clean.Length > 24) clean = clean[..24].Trim('-', '.', ' ');
        return clean.Length == 0 ? "练习生成" : clean;
    }

    private static string Size(string path)
    {
        var bytes = new FileInfo(path).Length;
        return bytes < 1024 ? $"{bytes} B" : $"{bytes / 1024.0:0.#} KB";
    }
}

/// <summary>Opens delivered files: Markdown inside the app, other formats externally.</summary>
internal static class DeliveryOpen
{
    public static void Reveal(string folder)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        var start = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(folder);
        Process.Start(start);
    }

    public static void External(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("交付文件不存在。", path);
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            Verb = "open",
            WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
            UseShellExecute = true,
        });
    }
}
