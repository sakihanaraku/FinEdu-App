using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FinEduApp;

namespace Round2Checks;

internal static partial class Program
{
    private sealed partial class FakePracticeServer
    {
        public List<string> StudioTrashIds { get; } = [];
        public string FailStudioDeleteId = "";

        public void SeedFixConversation(string sid, string title, string subject, string topic,
            string updated, string turnId, string prompt, string answer)
        {
            lock (gate)
            {
                StudioSessions.Add(new FakeStudioSession
                {
                    Id = sid, Title = title, Kind = "student", Subject = subject, Topic = topic,
                    CreatedAt = updated, UpdatedAt = updated,
                });
                StudioTurns.Add(new FakeStudioTurn
                {
                    Id = turnId, SessionId = sid, Ordinal = 1, Action = "coach", ActionLabel = "学习教练",
                    State = "completed", Prompt = prompt, Answer = answer,
                    UserCreatedAt = updated, CompletedAt = updated,
                });
            }
        }

        public string SeedFixBookmark(string title, string targetId, string turnId, string updated)
        {
            lock (gate)
            {
                var id = $"bm-fix-{++homeBookmarkSeq}";
                homeBookmarks.Add(new Dictionary<string, object?>
                {
                    ["id"] = id, ["targetKind"] = "conversation", ["targetId"] = targetId, ["turnId"] = turnId,
                    ["questionNo"] = 0, ["positionLabel"] = "第 1 轮回答", ["createdAt"] = updated, ["updatedAt"] = updated,
                    ["title"] = title, ["subject"] = "数学", ["topic"] = "一次函数", ["preview"] = "", ["note"] = "",
                    ["turnOrdinal"] = 1, ["gone"] = false,
                });
                return id;
            }
        }
    }

