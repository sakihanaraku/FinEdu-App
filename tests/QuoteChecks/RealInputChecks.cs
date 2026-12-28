using System.Collections;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using FinEduApp;
using FinEduTests;

namespace QuoteChecks;

internal static partial class Program
{
    private static void RealInputAcceptance()
    {
        var savedCursor = RealInputNative.SaveCursor();
        var tmpDir = Path.Combine(Path.GetTempPath(), "finedu-stage10-attach-" + Guid.NewGuid().ToString("N"));
        UiSession? session = null;
        try
        {
            session = new UiSession(teacher: false);
            var main = session.Main;
            RealInputNative.MakeVisibleOnScreen(main);
            Assert(RealInputNative.GetForegroundWindow() == new WindowInteropHelper(main).Handle,
                "isolated FinEdu MainWindow is foreground for OS input");
            Console.WriteLine("INFO actual FinEdu MainWindow shown on screen: " + main.Left + "," + main.Top + " " + main.ActualWidth + "x" + main.ActualHeight);

            const string phrase = "复利是把前一期";
            var extra = string.Concat(Enumerable.Range(1, 40).Select(i =>
                $"\n\n第 {i} 段：复利与单利的比较需要逐期累计，本段只用于虚构的滚动测试，不包含真实用户资料。"));
            var answer = "复利是把前一期的利息也计入本金。\n\n例如，本金 1000 元，年利率 3%。\n\n- 第一年利息是 30 元。\n- 每年结算一次。" + extra;
            var conv = session.AddConversation("请解释复利（合成输入核验）",
                new MsgSpec("user", "请解释复利（合成输入核验）", "coach", "学习教练", "turn-ri-1"),
                new MsgSpec("assistant", answer, "coach", "学习教练", "turn-ri-1"));
            session.Select(conv);
            RealInputNative.Pump(350);
            var view = session.ViewFor(conv, 1);
            var viewer = UiSession.Viewer(view);
            RealInputNative.Pump(300);
            var firstOuter = RealInputNative.Ancestor<ScrollViewer>(viewer);
            if (firstOuter != null) { firstOuter.ScrollToTop(); RealInputNative.Pump(250); }
            Console.WriteLine($"INFO after ScrollToTop: outer off={firstOuter?.VerticalOffset:0.0} scrollable={firstOuter?.ScrollableHeight:0.0}");

            // ---- real keyboard on the real composer TextBox ----
            var prompt = (TextBox)main.FindName("Prompt")!;
            RealInputNative.LeftClick(RealInputNative.Center(prompt));
            RealInputNative.Pump(250);
            Assert(prompt.IsKeyboardFocused, "real left click focused the real FinEdu Prompt TextBox");
            RealInputNative.TypeUnicode("draft 123");
            RealInputNative.Pump(300);
            Assert(prompt.Text == "draft 123", "real keyboard typing reached Prompt.Text (got '" + prompt.Text + "')");

            // ---- real left-button drag selects rendered FlowDocument text ----
            TextPointer startPointer = FindPointer(viewer.Document!, phrase);
            TextPointer endPointer = startPointer.GetPositionAtOffset(phrase.Length, LogicalDirection.Forward)!;
            var r1 = startPointer.GetCharacterRect(LogicalDirection.Forward);
            var r2 = endPointer.GetCharacterRect(LogicalDirection.Backward);
            Console.WriteLine($"INFO phrase rects start={r1} end={r2} viewer={viewer.ActualWidth}x{viewer.ActualHeight}");

            void DragPhrase()
            {
                var p1 = viewer.PointToScreen(new Point(r1.Left + 1.5, r1.Top + r1.Height / 2));
                var p2 = viewer.PointToScreen(new Point(r2.Left + r2.Width - 1.5, r2.Top + r2.Height / 2));
                RealInputNative.LeftDrag(p1, p2);
                for (var i = 0; i < 80 && !(bool)GetProp(main, "IsSelectionToolbarVisible")!; i++) RealInputNative.Pump(25);
                RealInputNative.Pump(120);
                Console.WriteLine($"INFO drag {p1} -> {p2}; selection='{(viewer.Selection?.Text ?? "").Replace("\n", "\\n")}' toolbar={(bool)GetProp(main, "IsSelectionToolbarVisible")!}");
            }

            DragPhrase();
            Assert(viewer.Selection != null && !viewer.Selection.IsEmpty, "real left drag created a WPF text selection in the actual FinEdu MarkdownView");
            var selectedText = viewer.Selection!.Text;
            Assert(selectedText.Contains(phrase), "real left drag selected the rendered phrase (got '" + selectedText.Replace("\n", "\\n") + "')");
            Assert((bool)GetProp(main, "IsSelectionToolbarVisible")!, "real drag shows the original SelectionToolbar");
            Assert(CurrentSnapshot(main) != null, "real drag produced a selection snapshot");

            // ---- real Esc keyboard cancels the selection toolbar/snapshot ----
            RealInputNative.Vk(0x1B, false); // Esc down
            RealInputNative.Vk(0x1B, true);
            RealInputNative.Pump(250);
            Assert(!(bool)GetProp(main, "IsSelectionToolbarVisible")!, "real Esc hides the selection toolbar");
            Assert(CurrentSnapshot(main) == null, "real Esc clears the selection snapshot");
            Assert(prompt.Text == "draft 123", "Esc/selection cancel keeps the typed draft");

            // ---- drag again, then real left click the real 「引用」 toolbar action ----
            view = session.ViewFor(conv, 1); // refresh after selection cancel
            viewer = UiSession.Viewer(view);
            startPointer = FindPointer(viewer.Document!, phrase);
            endPointer = startPointer.GetPositionAtOffset(phrase.Length, LogicalDirection.Forward)!;
            r1 = startPointer.GetCharacterRect(LogicalDirection.Forward);
            r2 = endPointer.GetCharacterRect(LogicalDirection.Backward);
            DragPhrase();
            var snap = CurrentSnapshot(main);
            Assert(snap != null && (bool)GetProp(main, "IsSelectionToolbarVisible")!, "second real drag shows toolbar + snapshot");
            var add = (Button)main.FindName("AddSelectionQuote")!;
            Assert(add.IsVisible && add.ActualWidth > 0 && add.IsEnabled, "AddSelectionQuote button is visible and enabled");
            RealInputNative.LeftClick(RealInputNative.Center(add));
            RealInputNative.Pump(350);
            var expectedQuote = (string)GetProp(snap!, "Text")!;
            Assert(CurrentQuote(main) == expectedQuote && expectedQuote.Contains(phrase), "real left click on 引用 sets exact pending quote (got '" + CurrentQuote(main).Replace("\n", "\\n") + "')");
            var quoteBar = (Border)main.FindName("QuoteBar")!;
            Assert(quoteBar.Visibility == Visibility.Visible, "real click on 引用 shows the QuoteBar in the composer");
            Assert(prompt.Text == "draft 123", "real quoting keeps the typed draft");

            // ---- real left click ClearQuote cancels the pending quote but keeps draft ----
            var clear = (Button)main.FindName("ClearQuote")!;
            Assert(clear.IsVisible && clear.ActualWidth > 0, "ClearQuote is visible");
            RealInputNative.LeftClick(RealInputNative.Center(clear));
            RealInputNative.Pump(300);
            Assert(CurrentQuote(main) == "", "real left click on ClearQuote cancels the pending quote");
            Assert(quoteBar.Visibility == Visibility.Collapsed, "cancelled QuoteBar collapses");
            Assert(prompt.Text == "draft 123", "quote cancel keeps the typed draft");

            // ---- drag again, then real mouse wheel scrolls the real conversation scroller and dismisses selection ----
            DragPhrase();
            viewer = UiSession.Viewer(session.ViewFor(conv, 1));
            var outer = RealInputNative.Ancestor<ScrollViewer>(viewer);
            var inner = RealInputNative.Descendants<ScrollViewer>(viewer).FirstOrDefault();
            Console.WriteLine($"INFO wheel: outer={(outer == null ? "null" : outer.Name + " off=" + outer.VerticalOffset + " scrollable=" + outer.ScrollableHeight + " viewport=" + outer.ViewportHeight)}; inner={(inner == null ? "null" : inner.Name + " off=" + inner.VerticalOffset + " scrollable=" + inner.ScrollableHeight + " viewport=" + inner.ViewportHeight)}");
            var beforeOuter = outer?.VerticalOffset ?? 0;
            var beforeInner = inner?.VerticalOffset ?? 0;
            for (var k = 0; k < 4 && (outer?.VerticalOffset ?? 0) <= beforeOuter && (inner?.VerticalOffset ?? 0) <= beforeInner; k++)
            {
                RealInputNative.Wheel(RealInputNative.Center(viewer), -360);
                RealInputNative.Pump(400);
                Console.WriteLine($"INFO wheel#{k + 1}: outerOff={outer?.VerticalOffset:0.0} innerOff={inner?.VerticalOffset:0.0} toolbar={(bool)GetProp(main, "IsSelectionToolbarVisible")!}");
            }
            var scrolled = (outer != null && outer.VerticalOffset > beforeOuter) || (inner != null && inner.VerticalOffset > beforeInner);
            Assert(scrolled, $"real mouse wheel scrolled an actual conversation/FlowDocument ScrollViewer (outer {beforeOuter:0.0} -> {outer?.VerticalOffset:0.0}; inner {beforeInner:0.0} -> {inner?.VerticalOffset:0.0})");
            Assert(!(bool)GetProp(main, "IsSelectionToolbarVisible")!, "real wheel scroll hides the selection toolbar");
            Assert(CurrentSnapshot(main) == null, "real wheel scroll clears the selection snapshot");
            Assert(prompt.Text == "draft 123", "wheel scroll keeps the draft");

            // ---- attachments: real AddPendingAttachments handler with synthetic temp files, then real click remove ----
            Directory.CreateDirectory(tmpDir);
            var f1 = Path.Combine(tmpDir, "虚构附件-一次函数.txt");
            var f2 = Path.Combine(tmpDir, "虚构附件-函数图象.md");
            File.WriteAllText(f1, "虚构附件内容：一次函数 y=kx+b。");
            File.WriteAllText(f2, "# 虚构附件\n\n仅用于隔离附件选择/取消核验。");
            var capType = Product.GetType("FinEduApp.ModelCapabilities", true)!;
            var modelType = Product.GetType("FinEduApp.ModelInfo", true)!;
            var caps = Activator.CreateInstance(capType, new object?[] { true, true })!;
            var model = Activator.CreateInstance(modelType, new object?[] { "ui-all", "All", new[] { "low" }, "low", null, null, caps })!;
            typeof(MainWindow).GetField("selectedModel", InstanceAny)!.SetValue(main, model);
            Invoke(main, "RefreshAttachmentMenu");
            var addPending = typeof(MainWindow).GetMethod("AddPendingAttachments", InstanceAny)!;
            var enumType = Product.GetType("FinEduApp.MultimodalKind", true)!;
            var kindFile = Enum.Parse(enumType, "File");
            addPending.Invoke(main, new object?[] { new[] { f1, f2 }, kindFile });
            RealInputNative.Pump(300);
            var pending = (IList)GetField(main, "pendingAttachments")!;
            Assert(pending.Count == 2, "two synthetic files were accepted by the real AddPendingAttachments path (pending=" + pending.Count + ")");
            var attachmentBar = (FrameworkElement)main.FindName("AttachmentBar")!;
            Assert(attachmentBar.Visibility == Visibility.Visible, "AttachmentBar is visible after attachment selection");
            var removeButtons = Descendants<Button>(attachmentBar).Where(b =>
            {
                var id = System.Windows.Automation.AutomationProperties.GetAutomationId(b);
                return id == "AttachmentRemove" && b.IsVisible && b.ActualWidth > 0;
            }).ToList();
            Assert(removeButtons.Count == 2, "two real remove-attachment buttons rendered (got " + removeButtons.Count + ")");
            RealInputNative.LeftClick(RealInputNative.Center(removeButtons[0]));
            RealInputNative.Pump(350);
            Assert(pending.Count == 1, "real left click on 移除附件 cancels one attachment (pending=" + pending.Count + ")");
            removeButtons = Descendants<Button>(attachmentBar).Where(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "AttachmentRemove" && b.IsVisible && b.ActualWidth > 0).ToList();
            RealInputNative.LeftClick(RealInputNative.Center(removeButtons[0]));
            RealInputNative.Pump(350);
            Assert(pending.Count == 0 && attachmentBar.Visibility != Visibility.Visible, "removing the last attachment cancels the attachment bar (pending=" + pending.Count + ")");
            Assert(prompt.Text == "draft 123", "attachment add/remove keeps the typed draft");

            Console.WriteLine("INFO NOTE: native OpenFileDialog picker itself was NOT driven by OS input in this check; synthetic files were passed to the real post-dialog AddPendingAttachments handler and removed with real left clicks. The picker dialog remains an explicit untested boundary.");
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            RealInputNative.RestoreCursor(savedCursor);
        }
    }
}
