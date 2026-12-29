using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using FinEduApp;
using FinEduTests;

namespace ExcerptChecks;

internal static partial class Program
{
    private static void RealInputAcceptance()
    {
        var savedCursor = RealInputNative.SaveCursor();
        try
        {
            using var server = new FakeStudio();
            using var s = new UiSession(false);
            s.UseServer(server);
            var main = s.Main;
            RealInputNative.MakeVisibleOnScreen(main);
            Assert(RealInputNative.GetForegroundWindow() == new WindowInteropHelper(main).Handle,
                "isolated FinEdu MainWindow is foreground for OS input");
            Console.WriteLine("INFO actual FinEdu MainWindow shown on screen: " + main.ActualWidth + "x" + main.ActualHeight);

            const string prompt = "请解释复利（合成摘录核验）";
            const string phrase = "再计算下一期";
            const string answer = "无关前文。复利是把前一期利息计入本金，再计算下一期。无关后文。";
            var conv = s.AddConversation(prompt,
                new MsgSpec("user", prompt, "coach", "学习教练", "turn-1"),
                new MsgSpec("assistant", answer, "coach", "学习教练", "turn-1"));
            s.Select(conv);
            RealInputNative.Pump(350);
            var view = s.ViewFor(conv, 1);
            var viewer = UiSession.Viewer(view);
            RealInputNative.Pump(250);
            var promptBox = (TextBox)main.FindName("Prompt")!;
            promptBox.Text = "draft excerpt 123";
            promptBox.CaretIndex = promptBox.Text.Length;
            RealInputNative.Pump(120);

            void DragPhrase(string ph)
            {
                var start = FindPointer(viewer.Document!, ph);
                var end = start.GetPositionAtOffset(ph.Length, LogicalDirection.Forward)!;
                var r1 = start.GetCharacterRect(LogicalDirection.Forward);
                var r2 = end.GetCharacterRect(LogicalDirection.Backward);
                var p1 = viewer.PointToScreen(new Point(r1.Left + 1.5, r1.Top + r1.Height / 2));
                var p2 = viewer.PointToScreen(new Point(r2.Left + r2.Width - 1.5, r2.Top + r2.Height / 2));
                RealInputNative.LeftDrag(p1, p2);
                for (var i = 0; i < 80 && !(bool)GetProp(main, "IsSelectionToolbarVisible")!; i++) Pump(25);
                Pump(150);
                Console.WriteLine($"INFO drag {p1} -> {p2}; selection='{(viewer.Selection?.Text ?? "").Replace("\n", "\\n")}' toolbar={(bool)GetProp(main, "IsSelectionToolbarVisible")!}");
            }

            // ---- real drag selects a half-sentence in the actual FinEdu conversation ----
            DragPhrase(phrase);
            Assert(viewer.Selection != null && viewer.Selection.Text.Contains(phrase),
                "real left drag selected only the rendered phrase '" + phrase + "' (got '" + (viewer.Selection?.Text ?? "").Replace("\n", "\\n") + "')");
            var add = (Button)main.FindName("AddToNotebook")!;
            var quote = (Button)main.FindName("AddSelectionQuote")!;
            Assert(add.Visibility == Visibility.Visible && add.IsEnabled && add.ActualWidth > 0, "student real selection shows enabled 加入整理本");
            Assert(quote.Visibility == Visibility.Visible, "existing quote action still visible");

            // ---- real left click 加入整理本 opens the in-window excerpt editor (no write yet) ----
            RealInputNative.LeftClick(RealInputNative.Center(add));
            for (var i = 0; i < 100 && !IsOpen(main); i++) Pump(25);
            Assert(IsOpen(main), "real left click on 加入整理本 opened the excerpt editor");
            Assert((string)GetProp(main, "ExcerptDraftMarkdown")! == phrase,
                "excerpt draft is exactly the selected phrase (got '" + (string)GetProp(main, "ExcerptDraftMarkdown")! + "')");
            Assert(((MarkdownView)main.FindName("ExcerptPreview")!).Text == phrase, "in-window excerpt preview equals the selected phrase");
            Assert(!((string)GetProp(main, "ExcerptDraftMarkdown")!).Contains("无关前文") &&
                   !((string)GetProp(main, "ExcerptDraftMarkdown")!).Contains("无关后文") &&
                   !((string)GetProp(main, "ExcerptDraftMarkdown")!).Contains("计入本金"),
                "excerpt draft excludes surrounding paragraphs and unselected words");
            Assert(server.EntryRequests().Count == 0, "opening the excerpt preview writes nothing");
            Assert(promptBox.Text == "draft excerpt 123", "opening excerpt preview keeps the composer draft");
            WaitTags(s);
            Pump(150);

            // ---- real left click ExcerptSave saves exactly the selected phrase ----
            var save = (Button)main.FindName("ExcerptSave")!;
            save.BringIntoView();
            Pump(250);
            Assert(save.IsVisible && save.ActualWidth > 0, "ExcerptSave button is visible on screen");
            RealInputNative.LeftClick(RealInputNative.Center(save));
            WaitFor(() => server.EntryRequests().Count == 1 && !(bool)GetField(main, "excerptEditorBusy")!, "real left click on 保存摘录 did not complete the write");
            Assert(!IsOpen(main), "successful real save closes the editor");
            var toast = (Border)main.FindName("ExcerptToast")!;
            Assert(toast.Visibility == Visibility.Visible, "successful real save shows the in-window toast");
            var requests = server.EntryRequests();
            Assert(requests.Count == 1 && requests[0].Path.EndsWith("/studio/notebook/entries", StringComparison.Ordinal) && requests[0].Method == "POST",
                "exactly one POST /studio/notebook/entries write was made");
            using (var doc = JsonDocument.Parse(requests[0].Body))
            {
                var root = doc.RootElement;
                var blocks = root.GetProperty("blocks").EnumerateArray().ToList();
                Assert(blocks.Count == 1 && blocks[0].GetProperty("type").GetString() == "text", "saved excerpt has one text block");
                Assert(blocks[0].GetProperty("text").GetString() == phrase, "saved excerpt body is exactly the selected phrase (got '" + blocks[0].GetProperty("text").GetString() + "')");
                var saved = root.GetRawText();
                Assert(!saved.Contains("无关前文") && !saved.Contains("无关后文") && !saved.Contains("计入本金"), "saved excerpt payload excludes all unselected surrounding text");
                var src = root.GetProperty("source");
                Assert(src.GetProperty("turnId").GetString() == "turn-1" && src.GetProperty("messageId").GetString() == "turn-1:m1" && src.GetProperty("question").GetString() == prompt,
                    "saved excerpt keeps the real source provenance (turn/message/question)");
            }
            Assert(promptBox.Text == "draft excerpt 123", "saving excerpt keeps the composer draft");

            // ---- second real selection → open editor → real click 取消: no additional save ----
            DragPhrase("计入本金");
            Assert(viewer.Selection != null && viewer.Selection.Text.Contains("计入本金"), "second real drag selected a different phrase");
            add = (Button)main.FindName("AddToNotebook")!;
            Assert(add.Visibility == Visibility.Visible && add.IsEnabled && add.ActualWidth > 0, "second real selection offers 加入整理本 again");
            RealInputNative.LeftClick(RealInputNative.Center(add));
            for (var i = 0; i < 100 && !IsOpen(main); i++) Pump(25);
            Assert(IsOpen(main), "second real click reopens the excerpt editor");
            Assert((string)GetProp(main, "ExcerptDraftMarkdown")! == "计入本金", "second excerpt draft equals the second selection only");
            WaitTags(s);
            var cancel = (Button)main.FindName("ExcerptCancel")!;
            cancel.BringIntoView();
            Pump(200);
            Assert(cancel.IsVisible && cancel.ActualWidth > 0, "ExcerptCancel button is visible on screen");
            RealInputNative.LeftClick(RealInputNative.Center(cancel));
            for (var i = 0; i < 80 && IsOpen(main); i++) Pump(25);
            Assert(!IsOpen(main), "real left click 取消 closes the excerpt editor");
            Assert(server.EntryRequests().Count == 1, "cancelling the excerpt writes nothing (still exactly one earlier save)");
            Assert(promptBox.Text == "draft excerpt 123", "cancelling the excerpt keeps the composer draft");
        }
        finally
        {
            RealInputNative.RestoreCursor(savedCursor);
        }
    }
}