    private static Entry FixSyntheticLocalEntry(MainWindow main, string title)
    {
        var existing = EntriesOf(main).Cast<Entry>().FirstOrDefault(e => e.Owner == "student");
        Mode mode;
        if (existing != null) mode = existing.Mode;
        else
        {
            var options = (IEnumerable<Mode>)typeof(MainWindow)
                .GetField("Options", AnyInstance | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
            mode = options.First(m => m.StudentOnly);
        }
        return new Entry(mode, title, "student");
    }

    private static (Entry Local, Entry FirstSave) FixAddProtectedEntries(FakePracticeServer server, MainWindow main)
    {
        server.SeedFixConversation("sess-fix-firstsave", "首次保存中的会话（验收合成）", "数学", "一次函数",
            "2026-12-27T12:30:00Z", "turn-fix-firstsave", "首次保存问题", "首次保存回答");
        var entries = EntriesOf(main);
        var local = FixSyntheticLocalEntry(main, "仅本地尚未入库草稿");
        var first = FixSyntheticLocalEntry(main, "首次保存正在进行");
        first.BeginTurn();
        var link = InvokePrivate(main, "ChatLinkFor", first)!;
        SetField(link, "StudioBacked", true);
        SetField(link, "SessionId", "sess-fix-firstsave");
        SetField(link, "Summary", new StudioSessionSummary { Id = "sess-fix-firstsave", TurnCount = 0 });
        entries.Add(local);
        entries.Add(first);
        Pump(150);
        return (local, first);
    }

    private static void FixFilterKeepsConversationChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedFixConversation("sess-fix-math", "数学原会话", "数学", "一次函数",
            "2026-12-27T11:00:00Z", "turn-fix-math", "原数学问题", "原数学回答");
        server.SeedFixConversation("sess-fix-cn", "语文会话", "语文", "阅读",
            "2026-12-27T10:00:00Z", "turn-fix-cn", "原语文问题", "原语文回答");
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            WaitUntil(() => GetField(main, "chatHistoryLoadedKey") as string == "student", 8000, "history loads");
            var entries = EntriesOf(main);
            var math = entries.Cast<Entry>().First(e => e.Owner == "student" &&
                server.Turns("sess-fix-math").Count > 0 && e.Messages.Any(m => m.TurnId == "turn-fix-math"));
            main.History.SelectedItem = math;
            Pump(150);
            SetPrompt(main, "筛选后继续追问");
            var subject = (ComboBox)main.FindName("TaskSidebarSubjectFilter")!;
            subject.SelectedItem = "语文";
            Pump(200);
            Assert(ReferenceEquals(GetProp(main, "Selected"), math), "subject filter must not drop the active conversation");
            Assert(main.History.SelectedItem == null, "the filtered-out row is no longer highlighted");
            Assert(main.Prompt.Text == "筛选后继续追问", "the unfinished draft belongs to the original conversation and stays in the box");
            Assert(!VisualText(main.History).Contains("数学原会话"), "the math row is hidden by the active subject filter");
            var clear = (Button)main.FindName("TaskSidebarClearFilterButton")!;
            Assert(clear.IsVisible && AutomationProperties.GetName(clear) == "清除筛选", "collapsed or hidden-current filter remains clearable");
            ClickButton(clear);
            Pump(200);
            Assert(ReferenceEquals(main.History.SelectedItem, math) && ReferenceEquals(GetProp(main, "Selected"), math),
                "clearing filters restores the original row highlight and logical ownership");
            Assert(main.Prompt.Text == "筛选后继续追问", "restoring highlight does not run SelectJob and never clears the draft");

            subject.SelectedItem = "语文";
            Pump(150);
            Assert(ReferenceEquals(GetProp(main, "Selected"), math), "hidden selection stays the send target");
            ClickButton(main.Run);
            Pump(150);
            if (main.PermissionCard.Visibility == Visibility.Visible)
            {
                ClickButton((Button)GetField(main, "StudyAccept")!);
                Pump(100);
            }
            WaitUntil(() => server.TurnPosts >= 1, 8000, "the follow-up is submitted");
            Assert(server.SessionPosts == 0, "a filtered active conversation must not create a new session");
            Assert(server.Turns("sess-fix-math").Count == 2 && server.Turns("sess-fix-cn").Count == 1,
                "the new turn belongs to the original math session only");
            Console.WriteLine("      [fix-core] filterSelected=true draftKept=true clearedRestores=true sessionPosts=0 turnOnOriginal=true");
        }
        finally { DisposeShell(main); }
    }

    private static void FixBookmarksAllAndJumpChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedFixConversation("sess-fix-math", "数学书签原会话", "数学", "一次函数",
            "2026-12-27T11:00:00Z", "turn-fix-math", "原数学问题", "原数学回答");
        server.SeedFixConversation("sess-fix-cn", "语文筛选会话", "语文", "阅读",
            "2026-12-27T10:00:00Z", "turn-fix-cn", "原语文问题", "原语文回答");
        for (var i = 1; i <= 6; i++)
            server.SeedFixBookmark("书签" + i, "sess-fix-math", "turn-fix-math",
                $"2026-12-27T0{i}:00:00Z");
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            WaitUntil(() => GetField(main, "chatHistoryLoadedKey") as string == "student", 8000, "history loads");
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Count == 4 && main.Round2AllBookmarksButton.IsVisible, 8000,
                "the welcome area keeps only four rows and offers all bookmarks");
            Assert(main.Round2RecentList.Items.Count == 4, "home displays at most four items");
            Assert(main.Round2AllBookmarksButton.Content.ToString()!.Contains("6"), "the entry shows the full bookmark count");
            ClickButton(main.Round2AllBookmarksButton);
            WaitUntil(() => main.Round2AllBookmarksPanel.Visibility == Visibility.Visible &&
                main.Round2AllBookmarksList.Items.Count == 6, 8000, "all six bookmarks load in place");
            Assert(main.Round2AllBookmarksList.Items.Cast<Round2RecentRow>().Any(r => r.Title == "书签6"),
                "the bookmark beyond the homepage four is reachable");
            var filter = (ComboBox)main.FindName("TaskSidebarSubjectFilter")!;
            filter.SelectedItem = "语文";
            Pump(150);
            var open = AllVisual<Button>(main.Round2AllBookmarksList).First(b =>
                AutomationProperties.GetName(b) == "打开这个位置" && b.IsVisible &&
                b.DataContext is Round2RecentRow row && row.Title == "书签6");
            ClickButton(open);
            WaitUntil(() => GetProp(main, "Selected") is Entry selected &&
                selected.Messages.Any(m => m.TurnId == "turn-fix-math"), 8000, "the hidden bookmark opens its exact session");
            WaitUntil(() => AnswerLocated(main, "turn-fix-math"), 5000, "the exact original answer is located");
            Assert(main.TaskArea.IsVisible && filter.SelectedIndex == 0, "jump clears the blocking filter and switches to chat");

            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Count == 4 && main.Round2AllBookmarksButton.IsVisible, 8000, "home reloads");
            ClickButton(main.Round2AllBookmarksButton);
            WaitUntil(() => main.Round2AllBookmarksPanel.Visibility == Visibility.Visible &&
                main.Round2AllBookmarksList.Items.Count == 6 &&
                AllVisual<Button>(main.Round2AllBookmarksList).Any(b =>
                    AutomationProperties.GetName(b) == "移除书签" && b.IsVisible &&
                    b.DataContext is Round2RecentRow row && row.Title == "书签6"), 8000, "all bookmarks reopen and render");
            var remove = AllVisual<Button>(main.Round2AllBookmarksList).First(b =>
                AutomationProperties.GetName(b) == "移除书签" && b.IsVisible &&
                b.DataContext is Round2RecentRow row && row.Title == "书签6");
            ClickButton(remove);
            WaitUntil(() => server.BookmarkDeletes.Count == 1, 8000, "removing the old bookmark reaches the service");
            WaitUntil(() => main.Round2AllBookmarksPanel.Visibility == Visibility.Visible &&
                main.Round2AllBookmarksList.Items.Count == 5 &&
                !VisualText(main.Round2AllBookmarksList).Contains("书签6"), 8000, "the all-bookmarks view refreshes after removal");
            var utc = "2026-12-27T18:30:00Z";
            var local = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            Assert(MainWindow.R2LocalTime(utc) == local, "UTC bookmark timestamps are converted to local time, including date rollover");
            Assert(!MainWindow.R2LocalTime(utc).StartsWith("2026-12-27 18:30"), "raw UTC wall clock is not shown");
            Console.WriteLine($"      [fix-core] homeRows=4 allBookmarks=6 exactTurnLocated=true oldBookmarkRemoved=true localTime={local}");
        }
        finally { DisposeShell(main); }
    }

    /// <summary>#10: clear-all must use a confirmed server snapshot, protect local/first-save rows, and leave a truthful recovery result.</summary>
    private static void FixClearAllSafetyChecks()
    {
        using var mixedServer = new FakePracticeServer();
        mixedServer.SeedFixConversation("sess-fix-math", "数学已入库", "数学", "一次函数",
            "2026-12-27T13:00:00Z", "turn-fix-math", "原数学问题", "原数学回答");
        mixedServer.SeedFixConversation("sess-fix-cn", "语文已入库", "语文", "阅读",
            "2026-12-27T11:00:00Z", "turn-fix-cn", "原语文问题", "原语文回答");
        var (main, _) = CreateShell(mixedServer, teacher: false);
        try
        {
            WaitUntil(() => GetField(main, "chatHistoryLoadedKey") as string == "student", 8000, "mixed history loads");
            var (local, first) = FixAddProtectedEntries(mixedServer, main);
            var prompts = new List<(string Caption, string Text, MessageBoxButton Buttons, MessageBoxImage Image)>();
            MainWindow.ClearAllPromptOverride = (_, text, caption, buttons, image) =>
            {
                prompts.Add((caption, text, buttons, image));
                return buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
            };
            try
            {
                InvokePrivate(main, "MenuClearAll", main, new RoutedEventArgs());
                WaitUntil(() => prompts.Any(p => p.Caption == "清空全部历史" && p.Image == MessageBoxImage.Information), 10000,
                    "mixed clear-all completes with a report");
            }
            finally { MainWindow.ClearAllPromptOverride = null; }
            var confirmation = prompts.First(p => p.Buttons == MessageBoxButton.YesNo);
            var completion = prompts.Last(p => p.Image == MessageBoxImage.Information);
            Assert(confirmation.Text.Contains("已确认入库的 2 条") && confirmation.Text.Contains("另有 2 条尚未入库、离线或正在首次保存"),
                "confirmation reports only the two confirmed rows as recoverable and explicitly lists two protected rows");
            Assert(completion.Text.Contains("已入库的 2 条") && completion.Text.Contains("另有 2 条未入库、离线或正在首次保存的会话已原样保留"),
                "completion separates moved rows from retained local/first-save rows");
            Assert(mixedServer.StudioTrashIds.OrderBy(x => x).SequenceEqual(new[] { "sess-fix-cn", "sess-fix-math" }),
                "only confirmed server conversations actually entered the fake trash");
            var remaining = EntriesOf(main).Cast<Entry>().ToList();
            Assert(remaining.Contains(local) && remaining.Contains(first) && remaining.All(e => e.Owner == "student"),
                "both protected rows remain owned by the account and usable; deleted server rows are gone");
            Assert(mixedServer.StudioSessions.Any(s => s.Id == "sess-fix-firstsave"),
                "the server-side session backing an in-progress first save is never deleted");
            Console.WriteLine("      [fix-clear] mixed: moved=2 protected=2/serverTrash=2/reportSeparated=true");
        }
        finally { MainWindow.ClearAllPromptOverride = null; DisposeShell(main); }

        using var localServer = new FakePracticeServer();
        var (localMain, _) = CreateShell(localServer, teacher: false);
        try
        {
            WaitUntil(() => GetField(localMain, "chatHistoryLoadedKey") as string == "student", 8000, "empty history loads");
            var localOnly = FixSyntheticLocalEntry(localMain, "仅本地的未入库草稿");
            EntriesOf(localMain).Add(localOnly);
            Pump(150);
            var prompts = new List<(string Caption, string Text, MessageBoxButton Buttons, MessageBoxImage Image)>();
            MainWindow.ClearAllPromptOverride = (_, text, caption, buttons, image) =>
            {
                prompts.Add((caption, text, buttons, image));
                return buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
            };
            try
            {
                InvokePrivate(localMain, "MenuClearAll", localMain, new RoutedEventArgs());
                WaitUntil(() => prompts.Any(p => p.Image == MessageBoxImage.Information), 5000, "local-only clear-all explains protection");
            }
            finally { MainWindow.ClearAllPromptOverride = null; }
            var report = prompts.Last(p => p.Image == MessageBoxImage.Information);
            Assert(report.Text.Contains("另有 1 条") && report.Text.Contains("已原样保留") && !report.Text.Contains("可在回收站恢复"),
                "a local-only row is not counted as recoverable trash");
            Assert(localServer.StudioTrashIds.Count == 0 && EntriesOf(localMain).Contains(localOnly) && !localOnly.Dropped,
                "a local-only row is retained untouched without any server delete");
            Console.WriteLine("      [fix-clear] localOnly: retained=1/trash=0/recoverableClaim=false");
        }
        finally { MainWindow.ClearAllPromptOverride = null; DisposeShell(localMain); }

        using var failServer = new FakePracticeServer();
        failServer.SeedFixConversation("sess-fix-c1", "最早会话", "数学", "一次函数",
            "2026-12-27T10:00:00Z", "turn-fix-c1", "问题一", "回答一");
        failServer.SeedFixConversation("sess-fix-c2", "中间会话（删除失败）", "数学", "一次函数",
            "2026-12-27T11:00:00Z", "turn-fix-c2", "问题二", "回答二");
        failServer.SeedFixConversation("sess-fix-c3", "最新会话", "数学", "一次函数",
            "2026-12-27T12:00:00Z", "turn-fix-c3", "问题三", "回答三");
        failServer.FailStudioDeleteId = "sess-fix-c2";
        var (failMain, _) = CreateShell(failServer, teacher: false);
        try
        {
            WaitUntil(() => GetField(failMain, "chatHistoryLoadedKey") as string == "student", 8000, "partial-failure history loads");
            FixAddProtectedEntries(failServer, failMain);
            var prompts = new List<(string Caption, string Text, MessageBoxButton Buttons, MessageBoxImage Image)>();
            MainWindow.ClearAllPromptOverride = (_, text, caption, buttons, image) =>
            {
                prompts.Add((caption, text, buttons, image));
                return buttons == MessageBoxButton.YesNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
            };
            try
            {
                InvokePrivate(failMain, "MenuClearAll", failMain, new RoutedEventArgs());
                WaitUntil(() => prompts.Any(p => p.Caption == "清空全部历史未完成"), 10000, "partial clear-all reports its failed remainder");
            }
            finally { MainWindow.ClearAllPromptOverride = null; }
            var report = prompts.Last(p => p.Caption == "清空全部历史未完成");
            Assert(report.Image == MessageBoxImage.Warning && report.Text.Contains("已移入回收站 1 条") && report.Text.Contains("失败或剩余 2 条尚未处理"),
                "partial failure reports exactly one processed and two requiring attention");
            Assert(report.Text.Contains("另有 2 条未入库") && report.Text.Contains("已原样保留"),
                "partial failure still accounts for protected local and first-save rows");
            Assert(failServer.StudioTrashIds.SequenceEqual(new[] { "sess-fix-c3" }) &&
                failServer.StudioSessions.Any(s => s.Id == "sess-fix-c2") && failServer.StudioSessions.Any(s => s.Id == "sess-fix-c1"),
                "the failed row and its unprocessed successor remain server-side and recoverable, not falsely counted");
            Console.WriteLine("      [fix-clear] partialFailure: processed=1/failed=1/unprocessed=1/protected=2");
        }
        finally { MainWindow.ClearAllPromptOverride = null; DisposeShell(failMain); }

        using var cancelServer = new FakePracticeServer();
        cancelServer.SeedFixConversation("sess-fix-cancel", "取消清空的会话", "数学", "一次函数",
            "2026-12-27T10:00:00Z", "turn-fix-cancel", "问题", "回答");
        var (cancelMain, _) = CreateShell(cancelServer, teacher: false);
        try
        {
            WaitUntil(() => GetField(cancelMain, "chatHistoryLoadedKey") as string == "student", 8000, "cancel history loads");
            var prompted = 0;
            MainWindow.ClearAllPromptOverride = (_, _, _, buttons, _) =>
            {
                if (buttons == MessageBoxButton.YesNo) Interlocked.Increment(ref prompted);
                return MessageBoxResult.No;
            };
            try
            {
                InvokePrivate(cancelMain, "MenuClearAll", cancelMain, new RoutedEventArgs());
                WaitUntil(() => Volatile.Read(ref prompted) == 1, 5000, "confirmation is shown");
                Pump(300);
            }
            finally { MainWindow.ClearAllPromptOverride = null; }
            Assert(cancelServer.StudioTrashIds.Count == 0 && cancelServer.StudioSessions.Count == 1 &&
                EntriesOf(cancelMain).Cast<Entry>().Any(e => e.Owner == "student" && !e.Dropped),
                "explicitly declining clear-all deletes nothing locally or remotely");
            Assert((bool)(GetField(cancelMain, "clearingHistory") ?? false) == false,
                "declining does not leave the clear-all guard busy");
            Console.WriteLine("      [fix-clear] cancelled: confirmation=1/trash=0/entriesKept=true/guardReleased=true");
        }
        finally { MainWindow.ClearAllPromptOverride = null; DisposeShell(cancelMain); }
    }
}
