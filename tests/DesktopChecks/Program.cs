using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FinEduApp;
using static System.Reflection.BindingFlags;

namespace DesktopChecks;

/// <summary>
/// Focused offline excerpt checks: exact excerpt composer, student-only toolbar, in-window preview,
/// append/cancel/failure/duplicate handling and the real StudioApi wire payload. No backend process,
/// login, real keys or user data are used; the loopback stub only returns fixture JSON.
/// </summary>
internal static partial class Program
{
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Product = typeof(MainWindow).Assembly;
    private static readonly Type BackendType = Product.GetType("FinEduApp.Backend", true)!;
    private static readonly Type StatusType = Product.GetType("FinEduApp.Status", true)!;
    private static readonly Type MotionType = Product.GetType("FinEduApp.Motion", true)!;
    private static readonly Type EntryType = Product.GetType("FinEduApp.Entry", true)!;
    private static readonly Type MessageType = Product.GetType("FinEduApp.ChatMessage", true)!;
    private static Window shell = null!;
    private static int passed;
    private static readonly List<string> failed = new();

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            using var profile = new FinEduTests.TestProfile();
            Test("desktop settings use the prepared temporary profile", () => SandboxIsolatesLocalData(profile.DataRoot));
            MotionType.GetMethod("Install", AnyStatic)!.Invoke(null, null);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            // Synthetic Click calls below run outside Dispatcher.Run; install its context so awaited local API continuations return to this UI thread.
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            app.Resources = LoadResources();
            MotionType.GetProperty("AnimationOverride", AnyStatic)!.SetValue(null, true);
            shell = new Window
            {
                Width = 8, Height = 8, Left = SystemParameters.WorkArea.Right - 8,
                Top = SystemParameters.WorkArea.Bottom - 8, Opacity = 0.02, WindowStyle = WindowStyle.None,
                ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
            };
            shell.Show();
            Pump(80);

