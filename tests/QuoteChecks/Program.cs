using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FinEduApp;
using static System.Reflection.BindingFlags;

namespace QuoteChecks;

/// <summary>
/// Offline quote checks: exact selections, transient toolbar, single quote card and the
/// existing Studio quote wire fields. No backend process, login, real account files or user data.
/// </summary>
internal static partial class Program
{
    private const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Assembly Product = typeof(MainWindow).Assembly;
    private static readonly Type BackendType = Product.GetType("FinEduApp.Backend", throwOnError: true)!;
    private static readonly Type StatusType = Product.GetType("FinEduApp.Status", throwOnError: true)!;
    private static readonly Type MotionType = Product.GetType("FinEduApp.Motion", throwOnError: true)!;
    private static readonly Type EntryType = Product.GetType("FinEduApp.Entry", throwOnError: true)!;
    private static readonly Type MessageType = Product.GetType("FinEduApp.ChatMessage", throwOnError: true)!;
    private static readonly Type PendingQuoteType = typeof(MainWindow).GetNestedType("PendingQuote", Public | NonPublic)!;
    private static readonly Type StudioApiType = Product.GetType("FinEduApp.StudioApi", throwOnError: true)!;
    private static readonly Type SnapshotType = Product.GetType("FinEduApp.TextSelectionSnapshot", throwOnError: true)!;
    private static readonly Type FragmentType = Product.GetType("FinEduApp.TextSelectionFragment", throwOnError: true)!;

    private static Window shell = null!;
    private static string currentTest = "";
    private static int passed;
    private static readonly List<string> failed = new();

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            using var profile = new FinEduTests.TestProfile();
            MotionType.GetMethod("Install", StaticAny)!.Invoke(null, null);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources = LoadAppResources();
            MotionType.GetProperty("AnimationOverride", StaticAny)!.SetValue(null, true);
            shell = new Window
            {
                Width = 8,
                Height = 8,
                Left = SystemParameters.WorkArea.Right - 8,
                Top = SystemParameters.WorkArea.Bottom - 8,
                Opacity = 0.02,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ResizeMode = ResizeMode.NoResize,
            };
            shell.Show();
            Pump(100);
            if (args.Contains("--real-input"))
            {
                try
                {
                    Test("real OS input on actual FinEdu MainWindow (synthetic): drag-select → quote → cancel, keyboard, wheel-scroll cancel", RealInputAcceptance);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("HARNESS ERROR: " + ex);
                    failed.Add("real-input");
                }
                Console.WriteLine();
                Console.WriteLine($"QuoteChecks(real-input): {passed} passed, {failed.Count} failed");
                try { shell.Close(); app.Shutdown(); } catch { }
                return failed.Count > 0 ? 1 : 0;
            }
            if (args.Contains("--real-attach-dialog"))
            {
                try
                {
                    Test("real native 选择文件 picker on isolated FinEdu MainWindow: select synthetic file → add, remove, reopen+cancel adds nothing, zero sends", RealAttachPickerAcceptance);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("HARNESS ERROR: " + ex);
                    failed.Add("real-attach-dialog");
                }
                Console.WriteLine();
                Console.WriteLine($"QuoteChecks(real-attach-dialog): {passed} passed, {failed.Count} failed");
                try { shell.Close(); app.Shutdown(); } catch { }
                return failed.Count > 0 ? 1 : 0;
            }

