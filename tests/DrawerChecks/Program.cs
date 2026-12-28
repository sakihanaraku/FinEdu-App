using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FinEduApp;
using FinEduTests;

namespace DrawerChecks;

internal static partial class Program
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    private static string ShotDir => Environment.GetEnvironmentVariable("FINEDU_DRAWER_SHOTS") is { Length: > 0 } custom
        ? custom : Path.Combine(RepoRoot, "teaching-desk-shots");

    private static Window shell = null!;
    private static readonly List<string> failures = new();
    private static int passed;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Directory.CreateDirectory(ShotDir);
        try
        {
            using var profile = new TestProfile();
            Motion.Install();
            Motion.AnimationOverride = true;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            app.Resources = LoadResources();
            shell = new Window
            {
                Width = 8, Height = 8, Left = SystemParameters.WorkArea.Right - 8,
                Top = SystemParameters.WorkArea.Bottom - 8, Opacity = 0.02, WindowStyle = WindowStyle.None,
                ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
            };
            shell.Show();
            Pump(80);

            Test("LaTeX source converts to Markdown with headings, lists, tables and math", LatexConversionChecks);
            Test("Office preview component renders DOCX, XLSX, PPTX and CSV/TSV", OfficeComponentChecks);
            Test("FileBrowser lists, searches, previews and manages files safely", BrowserServiceChecks);

            var root = Path.Combine(profile.DataRoot);
            PrepareAccountFixtures(root);
            using var server = new FakeServer();
            Test("Drawer UI: tabs, exploration, preview, management, recent and toggle", () => DrawerUiChecks(server, profile));
            Test("Student account also gets the file drawer toggle", () => StudentDrawerCheck(server, profile));
            Test("Delivery auto-opens the right drawer preview in a single hand-off tab", () => DeliveryPreviewChecks(server, profile));
            Test("Collapsed sidebar rail hides the filter/edit tools row", () => SidebarCollapseChecks(server, profile));
            Test("Tabs: closing the last tab keeps the drawer open; closing active restores state; workspace re-entry reuses the tab", () => TabLifecycleChecks(server, profile));
            Test("Drawer narrow layout: 950x660 keeps preview/input/collapse reachable without clipping", () => NarrowDrawerLayoutChecks(server, profile));
            Test("TopBar mode stays complete and caption-safe for teacher/student across drawer states and widths", () => TopBarCaptionClearanceChecks(server, profile));

            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failures.Add("harness");
        }
        Console.WriteLine();
        Console.WriteLine($"DrawerChecks: {passed} passed, {failures.Count} failed");
        if (failures.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failures));
            return 1;
        }
        Console.WriteLine("Screenshots: " + ShotDir);
        return 0;
    }

    // ---------------------------------------------------------------- pure checks

    private static void LatexConversionChecks()
    {
        var tex = """
\documentclass{article}
\usepackage{ctex}
\title{一次函数的概念}
\begin{document}
\maketitle
\section{教学目标}
理解 \textbf{一次函数} 的定义，掌握 $y=kx+b\ (k\neq 0)$。
\section{探究活动}
\begin{itemize}
\item 观察出租车计费表
\item 写出函数关系式
\end{itemize}
\begin{equation}
y = 2.4x + 2.8
\end{equation}
\begin{tabular}{|l|l|}
\hline
环节 & 时长 \\
\hline
导入 & 5 分钟 \\
\hline
\end{tabular}
\end{document}
""";
        var md = LatexPreview.ToMarkdown(tex);
        Assert(md.Contains("# 一次函数的概念"), "title becomes h1");
        Assert(md.Contains("## 教学目标") && md.Contains("## 探究活动"), "sections become h2");
        Assert(md.Contains("**一次函数**"), "textbf becomes bold");
        Assert(md.Contains("$y=kx+b\\ (k\\neq 0)$"), "inline math preserved");
        Assert(md.Contains("- 观察出租车计费表") && md.Contains("- 写出函数关系式"), "itemize becomes bullets");
        Assert(md.Contains("$$") && md.Contains("y = 2.4x + 2.8"), "equation becomes display math");
        Assert(md.Contains("| 环节 | 时长 |") && md.Contains("| 导入 | 5 分钟 |"), "tabular becomes markdown table");
        Assert(!md.Contains("\\documentclass") && !md.Contains("\\usepackage") && !md.Contains("\\begin{document}"), "preamble stripped");
    }

    private static void OfficeComponentChecks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "office-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var docx = Path.Combine(dir, "report.docx");
            CreateDocxFixture(docx);
            var word = OfficePreview.DocxToMarkdown(docx, out var wordSummary);
            Assert(word.Contains("## 一次函数教学设计"), "docx heading style maps to markdown heading");
            Assert(word.Contains("**待定系数法**"), "bold run maps to bold markdown");
            Assert(word.Contains("- 理解一次函数概念"), "numbered paragraph maps to list item");
            Assert(word.Contains("| 环节 | 时长 |") && word.Contains("| 情境导入 | 5 分钟 |"), "docx table maps to markdown table");
            Assert(wordSummary.Contains("Word 文档"), "docx summary describes paragraphs/tables");

            var realDocx = Path.Combine(dir, "worksheet.docx");
            File.WriteAllBytes(realDocx, WorksheetDocx.BuildDoc("FinEdu · 备课设计", "一次函数教学设计", "# 一次函数教学设计\n\n## 教学目标\n\n1. 理解一次函数的概念。\n"));
            var worksheet = OfficePreview.DocxToMarkdown(realDocx, out _);
            Assert(worksheet.Contains("一次函数教学设计") && worksheet.Contains("教学目标"), "generated Word deliverable previews cleanly");

            var xlsx = Path.Combine(dir, "scores.xlsx");
            CreateXlsxFixture(xlsx);
            var excel = OfficePreview.XlsxToMarkdown(xlsx, out var excelSummary);
            Assert(excel.Contains("## 工作表：成绩") && excel.Contains("## 工作表：名单"), "xlsx sheets become headings");
            Assert(excel.Contains("| 姓名 | 分数 |") && excel.Contains("| 张同学 | 92.5 |") && excel.Contains("| 李同学 | 88 |"), "xlsx cells including shared strings and numbers render as table");
            Assert(excelSummary.Contains("2 个工作表"), "xlsx summary counts sheets");

            var pptx = Path.Combine(dir, "slides.pptx");
            CreatePptxFixture(pptx);
            var slides = OfficePreview.PptxToMarkdown(pptx, out var slideSummary);
            Assert(slides.Contains("## 第 1 页 · 一次函数复习课"), "pptx slide title");
            Assert(slides.Contains("- 掌握待定系数法"), "pptx bullets");
            Assert(slides.Contains("## 第 2 页 · 课堂练习"), "pptx second slide order");
            Assert(slideSummary.Contains("2 页"), "pptx summary counts slides");

            var csv = Path.Combine(dir, "data.csv");
            File.WriteAllText(csv, "姓名,分数,备注\n\"张,三\",92,\"含,逗号\"\n李四,88,\n", Encoding.UTF8);
            var csvMd = OfficePreview.DelimitedToMarkdown(csv, ',', out var csvSummary);
            Assert(csvMd.Contains("| 姓名 | 分数 | 备注 |") && csvMd.Contains("| 张,三 | 92 | 含,逗号 |"), "csv quotes parsed into table");
            Assert(csvSummary.Contains("CSV"), "csv summary");

            var tsv = Path.Combine(dir, "data.tsv");
            File.WriteAllText(tsv, "A\tB\n1\t2\n", Encoding.UTF8);
            Assert(OfficePreview.DelimitedToMarkdown(tsv, '\t', out _).Contains("| 1 | 2 |"), "tsv parsed into table");

            var legacyPath = Path.Combine(dir, "old.doc");
            File.WriteAllBytes(legacyPath, [1, 2, 3]);
            var legacyPreview = FileBrowser.LoadPreview(legacyPath);
            Assert(legacyPreview.Kind == FilePreviewKind.Office && legacyPreview.Error != null && legacyPreview.Error.Contains("旧版"), "legacy binary office shows friendly message");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void BrowserServiceChecks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "drawer-service-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var deliveries = Path.Combine(dir, "deliveries");
            var docs = Path.Combine(deliveries, "docs");
            Directory.CreateDirectory(docs);
            File.WriteAllText(Path.Combine(deliveries, "a.md"), "# 标题\n\n$E=mc^2$", Encoding.UTF8);
            File.WriteAllText(Path.Combine(docs, "report.docx"), "placeholder", Encoding.UTF8);
            File.WriteAllText(Path.Combine(deliveries, "notes.txt"), "普通文本", Encoding.UTF8);
            File.WriteAllBytes(Path.Combine(deliveries, "image.png"), File.ReadAllBytes(Path.Combine(RepoRoot, "desktop", "Assets", "UserAvatar.png")));
            var old = Path.Combine(deliveries, "old.txt");
            File.WriteAllText(old, "old", Encoding.UTF8);
            File.SetLastWriteTime(old, DateTime.Now.AddDays(-45));
            File.SetLastWriteTime(Path.Combine(deliveries, "a.md"), DateTime.Now.AddMinutes(-5));
            File.SetLastWriteTime(Path.Combine(docs, "report.docx"), DateTime.Now.AddMinutes(-2));

            var rootList = FileBrowser.ListFolder(dir);
            Assert(rootList.Count == 1 && rootList[0].IsFolder && rootList[0].Name == "deliveries", "folders listed first");
            var top = FileBrowser.ListFolder(deliveries);
            Assert(top[0].IsFolder && top[0].Name == "docs", "subfolders sort before files");
            Assert(top.Any(e => e.Name == "a.md" && e.BadgeText == "MD" && e.KindLabel == "Markdown"), "markdown badge and kind");
            Assert(top.Any(e => e.Name == "image.png" && e.KindLabel == "图片"), "image kind label");

            var search = FileBrowser.ListFolder(dir, "report");
            Assert(search.Count == 1 && search[0].Name == "report.docx" && search[0].RelativeFolder == "deliveries/docs", "recursive search reports relative folder");

            var recent = FileBrowser.RecentFiles(dir, 30, 50);
            Assert(recent.All(e => e.Name != "old.txt"), "recent files exclude entries older than window");
            Assert(recent.Count >= 2 && recent[0].Modified >= recent[^1].Modified, "recent files sorted newest first");

            var mdPreview = FileBrowser.LoadPreview(Path.Combine(deliveries, "a.md"));
            Assert(mdPreview.Kind == FilePreviewKind.Markdown && mdPreview.Text == mdPreview.SourceText && mdPreview.MetaLabel.Contains("LaTeX"), "markdown preview keeps source and math hint");
            var texPath = Path.Combine(deliveries, "doc.tex");
            File.WriteAllText(texPath, "\\section{目标}\n理解 $x^2$。", Encoding.UTF8);
            var texPreview = FileBrowser.LoadPreview(texPath);
            Assert(texPreview.Kind == FilePreviewKind.Latex && texPreview.Text.Contains("## 目标") && texPreview.SourceText.Contains("\\section"), "latex preview separates rendered markdown and source");
            var imagePreview = FileBrowser.LoadPreview(Path.Combine(deliveries, "image.png"));
            Assert(imagePreview.Kind == FilePreviewKind.Image && imagePreview.ImageBytes is { Length: > 0 }, "image preview returns bytes");
            var textPreview = FileBrowser.LoadPreview(Path.Combine(deliveries, "notes.txt"));
            Assert(textPreview.Kind == FilePreviewKind.Text && textPreview.Text.Contains("普通文本"), "text preview");
            var pdfPath = Path.Combine(deliveries, "file.pdf");
            File.WriteAllText(pdfPath, "%PDF-1.4", Encoding.UTF8);
            Assert(FileBrowser.LoadPreview(pdfPath).Kind == FilePreviewKind.Pdf, "pdf preview kind");
            var binPath = Path.Combine(deliveries, "data.bin");
            File.WriteAllBytes(binPath, [1, 2, 3]);
            Assert(FileBrowser.LoadPreview(binPath).Kind == FilePreviewKind.Unsupported, "unknown file preview kind");

            // Management operations.
            var created = FileBrowser.CreateFolder(deliveries, "新教案");
            Assert(Directory.Exists(created), "create folder");
            AssertThrows<IOException>(() => FileBrowser.CreateFolder(deliveries, "新教案"), "duplicate folder rejected");
            AssertThrows<ArgumentException>(() => FileBrowser.CreateFolder(deliveries, "bad/name"), "invalid name rejected");
            AssertThrows<ArgumentException>(() => FileBrowser.CreateFolder(deliveries, ".."), "dot-dot rejected");

            var renamed = FileBrowser.Rename(Path.Combine(deliveries, "notes.txt"), "notes2.txt");
            Assert(File.Exists(renamed) && !File.Exists(Path.Combine(deliveries, "notes.txt")), "rename file");
            var renamedFolder = FileBrowser.Rename(created, "新教案2");
            Assert(Directory.Exists(renamedFolder) && !Directory.Exists(created), "rename folder");
            AssertThrows<IOException>(() => FileBrowser.Rename(renamed, "a.md"), "rename conflict rejected");

            var importSource = Path.Combine(dir, "outside.txt");
            File.WriteAllText(importSource, "outside", Encoding.UTF8);
            var copied = FileBrowser.ImportFiles(deliveries, [importSource, importSource]);
            Assert(copied.Count == 2 && copied.Any(p => p.EndsWith("outside.txt")) && copied.Any(p => p.EndsWith("outside (2).txt")), "import avoids name collisions");

            var terminal = FileBrowser.TerminalSpec(deliveries);
            Assert(terminal.FileName.EndsWith("wt.exe", StringComparison.OrdinalIgnoreCase) || terminal.FileName.Contains("powershell"),
                "terminal spec picks Windows Terminal or PowerShell");
            Assert(terminal.Arguments.Contains(deliveries), "terminal starts in current folder");
            Assert(FileBrowser.RevealArguments(renamed).StartsWith("/select,\"", StringComparison.Ordinal), "reveal file selects in explorer");
            Assert(!FileBrowser.RevealArguments(deliveries).StartsWith("/select", StringComparison.Ordinal), "reveal folder opens explorer directly");

            var savedLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            var savedCompat = Environment.GetEnvironmentVariable("__COMPAT_LAYER");
            try
            {
                Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(dir, "fake-localappdata"));
                Environment.SetEnvironmentVariable("__COMPAT_LAYER", "DPIUNAWARE");
                var realLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var launch = FileBrowser.ShellLaunch("explorer.exe", FileBrowser.RevealArguments(deliveries));
                Assert(!launch.UseShellExecute, "explorer launches directly via CreateProcess rather than ShellExecute");
                Assert(launch.Environment.TryGetValue("LOCALAPPDATA", out var restoredLocal) && restoredLocal == realLocal && restoredLocal != savedLocalAppData,
                    "shell launch restores real LOCALAPPDATA instead of Start.cmd's isolated folder");
                Assert(!launch.Environment.ContainsKey("__COMPAT_LAYER"), "shell launch drops compatibility shims for child shell apps");
                var explorerLaunch = FileBrowser.ExplorerRevealStart(deliveries);
                Assert(explorerLaunch.UseShellExecute && Path.IsPathRooted(explorerLaunch.FileName) &&
                       explorerLaunch.FileName.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase),
                    "explorer reveal uses full-path ShellExecute so Windows delegates to the running desktop shell");
                Assert(!string.IsNullOrWhiteSpace(FileBrowser.ProcessIntegrityLabel()), "integrity label is readable");
            }
            finally
            {
                Environment.SetEnvironmentVariable("LOCALAPPDATA", savedLocalAppData);
                Environment.SetEnvironmentVariable("__COMPAT_LAYER", savedCompat);
            }

            var deleted = FileBrowser.Delete(renamed, permanentFallback: true);
            Assert(!File.Exists(renamed) && (deleted.Contains("回收站") || deleted.Contains("删除")), "delete removes file (recycle bin or fallback)");
            try
            {
                var deletedDir = FileBrowser.Delete(renamedFolder, permanentFallback: false);
                Assert(!Directory.Exists(renamedFolder) && (deletedDir.Contains("回收站") || deletedDir.Contains("删除")), "delete recycles folder");
            }
            catch (IOException ex) when (ex.Message.Contains("回收站"))
            {
                // Sandboxed test sessions have no shell recycle bin (SHFileOperation returns 120); the caller gets a clear error.
                Assert(Directory.Exists(renamedFolder), "failed recycle keeps folder on disk");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------------------------------------------------------- UI checks

    private static void DrawerUiChecks(FakeServer server, TestProfile profile)
    {
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            var drawer = main.FileDrawer;
            Assert(string.Equals(service.AccountRoot, profile.DataRoot, StringComparison.OrdinalIgnoreCase), "account root is the isolated profile root");
            Assert(main.DrawerToggle.Visibility == Visibility.Visible, "drawer toggle visible for signed-in teacher");
            Assert(!drawer.IsVisible, "drawer starts collapsed");

            ClickButton(main.DrawerToggle);
            Pump(350);
            Assert(drawer.IsVisible && drawer.IsConnected, "toggle opens connected file drawer");
            double openDrawerLeft = drawer.TranslatePoint(new System.Windows.Point(0, 0), main).X;
            double openHandleRight = main.DrawerToggle.TranslatePoint(
                new System.Windows.Point(main.DrawerToggle.ActualWidth, 0), main).X;
            Assert(Math.Abs(openDrawerLeft - openHandleRight) < 1.0 &&
                   Math.Abs(drawer.DrawerOffset.X) < 0.5 && Math.Abs(main.DrawerGlyphFlip.ScaleX + 1) < 0.05,
                $"open drawer handle rides on its inner edge and points right like mirrored left rail (drawerLeft={openDrawerLeft:0.#}, handleRight={openHandleRight:0.#}, offset={drawer.DrawerOffset.X:0.#}, flip={main.DrawerGlyphFlip.ScaleX:0.##}, width={drawer.ActualWidth:0.#})");
            double openDrawerRight = openDrawerLeft + drawer.ActualWidth;
            Assert(Math.Abs(openDrawerRight - main.ActualWidth) < 1.5, "open drawer is docked to the window's right edge");
            Assert(Math.Abs(main.WorkspaceHost.Margin.Right - drawer.ActualWidth) < 1.0,
                $"workspace yields the drawer width instead of being covered (margin={main.WorkspaceHost.Margin.Right:0.#})");
            double chatRight = main.TaskArea.TranslatePoint(new System.Windows.Point(main.TaskArea.ActualWidth, 0), main).X;
            Assert(chatRight <= openDrawerLeft + 0.5,
                $"chat column ends before the drawer starts (chatRight={chatRight:0.#}, drawerLeft={openDrawerLeft:0.#})");
            Assert(drawer.Tabs.Count == 1 && drawer.Tabs[0].Title == "产物", "initial tab titled 产物");
            var rootEntries = Entries(drawer);
            Assert(rootEntries.Any(e => e.Name == "deliveries" && e.IsFolder), "root listing shows deliveries folder");
            Assert(rootEntries.Any(e => e.Name == "teaching-projects.json"), "root listing shows account files");
            SaveWindowShot(main, "10-drawer-list.png");

            // Enter deliveries.
            drawer.OpenEntry(rootEntries.First(e => e.Name == "deliveries"));
            Pump(150);
            Assert(drawer.ActiveTab!.Title == "deliveries" && drawer.ActiveTab!.Folder.EndsWith("deliveries", StringComparison.OrdinalIgnoreCase),
                "clicking folder navigates into it");
            Assert(drawer.NavUp.IsEnabled && drawer.BreadcrumbPanel.Children.Count >= 3, "breadcrumb and up button reflect nested folder");
            var deliveryEntries = Entries(drawer);
            Assert(deliveryEntries.Any(e => e.Name == "lesson.tex") && deliveryEntries.Any(e => e.Name == "report.docx") &&
                   deliveryEntries.Any(e => e.Name == "scores.xlsx") && deliveryEntries.Any(e => e.Name == "slides.pptx"), "deliveries listing shows fixtures");
            Assert(!deliveryEntries.Any(e => e.Name == "old.txt"), "old fixture moved out of deliveries for recent test");

            // LaTeX preview + source toggle.
            drawer.OpenEntry(deliveryEntries.First(e => e.Name == "lesson.tex"));
            Pump(350);
            Assert(drawer.IsPreviewOpen && drawer.CurrentPreview!.Kind == FilePreviewKind.Latex, "tex opens LaTeX preview");
            Assert(drawer.PreviewSource.Visibility == Visibility.Visible, "source toggle visible for LaTeX");
            Assert(AllVisual<MarkdownView>(drawer.PreviewBody).Any(), "LaTeX preview uses rendered MarkdownView");
            Assert(drawer.CurrentPreview.Text.Contains("## 教学目标") && drawer.CurrentPreview.SourceText.Contains("\\documentclass"), "LaTeX preview exposes rendered text and raw source");
            SaveWindowShot(main, "11-drawer-latex-preview.png");
            ClickButton(drawer.PreviewSource);
            Pump(120);
            Assert(AllVisual<TextBox>(drawer.PreviewBody).Any(tb => tb.Text.Contains("\\documentclass")), "source toggle shows raw .tex");
            Assert((string)drawer.PreviewSource.Content == "渲染预览", "source button label flips");
            ClickButton(drawer.PreviewSource);
            Pump(120);
            Assert(AllVisual<MarkdownView>(drawer.PreviewBody).Any(), "toggling back restores rendered preview");

            // Markdown preview with LaTeX math.
            ClickButton(drawer.PreviewBack);
            Pump(100);
            Assert(!drawer.IsPreviewOpen, "preview back returns to list");
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "lesson.md"));
            Pump(200);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Markdown && drawer.PreviewSource.Visibility == Visibility.Visible, "markdown preview offers source toggle");
            Assert(drawer.CurrentPreview.Text.Contains("$$"), "markdown with display math preserved");

            // Office previews: Word, Excel, PowerPoint.
            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "report.docx"));
            Pump(300);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Office && drawer.CurrentPreview.Error == null, "docx renders through office preview");
            Assert(drawer.CurrentPreview.Text.Contains("## 一次函数教学设计") && drawer.CurrentPreview.Text.Contains("**待定系数法**"), "docx preview shows headings and bold");
            Assert(drawer.PreviewSource.Visibility != Visibility.Visible, "office preview has no markdown source toggle");
            Assert(AllVisual<MarkdownView>(drawer.PreviewBody).Any(), "office preview rendered in MarkdownView");
            SaveWindowShot(main, "12-drawer-office-word.png");

            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "scores.xlsx"));
            Pump(300);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Office && drawer.CurrentPreview.Text.Contains("## 工作表：成绩") &&
                   drawer.CurrentPreview.Text.Contains("| 张同学 | 92.5 |") && drawer.CurrentPreview.Text.Contains("## 工作表：名单"), "xlsx preview renders sheet tables");
            SaveWindowShot(main, "13-drawer-office-excel.png");

            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "slides.pptx"));
            Pump(250);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Office && drawer.CurrentPreview.Text.Contains("## 第 1 页 · 一次函数复习课") &&
                   drawer.CurrentPreview.Text.Contains("- 掌握待定系数法"), "pptx preview renders slides");

            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "photo.png"));
            Pump(250);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Image, "image preview kind");
            Assert(AllVisual<Image>(drawer.PreviewBody).Any(i => i.Source != null), "image preview renders bitmap");
            Assert(drawer.PreviewSource.Visibility != Visibility.Visible, "image preview hides source toggle");

            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "legacy.doc"));
            Pump(120);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Office && drawer.CurrentPreview.Error != null && drawer.CurrentPreview.Error.Contains("旧版"),
                "legacy office file shows friendly fallback card");

            ClickButton(drawer.PreviewBack);
            Pump(80);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "unknown.bin"));
            Pump(120);
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Unsupported, "unknown type falls back to message card");
            ClickButton(drawer.PreviewBack);
            Pump(80);

            // New folder with inline input validation.
            ClickButton(drawer.NewFolderButton);
            Pump(80);
            Assert(drawer.IsInputOpen, "new folder opens inline input overlay");
            drawer.InputBox.Text = "bad/name";
            ClickButton(drawer.InputConfirm);
            Pump(80);
            Assert(drawer.IsInputOpen && drawer.InputError.Visibility == Visibility.Visible, "invalid folder name keeps overlay open with error");
            drawer.InputBox.Text = "新教案";
            ClickButton(drawer.InputConfirm);
            Pump(150);
            Assert(!drawer.IsInputOpen && Directory.Exists(Path.Combine(drawer.ActiveTab!.Folder, "新教案")), "valid new folder is created on disk");
            Assert(Entries(drawer).Any(e => e.Name == "新教案" && e.IsFolder), "new folder appears in list");

            // Rename with conflict + success.
            var draftPath = Path.Combine(drawer.ActiveTab.Folder, "draft.md");
            File.WriteAllText(draftPath, "# 草稿\n\n待修改内容。", Encoding.UTF8);
            ClickButton(drawer.RefreshButton);
            Pump(150);
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "draft.md"));
            Pump(150);
            ClickButton(drawer.PreviewRename);
            Pump(80);
            Assert(drawer.IsInputOpen && drawer.InputBox.Text == "draft.md", "rename overlay prefilled with file name");
            drawer.InputBox.Text = "lesson.md";
            ClickButton(drawer.InputConfirm);
            Pump(80);
            Assert(drawer.IsInputOpen && drawer.InputError.Visibility == Visibility.Visible, "rename conflict shows error without closing");
            drawer.InputBox.Text = "final.md";
            ClickButton(drawer.InputConfirm);
            Pump(180);
            Assert(!drawer.IsInputOpen && File.Exists(Path.Combine(drawer.ActiveTab.Folder, "final.md")) && !File.Exists(draftPath),
                "rename moves file on disk");
            Assert(drawer.PreviewTitle.Text == "final.md" && drawer.CurrentPreview!.Name == "final.md", "open preview follows renamed file");

            // Shell launcher hooks (no external windows opened during tests).
            string? revealed = null, terminalFolder = null, externalPath = null;
            FileDrawer.RevealLauncherOverride = p => revealed = p;
            FileDrawer.TerminalLauncherOverride = f => terminalFolder = f;
            FileDrawer.ExternalLauncherOverride = p => externalPath = p;
            try
            {
                ClickButton(drawer.RevealButton);
                Pump(60);
                Assert(revealed == drawer.CurrentPreview!.Path, "检视文件夹 targets the previewed file");
                revealed = null;
                ClickButton(drawer.PreviewReveal);
                Pump(60);
                Assert(revealed == drawer.CurrentPreview!.Path, "preview 所在文件夹 targets the file");
                ClickButton(drawer.TerminalButton);
                Pump(60);
                Assert(terminalFolder == drawer.ActiveTab.Folder, "开启终端 launches in current folder");
                ClickButton(drawer.PreviewOpen);
                Pump(60);
                Assert(externalPath == drawer.CurrentPreview!.Path, "打开 uses system default program hook");

                ClickButton(drawer.PreviewCopyPath);
                Pump(60);
                Assert(drawer.StatusText.Text.Contains("路径"), "copy path reports a status");

                string? confirmMessage = null;
                drawer.ConfirmDeleteOverride = (_, message) => { confirmMessage = message; return true; };
                var finalPath = drawer.CurrentPreview!.Path;
                ClickButton(drawer.PreviewDelete);
                Pump(250);
                Assert(confirmMessage != null && confirmMessage.Contains("final.md"), "delete asks for confirmation");
                Assert(!File.Exists(finalPath) && !drawer.IsPreviewOpen, "confirmed delete removes file and closes preview");
                Assert(drawer.StatusText.Text.Contains("回收站") || drawer.StatusText.Text.Contains("删除"), "delete reports result");
                drawer.ConfirmDeleteOverride = null;
            }
            finally
            {
                FileDrawer.RevealLauncherOverride = null;
                FileDrawer.TerminalLauncherOverride = null;
                FileDrawer.ExternalLauncherOverride = null;
            }

            // Back to root, recursive search, clear.
            ClickButton(drawer.NavUp);
            Pump(150);
            Assert(drawer.ActiveTab.Folder.EndsWith("FinEduApp", StringComparison.OrdinalIgnoreCase) || drawer.BreadcrumbPanel.Children.Count == 1,
                "up returns to account root");
            drawer.SearchBox.Text = "r";
            Pump(60);
            Assert(drawer.StatusText.Text.Contains("输入完成后搜索"), "search waits briefly for typing to pause");
            drawer.SearchBox.Text = "report";
            Pump(450);
            var hits = Entries(drawer);
            Assert(hits.Count == 1 && hits[0].Name == "report.docx" && hits[0].RelativeFolder == "deliveries", "debounced background search finds nested file with relative path");
            drawer.SearchClear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(150);
            Assert(drawer.SearchBox.Text.Length == 0 && Entries(drawer).Any(e => e.Name == "deliveries"), "clearing search restores listing");

            // Recent changes view.
            ClickButton(drawer.ChangesButton);
            Pump(200);
            Assert(drawer.ShowingRecent && drawer.ViewBadge.Visibility == Visibility.Visible && (string)drawer.ChangesLabel.Text == "返回文件",
                "检视变更 switches to recent changes view");
            var recentEntries = Entries(drawer);
            Assert(recentEntries.Count > 0 && recentEntries.All(e => !e.IsFolder), "recent view lists files only");
            Assert(recentEntries.Zip(recentEntries.Skip(1), (a, b) => a.Modified >= b.Modified).All(x => x), "recent view sorted newest first");
            Assert(recentEntries.Any(e => e.Name == "scores.xlsx" && e.RelativeFolder == "deliveries"), "recent view carries relative folder");
            Assert(!recentEntries.Any(e => e.Name == "teaching-projects.json"), "recent view excludes files older than 30 days");
            SaveWindowShot(main, "14-drawer-recent.png");
            ClickButton(drawer.ChangesButton);
            Pump(150);
            Assert(!drawer.ShowingRecent && drawer.ViewBadge.Visibility != Visibility.Visible, "second click returns to folder view");

            // Tabs: add, navigate, switch, close.
            ClickButton(drawer.NewTabButton);
            Pump(120);
            Assert(drawer.Tabs.Count == 2 && drawer.ActiveTab!.Title == "新分页", "new tab starts as 新分页");
            drawer.OpenEntry(Entries(drawer).First(e => e.Name == "deliveries"));
            Pump(120);
            Assert(drawer.ActiveTab!.Title == "deliveries", "tab title follows folder");
            ClickId(drawer.TabStrip, "DrawerTab_0");
            Pump(120);
            Assert(drawer.ActiveTab!.Title == "产物", "switching tab restores its title");
            ClickId(drawer.TabStrip, "DrawerTabClose_1");
            Pump(120);
            Assert(drawer.Tabs.Count == 1, "closing tab removes it");

            // Drawer docks beside other workspace pages too and compresses them instead of covering them.
            main.LessonMode.IsChecked = true;
            Pump(350);
            Assert(main.TeachingDesk.IsVisible && drawer.IsVisible &&
                   Math.Abs(main.WorkspaceHost.Margin.Right - drawer.Width) < 1.0,
                "drawer compresses workbench pages instead of overlaying them");
            SaveWindowShot(main, "15-drawer-over-workbench.png");
            main.TutorMode.IsChecked = true;
            Pump(250);

            // Collapse via the outer handle slides out horizontally and keeps the handle on its edge.
            ClickButton(main.DrawerToggle);
            Pump(110);
            double midOffset = drawer.DrawerOffset.X;
            Assert(drawer.IsVisible && midOffset > 1 && midOffset < drawer.Width,
                $"drawer slides horizontally during collapse instead of vanishing (midOffset={midOffset:0.#})");
            double midVisible = drawer.Width - midOffset;
            Assert(Math.Abs(main.WorkspaceHost.Margin.Right - midVisible) < 1.0,
                "workspace follows the drawer's visible width while it slides (never overlapped mid-animation)");
            Pump(380);
            Assert(!drawer.IsVisible, "outer handle hides drawer after slide-out completes");
            Assert(Math.Abs(main.WorkspaceHost.Margin.Right) < 0.5, "collapsed drawer releases the workspace width");
            Assert(Math.Abs(main.DrawerToggle.Margin.Right) < 0.5 && Math.Abs(main.DrawerGlyphFlip.ScaleX - 1) < 0.05,
                "collapsed handle returns flush to right edge pointing left (pull-out)");
            Assert((string)main.DrawerToggle.ToolTip == "展开文件与产物", "toggle tooltip reflects collapsed state");
            ClickButton(main.DrawerToggle);
            Pump(350);
            Assert(drawer.IsVisible && drawer.Tabs.Count == 1, "reopening keeps tabs");

            // Mid-close reversal behaves like the left rail's single reversible animation.
            ClickButton(main.DrawerToggle);
            Pump(100);
            ClickButton(main.DrawerToggle);
            Pump(380);
            Assert(drawer.IsVisible && Math.Abs(drawer.DrawerOffset.X) < 1.0,
                "clicking handle mid-collapse reverses back to fully open drawer");

            drawer.Disconnect();
            main.Close();
        }
        catch
        {
            FileDrawer.RevealLauncherOverride = null;
            FileDrawer.TerminalLauncherOverride = null;
            FileDrawer.ExternalLauncherOverride = null;
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void DeliveryPreviewChecks(FakeServer server, TestProfile profile)
    {
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            var drawer = main.FileDrawer;
            var deliveries = Path.Combine(profile.DataRoot, "deliveries");
            var markdown = Path.Combine(deliveries, "lesson.md");
            var docx = Path.Combine(deliveries, "report.docx");
            var openDeliveryPreview = typeof(MainWindow).GetMethod("OpenDeliveryPreview", AnyInstance)!;
            Assert(!drawer.IsVisible, "drawer stays closed before a delivery completes");

            openDeliveryPreview.Invoke(main, new object[]
            {
                new DeliveryPackage
                {
                    Folder = deliveries,
                    Files =
                    {
                        new DeliveryFile
                        {
                            Format = "markdown", Label = "Markdown 文档", Path = markdown, FileName = "lesson.md",
                            Detail = "", OpenName = "打开 Markdown 文档", AutomationId = "DeliveryOpen_markdown",
                            Glyph = "\uE8A5", InApp = true,
                        },
                    },
                },
            });
            Pump(420);
            Assert(drawer.IsVisible && drawer.IsPreviewOpen, "delivery auto-opens the drawer in preview mode");
            Assert(drawer.ActiveTab!.DeliveryPreview && drawer.ActiveTab.Title == "交付预览" && drawer.Tabs.Count == 2,
                "delivery preview uses one dedicated hand-off tab beside the original tab");
            Assert(drawer.CurrentPreview!.Kind == FilePreviewKind.Markdown && drawer.CurrentPreview.Name == "lesson.md",
                "delivery preview shows the delivered markdown document");
            Assert(Math.Abs(main.WorkspaceHost.Margin.Right - drawer.Width) < 1.0,
                "delivery preview compresses the workspace instead of covering the chat");
            SaveWindowShot(main, "16-drawer-delivery-preview.png");

            openDeliveryPreview.Invoke(main, new object[]
            {
                new DeliveryPackage
                {
                    Folder = deliveries,
                    Files =
                    {
                        new DeliveryFile
                        {
                            Format = "docx", Label = "Word 文档", Path = docx, FileName = "report.docx",
                            Detail = "", OpenName = "打开 Word 文档", AutomationId = "DeliveryOpen_docx",
                            Glyph = "\uE7C3",
                        },
                    },
                },
            });
            Pump(420);
            Assert(drawer.Tabs.Count == 2 && drawer.IsPreviewOpen && drawer.CurrentPreview!.Kind == FilePreviewKind.Office,
                "a later delivery reuses the hand-off tab and switches the preview to the new document");

            drawer.Disconnect();
            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void SidebarCollapseChecks(FakeServer server, TestProfile profile)
    {
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            var tools = (FrameworkElement)main.FindName("TaskSidebarTools")!;
            Assert(tools.IsVisible, "tools row visible on the expanded rail");
            var toggleSidebar = typeof(MainWindow).GetMethod("ToggleSidebar", AnyInstance)!;
            toggleSidebar.Invoke(main, new object[] { main, new RoutedEventArgs() });
            Pump(420);
            Assert(tools.Visibility == Visibility.Collapsed && tools.Opacity < 0.05 && !tools.IsEnabled,
                "collapsed rail hides the filter/edit tools row and disables both buttons");
            // Mid-collapse frame: still on screen but fading/sliding out and already unpressable.
            var layoutSidebar = typeof(MainWindow).GetMethod("LayoutSidebar", AnyInstance)!;
            layoutSidebar.Invoke(main, new object[] { 0.6 });
            Pump(60);
            Assert(tools.Visibility == Visibility.Visible && tools.Opacity > 0.05 && tools.Opacity < 0.95 && !tools.IsEnabled &&
                   tools.RenderTransform is TranslateTransform { X: < -0.1 },
                "collapsing fades and slides the tools row out while its buttons are already disabled");
            layoutSidebar.Invoke(main, new object[] { 0.0 });
            Pump(60);
            SaveWindowShot(main, "17-sidebar-collapsed.png");
            toggleSidebar.Invoke(main, new object[] { main, new RoutedEventArgs() });
            Pump(420);
            Assert(tools.IsVisible && tools.Opacity > 0.95 && tools.IsEnabled, "expanding the rail restores the tools row");
            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    private static void StudentDrawerCheck(FakeServer server, TestProfile profile)
    {
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            Assert(main.DrawerToggle.Visibility == Visibility.Visible, "student also gets drawer toggle");
            ClickButton(main.DrawerToggle);
            Pump(250);
            Assert(main.FileDrawer.IsVisible && main.FileDrawer.IsConnected && main.FileDrawer.Tabs.Count == 1, "student drawer opens on own account root");
            main.FileDrawer.Disconnect();
            main.Close();
        }
        catch
        {
            try { main.Close(); } catch { }
            throw;
        }
    }

    // ---------------------------------------------------------------- fixtures

    private static void PrepareAccountFixtures(string root)
    {
        Directory.CreateDirectory(root);
        var deliveries = Path.Combine(root, "deliveries");
        Directory.CreateDirectory(deliveries);
        File.WriteAllText(Path.Combine(root, "teaching-projects.json"), "[]", Encoding.UTF8);

        File.WriteAllText(Path.Combine(deliveries, "lesson.md"), """
# 一次函数教案

## 教学目标
理解 $y=kx+b\ (k\neq 0)$ 的图像特征：

$$\int_0^1 x^2\,dx = \frac{1}{3}$$

- 能由两点求一次函数解析式
- 能解释斜率与截距的实际意义
""", Encoding.UTF8);

        File.WriteAllText(Path.Combine(deliveries, "lesson.tex"), """
\documentclass{article}
\usepackage{ctex}
\title{一次函数的概念}
\begin{document}
\maketitle
\section{教学目标}
理解 \textbf{一次函数} 的定义，掌握 $y=kx+b\ (k\neq 0)$ 的图像特征。
\section{探究活动}
\begin{itemize}
\item 观察出租车计费表，写出费用与里程的关系
\item 比较三组解析式，归纳 $y=kx+b$ 的共同结构
\end{itemize}
\begin{equation}
y = 2.4x + 2.8 \quad (x \ge 3)
\end{equation}
\begin{tabular}{|l|l|}
\hline
环节 & 时长 \\
\hline
情境导入 & 5 分钟 \\
\hline
\end{tabular}
\end{document}
""", Encoding.UTF8);

        CreateDocxFixture(Path.Combine(deliveries, "report.docx"));
        CreateXlsxFixture(Path.Combine(deliveries, "scores.xlsx"));
        CreatePptxFixture(Path.Combine(deliveries, "slides.pptx"));
        File.Copy(Path.Combine(RepoRoot, "desktop", "Assets", "UserAvatar.png"), Path.Combine(deliveries, "photo.png"), overwrite: true);
        File.WriteAllText(Path.Combine(deliveries, "data.csv"), "姓名,分数\n张三,92\n李四,88\n", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(deliveries, "legacy.doc"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(deliveries, "unknown.bin"), [5, 6, 7]);

        // Distinct modification times for the recent-changes view.
        var now = DateTime.Now;
        File.SetLastWriteTime(Path.Combine(deliveries, "scores.xlsx"), now.AddMinutes(-2));
        File.SetLastWriteTime(Path.Combine(deliveries, "lesson.md"), now.AddMinutes(-18));
        File.SetLastWriteTime(Path.Combine(deliveries, "report.docx"), now.AddHours(-3));
        File.SetLastWriteTime(Path.Combine(deliveries, "photo.png"), now.AddDays(-9));
        File.SetLastWriteTime(Path.Combine(root, "teaching-projects.json"), now.AddDays(-40));
    }

    private static void CreateDocxFixture(string path)
    {
        const string document = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
  <w:body>
    <w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:r><w:t>一次函数教学设计</w:t></w:r></w:p>
    <w:p><w:r><w:t>教学重点：</w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>待定系数法</w:t></w:r></w:p>
    <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr></w:pPr><w:r><w:t>理解一次函数概念</w:t></w:r></w:p>
    <w:tbl>
      <w:tr><w:tc><w:p><w:r><w:t>环节</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>时长</w:t></w:r></w:p></w:tc></w:tr>
      <w:tr><w:tc><w:p><w:r><w:t>情境导入</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>5 分钟</w:t></w:r></w:p></w:tc></w:tr>
    </w:tbl>
  </w:body>
</w:document>
""";
        const string styles = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
  <w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="heading 2"/></w:style>
</w:styles>
""";
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(archive, "word/document.xml", document);
        WriteZipEntry(archive, "word/styles.xml", styles);
    }

    private static void CreateXlsxFixture(string path)
    {
        const string workbook = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"
          xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
  <sheets>
    <sheet name="成绩" sheetId="1" r:id="rId1"/>
    <sheet name="名单" sheetId="2" r:id="rId2"/>
  </sheets>
</workbook>
""";
        const string rels = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/>
</Relationships>
""";
        const string shared = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" count="3" uniqueCount="3">
  <si><t>姓名</t></si><si><t>分数</t></si><si><t>张同学</t></si>
</sst>
""";
        const string sheet1 = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <sheetData>
    <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="s"><v>1</v></c></row>
    <row r="2"><c r="A2" t="s"><v>2</v></c><c r="B2"><v>92.5</v></c></row>
    <row r="3"><c r="A3" t="inlineStr"><is><t>李同学</t></is></c><c r="B3"><v>88</v></c></row>
  </sheetData>
</worksheet>
""";
        const string sheet2 = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <sheetData>
    <row r="1"><c r="A1" t="inlineStr"><is><t>备注</t></is></c></row>
    <row r="2"><c r="A2" t="inlineStr"><is><t>周四交作业</t></is></c></row>
  </sheetData>
</worksheet>
""";
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(archive, "xl/workbook.xml", workbook);
        WriteZipEntry(archive, "xl/_rels/workbook.xml.rels", rels);
        WriteZipEntry(archive, "xl/sharedStrings.xml", shared);
        WriteZipEntry(archive, "xl/worksheets/sheet1.xml", sheet1);
        WriteZipEntry(archive, "xl/worksheets/sheet2.xml", sheet2);
    }

    private static void CreatePptxFixture(string path)
    {
        const string presentation = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"
                xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
  <p:sldIdLst>
    <p:sldId id="256" r:id="rId1"/>
    <p:sldId id="257" r:id="rId2"/>
  </p:sldIdLst>
</p:presentation>
""";
        const string rels = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide2.xml"/>
</Relationships>
""";
        const string slide1 = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"
       xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
  <p:cSld><p:spTree><p:sp><p:txBody>
    <a:p><a:r><a:t>一次函数复习课</a:t></a:r></a:p>
    <a:p><a:r><a:t>理解 y=kx+b 的图像特征</a:t></a:r></a:p>
    <a:p><a:r><a:t>掌握待定系数法</a:t></a:r></a:p>
  </p:txBody></p:sp></p:spTree></p:cSld>
</p:sld>
""";
        const string slide2 = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main"
       xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
  <p:cSld><p:spTree><p:sp><p:txBody>
    <a:p><a:r><a:t>课堂练习</a:t></a:r></a:p>
    <a:p><a:r><a:t>完成 5 道分层练习</a:t></a:r></a:p>
  </p:txBody></p:sp></p:spTree></p:cSld>
</p:sld>
""";
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteZipEntry(archive, "ppt/presentation.xml", presentation);
        WriteZipEntry(archive, "ppt/_rels/presentation.xml.rels", rels);
        WriteZipEntry(archive, "ppt/slides/slide1.xml", slide1);
        WriteZipEntry(archive, "ppt/slides/slide2.xml", slide2);
    }

    private static void WriteZipEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    // ---------------------------------------------------------------- test utilities

    private static (MainWindow Main, Backend Service) CreateShell(FakeServer server, bool teacher)
    {
        var service = new Backend();
        var username = teacher ? "teacher" : "student";
        typeof(Backend).GetProperty("Username", AnyInstance)!.SetValue(service, username);
        typeof(Backend).GetField("origin", AnyInstance)!.SetValue(service, new Uri(server.Origin));
        var status = new Status(true, false, true);
        var main = new MainWindow(service, status);
        var loadedMethod = typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | BindingFlags.DeclaredOnly)!;
        main.Loaded -= (RoutedEventHandler)loadedMethod.CreateDelegate(typeof(RoutedEventHandler), main);
        main.WindowStartupLocation = WindowStartupLocation.Manual;
        main.Width = 1480;
        main.Height = 920;
        main.Left = SystemParameters.VirtualScreenLeft - main.Width - 80;
        main.Top = SystemParameters.VirtualScreenTop - 40;
        main.ShowActivated = main.ShowInTaskbar = false;
        main.Opacity = 0.02;
        main.Show();
        Pump(220);
        typeof(MainWindow).GetField("activeAccount", AnyInstance)!.SetValue(main, username);
        main.AccountName.Text = username;
        main.KeyState.Text = "本地服务已就绪";
        typeof(MainWindow).GetMethod("ApplyAccountModes", AnyInstance)!.Invoke(main, null);
        Pump(150);
        return (main, service);
    }

    private static List<FileEntry> Entries(FileDrawer drawer) =>
        drawer.FileList.ItemsSource is System.Collections.IEnumerable source
            ? source.OfType<FileEntry>().ToList()
            : [];

    private static void Test(string name, Action action)
    {
        try
        {
            action();
            passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            failures.Add(name);
            Console.WriteLine("FAIL  " + name + "\n      " + ex.Message);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Assert failed: " + message);
    }

    private static void AssertThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception ex) { throw new Exception($"Assert failed: {message} (got {ex.GetType().Name})"); }
        throw new Exception("Assert failed: " + message + " (no exception)");
    }

    private static void ClickButton(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void ClickId(DependencyObject root, string automationId)
    {
        var button = AllVisual<Button>(root).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == automationId)
            ?? throw new Exception("Button AutomationId not found: " + automationId);
        Assert(button.IsEnabled, "button is disabled: " + automationId);
        ClickButton(button);
    }

    private static List<T> AllVisual<T>(DependencyObject root) where T : DependencyObject
    {
        var list = new List<T>();
        var seen = new HashSet<DependencyObject>();
        void Walk(DependencyObject node)
        {
            if (!seen.Add(node)) return;
            if (node is T match) list.Add(match);
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++) Walk(VisualTreeHelper.GetChild(node, i));
        }
        Walk(root);
        return list;
    }

    private static void Pump(int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        do
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            if (Environment.TickCount64 >= end) break;
            Thread.Sleep(15);
        } while (Environment.TickCount64 < end);
    }

    private static void SaveWindowShot(MainWindow main, string fileName)
    {
        Pump(350);
        main.Opacity = 1;
        main.UpdateLayout();
        Pump(120);
        var width = (int)Math.Ceiling(main.ActualWidth);
        var height = (int)Math.Ceiling(main.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(main);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(ShotDir);
        var path = Path.Combine(ShotDir, fileName);
        using (var stream = File.Create(path)) encoder.Save(stream);
        main.Opacity = 0.02;
        Console.WriteLine("SHOT  " + path + $" ({width}x{height})");
    }

    private static ResourceDictionary LoadResources()
    {
        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "desktop", "App.xaml"));
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("App.xaml resources not found");
        var inner = xaml[(start + open.Length)..end].Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)XamlReader.Parse(dictionary);
    }

    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        public string Origin { get; }

        public FakeServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var headerBytes = new List<byte>();
                    while (headerBytes.Count < 4 || !Encoding.ASCII.GetString(headerBytes.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, 1024));
                        if (read == 0) return;
                        headerBytes.AddRange(buffer.Take(read));
                    }
                    var headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
                    var headerEnd = headerText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    var parts = headerText[..headerEnd].Split("\r\n")[0].Split(' ');
                    var method = parts[0];
                    var path = parts[1];
                    var contentLength = 0;
                    foreach (var line in headerText[..headerEnd].Split("\r\n"))
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(line[15..].Trim());
                    var bodyBytes = headerBytes.Skip(headerEnd + 4).Take(contentLength).ToList();
                    while (bodyBytes.Count < contentLength)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(0, 8192));
                        if (read == 0) break;
                        bodyBytes.AddRange(buffer.Take(read));
                    }
                    var json = Route(method, path, Encoding.UTF8.GetString(bodyBytes.ToArray()));
                    var payload = Encoding.UTF8.GetBytes(json);
                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(payload);
                    await stream.FlushAsync();
                }
                catch { }
            }
        }

        private static string Route(string method, string path, string body)
        {
            if (method == "GET" && path.StartsWith("/models", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new
                {
                    models = new[]
                    {
                        new { id = "deepseek-chat", name = "DeepSeek-V3.2", levels = new[] { "none", "high" }, defaultLevel = "none", limit = 1, contextWindow = 128000,
                            capabilities = new { images = true, files = true } }
                    }
                });
            if (method == "GET" && path.StartsWith("/studio/sessions", StringComparison.Ordinal))
                return JsonSerializer.Serialize(new { role = "teacher", items = Array.Empty<object>(), page = 1, pageSize = 30, total = 0, hasMore = false });
            return "{}";
        }

        public void Dispose()
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            cts.Dispose();
        }
    }
}
