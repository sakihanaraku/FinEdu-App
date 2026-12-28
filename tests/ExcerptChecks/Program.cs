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
using System.Windows.Threading;
using FinEduApp;
using static System.Reflection.BindingFlags;

namespace ExcerptChecks;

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
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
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
            if (args.Contains("--real-input"))
            {
                try
                {
                    Test("real OS input on actual FinEdu MainWindow (synthetic): drag-select → 加入整理本 saves only selected text / cancel keeps nothing new", RealInputAcceptance);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("HARNESS ERROR: " + ex);
                    failed.Add("real-input");
                }
                Console.WriteLine();
                Console.WriteLine($"ExcerptChecks(real-input): {passed} passed, {failed.Count} failed");
                try { shell.Close(); app.Shutdown(); } catch { }
                return failed.Count > 0 ? 1 : 0;
            }

            Test("half sentence is saved alone; draft, quote, provenance, edit and tags", PartialExactSave);
            Test("teacher gets only the conversation quote action and cannot open or save an excerpt", TeacherIsolation);
            Test("same-answer selections append in order; duplicate/cancel keep inputs and write nothing", AppendDuplicateCancel);
            Test("cross-block selection keeps order and no surrounding paragraphs", CrossBlock);
            Test("inline math, list, quote, partial code and selected table keep restorable structure", RichStructures);
            Test("duplicate and failed saves keep edited inputs; failure can retry", DuplicateAndFailure);
            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failed.Add("harness");
        }
        Console.WriteLine();
        Console.WriteLine($"ExcerptChecks: {passed} passed, {failed.Count} failed");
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
            var diag = new StringBuilder();
            var hist = (ListBox)Main.FindName("History")!;
            diag.Append($"selected={hist.SelectedItem != null} selectedIsEntry={ReferenceEquals(hist.SelectedItem, conv.Entry)} ");
            var src = list.ItemsSource as IList;
            diag.Append($"itemsSource={(src == null ? "null" : src.Count.ToString())} ");
            var c2 = list.ItemContainerGenerator.ContainerFromIndex(index);
            diag.Append($"container={(c2 == null ? "null" : c2.GetType().Name)} ");
            if (c2 != null)
                foreach (var v in Descendants<MarkdownView>(c2))
                {
                    var vv = Viewer(v);
                    diag.Append($"view[dc={ReferenceEquals(v.DataContext, expected)},role={(v.DataContext == null ? "null" : GetProp(v.DataContext, "Role"))},vis={v.IsVisible},w={v.ActualWidth:F0},rendering={(bool)GetProp(v, "Rendering")!},doc={(vv.Document != null)},sel={vv.IsSelectionEnabled},text={v.Text?.Length ?? -1}] ");
                    DependencyObject? up = v;
                    while (up != null)
                    {
                        if (up is FrameworkElement fe)
                            diag.Append($"<{fe.GetType().Name}:{fe.Name}:{fe.Visibility}:{fe.IsVisible}>");
                        up = up is Visual ? VisualTreeHelper.GetParent(up) : LogicalTreeHelper.GetParent(up);
                    }
                    diag.Append(' ');
                }
            throw new Exception($"assistant MarkdownView {index} did not render ({diag})");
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
        // The merged UI uses upstream's 回答 wording for the source message ordinal.
        Assert(meta.Text.Contains("第 1 轮") && meta.Text.Contains("回答 2"), "source summary must show round/answer: " + meta.Text);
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

    // ---------------------------------------------------------------- fixture server

    private sealed record Captured(string Method, string Path, string Body);
    private sealed class FakeStudio : IDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly List<Captured> requests = new();
        private int tagSeq = 100;
        public readonly string Origin;
        public volatile string EntryMode = "ok";
        public volatile Exception? LastError;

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
                        json = "{\"items\":[{\"id\":\"tag-1\",\"name\":\"方法\",\"builtin\":true},{\"id\":\"tag-2\",\"name\":\"易错\",\"builtin\":false}],\"builtin\":[\"方法\"]}";
                    else if (method == "POST" && path.EndsWith("/studio/notebook/tags", StringComparison.Ordinal))
                    {
                        using var doc = JsonDocument.Parse(body);
                        var name = doc.RootElement.GetProperty("name").GetString() ?? "";
                        json = JsonSerializer.Serialize(new { tag = new { id = "tag-new", name, builtin = false } });
                    }
                    else if (method == "POST" && path.EndsWith("/studio/notebook/entries", StringComparison.Ordinal))
                    {
                        if (EntryMode == "fail") { status = 500; json = "{\"detail\":\"模拟本地保存失败\"}"; }
                        else if (EntryMode == "duplicate") json = "{\"entry\":null,\"duplicate\":true,\"message\":\"整理本中已有相同摘录。\"}";
                        else json = $"{{\"entry\":{{\"id\":\"entry-test-{tagSeq++}\"}}}}";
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

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "desktop", "App.xaml"))) dir = dir.Parent;
        return dir?.FullName ?? throw new Exception("repo root not found");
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