            Test("student exact selection, provenance and quote card", StudentSelectionAndQuote);
            Test("inline quote chip sits before the caret, shows a single-line excerpt and clears in place", InlineQuoteChip);
            Test("toolbar dismiss paths keep the pending quote where required", DismissPaths);
            Test("cancel and replace a single quote while keeping the draft", CancelAndReplace);
            Test("selection over the quote limit is refused without truncation", OverLimit);
            Test("failed send restores the quote and keeps a new draft", FailureRestore);
            Test("teacher can select and quote an assistant body", TeacherSelection);
            Test("StudioApi sends quote separately from prompt", () => StudioQuoteFieldsAsync().GetAwaiter().GetResult());
            Test("MainWindow stays free of a second Studio UI", NoSecondUi);
            shell.Close();
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.WriteLine("HARNESS ERROR: " + ex);
            failed.Add("harness");
        }

        Console.WriteLine();
        Console.WriteLine($"QuoteChecks: {passed} passed, {failed.Count} failed");
        if (failed.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failed));
            return 1;
        }
        return 0;
    }

    private static ResourceDictionary LoadAppResources()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "desktop", "App.xaml"))) dir = dir.Parent;
        var appXaml = dir == null ? null : Path.Combine(dir.FullName, "desktop", "App.xaml");
        if (appXaml == null) throw new Exception("desktop/App.xaml not found above the test output folder");
        var xaml = File.ReadAllText(appXaml);
        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end <= start) throw new Exception("could not extract Application.Resources from App.xaml");
        var inner = xaml[(start + open.Length)..end];
        inner = inner.Replace("local:Motion.SmoothSurface=\"True\"", "");
        var dictionary = "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                         "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                         "xmlns:local=\"clr-namespace:FinEduApp;assembly=FinEduApp\">" + inner + "</ResourceDictionary>";
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary);
    }

    // ------------------------------------------------------------------ UiSession

    private sealed record MsgSpec(string Role, string Text, string ActionCode, string ActionLabel, string TurnId,
        string ReplyTo = "", string FollowMark = "");

    private sealed class Conv
    {
        public object Entry = null!;
        public List<object> Messages = new();
        public string Prompt = "";
    }

    private sealed class UiSession : IDisposable
    {
        public readonly MainWindow Main;
        public readonly object Service;
        public readonly object Status;
        private readonly string owner;
        private readonly string modeCode;
        private readonly System.Collections.IList entries;

        public UiSession(bool teacher)
        {
            owner = teacher ? "teacher" : "student";
            modeCode = teacher ? "tutor" : "coach";
            Service = Activator.CreateInstance(BackendType, true)!;
            Status = Activator.CreateInstance(StatusType, new object?[] { false, false, false, null, null, null, false, null, null })!;
            SetProp(Service, "Username", owner);
            Main = (MainWindow)Activator.CreateInstance(typeof(MainWindow), InstanceAny, null, new[] { Service, Status }, null)!;
            Main.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("OnLoaded", InstanceAny | BindingFlags.DeclaredOnly)!
                .CreateDelegate(typeof(RoutedEventHandler), Main);
            SetField(Main, "activeAccount", owner);
            SetField(Main, "teacher", teacher);
            Main.WindowStartupLocation = WindowStartupLocation.Manual;
            Main.Left = shell.Left;
            Main.Top = shell.Top;
            Main.ShowActivated = Main.ShowInTaskbar = false;
            Main.Opacity = 0.02;
            Main.Show();
            Pump(260);
            Invoke(Main, "ShowTasks");
            entries = (System.Collections.IList)GetField(Main, "entries")!;
            Pump(80);
        }

        public Conv AddConversation(string prompt, params MsgSpec[] specs)
        {
            var mode = ((Array)GetField(Main, "Options", isStatic: true)!).Cast<object>()
                .First(m => (string)GetProp(m, "Code")! == modeCode);
            var first = specs.FirstOrDefault(s => s.Role == "assistant") ?? specs.First();
            var entry = Activator.CreateInstance(EntryType, InstanceAny, null,
                new object?[] { mode, prompt, owner, first.ActionCode, first.ActionLabel }, null)!;
            var conv = new Conv { Entry = entry, Prompt = prompt };
            foreach (var spec in specs)
            {
                var msg = Activator.CreateInstance(MessageType, InstanceAny, null,
                    new object?[] { spec.Role, spec.Text, "normal", "" }, null)!;
                SetProp(msg, "TurnId", spec.TurnId);
                SetProp(msg, "ActionCode", spec.ActionCode);
                SetProp(msg, "ActionLabel", spec.ActionLabel);
                if (spec.ReplyTo.Length > 0) SetProp(msg, "ReplyToTurnId", spec.ReplyTo);
                if (spec.FollowMark.Length > 0) SetProp(msg, "FollowMark", spec.FollowMark);
                conv.Messages.Add(msg);
            }
            entries.Add(entry);
            var list = (IList)GetProp(entry, "Messages")!;
            foreach (var msg in conv.Messages) list.Add(msg);
            return conv;
        }

        public void Select(Conv conv)
        {
            var history = (ListBox)Main.FindName("History")!;
            history.SelectedItem = conv.Entry;
            Pump(140);
            Main.UpdateLayout();
        }

        public MarkdownView ViewFor(Conv conv, int messageIndex, bool requireSelection = true)
        {
            var list = (ItemsControl)Main.FindName("ConversationList")!;
            var expected = conv.Messages[messageIndex];
            for (var attempt = 0; attempt < 350; attempt++)
            {
                list.UpdateLayout();
                Main.UpdateLayout();
                if (list.ItemContainerGenerator.ContainerFromIndex(messageIndex) is DependencyObject container)
                {
                    foreach (var view in Descendants<MarkdownView>(container))
                    {
                        if (!ReferenceEquals(view.DataContext, expected) || !view.IsVisible || view.ActualWidth <= 0) continue;
                        if ((bool)GetProp(view, "Rendering")!) continue;
                        if (!requireSelection) return view;
                        var viewer = (FlowDocumentScrollViewer)view.FindName("DocViewer")!;
                        if (viewer.Document == null || !viewer.IsSelectionEnabled) continue;
                        return view;
                    }
                }
                Pump(20);
            }
            throw new Exception($"assistant MarkdownView at message {messageIndex} did not render");
        }

        public static FlowDocumentScrollViewer Viewer(MarkdownView view) =>
            (FlowDocumentScrollViewer)view.FindName("DocViewer")!;

        public void Dispose()
        {
            try { Main.Close(); } catch { }
            Pump(30);
        }
    }

    // ------------------------------------------------------------------ tests

    private static void StudentSelectionAndQuote()
    {
        using var s = new UiSession(teacher: false);
        const string answer1 = "复利是把前一期的利息也计入本金。\n\n例如，本金 1000 元，年利率 3%。\n\n- 第一年利息是 30 元。\n- 每年结算一次。";
        const string answer2 = "我们把上一条回答再推进一步：复利的关键是利息也会产生利息。\n\n请先写出第一年的本息和。";
        var conv = s.AddConversation("请解释复利",
            new MsgSpec("user", "请解释复利", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer1, "coach", "学习教练", "turn-1"),
            new MsgSpec("user", "请再推进一步", "coach", "学习教练", "turn-2", "turn-1"),
            new MsgSpec("assistant", answer2, "coach", "学习教练", "turn-2", "turn-1", "定向追问"));
        s.Select(conv);

        var first = s.ViewFor(conv, 1);
        var second = s.ViewFor(conv, 3);
        Assert(first.Selectable && second.Selectable, "assistant bodies must be selectable");
        var userView = s.ViewFor(conv, 0, requireSelection: false);
        Assert(!userView.Selectable, "user bubble must not produce a quote selection");

        // Empty selection: mouseup must not surface the toolbar.
        var viewer1 = UiSession.Viewer(first);
        viewer1.Selection!.Select(viewer1.Document!.ContentStart, viewer1.Document.ContentStart);
        RaiseMouseUp(viewer1);
        Assert((Visibility)s.Main.FindName("SelectionToolbar")!.GetType().GetProperty("Visibility")!.GetValue(s.Main.FindName("SelectionToolbar"))! == Visibility.Collapsed,
            "empty selection must not show the toolbar");
        Assert(CurrentSnapshot(s.Main) == null, "empty selection must not produce a snapshot");

        // Select across paragraphs and list items in the first assistant body.
        var doc1 = viewer1.Document!;
        var start = FindPointer(doc1, "复利是把前一期");
        var end = FindPointer(doc1, "每年结算一次。");
        viewer1.Selection.Select(start, end.GetPositionAtOffset("每年结算一次。".Length));
        RaiseMouseUp(viewer1);
        var snapshot = CurrentSnapshot(s.Main) ?? throw new Exception("selection snapshot missing");
        var toolbar = (Border)s.Main.FindName("SelectionToolbar")!;
        Assert(toolbar.Visibility == Visibility.Visible, "non-empty selection must show the toolbar");
        Assert((bool)GetProp(snapshot, "StructureExact")!, "multi-block selection must map back to Markdown exactly");
        var fragments = ((IEnumerable)GetProp(snapshot, "Fragments")!).Cast<object>().ToList();
        Assert(fragments.Count >= 3, $"expected paragraph/list fragments, got {fragments.Count}");
        Assert(fragments.Any(f => ((string)GetProp(f, "Path")!).Contains("list-item", StringComparison.Ordinal)),
            "list items must be tagged with their structural list-item path");
        Assert(fragments.Any(f => ((string)GetProp(f, "Path")!).StartsWith("2:list", StringComparison.Ordinal) &&
                                  (int)GetProp(f, "TopLevelBlockIndex")! == 2),
            "list item fragments must point at the top-level list block");
        Assert(fragments.All(f => ((string)GetProp(f, "SourceMarkdown")!).Length > 0 && ((string)GetProp(f, "Path")!).Length > 0),
            "every fragment needs original Markdown and a structural path");
        var rawMarkdown = (string)GetProp(snapshot, "RawMarkdown")!;
        Assert(rawMarkdown.Contains("- 第一年利息是 30 元。", StringComparison.Ordinal),
            "snapshot must keep the original list Markdown syntax in RawMarkdown");
        Assert(fragments.Any(f => ((string)GetProp(f, "SourceMarkdown")!).Contains("第一年利息是 30 元。", StringComparison.Ordinal)),
            "list item fragment must keep its original paragraph Markdown (including closing punctuation)");
        foreach (var f in fragments)
        {
            var sourceStart = (int)GetProp(f, "SourceStart")!;
            var sourceEnd = (int)GetProp(f, "SourceEnd")!;
            var sourceMarkdown = (string)GetProp(f, "SourceMarkdown")!;
            Assert(sourceEnd > sourceStart && sourceEnd <= rawMarkdown.Length, "fragment source span must be valid");
            Assert(rawMarkdown.Substring(sourceStart, sourceEnd - sourceStart) == sourceMarkdown,
                "fragment SourceStart/SourceEnd must slice the exact original Markdown back out of RawMarkdown");
        }
        // WPF includes the rendered list bullet in the selected plain text (it is visible text, not Markdown syntax).
        var expected = "复利是把前一期的利息也计入本金。\n例如，本金 1000 元，年利率 3%。\n•\t第一年利息是 30 元。\n•\t每年结算一次。";
        Assert((string)GetProp(snapshot, "Text")! == expected, "selected plain text differs: " + (string)GetProp(snapshot, "Text")!);
        Assert((string)GetProp(snapshot, "RawMarkdown")! == answer1, "snapshot must keep raw Markdown of the source body");
        Assert((string)GetProp(snapshot, "SourceConversationId")! == (string)GetProp(conv.Entry, "ConversationId")!,
            "snapshot must carry the source conversation id");
        Assert((string)GetProp(snapshot, "SourceRole")! == "assistant", "snapshot must carry source role");
        Assert((string)GetProp(snapshot, "SourceTurnId")! == "turn-1", "snapshot must carry source turn id");
        Assert((int)GetProp(snapshot, "SourceTurnOrdinal")! == 1, "snapshot must carry 1-based turn ordinal");
        Assert((int)GetProp(snapshot, "SourceMessageIndex")! == 1, "snapshot must carry source message index");
        Assert(!(bool)GetProp(snapshot, "IsFollowUp")!, "first turn is not a follow-up");

        // The pill uses the existing teal token and was entered through Motion.
        var teal = (SolidColorBrush)Application.Current.Resources["Teal"];
        Assert(toolbar.Background is SolidColorBrush tb && tb.Color == teal.Color, "toolbar must use the existing teal UI color");
        // CaptureSelection is dispatched at Background priority; its delay isn't animation time.
        var deadline = Environment.TickCount64 + 1000;
        while (toolbar.Opacity <= 0.99 && Environment.TickCount64 < deadline) Pump(16);
        Assert(toolbar.IsVisible, "toolbar must stay visible after its entry animation");
        Assert(toolbar.Opacity > 0.99, $"toolbar should settle visible through Motion, opacity={toolbar.Opacity:0.00}");
        var add = (Button)s.Main.FindName("AddSelectionQuote")!;
        Assert(!add.Focusable, "toolbar action must not steal selection focus");

        // Add to the conversation: one inline chip inside the composer, draft untouched, selection retained.
        var prompt = (TextBox)s.Main.FindName("Prompt")!;
        prompt.Text = "我的草稿：先保留";
        prompt.CaretIndex = prompt.Text.Length;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
        Pump(160);
        var quoteBar = (Border)s.Main.FindName("QuoteBar")!;
        var preview = (TextBlock)s.Main.FindName("QuotePreview")!;
        Assert(quoteBar.Visibility == Visibility.Visible, "quote chip must appear inside the composer");
        Assert(preview.Text == "复利是把前一期的利息也计入本金。 例如，本金 1000 元，年利率 3%。 • 第一年利息是 30 元。 • 每年结算一次。",
            "quote chip must show a compact single-line plain-text excerpt, without Markdown syntax");
        Assert((preview.ToolTip as string) == expected, "quote chip tooltip must preserve the exact selected text including newlines");
        Assert(prompt.Text == "我的草稿：先保留", "adding a quote must keep the typed draft");
        Assert(CurrentQuote(s.Main) == expected, "pending quote must equal the exact selection");
        Assert(toolbar.Visibility == Visibility.Visible, "clicking the toolbar action must not drop the selection pill");
        Assert(!viewer1.Selection.IsEmpty, "clicking the toolbar action must not collapse the WPF selection");
        Assert(GetField(s.Main, "activeSelectionSnapshot") != null, "reusable selection snapshot must remain available to Phase B");

        // Follow-up answer provenance is filled from the source message, including reply target.
        var viewer2 = UiSession.Viewer(second);
        var doc2 = viewer2.Document!;
        var start2 = FindPointer(doc2, "复利的关键");
        var end2 = FindPointer(doc2, "利息也会产生利息。");
        viewer2.Selection!.Select(start2, end2.GetPositionAtOffset("利息也会产生利息。".Length));
        RaiseMouseUp(viewer2);
        var secondSnapshot = CurrentSnapshot(s.Main) ?? throw new Exception("second selection snapshot missing");
        Assert((string)GetProp(secondSnapshot, "SourceTurnId")! == "turn-2", "follow-up snapshot must use the second turn id");
        Assert((int)GetProp(secondSnapshot, "SourceTurnOrdinal")! == 2, "follow-up snapshot must use ordinal 2");
        Assert((int)GetProp(secondSnapshot, "SourceMessageIndex")! == 3, "follow-up snapshot must point at message index 3");
        Assert((bool)GetProp(secondSnapshot, "IsFollowUp")!, "reply target must mark the snapshot as follow-up");
        Assert((string)GetProp(secondSnapshot, "ReplyToTurnId")! == "turn-1", "snapshot must keep the reply-to turn id");

        // Re-selecting the identical visible text must still refresh and keep working.
        var sameStart = FindPointer(doc2, "复利的关键");
        viewer2.Selection.Select(sameStart, sameStart.GetPositionAtOffset("复利的关键".Length));
        RaiseMouseUp(viewer2);
        Assert(CurrentSnapshot(s.Main) != null, "re-selecting identical text must keep a snapshot");
        Assert(CurrentQuote(s.Main) == expected, "replacing selection must not silently change the pending quote");
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
        Pump(140);
        Assert(CurrentQuote(s.Main) == "复利的关键", "second selection must replace the single pending quote");
        Assert(QuoteCards(s.Main) == 1, "only one quote card may exist above the composer");
    }

    private static void InlineQuoteChip()
    {
        using var s = new UiSession(false);
        const string answer = "《春之祭》是斯特拉文斯基的芭蕾舞剧。它的节奏强烈而变化多端。";
        var conv = s.AddConversation("请介绍《春之祭》。",
            new MsgSpec("user", "请介绍《春之祭》。", "coach", "学习教练", "turn-chip"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-chip"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var prompt = (TextBox)s.Main.FindName("Prompt")!;
        var content = (Grid)s.Main.FindName("ComposerContent")!;
        s.Main.UpdateLayout();
        var before = Bounds(prompt, content);
        SelectAndQuote(s, view, "《春之祭》");
        s.Main.UpdateLayout();
        var bar = (Border)s.Main.FindName("QuoteBar")!;
        var chip = (Button)s.Main.FindName("ClearQuote")!;
        var preview = (TextBlock)s.Main.FindName("QuotePreview")!;
        var hint = (TextBlock)s.Main.FindName("Hint")!;
        var suggestion = (Grid)s.Main.FindName("SuggestionLayer")!;
        Assert(bar.IsVisible && content.IsAncestorOf(bar), "quote must live inside the existing composer, not above it");
        var row = VisualTreeHelper.GetParent(bar) as Grid;
        Assert(row != null && row.IsAncestorOf(prompt) && row.IsAncestorOf((DependencyObject)s.Main.FindName("PromptSurface")!),
            "quote chip and PromptSurface must share the input row");
        var qr = Bounds(chip, content);
        var pr = Bounds(prompt, content);
        Assert(qr.Width > 0 && qr.Height > 0 && qr.Height <= 32, $"inline quote chip must be compact; got {qr.Width:0.#}x{qr.Height:0.#}");
        Assert(qr.Top >= -1 && qr.Top <= 2, $"quote chip must sit at the start of the input line; top={qr.Top:0.#}");
        Assert(pr.Left >= qr.Right + 6, $"typed input must begin just after the chip; chip.right={qr.Right:0.#}, prompt.left={pr.Left:0.#}");
        Assert(prompt.Text.Length == 0 && preview.Text == "《春之祭》", "the empty draft must start with the selected quote only");
        Assert(preview.TextWrapping == TextWrapping.NoWrap && preview.TextTrimming == TextTrimming.CharacterEllipsis,
            "quote preview must stay on one line and ellipsize instead of growing the composer");
        Assert(hint.Visibility != Visibility.Visible && suggestion.Visibility != Visibility.Visible,
            "empty-input hint and suggestion ghost must not overlap the inline quote chip");
        Assert(chip.ToolTip?.ToString() == "移除引用，保留输入草稿", "clicking the whole chip must explain that it removes the quote");
        Assert(chip.Background is SolidColorBrush chipBrush && chipBrush.Color != ((SolidColorBrush)Application.Current.Resources["Teal"]).Color,
            "inline quote chip must use its own neutral surface rather than the selection toolbar teal");

        // Typed follow-up text stays independent of the quote; the caret follows the chip.
        prompt.Text = "它的节奏为什么重要？";
        prompt.CaretIndex = prompt.Text.Length;
        prompt.Focus();
        s.Main.UpdateLayout();
        Assert(bar.IsVisible && CurrentQuote(s.Main) == "《春之祭》" && prompt.Text == "它的节奏为什么重要？",
            "typing after an inline quote must keep both the exact quote and the draft");
        Assert(Bounds(prompt, content).Left >= qr.Right + 6, "typed follow-up must remain to the right of the chip");

        // The whole compact chip is the cancel action; clearing it restores the full-width input.
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, chip));
        Pump(100);
        s.Main.UpdateLayout();
        Assert(CurrentQuote(s.Main) == "" && !bar.IsVisible, "clicking the inline chip must remove the quote");
        Assert(prompt.Text == "它的节奏为什么重要？", "removing the inline quote must keep the typed follow-up");
        var after = Bounds(prompt, content);
        Assert(Math.Abs(after.Left - before.Left) <= 1, $"removing the chip must let the input return to full width; before={before.Left:0.#}, after={after.Left:0.#}");
    }

    private static void DismissPaths()
    {
        const string answer = "第一段可以引用。\n\n第二段也有重点。\n\n- 列表项一\n- 列表项二";
        var specs = new[]
        {
            new MsgSpec("user", "问题一", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"),
        };

        // Esc dismisses the pill, clears selection/snapshot but keeps the pending quote and draft.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            var prompt = (TextBox)s.Main.FindName("Prompt")!;
            prompt.Text = "保留草稿";
            SelectAndQuote(s, view, "第一段可以引用。");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "quote should be pending before Esc");
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(s.Main)!, Environment.TickCount, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            s.Main.RaiseEvent(key);
            Pump(100);
            Assert(key.Handled, "Esc must be handled when it dismisses the toolbar");
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "Esc must hide the toolbar");
            Assert(CurrentSnapshot(s.Main) == null, "Esc must clear the reusable selection snapshot");
            Assert(UiSession.Viewer(view).Selection!.IsEmpty, "Esc must clear the live selection");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "Esc must keep the pending quote");
            Assert(prompt.Text == "保留草稿", "Esc must keep the draft");
        }

        // A blank click outside the pill/view dismisses selection and clears the quote card.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            SelectAndQuote(s, view, "第一段可以引用。");
            ((TextBox)s.Main.FindName("Prompt")!).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
            Pump(100);
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "blank click must hide the toolbar");
            Assert(CurrentQuote(s.Main) == "第一段可以引用。", "blank click must keep an already added quote card");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "blank click must not clear the pending quote card");
            Assert(CurrentSnapshot(s.Main) == null, "blank click must clear the selection snapshot");
            Assert(UiSession.Viewer(view).Selection!.IsEmpty, "blank click must clear the live selection");
        }

        // Scrolling dismisses the pill but keeps an already added quote card.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            SelectAndQuote(s, view, "第一段可以引用。");
            s.Main.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            Pump(100);
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "wheel scroll must hide the toolbar");
            Assert(CurrentQuote(s.Main) == "第一段可以引用。", "wheel scroll must keep an already added quote card");
            Assert(CurrentSnapshot(s.Main) == null, "wheel scroll must clear the selection snapshot");
            Assert(UiSession.Viewer(view).Selection!.IsEmpty, "wheel scroll must clear the live selection");
        }

        // Changing the action keeps the pending quote and draft but collapses the old selection pill.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            var prompt = (TextBox)s.Main.FindName("Prompt")!;
            prompt.Text = "动作切换保留草稿";
            SelectAndQuote(s, view, "第一段可以引用。");
            ((RadioButton)s.Main.FindName("QuizMode")!).IsChecked = true;
            Pump(180);
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "changing action must hide the old selection pill");
            Assert(CurrentSnapshot(s.Main) == null, "changing action must clear the old selection snapshot");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "changing action must keep the pending quote card");
            Assert(CurrentQuote(s.Main) == "第一段可以引用。", "changing action must keep the exact quote");
            Assert(prompt.Text == "动作切换保留草稿", "changing action must keep the draft");
        }

        // Switching conversations clears the selection and the quote, even when switching back.
        using (var s = new UiSession(false))
        {
            var conv1 = s.AddConversation("问题一", specs);
            var conv2 = s.AddConversation("问题二",
                new MsgSpec("user", "问题二", "coach", "学习教练", "turn-9"),
                new MsgSpec("assistant", "第二会话的正文。", "coach", "学习教练", "turn-9"));
            s.Select(conv1);
            var view = s.ViewFor(conv1, 1);
            var prompt = (TextBox)s.Main.FindName("Prompt")!;
            prompt.Text = "会话切换前的草稿";
            SelectAndQuote(s, view, "第一段可以引用。");
            s.Select(conv2);
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "switching conversation must hide the toolbar");
            Assert(CurrentQuote(s.Main) == "", "switching conversation must clear the pending quote");
            Assert(CurrentSnapshot(s.Main) == null, "switching conversation must clear the selection snapshot");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "switching conversation must hide the quote card");
            Assert(prompt.Text == "", "switching conversation must clear the old draft");
            s.Select(conv1);
            Assert(CurrentQuote(s.Main) == "", "switching back must not resurrect the cleared quote");
        }

        // New task clears the pending quote and selection.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            SelectAndQuote(s, view, "第一段可以引用。");
            Invoke(s.Main, "NewTask", s.Main, new RoutedEventArgs());
            Pump(120);
            Assert(CurrentQuote(s.Main) == "", "new task must clear the pending quote");
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "new task must hide the toolbar");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "new task must hide the quote card");
        }

        // Account switch clears the pending quote and selection.
        using (var s = new UiSession(false))
        {
            var conv = s.AddConversation("问题一", specs);
            s.Select(conv);
            var view = s.ViewFor(conv, 1);
            SelectAndQuote(s, view, "第一段可以引用。");
            Invoke(s.Main, "ResetAccountView");
            Pump(120);
            Assert(CurrentQuote(s.Main) == "", "account switch must clear the pending quote");
            Assert(!(bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, "account switch must hide the toolbar");
            Assert(CurrentSnapshot(s.Main) == null, "account switch must clear the selection snapshot");
            Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "account switch must hide the quote card");
        }
    }

    private static void CancelAndReplace()
    {
        using var s = new UiSession(false);
        const string answer = "第一段可以引用。\n\n第二段也有重点。";
        var conv = s.AddConversation("问题一",
            new MsgSpec("user", "问题一", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var prompt = (TextBox)s.Main.FindName("Prompt")!;
        prompt.Text = "草稿不能丢";
        SelectAndQuote(s, view, "第一段可以引用。");
        ((Button)s.Main.FindName("ClearQuote")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(120);
        Assert(CurrentQuote(s.Main) == "", "cancel must clear the pending quote");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "cancel must hide the quote card");
        Assert(prompt.Text == "草稿不能丢", "cancel must keep the typed draft");

        // Selecting another range must not resurrect or replace the cancelled quote until Add is clicked.
        var viewer = UiSession.Viewer(view);
        var pointer = FindPointer(viewer.Document!, "第二段也有重点。");
        viewer.Selection!.Select(pointer, pointer.GetPositionAtOffset("第二段也有重点。".Length));
        RaiseMouseUp(viewer);
        Assert(CurrentQuote(s.Main) == "", "selecting after cancel must not silently recreate the pending quote");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "card must stay hidden after cancel until Add is clicked");
        ((Button)s.Main.FindName("AddSelectionQuote")!).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump(150);
        Assert(CurrentQuote(s.Main) == "第二段也有重点。", "a fresh selection must be able to replace the cleared quote");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "single quote card must return after adding the replacement");
        Assert(prompt.Text == "草稿不能丢", "replacement must keep the typed draft");
    }

    private static void OverLimit()
    {
        using var s = new UiSession(false);
        var answer = "长文本开头。" + new string('甲', 2100);
        var conv = s.AddConversation("超长选区",
            new MsgSpec("user", "超长选区", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var viewer = UiSession.Viewer(view);
        var toolbar = (Border)s.Main.FindName("SelectionToolbar")!;
        var count = 0;
        while (count++ < 3)
        {
            viewer.Selection!.Select(viewer.Document!.ContentStart, viewer.Document.ContentEnd);
            RaiseMouseUp(viewer);
            if ((bool)GetProp(s.Main, "IsSelectionToolbarVisible")!) break;
        }
        var snapshot = CurrentSnapshot(s.Main) ?? throw new Exception("long selection produced no snapshot");
        var length = ((string)GetProp(snapshot, "Text")!).Length;
        Assert(length > 2000, $"test selection should exceed the quote cap, got {length}");
        var add = (Button)s.Main.FindName("AddSelectionQuote")!;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
        Pump(180);
        Assert(CurrentQuote(s.Main) == "", "over-limit selection must not become a pending quote");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "over-limit selection must not show a quote card");
        var notice = (TextBlock)s.Main.FindName("QuoteNotice")!;
        Assert(notice.Visibility == Visibility.Visible && notice.Text.Contains("未添加", StringComparison.Ordinal) &&
               notice.Text.Contains("2000", StringComparison.Ordinal), "over-limit selection must show a visible no-truncation notice");
    }

    private static void FailureRestore()
    {
        using var s = new UiSession(false);
        const string answer = "失败后要恢复引用的正文。";
        var conv = s.AddConversation("发送失败",
            new MsgSpec("user", "发送失败", "coach", "学习教练", "turn-1"),
            new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var prompt = (TextBox)s.Main.FindName("Prompt")!;
        prompt.Text = "发送前草稿";
        SelectAndQuote(s, view, "失败后要恢复引用的正文。");
        var snapshot = CurrentSnapshot(s.Main) ?? throw new Exception("snapshot missing before simulated failure");
        var pendingType = PendingQuoteType;
        var pending = Activator.CreateInstance(pendingType, InstanceAny, null,
            new object?[] { snapshot, GetProp(snapshot, "Text") }, null)!;
        // Simulate the send clearing the card and the user typing a new draft while failure is reported.
        Invoke(s.Main, "ClearPendingQuote");
        prompt.Text = "失败期间新写的草稿";
        Pump(60);
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Collapsed, "precondition: quote card cleared before restore");
        Invoke(s.Main, "RestorePendingQuoteAfterFailure", pending, conv.Entry);
        Pump(120);
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "failed send must restore the quote card");
        Assert(((TextBlock)s.Main.FindName("QuotePreview")!).Text == "失败后要恢复引用的正文。", "restored card must show the exact selected text");
        Assert(prompt.Text == "失败期间新写的草稿", "restoring a quote after failure must keep the newly typed draft");
        Assert(CurrentQuote(s.Main) == "失败后要恢复引用的正文。", "failed send must not lose the pending quote");
    }

    private static void TeacherSelection()
    {
        using var s = new UiSession(teacher: true);
        const string answer = "导入可以这样设计：先让学生观察两个量。\n\n- 记录数据\n- 发现规律";
        var conv = s.AddConversation("函数导入",
            new MsgSpec("user", "函数导入", "discussion", "备课讨论", "turn-1"),
            new MsgSpec("assistant", answer, "discussion", "备课讨论", "turn-1"));
        s.Select(conv);
        var view = s.ViewFor(conv, 1);
        var add = (Button)s.Main.FindName("AddSelectionQuote")!;
        var viewer = UiSession.Viewer(view);
        var start = FindPointer(viewer.Document!, "导入可以这样设计");
        var end = FindPointer(viewer.Document!, "发现规律");
        viewer.Selection!.Select(start, end.GetPositionAtOffset("发现规律".Length));
        RaiseMouseUp(viewer);
        var snapshot = CurrentSnapshot(s.Main) ?? throw new Exception("teacher selection snapshot missing");
        Assert((string)GetProp(snapshot, "SourceRole")! == "assistant", "teacher selection must source from assistant");
        Assert((string)GetProp(snapshot, "SourceActionCode")! == "discussion", "teacher selection must carry discussion action code");
        Assert((string)GetProp(snapshot, "SourceActionLabel")! == "备课讨论", "teacher selection must carry action label");
        var toolbar = (Border)s.Main.FindName("SelectionToolbar")!;
        Assert(toolbar.Visibility == Visibility.Visible, "teacher selection must show the same toolbar");
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
        Pump(150);
        Assert(CurrentQuote(s.Main).Contains("导入可以这样设计", StringComparison.Ordinal) &&
               CurrentQuote(s.Main).Contains("发现规律", StringComparison.Ordinal), "teacher quote must contain the exact selected text");
        Assert(((Border)s.Main.FindName("QuoteBar")!).Visibility == Visibility.Visible, "teacher must be able to add a quote to the conversation");
    }

    private static void NoSecondUi()
    {
        var desktop = Path.Combine(RepoRoot(), "desktop");
        var source = File.ReadAllText(Path.Combine(desktop, "MainWindow.SelectionQuote.cs"));
        Assert(!source.Contains("StudioWindow", StringComparison.Ordinal), "quote selection must not introduce StudioWindow");
        Assert(!source.Contains("new Window", StringComparison.Ordinal), "quote UI must stay inside the original MainWindow");
        Assert(!source.Contains("加入整理本", StringComparison.Ordinal), "the quote-selection partial must not add the notebook action");
        Assert(source.Contains("SelectionSnapshotChanged", StringComparison.Ordinal) &&
               source.Contains("CurrentSelectionFragments", StringComparison.Ordinal), "quote selection must expose snapshots for the excerpt action");
    }

    // ------------------------------------------------------------------ Studio quote wire test

    private static async Task StudioQuoteFieldsAsync()
    {
        var backend = Activator.CreateInstance(BackendType, true)!;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        SetField(backend, "origin", new Uri($"http://127.0.0.1:{port}/"));
        var bodies = new List<string>();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                bodies.Add(await ReadHttpBodyAsync(stream));
                const string json = "{\"turn\":{\"id\":\"turn-test\",\"sessionId\":\"sess-1\",\"ordinal\":1,\"action\":\"coach\",\"actionLabel\":\"学习教练\",\"state\":\"queued\",\"createdAt\":\"2026-01-01T00:00:00Z\"}}";
                var bytes = Encoding.UTF8.GetBytes(json);
                var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
            }
        });

        try
        {
            var api = Activator.CreateInstance(StudioApiType, InstanceAny, null, new[] { backend }, null)!;
            var begin = StudioApiType.GetMethod("BeginTurnAsync")!;
            var import = StudioApiType.GetMethod("ImportTurnAsync")!;
            var importAny = StudioApiType.GetMethod("ImportAnyAsync")!;
            const string quote1 = "复利是把前一期的利息也计入本金。";
            var t1 = (Task)begin.Invoke(api, new object?[] { "sess-1", "coach", "请解释复利", quote1, null, false, null, null, CancellationToken.None })!;
            await t1;
            var t2 = (Task)import.Invoke(api, new object?[] { "sess-1", "quiz", "请出一道题", "答案正文", null, null, null, "第一年利息是 30 元。", CancellationToken.None })!;
            await t2;
            var t3 = (Task)begin.Invoke(api, new object?[] { "sess-2", "coach", "无引用的问题", null, null, false, null, null, CancellationToken.None })!;
            await t3;
            var t4 = (Task)importAny.Invoke(api, new object?[] { "coach", "离线问题", "离线答案", null, null, "离线引用原文", CancellationToken.None })!;
            await t4;
            await server;
            Assert(bodies.Count == 4, $"expected four captured Studio requests, got {bodies.Count}");

            using (var doc = JsonDocument.Parse(bodies[0]))
            {
                Assert(doc.RootElement.GetProperty("prompt").GetString() == "请解释复利", "begin: prompt must stay separate");
                Assert(doc.RootElement.GetProperty("quote").GetString() == quote1, "begin: quote must travel in its own field exactly");
                Assert(!doc.RootElement.GetProperty("prompt").GetString()!.Contains(quote1, StringComparison.Ordinal), "begin: prompt must not contain the quote");
            }
            using (var doc = JsonDocument.Parse(bodies[1]))
            {
                Assert(doc.RootElement.GetProperty("prompt").GetString() == "请出一道题", "import: prompt must stay separate");
                Assert(doc.RootElement.GetProperty("answer").GetString() == "答案正文", "import: answer must stay separate");
                Assert(doc.RootElement.GetProperty("quote").GetString() == "第一年利息是 30 元。", "import: quote must travel in its own field exactly");
                Assert(!doc.RootElement.GetProperty("prompt").GetString()!.Contains("第一年利息", StringComparison.Ordinal), "import: prompt must not contain quote");
            }
            using (var doc = JsonDocument.Parse(bodies[2]))
            {
                Assert(!doc.RootElement.TryGetProperty("quote", out _), "begin: no quote field when no quote is selected");
            }
            using (var doc = JsonDocument.Parse(bodies[3]))
            {
                Assert(doc.RootElement.GetProperty("quote").GetString() == "离线引用原文", "importAny: quote must travel in its own field exactly");
                Assert(!doc.RootElement.GetProperty("prompt").GetString()!.Contains("离线引用原文", StringComparison.Ordinal), "importAny: prompt must not contain quote");
            }
        }
        finally
        {
            listener.Stop();
            (backend as IDisposable)?.Dispose();
        }
    }

    private static async Task<string> ReadHttpBodyAsync(NetworkStream stream)
    {
        var head = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1));
            if (n == 0) break;
            head.WriteByte(one[0]);
            if (head.Length >= 4)
            {
                var buf = head.GetBuffer();
                var len = (int)head.Length;
                if (buf[len - 4] == '\r' && buf[len - 3] == '\n' && buf[len - 2] == '\r' && buf[len - 1] == '\n') break;
            }
        }
        var headerText = Encoding.ASCII.GetString(head.ToArray());
        var contentLength = 0;
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                contentLength = int.Parse(line["Content-Length:".Length..].Trim());
        }
        var body = new byte[contentLength];
        var read = 0;
        while (read < contentLength)
        {
            var n = await stream.ReadAsync(body.AsMemory(read, contentLength - read));
            if (n == 0) break;
            read += n;
        }
        return Encoding.UTF8.GetString(body);
    }

    // ------------------------------------------------------------------ helpers

    private static void Test(string name, Action body)
    {
        currentTest = name;
        try
        {
            body();
            passed++;
            Console.WriteLine($"PASS  {name}");
        }
        catch (Exception ex)
        {
            var actual = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            failed.Add(name);
            Console.WriteLine($"FAIL  {name}: {actual.Message}");
            Console.WriteLine(actual.StackTrace);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void SelectAndQuote(UiSession s, MarkdownView view, string phrase)
    {
        var viewer = UiSession.Viewer(view);
        var pointer = FindPointer(viewer.Document!, phrase);
        viewer.Selection!.Select(pointer, pointer.GetPositionAtOffset(phrase.Length));
        RaiseMouseUp(viewer);
        Assert((bool)GetProp(s.Main, "IsSelectionToolbarVisible")!, $"toolbar did not appear for '{phrase}'");
        var add = (Button)s.Main.FindName("AddSelectionQuote")!;
        add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, add));
        Pump(150);
    }

    private static void RaiseMouseUp(FlowDocumentScrollViewer viewer)
    {
        viewer.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = UIElement.PreviewMouseUpEvent });
        Pump(160);
    }

    private static TextPointer FindPointer(FlowDocument document, string phrase, int occurrence = 0)
    {
        var pointer = document.ContentStart;
        var seen = 0;
        while (pointer != null && pointer.CompareTo(document.ContentEnd) < 0)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var run = pointer.GetTextInRun(LogicalDirection.Forward);
                var index = run.IndexOf(phrase, StringComparison.Ordinal);
                if (index >= 0)
                {
                    if (seen == occurrence) return pointer.GetPositionAtOffset(index, LogicalDirection.Forward)!;
                    seen++;
                }
            }
            pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
        }
        throw new Exception($"rendered text not found: {phrase}");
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

    private static object? CurrentSnapshot(MainWindow main) => GetProp(main, "CurrentSelectionSnapshot");
    private static string CurrentQuote(MainWindow main) => (string)GetProp(main, "CurrentQuoteText")!;
    private static int QuoteCards(MainWindow main) =>
        Descendants<Border>((DependencyObject)main.FindName("TaskArea")!).Count(b => b.Name == "QuoteBar");

    private static Rect Bounds(FrameworkElement element, UIElement relativeTo)
    {
        var origin = element.TranslatePoint(new Point(0, 0), relativeTo);
        return new Rect(origin, new Size(element.ActualWidth, element.ActualHeight));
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
        var property = target.GetType().GetProperty(name, InstanceAny) ?? throw new Exception($"property {name} not found on {target.GetType().Name}");
        return property.GetValue(target);
    }

    private static void SetProp(object target, string name, object? value)
    {
        var property = target.GetType().GetProperty(name, InstanceAny) ?? throw new Exception($"property {name} not found on {target.GetType().Name}");
        property.SetValue(target, value);
    }

    private static object? GetField(object target, string name, bool isStatic = false)
    {
        var flags = isStatic ? StaticAny : InstanceAny;
        var type = isStatic && target is Type t ? t : target.GetType();
        var field = type.GetField(name, flags) ?? throw new Exception($"field {name} not found on {type.Name}");
        return field.GetValue(isStatic ? null : target);
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, InstanceAny) ?? throw new Exception($"field {name} not found on {target.GetType().Name}");
        field.SetValue(target, value);
    }

    private static void Invoke(object target, string method, params object?[] args)
    {
        var candidates = target.GetType().GetMethods(InstanceAny).Where(m => m.Name == method && m.GetParameters().Length == args.Length).ToArray();
        if (candidates.Length != 1) throw new Exception($"expected one {method}/{args.Length}, found {candidates.Length}");
        try { candidates[0].Invoke(target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }
}
