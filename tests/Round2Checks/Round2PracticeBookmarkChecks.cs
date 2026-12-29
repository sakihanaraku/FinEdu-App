using System.Collections;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FinEduApp;

namespace Round2Checks;

/// <summary>
/// 4A practice side: per-question bookmark button inside the real practice record, the practice
/// bookmark row in the welcome area opening the exact original record/question, the sidebar
/// subject after a cross-subject chat, stale handling after deleting the source record, and
/// isolation after switching accounts. Drives the real WPF controls against the loopback stub.
/// </summary>
internal static partial class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WmCommand = 0x0111;
    private const int IdYes = 6;

    private static Thread AnswerDeleteDialog(string caption)
    {
        var thread = new Thread(() =>
        {
            for (var i = 0; i < 240; i++)
            {
                var handle = FindWindow("#32770", caption);
                if (handle != IntPtr.Zero)
                {
                    Thread.Sleep(200);
                    PostMessage(handle, WmCommand, (IntPtr)IdYes, IntPtr.Zero);
                    return;
                }
                Thread.Sleep(50);
            }
        }) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static Button? PracticeStageButton(DependencyObject root, string name) =>
        AllVisual<Button>(root).FirstOrDefault(b => b.IsVisible && AutomationProperties.GetName(b) == name);

    private static string PracticeCurrentId(StudentPracticeView view) =>
        (string?)GetProp(GetField(view, "current")!, "Id") ?? "";

    private static void PracticeBookmarkChecks()
    {
        using var server = new FakePracticeServer();
        var (main, service) = CreateShell(server, teacher: false);
        try
        {
            // 1) 历史第 125 条练习：真实 PracticeStore 数据，含 3 道题。
            var now = DateTimeOffset.UtcNow;
            var records = new List<PracticeRecord>();
            for (var n = 1; n <= 125; n++)
            {
                records.Add(new PracticeRecord
                {
                    Id = $"hist-{n}",
                    Title = n == 125 ? "历史数学练习（第125条）" : $"历史练习第 {n} 条",
                    Subject = "数学",
                    Grade = "八年级",
                    UpdatedAt = now.AddMinutes(-(125 - n)).ToString("o"),
                    Questions =
                    {
                        new PracticeQuestion { Id = 1, Type = "choice", Stem = "第 1 题题干", Knowledge = "一次函数", Options = ["A. 1", "B. 2", "C. 3", "D. 4"], Answer = "A", Explanation = "略" },
                        new PracticeQuestion { Id = 2, Type = "fill", Stem = "第 2 题题干", Knowledge = "一次函数图象", Answer = "2", Explanation = "略" },
                        new PracticeQuestion { Id = 3, Type = "solve", Stem = "第 3 题题干", Knowledge = "一次函数性质", Answer = "3", Explanation = "略" },
                    },
                });
            }
            new PracticeStore(service.AccountRoot).Save(records);

            EnterPractice(main);
            var view = main.PracticeLoop;
            WaitUntil(() => view.RecordList.Items.Count == 125, 8000, "125 stored practice records are loaded");
            var target = records.First(r => r.Id == "hist-125");
            view.RecordList.SelectedItem = target;
            Pump(300);
            Assert(PracticeCurrentId(view) == "hist-125", $"selected the 125th record: {PracticeCurrentId(view)}");
            Assert(view.RecordTitle.Text.Contains("历史数学练习（第125条）"), $"record header shows the 125th title: {view.RecordTitle.Text}");

            // 2) 逐题书签：切到「提交作答」，点第 2 题的书签按钮，写服务端。
            var submitStage = PracticeStageButton(view, "提交作答");
            Assert(submitStage != null, "the record offers the 提交作答 stage");
            ClickButton(submitStage!);
            Pump(300);
            WaitUntil(() => AllVisual<Button>(view).Any(b => b.IsVisible && AutomationProperties.GetAutomationId(b) == "PracticeBookmark_2"),
                6000, "question cards carry per-question bookmark buttons");
            var q2 = AllVisual<Button>(view).First(b => b.IsVisible && AutomationProperties.GetAutomationId(b) == "PracticeBookmark_2");
            Assert(AutomationProperties.GetName(q2) == "书签：第 2 题", $"question bookmark name: {AutomationProperties.GetName(q2)}");
            ClickButton(q2);
            WaitUntil(() => server.BookmarkBodies.Count == 1, 8000, "clicking a question bookmark posts it to the service");
            Pump(300);
            var body = server.BookmarkBodies[0];
            Assert(JsonText(body, "targetKind") == "practice" && JsonText(body, "targetId") == "hist-125" && JsonField(body, "questionNo") == "2",
                $"the question bookmark binds record + question number: {body}");
            Assert(JsonText(body, "title") == "历史数学练习（第125条）" && JsonText(body, "subject") == "数学" && JsonText(body, "topic") == "一次函数图象",
                $"the question bookmark carries title/subject/topic: {body}");
            Assert(JsonText(body, "positionLabel") == "练习第 2 题" && JsonText(body, "preview").Contains("第 2 题题干"),
                $"the question bookmark carries position + stem preview: {body}");
            WaitUntil(() => AllVisual<Button>(view).Any(b => b.IsVisible && AutomationProperties.GetName(b) == "移除书签：第 2 题"),
                6000, "the question button flips to the saved state");
            Assert(AllVisual<Button>(view).Any(b => b.IsVisible && AutomationProperties.GetName(b) == "书签：第 1 题"),
                "other questions stay unbookmarked");

            // 3) 回到欢迎区：练习书签出现在「近期」，带练习位置；跨科聊天后侧栏显示新科目。
            LeavePractice(main);
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Cast<Round2RecentRow>().Any(r => r.TargetKind == "practice" && r.TargetId == "hist-125" && r.Bookmarked),
                8000, "the practice bookmark is listed in the welcome area");
            Pump(300);
            var recentText = VisualText(main.Round2RecentPanel);
            Assert(recentText.Contains("历史数学练习（第125条）") && recentText.Contains("练习第 2 题") && recentText.Contains("数学"),
                $"the practice bookmark row shows its title, position and subject: {recentText}");

            SetPrompt(main, "物理：牛顿第一定律是什么？");
            ClickButton(main.Run);
            Pump(250);
            if (main.PermissionCard.Visibility == Visibility.Visible)
            {
                ClickButton((Button)GetField(main, "StudyAccept")!);
                Pump(150);
            }
            WaitUntil(() => server.LatestJob("chat") != null, 10000, "the physics chat turn is posted");
            var job = server.LatestJob("chat")!;
            server.Complete(job.Id);
            WaitForAssistantAnswer(main, "先看第 3 题");
            Pump(400);
            Assert(EntriesOf(main).Cast<object>().Any(e => (string?)GetProp(e, "SubjectTag") == "物理"),
                $"the sidebar entry shows the new subject: {string.Join("|", EntriesOf(main).Cast<object>().Select(e => (string?)GetProp(e, "SubjectTag")))} ");
            var physicsEntry = EntriesOf(main).Cast<object>().First(e => (string?)GetProp(e, "SubjectTag") == "物理");
            Assert((string?)GetProp(physicsEntry, "SidebarSubject") == "物理", $"sidebar subject: {(string?)GetProp(physicsEntry, "SidebarSubject")}");

            // 4) 隔天（回到欢迎区）点书签“打开”：精确落到第 125 条的第 2 题。
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Cast<Round2RecentRow>().Any(r => r.TargetKind == "practice" && r.TargetId == "hist-125"),
                8000, "welcome list reloads after the physics chat");
            Pump(300);
            var open = AllVisual<Button>(main.Round2RecentList).FirstOrDefault(b =>
                b.IsVisible && AutomationProperties.GetName(b) == "打开这个位置" && b.DataContext is Round2RecentRow row && row.TargetKind == "practice" && row.TargetId == "hist-125");
            Assert(open != null, "the practice bookmark row offers 打开");
            ClickButton(open!);
            WaitUntil(() => main.PracticeLoop.IsVisible, 8000, "打开 returns to the practice page");
            Pump(350);
            Assert(PracticeCurrentId(view) == "hist-125", $"打开 selects the original practice record: {PracticeCurrentId(view)}");
            Assert((string?)GetField(view, "selectedStage") == "submit", $"打开 lands on the stage where the bookmarked question lives: {GetField(view, "selectedStage")}");
            WaitUntil(() => AllVisual<FrameworkElement>(view).Any(e => AutomationProperties.GetName(e) == "已定位：第 2 题"),
                6000, "打开 highlights the bookmarked question");
            Assert(((string?)GetField(view, "locateHighlightKey") ?? "").EndsWith(":2"), $"locate key: {GetField(view, "locateHighlightKey")}");
            Assert(view.RecordTitle.Text.Contains("历史数学练习（第125条）"), "the original practice title is shown");

            // 5) 回欢迎区再点一次打开：仍然落在同一记录同一题（可重复打开，不消失）。
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Cast<Round2RecentRow>().Any(r => r.TargetKind == "practice" && r.TargetId == "hist-125"), 8000, "welcome list loads again");
            Pump(300);
            var openAgain = AllVisual<Button>(main.Round2RecentList).FirstOrDefault(b =>
                b.IsVisible && AutomationProperties.GetName(b) == "打开这个位置" && b.DataContext is Round2RecentRow row && row.TargetKind == "practice" && row.TargetId == "hist-125");
            Assert(openAgain != null, "the practice bookmark can be opened again");
            ClickButton(openAgain!);
            WaitUntil(() => main.PracticeLoop.IsVisible && PracticeCurrentId(view) == "hist-125", 8000, "second 打开 lands on the original record again");
            Pump(350);
            WaitUntil(() => AllVisual<FrameworkElement>(view).Any(e => AutomationProperties.GetName(e) == "已定位：第 2 题"), 6000, "second 打开 highlights the bookmarked question again");
            Assert((string?)GetField(view, "selectedStage") == "submit", "second 打开 lands on the same stage");

            // 5b) 再回数学聊一轮：新条目侧栏显示数学，之前的物理条目保留物理（跨科不串）。
            ClickButton(main.NewTaskButton);
            Pump(300);
            SetPrompt(main, "数学：一次函数 y = kx + b 中 k 的几何意义是什么？");
            ClickButton(main.Run);
            Pump(250);
            if (main.PermissionCard.Visibility == Visibility.Visible)
            {
                ClickButton((Button)GetField(main, "StudyAccept")!);
                Pump(150);
            }
            WaitUntil(() => server.LatestJob("chat") is { } j && j.Id != job.Id, 10000, "the math chat turn is posted");
            server.Complete(server.LatestJob("chat")!.Id);
            WaitUntil(() => EntriesOf(main).Cast<object>().Any(e => (string?)GetProp(e, "SubjectTag") == "数学"), 8000, "the math entry is tagged 数学 in the sidebar");
            Pump(300);
            Assert(EntriesOf(main).Cast<object>().Any(e => (string?)GetProp(e, "SubjectTag") == "物理"), "the earlier physics entry keeps its own subject tag");

            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Cast<Round2RecentRow>().Any(r => r.TargetKind == "practice" && r.TargetId == "hist-125"), 8000, "welcome list loads before deleting");
            Pump(300);
            var openBeforeDelete = AllVisual<Button>(main.Round2RecentList).FirstOrDefault(b =>
                b.IsVisible && AutomationProperties.GetName(b) == "打开这个位置" && b.DataContext is Round2RecentRow row && row.TargetKind == "practice" && row.TargetId == "hist-125");
            Assert(openBeforeDelete != null, "the practice bookmark is still open after the math chat");
            ClickButton(openBeforeDelete!);
            WaitUntil(() => main.PracticeLoop.IsVisible && PracticeCurrentId(view) == "hist-125", 8000, "back on the original record before deleting");
            Pump(350);

            // 6) 删除原练习记录：书签变失效提示，不露正文、不给“打开”。
            var dialog = AnswerDeleteDialog("删除练习记录");
            var deleteButton = AllVisual<Button>(view).FirstOrDefault(b => b.IsVisible && AutomationProperties.GetAutomationId(b) == "PracticeDelete");
            Assert(deleteButton != null, "the practice page offers 删除当前练习记录");
            ClickButton(deleteButton!);
            dialog.Join(5000);
            WaitUntil(() => server.TargetDeletes.Any(d => JsonText(d, "targetKind") == "practice" && JsonText(d, "targetId") == "hist-125"),
                8000, "deleting the source record tells the bookmark service");
            WaitUntil(() => view.RecordList.Items.Count == 124, 8000, "the deleted record leaves the practice list");
            Assert(PracticeCurrentId(view) != "hist-125", "the deleted record is no longer current");

            LeavePractice(main);
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Cast<Round2RecentRow>().Any(r => r.TargetKind == "practice" && r.TargetId == "hist-125" && r.Stale),
                8000, "the bookmark turns into a stale notice in the welcome area");
            Pump(350);
            var staleRow = main.Round2RecentList.Items.Cast<Round2RecentRow>().First(r => r.TargetKind == "practice" && r.TargetId == "hist-125");
            Assert(staleRow.Title == "已失效的书签", $"stale row title: {staleRow.Title}");
            Assert(staleRow.OpenVisibility == Visibility.Collapsed, "a stale bookmark offers no 打开 action");
            Assert(staleRow.StateMessage.Contains("原练习已删除"), $"stale row notice: {staleRow.StateMessage}");
            var staleText = VisualText(main.Round2RecentPanel);
            Assert(staleText.Contains("已失效的书签") && staleText.Contains("原练习已删除"), $"stale notice rendered: {staleText}");
            Assert(!staleText.Contains("历史数学练习（第125条）") && !staleText.Contains("第 2 题题干") && !staleText.Contains("一次函数图象"),
                $"stale bookmark never leaks the deleted content: {staleText}");
            Assert(!AllVisual<Button>(main.Round2RecentList).Any(b =>
                    b.IsVisible && AutomationProperties.GetName(b) == "打开这个位置" && b.DataContext is Round2RecentRow row && row.TargetId == "hist-125"),
                "no visible 打开 button is bound to the stale practice bookmark");
            Assert(AllVisual<Button>(main.Round2RecentList).Any(b => b.IsVisible && AutomationProperties.GetName(b) == "移除书签"),
                "the stale bookmark can still be removed manually");

            // 7) 换账号：清空本地视图并重新读取，不串上一个账号的书签。
            server.SwitchHomeEmpty = true;
            SetProperty(service, "Username", "student2");
            InvokePrivate(main, "ApplyAccountModes");
            Pump(400);
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Count == 0, 8000, "the second account sees no bookmarks from the first account");
            Pump(250);
            Assert(!main.Round2RecentPanel.IsVisible, "the recent panel hides when the second account has no bookmarks");
            var otherText = VisualText(main.TaskArea);
            Assert(!otherText.Contains("历史数学练习（第125条）") && !otherText.Contains("已失效的书签") && !otherText.Contains("最近一次数学会话"),
                $"switching accounts does not leak the previous bookmarks: {otherText}");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static string JsonField(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out var v) ? v.ToString() : "";
    }
}