            Test("half sentence is saved alone; draft, quote, provenance, edit and tags", PartialExactSave);
            Test("teacher gets only the conversation quote action and cannot open or save an excerpt", TeacherIsolation);
            Test("same-answer selections append in order; duplicate/cancel keep inputs and write nothing", AppendDuplicateCancel);
            Test("cross-block selection keeps order and no surrounding paragraphs", CrossBlock);
            Test("inline math, list, quote, partial code and selected table keep restorable structure", RichStructures);
            Test("duplicate and failed saves keep edited inputs; failure can retry", DuplicateAndFailure);
            Test("answer image paths are placeholders only; explicitly picked local bytes upload only on confirm", SelectedLocalImage);
            Test("conversation export overlays in MainWindow; safe name, privacy reminder, follow-up, optional results", ExportPreviewAndRender);
    Test("original sidebar metadata, independent details and action locate use entries and keep selection semantics", SidebarMetadataFiltersAndLocate);
    Test("embedded notebook renders stored entries; search, mask, quick mastery and inline edit/save stay in MainWindow", NotebookManagementSmoke);
            Test("C: sidebar keeps duplicate names by session ID and loads beyond 100 entries", SidebarDuplicatesAndLoadMore);
            Test("C: notebook loads a second page and rejects duplicate tag names in the inline manager", NotebookPaginationAndDuplicateTags);
            Test("C: confirmed notebook edits are read back after closing and reopening the isolated window", NotebookRestartReadback);
            Test("C: notebook source jump opens the exact original turn; invalid source never jumps elsewhere", NotebookSourceJumpAndInvalidation);
            Test("merge: measured usage and an exact selection quote coexist in the coach composer", MergedUsageAndQuoteCoexist);
            Test("phase 6 visual evidence: real WPF layout rendered in MainWindow to local PNGs", VisualEvidenceScreenshots);
            Test("user bubble drops the action tag and centers the typed text; assistant stays left aligned", UserBubbleDropsActionTagAndCentersText);
            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failed.Add("harness");
        }
        Console.WriteLine();
        Console.WriteLine($"DesktopChecks: {passed} passed, {failed.Count} failed");
        if (failed.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failed));
            return 1;
        }
        return 0;
    }

    private static ResourceDictionary LoadResources()
    {
        var root = RepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "desktop", "App.xaml"));
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("App.xaml resources not found");
        var inner = xaml[(start + open.Length)..end].Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary);
    }

    private sealed record MsgSpec(string Role, string Text, string ActionCode, string ActionLabel, string TurnId);

    private sealed class Conv
    {
        public object Entry = null!;
        public readonly List<object> Messages = new();
    }

    private sealed class UiSession : IDisposable
    {
        public readonly MainWindow Main;
        public readonly object Service;
        public FakeStudio? Server;
        private readonly string owner;
        private readonly string modeCode;
        private readonly IList entries;

        public UiSession(bool teacher)
        {
            owner = teacher ? "teacher" : "student";
            modeCode = teacher ? "tutor" : "coach";
            Service = Activator.CreateInstance(BackendType, true)!;
            var status = Activator.CreateInstance(StatusType, new object?[] { false, false, false, null, null, null, false, null, null })!;
            SetProp(Service, "Username", owner);
            Main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), AnyInstance, null, new[] { Service, status }, null)!;
            Main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), Main);
            SetField(Main, "activeAccount", owner);
            SetField(Main, "teacher", teacher);
            Main.WindowStartupLocation = WindowStartupLocation.Manual;
            Main.Left = shell.Left;
            Main.Top = shell.Top;
            Main.ShowActivated = Main.ShowInTaskbar = false;
            Main.Opacity = 0.02;
            Main.Show();
            Pump(220);
            Invoke(Main, "ShowTasks");
            entries = (IList)GetField(Main, "entries")!;
            Pump(60);
        }

        public void UseServer(FakeStudio server) { Server = server; SetField(Service, "origin", new Uri(server.Origin)); }

        public Conv AddConversation(string prompt, params MsgSpec[] specs)
        {
            var mode = ((Array)GetField(Main, "Options", isStatic: true)!).Cast<object>()
                .First(m => (string)GetProp(m, "Code")! == modeCode);
            var first = specs.FirstOrDefault(s => s.Role == "assistant") ?? specs.First();
            var entry = Activator.CreateInstance(EntryType, AnyInstance, null,
                new object?[] { mode, prompt, owner, first.ActionCode, first.ActionLabel }, null)!;
            var conv = new Conv { Entry = entry };
            foreach (var spec in specs)
            {
                var msg = Activator.CreateInstance(MessageType, AnyInstance, null,
                    new object?[] { spec.Role, spec.Text, "normal", "" }, null)!;
                SetProp(msg, "TurnId", spec.TurnId);
                SetProp(msg, "ActionCode", spec.ActionCode);
                SetProp(msg, "ActionLabel", spec.ActionLabel);
                conv.Messages.Add(msg);
            }
            entries.Add(entry);
            var list = (IList)GetProp(entry, "Messages")!;
            foreach (var msg in conv.Messages) list.Add(msg);
            return conv;
        }

        public void Select(Conv conv)
        {
            ((ListBox)Main.FindName("History")!).SelectedItem = conv.Entry;
            Pump(130);
            Main.UpdateLayout();
        }

        public MarkdownView ViewFor(Conv conv, int index, bool requireSelection = true)
        {
            var list = (ItemsControl)Main.FindName("ConversationList")!;
            var expected = conv.Messages[index];
            for (var attempt = 0; attempt < 350; attempt++)
            {
                list.UpdateLayout();
                Main.UpdateLayout();
                if (list.ItemContainerGenerator.ContainerFromIndex(index) is DependencyObject container)
                    foreach (var view in Descendants<MarkdownView>(container))
                    {
                        if (!ReferenceEquals(view.DataContext, expected) || !view.IsVisible || view.ActualWidth <= 0) continue;
                        if ((bool)GetProp(view, "Rendering")!) continue;
                        if (!requireSelection) return view;
                        var viewer = Viewer(view);
                        if (viewer.Document != null && viewer.IsSelectionEnabled) return view;
                    }
                Pump(20);
            }
            throw new Exception($"assistant MarkdownView {index} did not render");
        }

        public static FlowDocumentScrollViewer Viewer(MarkdownView view) =>
            (FlowDocumentScrollViewer)view.FindName("DocViewer")!;

        public void Dispose()
        {
            try { Main.Close(); } catch { }
            Pump(30);
        }
    }

    // ---------------------------------------------------------------- tests

    private static void SidebarMetadataFiltersAndLocate()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        var first = s.AddConversation("请解释复利",
            new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-1"));
        var second = s.AddConversation("英语时态怎么用",
            new MsgSpec("user", "英语时态怎么用", "coach", "学习教练", "turn-2"),
            new MsgSpec("assistant", "一般现在时表示习惯。", "coach", "学习教练", "turn-2"));
        var summaryType = Product.GetType("FinEduApp.StudioSessionSummary", true)!;
        object Summary(string id, string title, string subject, string topic)
        {
            var summary = Activator.CreateInstance(summaryType, true)!;
            SetProp(summary, "Id", id); SetProp(summary, "Title", title); SetProp(summary, "Subject", subject); SetProp(summary, "Topic", topic);
            return summary;
        }
        var firstSummary = Summary("session-1", "复利入门", "数学", "复利");
        var secondSummary = Summary("session-2", "英语时态", "英语", "一般现在时");
        Invoke(s.Main, "TaskSidebarApplySessionSummary", first.Entry, firstSummary);
        Invoke(s.Main, "TaskSidebarApplySessionSummary", second.Entry, secondSummary);
        Assert((string)GetProp(first.Entry, "SubjectTag")! == "数学" && (string)GetProp(first.Entry, "SidebarTopic")! == "复利" &&
               (string)GetProp(first.Entry, "SidebarTitle")! == "复利入门", "student sidebar must show subject, topic and safe title from summary");
        Assert(((string)GetProp(first.Entry, "SidebarTitleHint")!).Contains("知识点：复利"), "hover hint must expose topic");
        s.Select(first);
        var subject = (ComboBox)s.Main.FindName("TaskSidebarSubjectFilter")!;
        var topic = (ComboBox)s.Main.FindName("TaskSidebarTopicFilter")!;
        Assert(((IEnumerable<string>)subject.ItemsSource).Contains("数学") && ((IEnumerable<string>)subject.ItemsSource).Contains("英语") &&
               ((IEnumerable<string>)topic.ItemsSource).Contains("复利"), "filter values must derive from hydrated summaries");
        subject.SelectedItem = "数学";
        Pump(100);
        var filteredItems = ((ListBox)s.Main.FindName("History")!).Items;
        Assert(filteredItems.Count == 1 && ReferenceEquals(filteredItems[0], first.Entry) &&
               ReferenceEquals(((ListBox)s.Main.FindName("History")!).SelectedItem, first.Entry),
            "subject filter must hide the other subject by Entry metadata and keep the visible selection");
        subject.SelectedItem = ((IEnumerable<string>)subject.ItemsSource).First(x => x.StartsWith("全部"));
        Pump(80);
        Assert(((ListBox)s.Main.FindName("History")!).Items.Count == 2, "clearing the subject filter must restore both conversations");
        var expand = new Button { Tag = second.Entry };
        Invoke(s.Main, "TaskSidebarExpandClick", expand, new RoutedEventArgs(Button.ClickEvent, expand));
        Assert((bool)GetProp(second.Entry, "SidebarExpanded")! && ReferenceEquals(s.Main.FindName("History") is ListBox box ? box.SelectedItem : null, first.Entry),
            "expanding details must not switch the selected conversation");
        Invoke(s.Main, "TaskSidebarExpandClick", expand, new RoutedEventArgs(Button.ClickEvent, expand));
        Assert(!(bool)GetProp(second.Entry, "SidebarExpanded")!, "second expand click must collapse independently");
        var action = new Button { Tag = second.Messages[1] };
        Invoke(s.Main, "TaskSidebarActionClick", action, new RoutedEventArgs(Button.ClickEvent, action));
        Pump(300);
        Assert(ReferenceEquals(((ListBox)s.Main.FindName("History")!).SelectedItem, second.Entry), "action detail must open its owning conversation");
        Assert((bool)GetProp(second.Messages[1], "IsLocated")!, "action detail must highlight the clicked message");
        var tools = (FrameworkElement)s.Main.FindName("TaskSidebarTools")!;
        Assert(tools.IsVisible, "sidebar filter/edit tools row visible while rail is expanded");
        Invoke(s.Main, "ToggleSidebar", s.Main, new RoutedEventArgs());
        Pump(120);
        Assert(tools.Visibility == Visibility.Collapsed && tools.Opacity < 0.05 && !tools.IsEnabled,
            "collapsing the rail hides the filter/edit tools and disables both buttons");
        Invoke(s.Main, "ToggleSidebar", s.Main, new RoutedEventArgs());
        // The rail uses the real 280 ms Motion sidebar timeline (longer fade for the tools row);
        // wait for the settle instead of sampling one fixed 120 ms frame, then require full state.
        WaitFor(() => tools.IsVisible && tools.Opacity > 0.95 && tools.IsEnabled, "expanding the rail brings the tools row back");
    }

    private static void ExportPreviewAndRender()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        var conv = s.AddConversation("请解释复利",
            new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-1"));
        var jobInfo = Product.GetType("FinEduApp.JobInfo", true)!;
        // JobInfo 在合并后同时保留 LocalProfile、Usage、Meta、Studio 与 StudioError。
        SetField(conv.Entry, "info", Activator.CreateInstance(jobInfo,
            new object?[] { "turn-1", "completed", "复利是把利息计入本金。", "", null, null, null, null, null, null, null, null, null, null, null, null })!);
        var export = (Button)s.Main.FindName("ExportConversation")!;
        Assert(export.Visibility != Visibility.Visible && !export.IsEnabled, "unlinked conversation must not offer export");

        var link = typeof(MainWindow).GetMethod("ChatLinkFor", AnyInstance)!.Invoke(s.Main, new[] { conv.Entry })!;
        SetField(link, "SessionId", "session-fixture-1");
        s.Select(conv);
        Invoke(s.Main, "Render");
        Pump(80);
        Assert(export.Visibility == Visibility.Visible && export.IsEnabled, "persisted selected conversation must offer local export");
        Click(export);
        WaitFor(() => GetField(s.Main, "conversationExportData") != null && !(bool)GetField(s.Main, "conversationExportBusy")!,
            "export preview did not finish local read; loading=" + ((TextBlock)GetField(s.Main, "conversationExportLoading")!).Text);
        var requests = server.Requests().Where(r => r.Path.Contains("/export", StringComparison.Ordinal)).ToList();
        Assert(requests.Count == 1 && requests[0].Method == "GET" &&
               requests[0].Path.EndsWith("/studio/sessions/session-fixture-1/export?includeResults=false", StringComparison.Ordinal),
            "export must read only the selected conversation through existing local endpoint");
        Assert(Descendants<Window>(s.Main).Count() == 0, "export preview must live inside MainWindow, never old StudioWindow");
        Assert(((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("2 轮对话") &&
               ((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("4 条消息") &&
               ((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("生成结果未附加"), "wrong export summary");
        var notice = ((TextBlock)GetField(s.Main, "conversationExportNotice")!).Text;
        Assert(notice.Contains("明文") && notice.Contains("妥善保管"), "privacy reminder must be visible before saving");
        var name = (TextBox)GetField(s.Main, "conversationExportName")!;
        Assert(name.Text.Length > 0 && name.Text.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "unsafe default filename");
        Assert(name.IsEnabled && ((Button)GetField(s.Main, "conversationExportWordButton")!).IsEnabled &&
               ((Button)GetField(s.Main, "conversationExportMarkdownButton")!).IsEnabled, "export actions must enable only after data loaded");

        var include = (CheckBox)GetField(s.Main, "conversationExportIncludeResults")!;
        include.IsChecked = true;
        include.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, include));
        Pump(40);
        WaitFor(() => server.Requests().Any(r => r.Path.EndsWith("includeResults=true", StringComparison.Ordinal)) &&
                      GetField(s.Main, "conversationExportData") != null && !(bool)GetField(s.Main, "conversationExportBusy")!,
            "attaching results did not reload");
        Assert(((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("附加 1 轮生成结果") &&
               ((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("附加 1 轮生成结果"), "result inclusion summary missing");
        var data = GetField(s.Main, "conversationExportData")!;
        var map = typeof(MainWindow).GetMethod("ConversationExportMap", AnyStatic)!;
        var doc = map.Invoke(null, new[] { data })!;
        var exporter = Product.GetType("FinEduApp.StudioExport", true)!;
        var md = (string)exporter.GetMethod("BuildMarkdown", AnyStatic)!.Invoke(null, new[] { doc })!;
        Assert(md.Contains("请解释复利") && md.Contains("为什么按年复利") && md.Contains("追问"), "dialogue/follow-up missing from Markdown");
        Assert(md.Contains("复利是把利息计入本金") && md.Contains("附加") && md.Contains("生成结果"), "quoted assistant text or attached result missing");
        Assert(md.Contains("草稿.png（图片 · 2 KB）") && !md.Contains("SECRET_ATTACHMENT_CONTENT"), "attachment metadata must be names only");
        Assert(md.Contains("明文") && md.Contains("妥善保管"), "Markdown privacy/privacy reminder missing");
        var bytes = (byte[])exporter.GetMethod("BuildDocx", AnyStatic)!.Invoke(null, new[] { doc })!;
        Assert(bytes.Length > 2000 && bytes[0] == (byte)'P' && bytes[1] == (byte)'K', "Word export must be a valid docx package");
        Click((Button)GetField(s.Main, "conversationExportCancelButton")!);
        Assert(!(bool)GetField(s.Main, "conversationExportOpen")! && GetField(s.Main, "conversationExportData") == null, "cancel must close preview without retaining data");
        Assert(server.Requests().All(r => r.Method == "GET"), "preview/cancel must not call model or write backend");
    }

    private static void PartialExactSave()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        const string prompt = "请用数学解释复利";
        const string answer = "无关前文。复利是把前一期利息计入本金，再计算下一期。无关后文。";
        var conv = s.AddConversation(prompt,
            new MsgSpec("user", prompt, "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var viewer = UiSession.Viewer(view);
        var promptBox = (TextBox)s.Main.FindName("Prompt")!;
        promptBox.Text = "我的草稿：先保留";
        promptBox.CaretIndex = promptBox.Text.Length;

        // Empty selection leaves no snapshot and keeps the new action unavailable.
        viewer.Selection!.Select(viewer.Document!.ContentStart, viewer.Document.ContentStart);
        RaiseMouseUp(viewer);
        var add = (Button)s.Main.FindName("AddToNotebook")!;
        Assert(add.Visibility == Visibility.Collapsed && !add.IsEnabled, "empty selection must disable/hide 加入整理本");

        SelectPhrase(view, "再计算下一期");
        var quoteAction = (Button)s.Main.FindName("AddSelectionQuote")!;
        Assert(quoteAction.Visibility == Visibility.Visible, "existing conversation quote action must remain");
        Assert(add.Visibility == Visibility.Visible && add.IsEnabled, "student assistant selection must enable 加入整理本");
        Assert(!add.Focusable, "excerpt action must not steal selection focus");
        ((Button)s.Main.FindName("AddSelectionQuote")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(80);
        Assert((string)GetProp(s.Main, "CurrentQuoteText")! == "再计算下一期", "existing quote must capture the exact phrase");

        Click(add);
        Pump(60);
        Assert(IsOpen(s.Main), "加入整理本 must open the in-window editor");
        Assert(server.EntryRequests().Count == 0, "opening the preview must not write");
        Assert((string)GetProp(s.Main, "ExcerptDraftMarkdown")! == "再计算下一期",
            "preview content must be exactly the selected half sentence: " + (string)GetProp(s.Main, "ExcerptDraftMarkdown")!);
        Assert(((MarkdownView)s.Main.FindName("ExcerptPreview")!).Text == "再计算下一期", "preview must update from the editable content");
        Assert(!((string)GetProp(s.Main, "ExcerptDraftMarkdown")!).Contains("无关前文") &&
               !((string)GetProp(s.Main, "ExcerptDraftMarkdown")!).Contains("复利是把") &&
               !((string)GetProp(s.Main, "ExcerptDraftMarkdown")!).Contains("无关后文"), "half-sentence excerpt must not include surrounding text");
        Assert(promptBox.Text == "我的草稿：先保留", "opening preview must preserve the chat draft");
        Assert((string)GetProp(s.Main, "CurrentQuoteText")! == "再计算下一期", "opening preview must preserve the pending quote");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "quote card must remain visible");
        Assert(Descendants<Window>(s.Main).Count() == 0, "no old Studio/Notebook/EntryEditor dialog may be opened");

        // Provenance comes from the real conversation/turn, not from typed fields.
        var source = GetProp(s.Main, "ExcerptDraftSource")!;
        Assert((string)GetProp(source, "SessionId")! == (string)GetProp(conv.Entry, "ConversationId")!, "source session must be the real conversation id");
        Assert((string)GetProp(source, "TurnId")! == "turn-1", "source turn must be the real turn id");
        Assert((string)GetProp(source, "MessageId")! == "turn-1:m1", "source message id must identify the assistant message");
        Assert((string?)GetProp(source, "Question") == prompt, "source question must be the original question");
        Assert(!string.IsNullOrWhiteSpace((string?)GetProp(source, "At")), "source time must be set");
        var meta = (TextBlock)s.Main.FindName("ExcerptSourceMeta")!;
        Assert(meta.Text.Contains("第 1 轮") && meta.Text.Contains("回答 2"), "source summary must show round/message: " + meta.Text);
        Assert((meta.ToolTip?.ToString() ?? "").Contains((string)GetProp(conv.Entry, "ConversationId")!), "full source tooltip must expose session id");
        Assert(((TextBlock)s.Main.FindName("ExcerptQuestion")!).Text == "原问题：" + prompt, "original question must be visible");

        WaitTags(s);
        var subject = (TextBox)s.Main.FindName("ExcerptSubject")!;
        var topic = (TextBox)s.Main.FindName("ExcerptTopic")!;
        var note = (TextBox)s.Main.FindName("ExcerptNote")!;
        Assert(subject.Text == "数学", "subject should be auto-filled from the original question, got " + subject.Text);
        Assert(topic.Text == "未分类", "topic fallback must be 未分类");
        subject.Text = "数学与生活";
        topic.Text = "复利";
        note.Text = "只记这一种方法，注意半句。";
        ((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue = "fuzzy";

        var tags = (WrapPanel)s.Main.FindName("ExcerptTagsPanel")!;
        var boxes = tags.Children.OfType<CheckBox>().ToList();
        Assert(boxes.Count == 2, "tag choices should load from StudioApi.ListTagsAsync");
        boxes[0].IsChecked = true;
        ((TextBox)s.Main.FindName("ExcerptNewTag")!).Text = "我的标签";
        Click((Button)s.Main.FindName("ExcerptCreateTag")!);
        WaitFor(() => server.TagRequests().Count == 1 && !(bool)GetField(s.Main, "excerptTagBusy")!, "new tag was not created");
        using (var tagDoc = JsonDocument.Parse(server.TagRequests()[0].Body))
            Assert(tagDoc.RootElement.GetProperty("name").GetString() == "我的标签", "new tag name must use the existing CreateTagAsync request");
        boxes = tags.Children.OfType<CheckBox>().ToList();
        Assert(boxes.Count == 3 && boxes[2].IsChecked == true, "new tag must be added to choices and selected");
        // Editing the content is allowed before saving.
        var content = (TextBox)s.Main.FindName("ExcerptContent")!;
        content.Text = "再计算下一期，然后验算。";
        Assert(((MarkdownView)s.Main.FindName("ExcerptPreview")!).Text == content.Text, "inline preview must follow edits");

        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 1 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "save did not complete");
        Assert(!IsOpen(s.Main), "successful save should close the editor card");
        Assert(((Border)s.Main.FindName("ExcerptToast")!).Visibility == Visibility.Visible, "successful save should show the in-window toast");
        var requests = server.EntryRequests();
        Assert(requests.Count == 1, "exactly one write expected");
        Assert(requests[0].Path.EndsWith("/studio/notebook/entries", StringComparison.Ordinal) && requests[0].Method == "POST", "must use existing StudioApi CreateEntryAsync endpoint");
        using var doc = JsonDocument.Parse(requests[0].Body);
        var root = doc.RootElement;
        var blocks = root.GetProperty("blocks").EnumerateArray().ToList();
        Assert(blocks.Count == 1 && blocks[0].GetProperty("type").GetString() == "text", "edited single text block expected");
        Assert(blocks[0].GetProperty("text").GetString() == "再计算下一期，然后验算。", "saved text must match edited preview only");
        Assert(root.GetProperty("note").GetString() == "只记这一种方法，注意半句。", "note must be saved");
        Assert(root.GetProperty("subject").GetString() == "数学与生活", "edited subject must be saved");
        Assert(root.GetProperty("topic").GetString() == "复利", "edited topic must be saved");
        Assert(root.GetProperty("mastery").GetString() == "fuzzy", "selected mastery must be saved");
        var tagsJson = root.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert(tagsJson.SequenceEqual(new[] { "tag-1", "tag-new" }), "selected existing + new tag ids expected, got " + string.Join(",", tagsJson));
        var src = root.GetProperty("source");
        Assert(src.GetProperty("sessionId").GetString() == (string)GetProp(conv.Entry, "ConversationId")!, "payload source session");
        Assert(src.GetProperty("turnId").GetString() == "turn-1", "payload source turn");
        Assert(src.GetProperty("messageId").GetString() == "turn-1:m1", "payload source message");
        Assert(src.GetProperty("question").GetString() == prompt, "payload source question");
        Assert(promptBox.Text == "我的草稿：先保留", "saving excerpt must not touch the chat draft");
        Assert((string)GetProp(s.Main, "CurrentQuoteText")! == "再计算下一期", "saving excerpt must keep the pending quote");
    }

    private static void SelectedLocalImage()
    {
        var folder = Path.Combine(ProofRoot(), "image-fixtures");
        Directory.CreateDirectory(folder);
        var imagePath = Path.Combine(folder, "answer-" + Guid.NewGuid().ToString("N") + ".png");
        var unpickedPath = Path.Combine(folder, "not-picked-" + Guid.NewGuid().ToString("N") + ".png");
        var badPickPath = Path.Combine(folder, "not-an-image-" + Guid.NewGuid().ToString("N") + ".png");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        File.WriteAllBytes(imagePath, png);
        File.WriteAllBytes(unpickedPath, png);
        File.WriteAllText(badPickPath, "not an image");
        try
        {
            using var server = new FakeStudio();
            using var s = new UiSession(false);
            s.UseServer(server);
            const string prompt = "请结合图示解释实验";
            var localUri = new Uri(imagePath).AbsoluteUri;
            var draftImage = $"![实验图](<{localUri}>)";
            var answer = "无关前文。\n\n" + draftImage + "\n\n无关后文。";
            var conv = s.AddConversation(prompt,
                new MsgSpec("user", prompt, "coach", "学习教练", "turn-image"),
                new MsgSpec("assistant", answer, "coach", "学习教练", "turn-image"));
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            var viewer = UiSession.Viewer(view);
            var add = (Button)s.Main.FindName("AddToNotebook")!;
            WaitFor(() => Descendants<FrameworkElement>(viewer).Any(e => e.Tag?.GetType().Name == "SelectionBlockInfo"), "local answer image did not render as a selectable atomic block");
            Assert(Descendants<Image>(viewer).Count() == 0, "answer Markdown image path must render as a placeholder only, never load a local bitmap");
            Assert(Descendants<TextBlock>(viewer).Any(t => t.Text == "图片占位：实验图") &&
                   Descendants<TextBlock>(viewer).Any(t => t.Text.Contains("未读取本机文件或网络")),
                "standalone answer image must show the inert placeholder explanation");
            Assert(ContentText(viewer).Contains("实验图") && !ContentText(viewer).Contains(imagePath) && !ContentText(viewer).Contains("file:///"),
                "rendered placeholder must not leak the answer's local path");

            viewer.Selection!.Select(viewer.Document!.ContentStart, viewer.Document.ContentStart);
            RaiseMouseUp(viewer);
            Assert(!add.IsEnabled, "image must not be excerpted without a selection");
            SelectPhrase(view, "无关前文。");
            Click(add);
            Pump(60);
            Assert(IsOpen(s.Main), "plain adjacent selection should still open the in-window editor");
            Assert(((string)GetProp(s.Main, "ExcerptDraftMarkdown")!).Trim() == "无关前文。", "selecting adjacent text must not pull in the image");
            Assert(server.UploadRequests().Count == 0 && server.EntryRequests().Count == 0, "previewing text must not upload or save anything");
            Click((Button)s.Main.FindName("ExcerptCancel")!);
            Assert(!IsOpen(s.Main) && ((TextBox)s.Main.FindName("ExcerptContent")!).Text == "", "cancel must close and clear the image-free draft");

            ClickAtomicCard(view);
            Assert(add.Visibility == Visibility.Visible && add.IsEnabled, "explicit left click on a local image must enable 加入整理本");
            Click(add);
            Pump(60);
            Assert(IsOpen(s.Main), "selected image placeholder should open the editor inside MainWindow");
            var content = (TextBox)s.Main.FindName("ExcerptContent")!;
            Assert(content.Text.StartsWith("![实验图](<finedu-draft-image:", StringComparison.Ordinal), "draft must carry the selected image as an opaque slot only: " + content.Text);
            Assert(!content.Text.Contains(imagePath) && !content.Text.Contains("file:///") && !content.Text.Contains("http://") && !content.Text.Contains("https://"),
                "draft must not carry the answer path, file URI or a remote address");
            var tokenStart = content.Text.IndexOf("finedu-draft-image:", StringComparison.Ordinal);
            Assert(tokenStart >= 0 && content.Text.Length >= tokenStart + 39, "draft image token is missing");
            var token = content.Text.Substring(tokenStart, 39);
            var originalDraft = content.Text;
            var preview = (MarkdownView)s.Main.FindName("ExcerptPreview")!;
            Assert(preview.Text.Contains("实验图") && !preview.Text.Contains(imagePath) && !preview.Text.Contains("file:///") &&
                   !preview.Text.Contains("无关前文") && !preview.Text.Contains("无关后文"),
                "image preview must carry only the selected placeholder slot, not adjacent paragraphs or the answer path");
            Assert(server.UploadRequests().Count == 0 && server.EntryRequests().Count == 0 && server.DeleteAssetRequests().Count == 0, "opening image preview must not upload, save or delete");
            Assert(Descendants<Window>(s.Main).Count() == 0, "image preview must not open StudioWindow/NotebookWindow/EntryEditorWindow");
            var slots = (IDictionary)GetField(s.Main, "excerptDraftImages")!;
            var slot = slots[token]!;
            Assert(GetField(slot, "Bytes") == null && GetField(slot, "Preview") == null, "opening a placeholder must not attach bytes or read the answer path");
            var rows = (StackPanel)s.Main.FindName("ExcerptImageRows")!;
            Assert(((Border)s.Main.FindName("ExcerptImagesPanel")!).Visibility == Visibility.Visible && Descendants<Button>(rows).Count() == 1 && Descendants<Image>(rows).Count() == 0,
                "inline preview should show one explicit local picker and no auto-loaded bitmap");

            Click((Button)s.Main.FindName("ExcerptSave")!);
            Pump(80);
            Assert(IsOpen(s.Main) && content.Text == originalDraft && ((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("未选择本地图片"),
                "a bare image placeholder must be rejected without changing the draft");
            Assert(server.UploadRequests().Count == 0 && server.EntryRequests().Count == 0 && server.DeleteAssetRequests().Count == 0,
                "saving a bare placeholder must not upload, save or delete anything");

            content.Text = $"![不应保存](<{new Uri(unpickedPath).AbsoluteUri}>)";
            Pump(30);
            Assert(((Border)s.Main.FindName("ExcerptImagesPanel")!).Visibility != Visibility.Visible && Descendants<Button>(rows).Count() == 0,
                "editing in a raw file URI must not turn it into an image slot or picker");
            Assert(GetField(slot, "Bytes") == null && server.UploadRequests().Count == 0, "raw path in editable text must not cause a read or upload");
            content.Text = originalDraft;
            Pump(30);

            Click((Button)s.Main.FindName("ExcerptCancel")!);
            Assert(!IsOpen(s.Main) && server.UploadRequests().Count == 0 && server.EntryRequests().Count == 0 && ((IDictionary)GetField(s.Main, "excerptDraftImages")!).Count == 0,
                "cancelled image draft must write nothing and discard its in-memory slots");

            ClickAtomicCard(view);
            Click(add);
            Pump(60);
            Assert(content.Text.StartsWith("![实验图](<finedu-draft-image:", StringComparison.Ordinal), "re-selecting the same answer placeholder should recreate an opaque draft slot");
            var token2 = content.Text.Substring(content.Text.IndexOf("finedu-draft-image:", StringComparison.Ordinal), 39);
            var selectedText = content.Text;
            var slots2 = (IDictionary)GetField(s.Main, "excerptDraftImages")!;
            var slot2 = slots2[token2]!;
            var rows2 = (StackPanel)s.Main.FindName("ExcerptImageRows")!;
            var pick = Descendants<Button>(rows2).Single();
            Assert(GetField(slot2, "Bytes") == null && server.UploadRequests().Count == 0, "reopening a placeholder must still wait for an explicit local pick");

            var accept = typeof(MainWindow).GetMethod("AcceptExcerptPickedImageFileAsync", AnyInstance)!;
            var badPick = (Task)accept.Invoke(s.Main, new object[] { token2, badPickPath })!;
            WaitFor(() => badPick.IsCompleted, "explicit bad image pick did not finish");
            if (badPick.IsFaulted) throw badPick.Exception!;
            Pump(30);
            Assert(IsOpen(s.Main) && content.Text == selectedText && GetField(slot2, "Bytes") == null &&
                   ((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("不是可用的本地图片") && server.UploadRequests().Count == 0,
                "an invalid explicitly picked file must not change the draft/slot or upload anything");

            var picked = (Task)accept.Invoke(s.Main, new object[] { token2, imagePath })!;
            WaitFor(() => picked.IsCompleted, "explicit local image pick did not finish");
            if (picked.IsFaulted) throw picked.Exception!;
            Pump(40);
            Assert(IsOpen(s.Main) && content.Text == selectedText && ((byte[])GetField(slot2, "Bytes")!).SequenceEqual(png),
                "explicit pick should attach exactly the chosen local bytes without rewriting the draft path");
            Assert(Descendants<Image>(rows2).Count() == 1 && Descendants<Button>(rows2).Single().Content?.ToString()?.Contains("更换本地图片") == true,
                "explicit pick should render an in-window preview and allow replacing the file");
            Assert(((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("确认保存前尚未写入任何内容") &&
                   server.UploadRequests().Count == 0 && server.EntryRequests().Count == 0 && server.DeleteAssetRequests().Count == 0,
                "explicit pick before confirm must not call any upload, entry or delete endpoint");

            server.EntryMode = "fail";
            Click((Button)s.Main.FindName("ExcerptSave")!);
            WaitFor(() => server.UploadRequests().Count == 1 && server.EntryRequests().Count == 1 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "image save failure did not return to the UI");
            Assert(IsOpen(s.Main) && content.Text == selectedText, "failed image save must keep the exact edited draft");
            Assert(((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("保存失败") && ((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("输入已保留"), "failed image save must explain that input is retained");
            Assert(server.DeleteAssetRequests().Count == 1 && server.DeleteAssetRequests()[0].Path.EndsWith("/asset-test-2", StringComparison.Ordinal), "failed entry must compensate its newly uploaded asset-2 through the local delete API");
            Assert(GetField(slot2, "Bytes") != null && Descendants<Image>(rows2).Count() == 1, "failed save must retain the explicitly picked in-memory image for retry");

            server.EntryMode = "ok";
            Click((Button)s.Main.FindName("ExcerptSave")!);
            WaitFor(() => server.UploadRequests().Count == 2 && server.EntryRequests().Count == 2 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "retry after image save failure did not complete");
            Assert(!IsOpen(s.Main), "successful image retry should close the editor");
            Assert(server.DeleteAssetRequests().Count == 1, "successful image save must keep its newly uploaded asset");
            Assert(((IDictionary)GetField(s.Main, "excerptDraftImages")!).Count == 0, "successful save or close must clear the in-memory image bytes");
            var uploads = server.UploadRequests();
            var entries = server.EntryRequests();
            using (var uploadDoc = JsonDocument.Parse(uploads[0].Body))
            {
                var up = uploadDoc.RootElement;
                Assert(up.GetProperty("name").GetString() == Path.GetFileName(imagePath), "upload must use the selected local image file name");
                Assert(up.GetProperty("mime").GetString() == "image/png", "upload must use the local image MIME");
                Assert(Convert.FromBase64String(up.GetProperty("data").GetString() ?? "").SequenceEqual(png), "upload must carry exactly the selected local image bytes");
            }
            var firstUploadAt = server.Requests().FindIndex(r => r == uploads[0]);
            var firstEntryAt = server.Requests().FindIndex(r => r == entries[0]);
            Assert(firstUploadAt >= 0 && firstEntryAt > firstUploadAt, "asset upload must finish before CreateEntryAsync references it");
            using (var entryDoc = JsonDocument.Parse(entries[0].Body))
            {
                var blocks = entryDoc.RootElement.GetProperty("blocks").EnumerateArray().ToList();
                Assert(blocks.Count == 1 && blocks[0].GetProperty("type").GetString() == "image", "confirmed image-only excerpt must save one image block");
                Assert(blocks[0].GetProperty("assetId").GetString() == "asset-test-2", "saved image must reference the encrypted asset returned by the upload API");
                Assert(blocks[0].GetProperty("alt").GetString() == "实验图", "saved image must keep the selected alt text");
                Assert(!entries[0].Body.Contains("无关前文") && !entries[0].Body.Contains("无关后文") && !entries[0].Body.Contains("not-picked-") && !entries[0].Body.Contains("finedu-draft-image:"), "saved image entry must contain no adjacent text, unpicked filename or draft slot token");
                Assert(!entries[0].Body.Contains("file:///") && !entries[0].Body.Contains("data:image") && !entries[0].Body.Contains("http://") && !entries[0].Body.Contains("https://"), "saved image block must store an encrypted local asset reference, not a source/remote URL");
            }
        }
        finally
        {
            File.Delete(imagePath);
            File.Delete(unpickedPath);
            File.Delete(badPickPath);
        }
    }

    private static void TeacherIsolation()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(true);
        s.UseServer(server);
        const string answer = "教师可引用这句回答。后一句无关。";
        var conv = s.AddConversation("请设计教学",
            new MsgSpec("user", "请设计教学", "tutor", "教学顾问", "turn-t1"),
            new MsgSpec("assistant", answer, "tutor", "教学顾问", "turn-t1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        SelectPhrase(view, "教师可引用这句回答");
        var quote = (Button)s.Main.FindName("AddSelectionQuote")!;
        var add = (Button)s.Main.FindName("AddToNotebook")!;
        Assert(quote.Visibility == Visibility.Visible && quote.IsEnabled, "teacher must keep the conversation quote action");
        Assert(add.Visibility == Visibility.Collapsed && !add.IsEnabled, "teacher must not see/enable 加入整理本");
        var toolbar = (Border)s.Main.FindName("SelectionToolbar")!;
        Assert(toolbar.Visibility == Visibility.Visible, "teacher selection toolbar should still appear for quoting");
        Click(add);
        Pump(120);
        Assert(!IsOpen(s.Main), "Clicking the hidden excerpt action must not open the editor for a teacher");
        Assert(server.Requests().All(r => !r.Path.Contains("/notebook", StringComparison.Ordinal)), "teacher must never reach notebook APIs");
        Click(quote);
        Pump(80);
        Assert((string)GetProp(s.Main, "CurrentQuoteText")! == "教师可引用这句回答", "teacher quote must remain exact");
    }

    private static void AppendDuplicateCancel()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        const string answer = "前半句甲，关键一。中间句不要。后半句乙，关键二。收尾无关。";
        var conv = s.AddConversation("数学问题",
            new MsgSpec("user", "数学问题", "practice", "练习生成", "turn-a"),
            new MsgSpec("assistant", answer, "practice", "练习生成", "turn-a"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        SelectPhrase(view, "关键一");
        var add = (Button)s.Main.FindName("AddToNotebook")!;
        Click(add);
        Pump(80);
        Assert(IsOpen(s.Main) && (string)GetProp(s.Main, "ExcerptDraftMarkdown")! == "关键一", "first partial excerpt wrong");
        WaitTags(s);
        var note = (TextBox)s.Main.FindName("ExcerptNote")!;
        var subject = (TextBox)s.Main.FindName("ExcerptSubject")!;
        var topic = (TextBox)s.Main.FindName("ExcerptTopic")!;
        note.Text = "先保留备注";
        subject.Text = "自定义科目";
        topic.Text = "自定义知识点";
        ((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue = "understood";
        ((WrapPanel)s.Main.FindName("ExcerptTagsPanel")!).Children.OfType<CheckBox>().First().IsChecked = true;

        SelectPhrase(view, "关键二");
        Assert(add.Visibility == Visibility.Visible, "continuing selection in the same answer must keep 加入整理本 available");
        Click(add);
        Pump(100);
        var content = (TextBox)s.Main.FindName("ExcerptContent")!;
        Assert(content.Text == "关键一\n\n关键二", "same-answer selections must append in order: " + content.Text);
        Assert(note.Text == "先保留备注" && subject.Text == "自定义科目" && topic.Text == "自定义知识点", "append must preserve edited metadata");
        Assert(((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue as string == "understood", "append must preserve mastery");
        Assert(((WrapPanel)s.Main.FindName("ExcerptTagsPanel")!).Children.OfType<CheckBox>().First().IsChecked == true, "append must preserve tags");
        Assert(server.EntryRequests().Count == 0, "append is preview-only until confirmation");

        SelectPhrase(view, "关键二");
        Click(add);
        Pump(80);
        Assert(content.Text == "关键一\n\n关键二", "duplicate selection must not be appended again");
        Assert(((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("已在当前摘录中", StringComparison.Ordinal), "duplicate selection should explain why nothing was appended");

        Click((Button)s.Main.FindName("ExcerptCancel")!);
        Pump(80);
        Assert(!IsOpen(s.Main), "cancel must close the card");
        Assert(content.Text.Length == 0 && note.Text.Length == 0, "cancel must clear the draft inputs");
        Assert(server.EntryRequests().Count == 0, "cancel must never write");

        // A fresh selection after cancel opens a fresh auto-filled, empty draft.
        SelectPhrase(view, "收尾无关");
        Click(add);
        Pump(80);
        Assert(IsOpen(s.Main) && content.Text == "收尾无关", "new draft after cancel must contain only the new selection");
        Assert(note.Text.Length == 0 && topic.Text == "未分类", "new draft must not inherit cancelled inputs");
        string key = (string)GetProp(s.Main, "ExcerptDraftSource")!.GetType().GetProperty("SessionId")!.GetValue(GetProp(s.Main, "ExcerptDraftSource"))!;
        Assert(key == (string)GetProp(conv.Entry, "ConversationId")!, "new draft must keep the real source");
        Click((Button)s.Main.FindName("ExcerptCancel")!);
    }

    private static void CrossBlock()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        const string answer = "前文无关。第一块选中句\n\n第二块选中句。后文无关。";
        var conv = s.AddConversation("跨块问题",
            new MsgSpec("user", "跨块问题", "coach", "学习教练", "turn-b"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-b"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        SelectRange(view, "第一块选中句", "第二块选中句");
        var snapshot = GetProp(s.Main, "CurrentSelectionSnapshot")!;
        Assert((bool)GetProp(snapshot, "StructureExact")!, "cross-paragraph selection must remain exact");
        var fragments = ((IEnumerable)GetProp(snapshot, "Fragments")!).Cast<object>().ToList();
        Assert(fragments.Count == 2, $"expected two paragraph fragments, got {fragments.Count}");
        Assert(((string)GetProp(fragments[0], "Text")!).Trim() == "第一块选中句" && ((string)GetProp(fragments[1], "Text")!).Trim() == "第二块选中句",
            $"fragments must contain only the selected paragraphs; actual=[{(string)GetProp(fragments[0], "Text")!}] / [{(string)GetProp(fragments[1], "Text")!}]");
        Click((Button)s.Main.FindName("AddToNotebook")!);
        Pump(80);
        var content = (TextBox)s.Main.FindName("ExcerptContent")!;
        Assert(content.Text == "第一块选中句\n\n第二块选中句", "preview must order cross-block selection: " + content.Text);
        Assert(!content.Text.Contains("前文无关") && !content.Text.Contains("后文无关"), "cross-block must not drag in surrounding paragraphs");
        WaitTags(s);
        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 1 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "cross-block save did not finish");
        using var doc = JsonDocument.Parse(server.EntryRequests()[0].Body);
        var blocks = doc.RootElement.GetProperty("blocks").EnumerateArray().ToList();
        Assert(blocks.Count == 2, $"cross-block payload expected 2 blocks, got {blocks.Count}");
        Assert(blocks.All(b => b.GetProperty("type").GetString() == "text"), "cross-block paragraphs should be text blocks");
        Assert(blocks[0].GetProperty("text").GetString() == "第一块选中句" && blocks[1].GetProperty("text").GetString() == "第二块选中句", "cross-block payload order/content wrong");
        Assert(!server.EntryRequests()[0].Body.Contains("前文无关") && !server.EntryRequests()[0].Body.Contains("后文无关"), "payload must not contain unrelated paragraphs");
    }

    private static void RichStructures()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        const string answer = "前文。先看公式 $a^2+b^2=c^2$ 结束。后文。\n\n- 列表甲\n- 列表乙\n\n> 引用一句\n\n```python\nx = 1\ny = 2\n```\n\n| 名称 | 值 |\n| --- | --- |\n| 甲 | 1 |\n| 乙 | 2 |";
        var conv = s.AddConversation("数学与表格",
            new MsgSpec("user", "数学与表格", "review", "学习点评", "turn-r"),
            new MsgSpec("assistant", answer, "review", "学习点评", "turn-r"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var add = (Button)s.Main.FindName("AddToNotebook")!;
        SelectRange(view, "先看公式", "结束。");
        Click(add);
        Pump(90);
        if (!IsOpen(s.Main))
        {
            var snap = GetProp(s.Main, "CurrentSelectionSnapshot");
            throw new Exception("formula selection did not open preview; snapshot exact=" + (snap == null ? "null" : GetProp(snap, "StructureExact")!.ToString()) + " text=" + (snap == null ? "" : (string)GetProp(snap, "Text")!));
        }
        var content = (TextBox)s.Main.FindName("ExcerptContent")!;
        Assert(content.Text == "先看公式 $a^2+b^2=c^2$ 结束。", "inline formula must keep restorable $...$ and exclude surrounding text; got: " + content.Text);
        Assert(!content.Text.Contains("前文") && !content.Text.Contains("后文"), "formula selection must not include outside paragraph text");

        SelectRange(view, "列表甲", "列表乙");
        Click(add);
        Pump(80);
        Assert(content.Text == "先看公式 $a^2+b^2=c^2$ 结束。\n\n- 列表甲\n- 列表乙", "selected list items must serialize as a list in selection order; got: " + content.Text);

        SelectPhrase(view, "引用一句");
        Click(add);
        Pump(80);
        Assert(content.Text.EndsWith("\n\n> 引用一句", StringComparison.Ordinal), "selected quote must serialize as a quote; got: " + content.Text);

        // Only the first line of the fenced code is explicitly selected: the second line must not be added.
        SelectPhrase(view, "x = 1");
        Click(add);
        Pump(80);
        Assert(content.Text.EndsWith("\n\n```python\nx = 1\n```", StringComparison.Ordinal), "partial code must preserve language and only the selected line; got: " + content.Text);
        Assert(!content.Text.Contains("y = 2", StringComparison.Ordinal), "unselected code line leaked into preview");

        // The rendered table is an atomic card: an explicit click on that card is the selection gesture.
        var second = s.AddConversation("表格问题",
            new MsgSpec("user", "表格问题", "review", "学习点评", "turn-t"),
            new MsgSpec("assistant", "| 名称 | 值 |\n| --- | --- |\n| 甲 | 1 |\n| 乙 | 2 |", "review", "学习点评", "turn-t"));
        s.Select(second);
        var tableView = s.ViewFor(second, 1);
        ClickAtomicCard(tableView);
        var snapT = GetProp(s.Main, "CurrentSelectionSnapshot") ?? throw new Exception("table card was not capturable");
        Assert((bool)GetProp(snapT, "StructureExact")!, "explicit table selection must be structurally exact");
        Click(add);
        Pump(120);
        Assert(((TextBlock)s.Main.FindName("ExcerptStatus")!).Text.Contains("另一条回答", StringComparison.Ordinal),
            "selecting a different answer while a preview is open must be refused without changing the current preview");
        Assert(content.Text.EndsWith("```python\nx = 1\n```", StringComparison.Ordinal) && !content.Text.Contains("名称", StringComparison.Ordinal),
            "refusing another answer must leave the current preview untouched");
        // Return to the original answer and append its explicitly clicked table card to the same draft.
        s.Select(conv);
        var richView = s.ViewFor(conv, 1);
        ClickAtomicCard(richView);
        var snapTable = GetProp(s.Main, "CurrentSelectionSnapshot") ?? throw new Exception("table card in the original answer was not captured");
        Assert((bool)GetProp(snapTable, "StructureExact")!, "table card in the original answer must be structurally exact");
        Click(add);
        Pump(100);
        Assert(IsOpen(s.Main), "adding the table to the open draft must keep the editor open");
        Assert(content.Text.StartsWith("先看公式 $a^2+b^2=c^2$ 结束。", StringComparison.Ordinal) && content.Text.Contains("引用一句", StringComparison.Ordinal),
            "appending the table must keep previously selected blocks");
        Assert(content.Text.Contains("| 名称 | 值 |", StringComparison.Ordinal) && content.Text.Contains("| 甲 | 1 |", StringComparison.Ordinal) &&
               content.Text.Contains("| 乙 | 2 |", StringComparison.Ordinal), "selected table must keep rows/columns; got: " + content.Text);
        WaitTags(s);
        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 1 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "rich save did not finish");
        using var doc = JsonDocument.Parse(server.EntryRequests()[0].Body);
        var blocks = doc.RootElement.GetProperty("blocks").EnumerateArray().ToList();
        var types = blocks.Select(b => b.GetProperty("type").GetString()).ToArray();
        Assert(types.SequenceEqual(new[] { "text", "formula", "text", "list", "quote", "code", "table" }), "expected ordered inline formula as a restorable block, got: " + string.Join(",", types));
        Assert(blocks[0].GetProperty("text").GetString() == "先看公式", "text before inline formula wrong");
        var formula = blocks[1];
        Assert(formula.GetProperty("latex").GetString() == "a^2+b^2=c^2" && formula.GetProperty("fallback").GetString() == "a^2+b^2=c^2", "inline formula must keep LaTeX and fallback");
        Assert(blocks[2].GetProperty("text").GetString() == "结束。", "text after inline formula wrong");
        var list = blocks[3];
        Assert(list.GetProperty("ordered").GetBoolean() == false && list.GetProperty("items").EnumerateArray().Select(i => i.GetString()).SequenceEqual(new[] { "列表甲", "列表乙" }), "list block wrong");
        Assert(blocks[4].GetProperty("text").GetString() == "引用一句", "quote block wrong");
        var code = blocks[5];
        Assert(code.GetProperty("language").GetString() == "python" && code.GetProperty("text").GetString() == "x = 1", "code block must only contain selected source line");
        var table = blocks[6];
        var rows = table.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(c => c.GetString()).ToArray()).ToArray();
        Assert(rows.Length == 3 && rows[0].SequenceEqual(new[] { "名称", "值" }) && rows[2].SequenceEqual(new[] { "乙", "2" }), "table rows must exclude divider and keep 3x2 cells");
    }

    private static void DuplicateAndFailure()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        const string answer = "重复保存测试的半句。其他内容。";
        var conv = s.AddConversation("数学问题",
            new MsgSpec("user", "数学问题", "coach", "学习教练", "turn-d"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-d"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        SelectPhrase(view, "重复保存测试的半句");
        Click((Button)s.Main.FindName("AddToNotebook")!);
        Pump(80);
        WaitTags(s);
        var content = (TextBox)s.Main.FindName("ExcerptContent")!;
        var note = (TextBox)s.Main.FindName("ExcerptNote")!;
        var subject = (TextBox)s.Main.FindName("ExcerptSubject")!;
        var topic = (TextBox)s.Main.FindName("ExcerptTopic")!;
        ((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue = "unfamiliar";
        ((WrapPanel)s.Main.FindName("ExcerptTagsPanel")!).Children.OfType<CheckBox>().First().IsChecked = true;
        content.Text = "编辑后的摘录内容";
        note.Text = "失败时这段备注要保留";
        subject.Text = "数学";
        topic.Text = "易错点";

        server.EntryMode = "duplicate";
        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 1 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "duplicate response not handled");
        Assert(IsOpen(s.Main), "duplicate must keep the editor open");
        Assert(content.Text == "编辑后的摘录内容" && note.Text == "失败时这段备注要保留" && subject.Text == "数学" && topic.Text == "易错点", "duplicate must preserve every edited input");
        Assert(((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue as string == "unfamiliar", "duplicate must preserve mastery");
        Assert(((WrapPanel)s.Main.FindName("ExcerptTagsPanel")!).Children.OfType<CheckBox>().First().IsChecked == true, "duplicate must preserve tags");
        var status = ((TextBlock)s.Main.FindName("ExcerptStatus")!).Text;
        Assert(status.Contains("已有相同", StringComparison.Ordinal) && status.Contains("保留", StringComparison.Ordinal), "duplicate needs a visible warning and retention hint; got: " + status);

        server.EntryMode = "fail";
        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 2 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "failure response not handled");
        Assert(IsOpen(s.Main), "failed save must keep the editor open");
        Assert(content.Text == "编辑后的摘录内容" && note.Text == "失败时这段备注要保留" && topic.Text == "易错点", "failure must preserve every edited input");
        status = ((TextBlock)s.Main.FindName("ExcerptStatus")!).Text;
        Assert(status.Contains("保存失败", StringComparison.Ordinal) && status.Contains("输入已保留", StringComparison.Ordinal), "failure status must explain retained input; got: " + status);

        // Retry after failure uses the same edited values and closes only on confirmed success.
        server.EntryMode = "ok";
        Click((Button)s.Main.FindName("ExcerptSave")!);
        WaitFor(() => server.EntryRequests().Count == 3 && !(bool)GetField(s.Main, "excerptEditorBusy")!, "retry did not finish");
        Assert(!IsOpen(s.Main), "successful retry must close the editor");
        using var doc = JsonDocument.Parse(server.EntryRequests()[2].Body);
        Assert(doc.RootElement.GetProperty("note").GetString() == "失败时这段备注要保留", "retry must send retained note");
        Assert(doc.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() == "编辑后的摘录内容", "retry must send retained edited content");
        Assert(doc.RootElement.GetProperty("tags").GetArrayLength() == 1, "retry must send retained tag selection");
    }

    private static void NotebookManagementSmoke()
    {
        using var server = new FakeStudio();
        using var s = new UiSession(false);
        s.UseServer(server);
        var conv = s.AddConversation("请解释复利",
            new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var prompt = (TextBox)s.Main.FindName("Prompt")!;
        prompt.Text = "未发送的原聊天草稿";
        var journalCount = s.Main.GetType().GetField("taskSidebarVisibleEntries", AnyInstance | BindingFlags.DeclaredOnly);
        Assert(journalCount != null, "sidebar visible collection missing");
        var numbers = server.Requests().Count;
        var notebookButton = (Button)s.Main.FindName("NotebookButton")!;
        Click(notebookButton);
        WaitFor(() => ((System.Collections.ICollection)GetField(s.Main, "notebookEntries")!).Count == 2 &&
            Descendants<Button>(s.Main).Any(b => b.Content?.ToString() == "编辑"), "embedded notebook did not load two entries");
        SwitchNotebookToCardEditing(s.Main);
        var host = (FrameworkElement)s.Main.FindName("NotebookHost")!;
        Assert(host.Visibility == Visibility.Visible, "notebook should replace content in MainWindow");
        Assert(Descendants<Window>(s.Main).Count() == 0 && !Application.Current.Windows.OfType<Window>().Any(w => w.GetType().Name is "StudioWindow" or "NotebookWindow" or "EntryEditorWindow"), "notebook must not open old windows");
        Assert(Descendants<TextBlock>(host).Any(t => t.Text.Contains("共 2 条摘录", StringComparison.Ordinal)), "notebook metadata total not shown");
        WaitFor(() => Descendants<MarkdownView>(host).Any(v => Descendants<FlowDocumentScrollViewer>(v).Any(d => ContentText(d).Contains("复利只取半句。", StringComparison.Ordinal))), "stored excerpt not rendered");
        WaitFor(() => Descendants<Image>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(i => i.Source != null), "stored locally encrypted image did not load from the authenticated API");
        Assert(Descendants<TextBlock>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(t => t.Text.Contains("本地加密图片：复习图.png", StringComparison.Ordinal)), "notebook image needs a local encrypted image caption");

        Button CardButton(int card, string text) => Descendants<Button>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[card]).Single(b => b.Content?.ToString() == text);
        Click(CardButton(0, "遮住复现"));
        Assert(!Descendants<MarkdownView>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(), "masked card must hide stored excerpt");
        Assert(Descendants<TextBlock>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(t => t.Text.Contains("内容已遮挡", StringComparison.Ordinal)), "masked card needs recall prompt");
        Click(CardButton(0, "显示答案"));
        Assert(Descendants<MarkdownView>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(), "revealing masked card did not restore excerpt");

        var search = (TextBox)GetField(s.Main, "notebookSearch")!;
        search.Text = "不存在的检索词";
        Click(Descendants<Button>(host).Single(b => b.Content?.ToString() == "搜索"));
        WaitFor(() => ((System.Collections.ICollection)GetField(s.Main, "notebookEntries")!).Count == 0 && !(bool)GetField(s.Main, "notebookBusy")!, "empty notebook search did not finish");
        Assert(server.Requests().Any(r => r.Method == "GET" && r.Path.Contains("query=", StringComparison.Ordinal)), "search must query the local API, not filter a stale list");
        search.Text = "";
        Click(Descendants<Button>(host).Single(b => b.Content?.ToString() == "搜索"));
        WaitFor(() => ((System.Collections.ICollection)GetField(s.Main, "notebookEntries")!).Count == 2, "clearing notebook search did not restore entries");

        var patchBefore = server.Requests().Count(r => r.Method == "PATCH");
        Click(CardButton(0, "不熟"));
        WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && server.NoteMastery == "unfamiliar" &&
            Descendants<TextBlock>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(t => t.Text == "掌握：不熟"), "quick mastery was not saved and re-rendered");

        Click(CardButton(0, "编辑"));
        WaitFor(() => GetField(s.Main, "notebookEditState") != null, "inline editor did not open");
        Assert(Descendants<Window>(s.Main).Count() == 0 && !Application.Current.Windows.OfType<Window>().Any(w => w.GetType().Name is "StudioWindow" or "NotebookWindow" or "EntryEditorWindow"), "inline editor must not open EntryEditorWindow");
        var content = (TextBox)GetField(s.Main, "studyNoteEditContent")!;
        var note = (TextBox)GetField(s.Main, "studyNoteEditNote")!;
        var subject = (TextBox)GetField(s.Main, "studyNoteEditSubject")!;
        var topic = (TextBox)GetField(s.Main, "studyNoteEditTopic")!;
        Assert(content.Text == "复利只取半句。" && note.Text == "原备注" && subject.Text == "数学" && topic.Text == "复利", "inline editor did not carry stored editable fields");
        content.Text = "取消时不应写入的变化";
        note.Text = "取消时不应写入的备注";
        Click(Descendants<Button>(host).Single(b => b.Content?.ToString() == "取消"));
        Assert(GetField(s.Main, "notebookEditState") == null && server.NoteContent == "复利只取半句。" && server.NoteRemark == "原备注", "cancel must discard edits without any write");
        Assert(server.Requests().Count(r => r.Method == "PATCH") == patchBefore + 1, "cancel issued an unexpected PATCH");

        Click(CardButton(0, "编辑"));
        WaitFor(() => GetField(s.Main, "notebookEditState") != null, "second inline editor did not open");
        content = (TextBox)GetField(s.Main, "studyNoteEditContent")!;
        note = (TextBox)GetField(s.Main, "studyNoteEditNote")!;
        subject = (TextBox)GetField(s.Main, "studyNoteEditSubject")!;
        topic = (TextBox)GetField(s.Main, "studyNoteEditTopic")!;
        content.Text = "复利只取半句（已改）";
        note.Text = "修改后备注";
        subject.Text = "数学";
        topic.Text = "复利";
        var patchCount = server.Requests().Count(r => r.Method == "PATCH" && r.Path.EndsWith("/entries/note-1", StringComparison.Ordinal));
        Click((Button)GetField(s.Main, "studyNoteEditSave")!);
        WaitFor(() => !(bool)GetField(s.Main, "notebookBusy")! && GetField(s.Main, "notebookEditState") == null &&
            Descendants<TextBlock>((DependencyObject)((StackPanel)GetField(s.Main, "notebookCards")!).Children[0]).Any(t => t.Text.Contains("修改后备注", StringComparison.Ordinal)), "inline notebook save did not persist and re-render");
        var patches = server.Requests().Where(r => r.Method == "PATCH" && r.Path.EndsWith("/entries/note-1", StringComparison.Ordinal)).ToList();
        Assert(patches.Count == patchCount + 1 && server.NoteContent == "复利只取半句（已改）" && server.NoteRemark == "修改后备注", "confirmed save did not send edited values");
        using (var doc = JsonDocument.Parse(patches[^1].Body))
        {
            Assert(doc.RootElement.GetProperty("blocks")[0].GetProperty("text").GetString() == "复利只取半句（已改）" && doc.RootElement.GetProperty("note").GetString() == "修改后备注" && doc.RootElement.GetProperty("mastery").GetString() == "unfamiliar", "saved payload must keep edited text/note/mastery");
            Assert(doc.RootElement.GetProperty("blocks").EnumerateArray().Any(b => b.GetProperty("type").GetString() == "image" && b.GetProperty("assetId").GetString() == "asset-note-1"), "editing text must preserve the selected local image block reference");
        }
        Click(Descendants<Button>(host).Single(b => b.Content?.ToString() == "← 返回对话"));
        Assert(host.Visibility != Visibility.Visible && prompt.Text == "未发送的原聊天草稿" && ReferenceEquals(((ListBox)s.Main.FindName("History")!).SelectedItem, conv.Entry), "returning from notebook must keep draft and selected conversation");
    }

    private static void MergedUsageAndQuoteCoexist()
    {
        using var s = new UiSession(false);
        var conv = s.AddConversation("请解释复利。",
            new MsgSpec("user", "请解释复利。", "coach", "学习教练", "turn-merged-usage"),
            new MsgSpec("assistant", "前文略。复利是把利息计入本金，再计算下一期。后文略。", "coach", "学习教练", "turn-merged-usage"));
        var usageType = Product.GetType("FinEduApp.JobUsage", true)!;
        var usage = Activator.CreateInstance(usageType,
            new object?[] { 2L, 1000L, 200L, 1200L, 600L, 400L, true, 50L, 1000L, 128000 })!;
        var jobInfo = Product.GetType("FinEduApp.JobInfo", true)!;
        SetField(conv.Entry, "info", Activator.CreateInstance(jobInfo, new object?[] {
            "turn-merged-usage", "completed", "前文略。复利是把利息计入本金，再计算下一期。后文略。", "",
            null, null, null, null, null, usage, null, null, null, null, null, null })!);
        s.Select(conv);
        Invoke(s.Main, "Render");
        Pump(180);
        var bar = (Border)s.Main.FindName("UsageBar")!;
        var composer = (Border)s.Main.FindName("Composer")!;
        var area = (Grid)s.Main.FindName("TaskArea")!;
        string Text(string name) => ((TextBlock)s.Main.FindName(name)!).Text;
        Assert(bar.IsVisible && composer.IsAncestorOf(bar), "measured usage must be visible inside the merged coach composer");
        Assert(Text("UsageActivity").EndsWith(" 2 步", StringComparison.Ordinal) &&
               Text("UsageVolume") == "1.2K tok · 缓存命中 60%" && Text("UsageContextValue") == "0.8%",
            $"merged usage did not reflect the measured job: {Text("UsageActivity")} / {Text("UsageVolume")} / {Text("UsageContextValue")}");
        var view = s.ViewFor(conv, 1);
        SelectPhrase(view, "再计算下一期");
        WaitFor(() => ((Border)s.Main.FindName("SelectionToolbar")!).Visibility == Visibility.Visible,
            "selection toolbar missing while usage is visible");
        Assert(bar.IsVisible && Text("UsageVolume") == "1.2K tok · 缓存命中 60%", "selecting a phrase must not hide or reset measured usage");
        Click((Button)s.Main.FindName("AddSelectionQuote")!);
        Pump(160);
        var quote = (Border)s.Main.FindName("QuoteBar")!;
        Assert(quote.IsVisible && ((TextBlock)s.Main.FindName("QuotePreview")!).Text == "再计算下一期",
            "exact half sentence did not become the pending quote");
        Rect R(FrameworkElement element)
        {
            var origin = element.TranslatePoint(new Point(0, 0), area);
            return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
        }
        var cr = R(composer);
        var qr = R(quote);
        var ur = R(bar);
        Assert(qr.Top >= cr.Top - 1 && ur.Bottom <= cr.Bottom + 1, "quote and usage must both remain inside the composer card");
        Assert(qr.Bottom <= ur.Top + 1, $"quote row must not overlap usage: quote.bottom={qr.Bottom:0.#}, usage.top={ur.Top:0.#}");
        var shots = Path.Combine(ProofRoot(), "screenshots");
        Directory.CreateDirectory(shots);
        PrepareVisibleShot(s.Main);
        SaveVisualPng(s.Main, Path.Combine(shots, "08-merged-usage-and-quote.png"));
    }

    private static void VisualEvidenceScreenshots()
    {
        var shots = Path.Combine(ProofRoot(), "screenshots");
        Directory.CreateDirectory(shots);
        string Shot(string name) => Path.Combine(shots, name);
        object Summary(string id, string subject, string stage, string topic)
        {
            var summary = Activator.CreateInstance(Product.GetType("FinEduApp.StudioSessionSummary", true)!, true)!;
            SetProp(summary, "Id", id); SetProp(summary, "Title", topic); SetProp(summary, "Subject", subject);
            SetProp(summary, "Stage", stage); SetProp(summary, "Topic", topic);
            return summary;
        }
        void SaveUi(MainWindow main, string name)
        {
            PrepareVisibleShot(main);
            SaveVisualPng(main, Shot(name));
        }

        // Student: exact half-sentence toolbar -> pending quote with a persisted follow-up -> inline excerpt preview.
        using (var server = new FakeStudio())
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            var conv = s.AddConversation("请解释复利。",
                new MsgSpec("user", "请解释复利。", "coach", "学习教练", "turn-shot-1"),
                new MsgSpec("assistant", "前文略。复利是把利息计入本金，再计算下一期。后文略。", "coach", "学习教练", "turn-shot-1"),
                new MsgSpec("user", "追问：为什么按年复利？", "coach", "学习教练", "turn-shot-2"),
                new MsgSpec("assistant", "因为每个计息期末才结算一次。", "coach", "学习教练", "turn-shot-2"));
            Invoke(s.Main, "TaskSidebarApplySessionSummary", conv.Entry, Summary("session-shot-s1", "数学", "", "复利"));
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            SelectPhrase(view, "再计算下一期");
            WaitFor(() => ((Border)s.Main.FindName("SelectionToolbar")!).Visibility == Visibility.Visible &&
                ((Border)s.Main.FindName("SelectionToolbar")!).ActualWidth > 0, "selection toolbar must be laid out for visual evidence");
            SaveUi(s.Main, "01-student-selection-toolbar.png");
            Click((Button)s.Main.FindName("AddSelectionQuote")!);
            Pump(100);
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "quote evidence needs the visible quote card");
            SaveUi(s.Main, "02-student-quote-and-followup.png");

            Click((Button)s.Main.FindName("AddToNotebook")!);
            WaitFor(() => IsOpen(s.Main), "excerpt preview must open for visual evidence");
            WaitTags(s);
            ((TextBox)s.Main.FindName("ExcerptSubject")!).Text = "数学";
            ((TextBox)s.Main.FindName("ExcerptTopic")!).Text = "复利";
            ((TextBox)s.Main.FindName("ExcerptNote")!).Text = "只记半句，注意每期结算。";
            ((ComboBox)s.Main.FindName("ExcerptMastery")!).SelectedValue = "fuzzy";
            var tagBoxes = ((WrapPanel)s.Main.FindName("ExcerptTagsPanel")!).Children.OfType<CheckBox>().ToList();
            if (tagBoxes.Count > 0) tagBoxes[0].IsChecked = true;
            Pump(100);
            SaveUi(s.Main, "03-student-inline-excerpt-preview.png");
            Assert(server.EntryRequests().Count == 0, "visual preview must not write before confirmation");
        }

        // Embedded notebook in the original MainWindow, with synthetic encrypted-image fixture.
        using (var server = new FakeStudio())
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            var conv = s.AddConversation("请解释复利。",
                new MsgSpec("user", "请解释复利。", "coach", "学习教练", "turn-note-shot"),
                new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-note-shot"));
            Invoke(s.Main, "TaskSidebarApplySessionSummary", conv.Entry, Summary("session-note-shot", "数学", "", "复利"));
            s.Select(conv);
            Click((Button)s.Main.FindName("NotebookButton")!);
            WaitFor(() => ((ICollection)GetField(s.Main, "notebookEntries")!).Count == 2 &&
                Descendants<Button>(s.Main).Any(b => b.Content?.ToString() == "编辑"), "notebook fixture did not load");
            SwitchNotebookToCardEditing(s.Main);
            WaitFor(() => Descendants<MarkdownView>(s.Main.FindName("NotebookHost") as DependencyObject ?? s.Main)
                .Any(v => Descendants<FlowDocumentScrollViewer>(v).Any(d => ContentText(d).Contains("复利只取半句。", StringComparison.Ordinal))),
                "notebook text not rendered for visual evidence");
            WaitFor(() => Descendants<Image>(s.Main).Any(i => i.Source != null && i.ActualWidth > 0), "notebook image not rendered for visual evidence");
            SaveUi(s.Main, "04-student-embedded-notebook.png");
        }

        // Teacher: metadata line, independent expansion and action rows (no notebook action in the selection bar).
        using (var s = new UiSession(true))
        {
            var first = s.AddConversation("设计函数概念导入",
                new MsgSpec("user", "设计函数概念导入", "tutor", "备课讨论", "turn-teach-1"),
                new MsgSpec("assistant", "用行程与速度的对应关系引入函数。", "tutor", "备课讨论", "turn-teach-1"),
                new MsgSpec("assistant", "补充一个生活情境作为迁移练习。", "review", "作业点评", "turn-teach-2"));
            var second = s.AddConversation("准备函数单调性练习",
                new MsgSpec("user", "准备函数单调性练习", "tutor", "备课讨论", "turn-teach-3"),
                new MsgSpec("assistant", "由浅入深安排三道题。", "tutor", "备课讨论", "turn-teach-3"));
            Invoke(s.Main, "TaskSidebarApplySessionSummary", first.Entry, Summary("session-shot-t1", "数学", "高一", "函数概念"));
            Invoke(s.Main, "TaskSidebarApplySessionSummary", second.Entry, Summary("session-shot-t2", "数学", "高一", "函数单调性"));
            s.Select(first);
            Invoke(first.Entry, "ToggleSidebarExpanded");
            Invoke(s.Main, "TaskSidebarRefreshHistoryRows");
            Pump(120);
            SaveUi(s.Main, "05-teacher-sidebar-expanded.png");
            var teacherShot = s.ViewFor(first, 1);
            SelectPhrase(teacherShot, "行程与速度");
            WaitFor(() => ((Border)s.Main.FindName("SelectionToolbar")!).Visibility == Visibility.Visible, "teacher quote toolbar not visible");
            Assert(((Button)s.Main.FindName("AddToNotebook")!).Visibility != Visibility.Visible, "teacher screenshot must not expose notebook action");
            SaveUi(s.Main, "06-teacher-quote-only-toolbar.png");
        }

        // Export preview rendered inside the original MainWindow from the synthetic local endpoint.
        using (var server = new FakeStudio())
        using (var s = new UiSession(false))
        {
            s.UseServer(server);
            var conv = s.AddConversation("请解释复利",
                new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
                new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-1"));
            var jobInfo = Product.GetType("FinEduApp.JobInfo", true)!;
            SetField(conv.Entry, "info", Activator.CreateInstance(jobInfo,
                new object?[] { "turn-1", "completed", "复利是把利息计入本金。", "", null, null, null, null, null, null, null, null, null, null, null, null })!);
            var link = typeof(MainWindow).GetMethod("ChatLinkFor", AnyInstance)!.Invoke(s.Main, new[] { conv.Entry })!;
            SetField(link, "SessionId", "session-fixture-1");
            s.Select(conv);
            Invoke(s.Main, "Render");
            Pump(80);
            Click((Button)s.Main.FindName("ExportConversation")!);
            WaitFor(() => GetField(s.Main, "conversationExportData") != null && !(bool)GetField(s.Main, "conversationExportBusy")!, "export preview did not load for visual evidence");
            var include = (CheckBox)GetField(s.Main, "conversationExportIncludeResults")!;
            include.IsChecked = true;
            include.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, include));
            WaitFor(() => ((TextBlock)GetField(s.Main, "conversationExportSummary")!).Text.Contains("附加 1 轮生成结果") &&
                GetField(s.Main, "conversationExportData") != null && !(bool)GetField(s.Main, "conversationExportBusy")!, "export with results did not load");
            SaveUi(s.Main, "07-export-preview-in-mainwindow.png");
        }
        foreach (var file in Directory.GetFiles(shots, "*.png"))
            Assert(new FileInfo(file).Length > 10000, "rendered screenshot unexpectedly empty: " + Path.GetFileName(file));
    }

    /// <summary>
    /// 用户气泡不再重复动作标签，并把输入文字在气泡内居中；助手气泡保持原有的左对齐标签。
    /// </summary>
    private static void UserBubbleDropsActionTagAndCentersText()
    {
        using var s = new UiSession(false);
        var conv = s.AddConversation("请解释复利",
            new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", "复利是把利息计入本金。", "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var list = (ItemsControl)s.Main.FindName("ConversationList")!;
        list.UpdateLayout();
        s.Main.UpdateLayout();
        var userContainer = list.ItemContainerGenerator.ContainerFromIndex(0) as DependencyObject;
        var assistantContainer = list.ItemContainerGenerator.ContainerFromIndex(1) as DependencyObject;
        Assert(userContainer != null && assistantContainer != null, "conversation bubbles were not generated");
        var userTag = Descendants<Border>(userContainer!).FirstOrDefault(b => b.Name == "ActionTag");
        var assistantTag = Descendants<Border>(assistantContainer!).FirstOrDefault(b => b.Name == "ActionTag");
        Assert(userTag != null && assistantTag != null, "the action tag controls are missing");
        Assert(userTag!.Visibility == Visibility.Collapsed, "the user bubble must not repeat the action label");
        Assert(assistantTag!.Visibility == Visibility.Visible, "the assistant bubble keeps its action label");

        var userView = s.ViewFor(conv, 0, requireSelection: false);
        Assert(userView.ContentTextAlignment == TextAlignment.Center, "the user text must be centered inside the bubble");
        var inline = (TextBlock)userView.FindName("InlineText")!;
        Assert(inline.TextAlignment == TextAlignment.Center, "the compact user text must be centered");
        var assistantView = s.ViewFor(conv, 1);
        Assert(assistantView.ContentTextAlignment == TextAlignment.Left, "the assistant text must stay left aligned");

        var bubble = Descendants<Border>(userContainer!).First(b => b.Name == "Bubble");
        Assert(bubble.ActualWidth >= 180, "the user bubble must keep room for the centered text");
        var header = Descendants<StackPanel>(userContainer!).First(p => p.Name == "BubbleHeader");
        Assert(header.ActualHeight <= 0.5, "an empty bubble header must not leave a gap above the text");

        userView.Text = "第一段。\n\n第二段。";
        var document = ((FlowDocumentScrollViewer)userView.FindName("DocViewer")!).Document!;
        var paragraphs = document.Blocks.OfType<Paragraph>().ToArray();
        Assert(paragraphs.Length == 2 && paragraphs.All(p => p.TextAlignment == TextAlignment.Center),
            "multi-paragraph input must be centered");
        userView.ContentTextAlignment = TextAlignment.Left;
        Assert(paragraphs.All(p => p.TextAlignment == TextAlignment.Left), "reused content must reset alignment");
    }

    private static void SandboxIsolatesLocalData(string expectedRoot)
    {
        var dataRoot = BackendType.GetProperty("DataRoot", AnyStatic)!.GetValue(null) as string;
        Assert(string.Equals(dataRoot, expectedRoot, StringComparison.OrdinalIgnoreCase),
            "the local data root must point into the sandbox, not the real profile");
        foreach (var file in new[] { "student-reminders.json", "suggestion-settings.json", "login-history.json", "login-settings.json" })
            Assert(File.Exists(Path.Combine(expectedRoot, file)), $"missing temporary setting: {file}");
    }

    private static void PrepareVisibleShot(MainWindow main)
    {
        main.ShowInTaskbar = false;
        main.Left = SystemParameters.VirtualScreenLeft - main.ActualWidth - 80;
        main.Top = SystemParameters.VirtualScreenTop + 20;
        main.Opacity = 1;
        Pump(120);
        main.UpdateLayout();
    }

    private static void SaveVisualPng(Window window, string path)
    {
        window.UpdateLayout();
        var width = (int)Math.Ceiling(window.ActualWidth);
        var height = (int)Math.Ceiling(window.ActualHeight);
        if (width < 900 || height < 600) throw new Exception($"MainWindow layout too small for PNG: {width}x{height}");
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Console.WriteLine($"SHOT {Path.GetFileName(path)} {width}x{height} {new FileInfo(path).Length} bytes");
        window.Opacity = 0.02;
        Pump(60);
    }

    // ---------------------------------------------------------------- fixture server

    private sealed record Captured(string Method, string Path, string Body);
    private sealed class FakeStudio : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly List<Captured> requests = new();
        private static readonly string NotebookSampleBase64 = Convert.ToBase64String(File.ReadAllBytes(
            Path.Combine(RepoRoot(), "tests", "DesktopChecks", "assets", "notebook-sample.png")));
        private int tagSeq = 100;
        private int assetSeq = 1;
        public readonly string Origin;
        public volatile string EntryMode = "ok";
        public volatile Exception? LastError;
        public volatile string NoteContent = "复利只取半句。";
        public volatile string NoteRemark = "原备注";
        public volatile string NoteSubject = "数学";
        public volatile string NoteTopic = "复利";
        public volatile string NoteMastery = "understood";
        private readonly HashSet<string> noteTags = new() { "tag-1" };
        private readonly List<(string Id, string Name, bool Builtin)> notebookTags = new() { ("tag-1", "方法", true), ("tag-2", "易错", false) };
        public volatile int SessionCount;
        public volatile int NotebookPageCount;
        public volatile string SourceMode = "none";

        public FakeStudio()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            _ = Task.Run(LoopAsync);
        }

        public List<Captured> Requests() { lock (requests) return requests.ToList(); }
        public List<Captured> EntryRequests() => Requests().Where(r => r.Method == "POST" && r.Path.EndsWith("/studio/notebook/entries", StringComparison.Ordinal)).ToList();
        public List<Captured> TagRequests() => Requests().Where(r => r.Method == "POST" && r.Path.EndsWith("/studio/notebook/tags", StringComparison.Ordinal)).ToList();
        public List<Captured> UploadRequests() => Requests().Where(r => r.Method == "POST" && r.Path.EndsWith("/studio/notebook/assets", StringComparison.Ordinal)).ToList();
        public List<Captured> DeleteAssetRequests() => Requests().Where(r => r.Method == "DELETE" && r.Path.Contains("/studio/notebook/assets/", StringComparison.Ordinal)).ToList();

        private static string HistoryStamp(int n) => new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero).AddMinutes(-n).ToString("yyyy-MM-ddTHH:mm:ssZ");

        private Dictionary<string, object?> HistorySummary(int n)
        {
            var duplicate = n <= 2;
            return new Dictionary<string, object?>
            {
                ["id"] = $"sess-{n:000}", ["title"] = duplicate ? "同名会话：复利" : $"会话 {n:000}",
                ["subject"] = "数学", ["stage"] = "", ["topic"] = "复利", ["kind"] = "student",
                ["createdAt"] = HistoryStamp(n), ["updatedAt"] = HistoryStamp(n), ["turnCount"] = 1, ["messageCount"] = 2,
                ["lastAction"] = "coach", ["lastActionLabel"] = "学习教练"
            };
        }

        private Dictionary<string, object?> HistoryTurn(int n)
        {
            var id = $"sess-{n:000}";
            var turnId = $"turn-{n:000}-1";
            var stamp = HistoryStamp(n);
            var question = n == 1 ? "请解释复利（来源一）" : n == 2 ? "请解释复利（来源二）" : $"请解释第 {n:000} 个问题";
            var answer = n == 1 ? "来源一：复利是把利息计入本金并按周期结算。"
                : n == 2 ? "来源二：复利的核心是利息也生息。"
                : $"第 {n:000} 条模拟回答：只选中的半句才应进入摘录。";
            return new Dictionary<string, object?>
            {
                ["id"] = turnId, ["sessionId"] = id, ["ordinal"] = 1, ["action"] = "coach", ["actionLabel"] = "学习教练",
                ["state"] = "completed", ["isFollowUp"] = false, ["createdAt"] = stamp, ["completedAt"] = stamp,
                ["userMessage"] = new Dictionary<string, object?> { ["id"] = $"msg-{n:000}-user", ["sessionId"] = id, ["turnId"] = turnId, ["ordinal"] = 1, ["role"] = "user", ["action"] = "coach", ["actionLabel"] = "学习教练", ["content"] = question, ["createdAt"] = stamp },
                ["assistantMessage"] = new Dictionary<string, object?> { ["id"] = $"msg-{n:000}-answer", ["sessionId"] = id, ["turnId"] = turnId, ["ordinal"] = 2, ["role"] = "assistant", ["action"] = "coach", ["actionLabel"] = "学习教练", ["content"] = answer, ["createdAt"] = stamp }
            };
        }

        private static string MasteryLabel(string code) => code switch
        {
            "unfamiliar" => "不熟", "fuzzy" => "模糊", "understood" => "懂了", _ => "未标记"
        };

        private object[] NotebookTagObjects() => notebookTags.Select(t => (object)new Dictionary<string, object?>
        {
            ["id"] = t.Id, ["name"] = t.Name, ["builtin"] = t.Builtin
        }).ToArray();

        private Dictionary<string, object?> SourceSummary() => new()
        {
            ["id"] = "sess-source", ["title"] = "来源会话", ["subject"] = "数学", ["stage"] = "", ["topic"] = "来源",
            ["kind"] = "student", ["createdAt"] = "2026-12-20T23:40:00+08:00", ["updatedAt"] = "2026-12-20T23:50:00+08:00",
            ["turnCount"] = 2, ["messageCount"] = 4, ["lastAction"] = "coach", ["lastActionLabel"] = "学习教练"
        };

        private Dictionary<string, object?> SourceTurn(int ordinal, string id, string question, string answer) => new()
        {
            ["id"] = id, ["sessionId"] = "sess-source", ["ordinal"] = ordinal, ["action"] = "coach", ["actionLabel"] = "学习教练",
            ["state"] = "completed", ["isFollowUp"] = false, ["createdAt"] = "2026-12-20T23:40:00+08:00", ["completedAt"] = "2026-12-20T23:40:01+08:00",
            ["userMessage"] = new Dictionary<string, object?> { ["id"] = "msg-" + id + "-user", ["sessionId"] = "sess-source", ["turnId"] = id, ["ordinal"] = 1, ["role"] = "user", ["action"] = "coach", ["actionLabel"] = "学习教练", ["content"] = question, ["createdAt"] = "2026-12-20T23:40:00+08:00" },
            ["assistantMessage"] = new Dictionary<string, object?> { ["id"] = id == "turn-source-answer" ? "msg-source-answer" : "msg-source-other", ["sessionId"] = "sess-source", ["turnId"] = id, ["ordinal"] = 2, ["role"] = "assistant", ["action"] = "coach", ["actionLabel"] = "学习教练", ["content"] = answer, ["createdAt"] = "2026-12-20T23:40:01+08:00" }
        };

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
                    var (method, path, body) = await ReadRequestAsync(stream);
                    lock (requests) requests.Add(new Captured(method, path, body));
                    var status = 200;
                    string json;
                    if (method == "GET" && path.EndsWith("/studio/notebook/tags", StringComparison.Ordinal))
                        json = JsonSerializer.Serialize(new { items = NotebookTagObjects(), builtin = new[] { "方法" } });
                    else if (method == "GET" && path.EndsWith("/studio/notebook/meta", StringComparison.Ordinal))
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["total"] = NotebookPageCount > 0 ? 125 : 2,
                            ["subjects"] = NotebookPageCount > 0 ? new[] { "数学" } : new[] { "数学", "英语" },
                            ["tags"] = NotebookTagObjects(),
                            ["byMastery"] = NotebookPageCount > 0 ? new Dictionary<string, int> { ["understood"] = 5, ["unmarked"] = 120 } : new Dictionary<string, int> { ["understood"] = 1, ["unmarked"] = 1 },
                            ["uncategorized"] = NotebookPageCount > 0 ? 125 : 0
                        });
                    else if (method == "GET" && SessionCount > 0 && path.Contains("/studio/sessions?", StringComparison.Ordinal))
                    {
                        var page = int.TryParse(QueryValue(path, "page"), out var requested) ? requested : 1;
                        var size = int.TryParse(QueryValue(path, "pageSize"), out var wanted) ? wanted : 50;
                        var items = new List<object>();
                        for (var n = (page - 1) * size + 1; n <= Math.Min(SessionCount, page * size); n++) items.Add(HistorySummary(n));
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["role"] = "student", ["items"] = items, ["page"] = page, ["pageSize"] = size,
                            ["total"] = SessionCount, ["hasMore"] = page * size < SessionCount
                        });
                    }
                    else if (method == "GET" && path.EndsWith("/studio/sessions/sess-source", StringComparison.Ordinal))
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["session"] = SourceSummary(),
                            ["turns"] = new[] { SourceTurn(1, "turn-source-other", "来源会话的前一轮？", "前一回答不应被定位。"), SourceTurn(2, "turn-source-answer", "来源问题？", "来源回答：只定位真实原轮次。") },
                            ["turnTotal"] = 2, ["hasOlder"] = false
                        });
                    }
                    else if (method == "GET" && path.Contains("/studio/sessions/sess-source/turns?", StringComparison.Ordinal))
                    {
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["items"] = new[] { SourceTurn(1, "turn-source-other", "来源会话的前一轮？", "前一回答不应被定位。"), SourceTurn(2, "turn-source-answer", "来源问题？", "来源回答：只定位真实原轮次。") },
                            ["page"] = 1, ["pageSize"] = 50, ["total"] = 2, ["hasMore"] = false
                        });
                    }
                    else if (method == "GET" && SessionCount > 0 && path.Contains("/studio/sessions/sess-", StringComparison.Ordinal) && path.Contains("/turns?", StringComparison.Ordinal))
                    {
                        var id = path[(path.IndexOf("/studio/sessions/", StringComparison.Ordinal) + "/studio/sessions/".Length)..];
                        id = id[..id.IndexOf('/')];
                        var n = int.Parse(id["sess-".Length..]);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["items"] = new[] { HistoryTurn(n) }, ["page"] = 1, ["pageSize"] = 50, ["total"] = 1, ["hasMore"] = false
                        });
                    }
                    else if (method == "GET" && path.Contains("/studio/notebook/entries", StringComparison.Ordinal))
                    {
                        var q = QueryValue(path, "query") ?? "";
                        var mastery = QueryValue(path, "mastery") ?? "all";
                        if (NotebookPageCount > 0)
                        {
                            var page = int.TryParse(QueryValue(path, "page"), out var requested) ? requested : 1;
                            var size = int.TryParse(QueryValue(path, "pageSize"), out var wanted) ? wanted : 50;
                            var paged = new List<object>();
                            for (var n = (page - 1) * size + 1; n <= Math.Min(NotebookPageCount, page * size); n++)
                            {
                                var text = $"整理本第 {n:000} 条：仅摘录已确认的内容。";
                                paged.Add(new Dictionary<string, object?>
                                {
                                    ["id"] = $"note-c-{n:000}", ["blocks"] = new object[] { new { type = "text", text } }, ["plainText"] = text,
                                    ["note"] = "", ["subject"] = "数学", ["topic"] = "复利", ["tags"] = Array.Empty<object>(),
                                    ["mastery"] = "unmarked", ["masteryLabel"] = "未标记", ["source"] = null, ["sourceState"] = "none",
                                    ["createdAt"] = "2026-12-20T22:00:00+08:00", ["updatedAt"] = "2026-12-20T22:10:00+08:00"
                                });
                            }
                            json = JsonSerializer.Serialize(new Dictionary<string, object?>
                            {
                                ["items"] = paged, ["page"] = page, ["pageSize"] = size, ["total"] = NotebookPageCount,
                                ["hasMore"] = page * size < NotebookPageCount, ["sort"] = "subject"
                            });
                        }
                        else {
                        var items = new List<object>();
                        var source = SourceMode is "valid" or "invalid" ? new Dictionary<string, object?>
                        {
                            ["sessionId"] = "sess-source", ["turnId"] = "turn-source-answer", ["messageId"] = "msg-source-answer",
                            ["question"] = "来源问题？", ["at"] = "2026-12-20T23:50:00+08:00"
                        } : null;
                        var state = SourceMode is "valid" or "invalid" ? SourceMode : "none";
                        var noteTagObjects = noteTags.Select(id => id == "tag-1"
                            ? new Dictionary<string, object?> { ["id"] = "tag-1", ["name"] = "方法", ["builtin"] = true }
                            : new Dictionary<string, object?> { ["id"] = id, ["name"] = id == "tag-2" ? "易错" : "新标签", ["builtin"] = false }).ToArray();
                        if ((q.Length == 0 || (NoteContent + NoteRemark + NoteSubject + " " + NoteTopic).Contains(q, StringComparison.OrdinalIgnoreCase)) && (mastery == "all" || mastery == NoteMastery))
                            items.Add(new Dictionary<string, object?>
                            {
                                ["id"] = "note-1", ["blocks"] = new object[] { new { type = "text", text = NoteContent }, new { type = "image", assetId = "asset-note-1", name = "复习图.png", alt = "复习图.png" } }, ["plainText"] = NoteContent,
                                ["note"] = NoteRemark, ["subject"] = NoteSubject, ["topic"] = NoteTopic, ["tags"] = noteTagObjects,
                                ["mastery"] = NoteMastery, ["masteryLabel"] = MasteryLabel(NoteMastery), ["source"] = source, ["sourceState"] = state,
                                ["createdAt"] = "2026-12-20T23:00:00+08:00", ["updatedAt"] = "2026-12-20T23:10:00+08:00"
                            });
                        if (q.Length == 0 || "An English phrase for search.".Contains(q, StringComparison.OrdinalIgnoreCase))
                            items.Add(new Dictionary<string, object?>
                            {
                                ["id"] = "note-2", ["blocks"] = new[] { new { type = "text", text = "An English phrase for search." } }, ["plainText"] = "An English phrase for search.",
                                ["note"] = "", ["subject"] = "英语", ["topic"] = "例句", ["tags"] = Array.Empty<object>(),
                                ["mastery"] = "unmarked", ["masteryLabel"] = "未标记", ["source"] = (object?)null, ["sourceState"] = "none",
                                ["createdAt"] = "2026-12-20T22:00:00+08:00", ["updatedAt"] = "2026-12-20T22:10:00+08:00"
                            });
                        json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["items"] = items, ["page"] = 1, ["pageSize"] = 50, ["total"] = items.Count, ["hasMore"] = false, ["sort"] = "subject" });
                        }
                    }
                    else if (method == "PATCH" && path.EndsWith("/studio/notebook/entries/note-1", StringComparison.Ordinal))
                    {
                        using var editDoc = JsonDocument.Parse(body);
                        var root = editDoc.RootElement;
                        NoteContent = root.GetProperty("blocks")[0].GetProperty("text").GetString() ?? "";
                        NoteRemark = root.GetProperty("note").GetString() ?? "";
                        NoteSubject = root.GetProperty("subject").GetString() ?? NoteSubject;
                        NoteTopic = root.GetProperty("topic").GetString() ?? NoteTopic;
                        NoteMastery = root.GetProperty("mastery").GetString() ?? NoteMastery;
                        noteTags.Clear();
                        foreach (var tag in root.GetProperty("tags").EnumerateArray()) noteTags.Add(tag.GetString() ?? "");
                        json = JsonSerializer.Serialize(new { entry = new { id = "note-1", mastery = NoteMastery, masteryLabel = MasteryLabel(NoteMastery), updatedAt = "2026-12-20T23:50:00+08:00" } });
                    }
                    else if (method == "GET" && path.EndsWith("/studio/notebook/assets/asset-note-1", StringComparison.Ordinal))
                        json = JsonSerializer.Serialize(new { assetId = "asset-note-1", name = "复习图.png", mime = "image/png", data = NotebookSampleBase64 });
                    else if (method == "PATCH" && path.EndsWith("/studio/notebook/entries/note-1/mastery", StringComparison.Ordinal))
                    {
                        using var masteryDoc = JsonDocument.Parse(body);
                        NoteMastery = masteryDoc.RootElement.GetProperty("mastery").GetString() ?? "";
                        json = JsonSerializer.Serialize(new { entry = new { id = "note-1", mastery = NoteMastery, masteryLabel = MasteryLabel(NoteMastery), updatedAt = "2026-12-20T23:51:00+08:00" } });
                    }
                    else if (method == "POST" && path.EndsWith("/studio/notebook/tags", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(body);
                        var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                        if (notebookTags.Any(t => t.Name == name)) { status = 409; json = "{\"detail\":\"标签名不可重复。\"}"; }
                        else
                        {
                            var newId = notebookTags.Any(t => t.Id == "tag-new") ? $"tag-new-{++tagSeq}" : "tag-new";
                            notebookTags.Add((newId, name, false));
                            json = JsonSerializer.Serialize(new { tag = new { id = newId, name, builtin = false } });
                        }
                    }
                    else if (method == "PATCH" && path.Contains("/studio/notebook/tags/tag-", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(body);
                        var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                        var id = path[(path.LastIndexOf('/') + 1)..];
                        if (notebookTags.Any(t => t.Name == name && t.Id != id)) { status = 409; json = "{\"detail\":\"标签名不可重复。\"}"; }
                        else
                        {
                            var index = notebookTags.FindIndex(t => t.Id == id);
                            var builtin = index >= 0 && notebookTags[index].Builtin;
                            if (index >= 0) notebookTags[index] = (id, name, builtin);
                            json = JsonSerializer.Serialize(new { tag = new { id, name, builtin } });
                        }
                    }
                    else if (method == "POST" && path.Contains("/studio/notebook/entries/", StringComparison.Ordinal) && path.EndsWith("/source", StringComparison.Ordinal))
                    {
                        var source = new Dictionary<string, object?>
                        {
                            ["sessionId"] = "sess-source", ["turnId"] = "turn-source-answer", ["messageId"] = "msg-source-answer",
                            ["question"] = "来源问题？", ["at"] = "2026-12-20T23:50:00+08:00"
                        };
                        var state = SourceMode == "valid" ? "valid" : "invalid";
                        json = JsonSerializer.Serialize(new { entry = new { id = "note-1", blocks = Array.Empty<object>(), plainText = "", source = (object?)source, sourceState = state } });
                    }
                    else if (method == "POST" && path.EndsWith("/studio/notebook/entries", StringComparison.Ordinal))
                    {
                        if (EntryMode == "fail") { status = 500; json = "{\"detail\":\"模拟本地保存失败\"}"; }
                        else if (EntryMode == "duplicate") json = "{\"entry\":null,\"duplicate\":true,\"message\":\"整理本中已有相同摘录。\"}";
                        else json = $"{{\"entry\":{{\"id\":\"entry-test-{tagSeq++}\"}}}}";
                    }
                    else if (method == "POST" && path.EndsWith("/studio/notebook/assets", StringComparison.Ordinal))
                    {
                        using var assetDoc = JsonDocument.Parse(body);
                        var name = assetDoc.RootElement.GetProperty("name").GetString() ?? "";
                        var mime = assetDoc.RootElement.GetProperty("mime").GetString() ?? "";
                        var imageBytes = Convert.FromBase64String(assetDoc.RootElement.GetProperty("data").GetString() ?? "");
                        json = JsonSerializer.Serialize(new { assetId = $"asset-test-{Interlocked.Increment(ref assetSeq)}", name, mime, size = imageBytes.Length });
                    }
                    else if (method == "DELETE" && path.Contains("/studio/notebook/assets/", StringComparison.Ordinal))
                        json = JsonSerializer.Serialize(new { deleted = true, id = path[(path.LastIndexOf('/') + 1)..] });
                    else if (method == "GET" && path.Contains("/studio/sessions/", StringComparison.Ordinal) && path.Contains("/export?", StringComparison.Ordinal))
                    {
                        var withResults = path.EndsWith("includeResults=true", StringComparison.Ordinal);
                        json = JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["title"] = "复利 讨论/第1次: 隐私?*", ["role"] = "student", ["exportedAt"] = "2026-12-20T23:45:00+08:00",
                            ["includeResults"] = withResults,
                            ["dialogue"] = new object[]
                            {
                                new Dictionary<string, object?>
                                {
                                    ["turnId"] = "turn-1", ["action"] = "coach", ["actionLabel"] = "学习教练", ["isFollowUp"] = false,
                                    ["at"] = "2026-12-20T23:40:00+08:00",
                                    ["messages"] = new object[]
                                    {
                                        new Dictionary<string, object?> { ["role"] = "user", ["content"] = "请解释复利", ["at"] = "2026-12-20T23:40:00+08:00",
                                            ["attachments"] = new object[] { new Dictionary<string, object?> { ["id"] = "att-1", ["name"] = "草稿.png", ["kind"] = "image", ["size"] = 2048 } } },
                                        new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = "复利是把利息计入本金。", ["at"] = "2026-12-20T23:40:01+08:00" }
                                    }
                                },
                                new Dictionary<string, object?>
                                {
                                    ["turnId"] = "turn-2", ["action"] = "coach", ["actionLabel"] = "学习教练", ["isFollowUp"] = true,
                                    ["targetTurnId"] = "turn-1", ["at"] = "2026-12-20T23:41:00+08:00",
                                    ["messages"] = new object[]
                                    {
                                        new Dictionary<string, object?> { ["role"] = "user", ["content"] = "为什么按年复利？", ["quote"] = "复利是把利息计入本金。", ["at"] = "2026-12-20T23:41:00+08:00" },
                                        new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = "追问回答：每年把利息并入本金。", ["at"] = "2026-12-20T23:41:01+08:00" }
                                    }
                                }
                            },
                            ["results"] = withResults
                                ? new object[] { new Dictionary<string, object?> { ["turnId"] = "result-1", ["action"] = "coach", ["actionLabel"] = "学习教练", ["at"] = "2026-12-20T23:42:00+08:00",
                                    ["messages"] = new object[] { new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = "附加结果：复利练习。", ["at"] = "2026-12-20T23:42:00+08:00" } } } }
                                : Array.Empty<object>()
                        });
                    }
                    else { status = 404; json = "{\"detail\":\"fixture route not found\"}"; }
                    var bytes = Encoding.UTF8.GetBytes(json);
                    var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(bytes);
                    await stream.FlushAsync();
                }
                catch (Exception ex) { LastError = ex; }
            }
        }

        private static async Task<(string Method, string Path, string Body)> ReadRequestAsync(NetworkStream stream)
        {
            var head = new MemoryStream();
            var one = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(one) == 0) break;
                head.WriteByte(one[0]);
                if (head.Length >= 4)
                {
                    var buf = head.GetBuffer();
                    var len = (int)head.Length;
                    if (buf[len - 4] == '\r' && buf[len - 3] == '\n' && buf[len - 2] == '\r' && buf[len - 1] == '\n') break;
                }
            }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var first = lines.FirstOrDefault()?.Split(' ') ?? Array.Empty<string>();
            var method = first.Length > 0 ? first[0] : "";
            var path = first.Length > 1 ? first[1] : "";
            var length = 0;
            foreach (var line in lines)
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line["Content-Length:".Length..].Trim());
            var body = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = await stream.ReadAsync(body.AsMemory(read, length - read));
                if (n == 0) break;
                read += n;
            }
            return (method, path, Encoding.UTF8.GetString(body));
        }

        public void Dispose()
        {
            cts.Cancel();
            listener.Stop();
            cts.Dispose();
        }

        private static string? QueryValue(string path, string key)
        {
            var mark = path.IndexOf('?');
            if (mark < 0) return null;
            foreach (var part in path[(mark + 1)..].Split('&'))
            {
                var pair = part.Split('=', 2);
                if (pair[0] == key) return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
            }
            return null;
        }
    }

    // ---------------------------------------------------------------- helpers

    private static void Test(string name, Action body)
    {
        try
        {
            body();
            passed++;
            Console.WriteLine("PASS  " + name);
        }
        catch (Exception ex)
        {
            var actual = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            failed.Add(name);
            Console.WriteLine("FAIL  " + name + ": " + actual.Message);
            Console.WriteLine(actual.StackTrace);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static bool IsOpen(MainWindow main) => (bool)GetProp(main, "IsExcerptEditorOpen")!;

    private static void WaitTags(UiSession s)
    {
        var panel = (WrapPanel)s.Main.FindName("ExcerptTagsPanel")!;
        var notice = (TextBlock)s.Main.FindName("ExcerptTagNotice")!;
        for (var i = 0; i < 250; i++)
        {
            if (panel.Children.OfType<CheckBox>().Any()) return;
            Pump(20);
        }
        throw new Exception("tags did not load; notice=" + notice.Text + "; requests=" +
            string.Join(" | ", s.Server?.Requests().Select(r => r.Method + " " + r.Path + " => " + r.Body) ?? Array.Empty<string>()) +
            "; serverError=" + (s.Server?.LastError?.ToString() ?? "none"));
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        Pump(40);
    }

    private static void WaitFor(Func<bool> condition, string message)
    {
        for (var i = 0; i < 250; i++)
        {
            if (condition()) return;
            Pump(20);
        }
        throw new Exception(message);
    }

    private static void RaiseMouseUp(FlowDocumentScrollViewer viewer)
    {
        viewer.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.PreviewMouseUpEvent });
        Pump(160);
    }

    private static void ClickAtomicCard(MarkdownView view)
    {
        var viewer = UiSession.Viewer(view);
        var card = Descendants<FrameworkElement>(viewer).FirstOrDefault(e => e.Tag?.GetType().Name == "SelectionBlockInfo")
                   ?? throw new Exception("rendered atomic card with its selection source was not found");
        // Invoke the view's real card-click handlers with the rendered card as OriginalSource;
        // synthetic WPF mouse events do not hit-test through the off-screen test window.
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent, Source = card };
        var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent, Source = card };
        Invoke(view, "DocViewerBlockMouseDown", viewer, down);
        Invoke(view, "DocViewerBlockMouseUp", viewer, up);
        // In a real mouse-up the viewer also raises PreviewMouseUp, which schedules CaptureSelection.
        RaiseMouseUp(viewer);
    }

    private static void SelectPhrase(MarkdownView view, string phrase)
    {
        var viewer = UiSession.Viewer(view);
        var pointer = FindPointer(viewer.Document!, phrase);
        viewer.Selection!.Select(pointer, pointer.GetPositionAtOffset(phrase.Length));
        RaiseMouseUp(viewer);
    }

    private static void SelectRange(MarkdownView view, string startPhrase, string endPhrase, string endSuffix = "", bool occurrenceCheck = false)
    {
        var viewer = UiSession.Viewer(view);
        var start = FindPointer(viewer.Document!, startPhrase);
        var end = FindPointer(viewer.Document!, endPhrase);
        var endPosition = end.GetPositionAtOffset(endPhrase.Length + endSuffix.Length);
        viewer.Selection!.Select(start, endPosition);
        RaiseMouseUp(viewer);
    }

    private static TextPointer FindPointer(FlowDocument document, string phrase)
    {
        var pointer = document.ContentStart;
        while (pointer != null && pointer.CompareTo(document.ContentEnd) < 0)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var run = pointer.GetTextInRun(LogicalDirection.Forward);
                var index = run.IndexOf(phrase, StringComparison.Ordinal);
                if (index >= 0) return pointer.GetPositionAtOffset(index, LogicalDirection.Forward)!;
            }
            pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
        }
        throw new Exception("rendered text not found: " + phrase);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static string ContentText(FlowDocumentScrollViewer viewer)
    {
        var flow = new TextRange(viewer.Document!.ContentStart, viewer.Document.ContentEnd).Text;
        return flow + "\n" + string.Join("\n", Descendants<TextBlock>(viewer).Select(t => t.Text));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "desktop", "App.xaml"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Exception("repo root not found");
    }

    /// <summary>
    /// 证据默认仍落在旧位置；合并验收显式指定新目录，避免覆盖既有六阶段截图。
    /// </summary>
    private static string ProofRoot()
    {
        var configured = Environment.GetEnvironmentVariable("FINEDU_PROOF_DIR");
        var root = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(RepoRoot(), "desktop", "obj", "desktop-checks")
            : Path.GetFullPath(configured);
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms)) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static object? GetProp(object target, string name)
    {
        var property = target.GetType().GetProperty(name, AnyInstance) ?? throw new Exception($"property {name} not found on {target.GetType().Name}");
        return property.GetValue(target);
    }

    private static void SetProp(object target, string name, object? value)
    {
        var property = target.GetType().GetProperty(name, AnyInstance) ?? throw new Exception($"property {name} not found on {target.GetType().Name}");
        property.SetValue(target, value);
    }

    private static object? GetField(object target, string name, bool isStatic = false)
    {
        var flags = isStatic ? AnyStatic : AnyInstance;
        var type = isStatic && target is Type t ? t : target.GetType();
        var field = type.GetField(name, flags) ?? throw new Exception($"field {name} not found on {type.Name}");
        return field.GetValue(isStatic ? null : target);
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, AnyInstance) ?? throw new Exception($"field {name} not found on {target.GetType().Name}");
        field.SetValue(target, value);
    }

    private static void Invoke(object target, string method, params object?[] args)
    {
        var candidates = target.GetType().GetMethods(AnyInstance).Where(m => m.Name == method && m.GetParameters().Length == args.Length).ToArray();
        if (candidates.Length != 1) throw new Exception($"expected one {method}/{args.Length}, found {candidates.Length}");
        try { candidates[0].Invoke(target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }
}
