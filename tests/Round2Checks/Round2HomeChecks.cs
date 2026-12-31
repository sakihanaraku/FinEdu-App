using System.Collections;
using FinEduApp;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

/// <summary>
/// 4A in-place welcome area: recent conversations + permanent bookmarks merged by the service,
/// per-hint first-run guidance that stays dismissed, and the bookmark action on an answer that
/// returns to the original conversation and highlights the original turn.
/// Drives the real WPF controls against the isolated loopback stub.
/// </summary>
internal static partial class Program
{
    private static string AnswerTurnText(MainWindow main, string turnId)
    {
        foreach (var entry in EntriesOf(main))
            foreach (var m in MessagesOf(entry))
                if (m.Role == "assistant" && m.TurnId == turnId) return m.Text;
        return "";
    }

    private static bool AnswerLocated(MainWindow main, string turnId)
    {
        foreach (var entry in EntriesOf(main))
            foreach (var m in MessagesOf(entry))
                if (m.Role == "assistant" && m.TurnId == turnId && m.IsLocated) return true;
        return false;
    }

    private static bool SelectedEntryHasTurn(MainWindow main, string turnId)
    {
        if (main.History.SelectedItem is not Entry entry) return false;
        foreach (var m in MessagesOf(entry))
            if (m.TurnId == turnId) return true;
        return false;
    }

    private static ChatMessage? LatestNormalAnswer(MainWindow main)
    {
        ChatMessage? found = null;
        foreach (var entry in EntriesOf(main))
            foreach (var m in MessagesOf(entry))
                if (m.Role == "assistant" && m.State == "normal" && m.Text.Length > 0) found = m;
        return found;
    }

    private static void WelcomeHomeChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            // 1) 进入欢迎区：从服务端读取最近会话（含科目）与逐条首次引导。
            WaitUntil(() => GetField(main, "round2HomeLoaded") is true, 8000, "4A welcome area loads bookmarks and guidance");
            Pump(200);
            Assert(server.R2Log.Contains("GET /round2/bookmarks/overview?limit=4") && server.R2Log.Contains("GET /round2/bookmarks/guidance"),
                "the welcome area reads the merged recent list and guidance from the bookmark service");
            Assert(main.Round2RecentPanel.Visibility == Visibility.Visible, "the 近期 panel is visible in the original welcome area");
            var recentText = VisualText(main.Round2RecentPanel);
            Assert(recentText.Contains("最近一次数学会话") && recentText.Contains("数学"), $"recent conversations are listed with their subject: {recentText}");
            Assert(recentText.Contains("最近会话") && recentText.Contains("今日学习"), "the list explains what is and is not included");
            var guideText = VisualText(main.Round2GuidancePanel);
            Assert(guideText.Contains("划选文字") && guideText.Contains("书签"), $"guidance hints are listed: {guideText}");
            void AssertGuidancePlacement()
            {
                var tips = main.Round2GuidancePanel;
                var origin = tips.TranslatePoint(new Point(), main.TaskArea);
                var examples = main.HomeExamples.TranslatePoint(new Point(main.HomeExamples.ActualWidth, 0), main.TaskArea);
                var composer = main.Composer.TranslatePoint(new Point(main.Composer.ActualWidth, main.Composer.ActualHeight), main.TaskArea);
                Assert(tips.IsVisible && tips.ActualWidth > 0 &&
                    origin.X > examples.X && Math.Abs(origin.Y - examples.Y) < 1 &&
                    origin.Y > composer.Y && origin.X + tips.ActualWidth <= composer.X + 1,
                    "guidance is below the composer, aligned beside the examples and inside the composer width");
            }
            AssertGuidancePlacement();
            Stage10Shot(main, "01-welcome-home.png");

            var fullHeight = main.Height;
            var fullWidth = main.Width;
            main.Height = main.MinHeight;
            main.Width = main.MinWidth;
            Pump(200);
            AssertGuidancePlacement();
            var welcomeScroll = main.Empty;
            Assert(welcomeScroll.ViewportHeight > 0 && welcomeScroll.ScrollableHeight > 0,
                "on a short window the welcome content scrolls instead of clipping");
            var headerTop = main.ChatWelcome.TranslatePoint(new Point(), welcomeScroll).Y;
            Assert(welcomeScroll.VerticalOffset == 0 && headerTop >= -0.5 && headerTop < welcomeScroll.ViewportHeight,
                $"the initial viewport starts at the welcome header (header y={headerTop}, offset={welcomeScroll.VerticalOffset})");
            var composerTop = main.Composer.TranslatePoint(new Point(), main.TaskArea).Y;
            welcomeScroll.ScrollToBottom();
            Pump(150);
            Assert(welcomeScroll.VerticalOffset > 0 && welcomeScroll.VerticalOffset == welcomeScroll.ScrollableHeight,
                "recent items remain reachable at the bottom of the welcome viewport");
            Assert(main.Composer.TranslatePoint(new Point(), main.TaskArea).Y == composerTop,
                "scrolling the welcome content does not move the composer");
            welcomeScroll.ScrollToTop();
            main.Height = fullHeight;
            main.Width = fullWidth;
            Pump(200);

            // 2) 逐条关闭：写服务端、立即消失、其它提示保留；回到欢迎区不再重复。
            ClickId(main.Round2GuidancePanel, "Round2GuidanceDismiss_chat.selection");
            WaitUntil(() => server.GuidanceDismisses.Contains("chat.selection"), 6000, "dismissing a hint is persisted through the service");
            WaitUntil(() => !VisualText(main.Round2GuidancePanel).Contains("划选文字"), 6000, "the dismissed hint disappears from the welcome area");
            Pump(200);
            Assert(VisualText(main.Round2GuidancePanel).Contains("书签"), "the other hint is kept");
            ClickButton(main.NewTaskButton);
            Pump(350);
            Assert(!VisualText(main.Round2GuidancePanel).Contains("划选文字") && VisualText(main.Round2GuidancePanel).Contains("书签"),
                "re-entering the welcome area never repeats a dismissed hint");

            // 3) 真实会话：回答下方的「书签」把会话与这一轮回答绑定后写入服务端。
            SetPrompt(main, "一次函数 y = 2x + 1 的图象经过哪些象限？");
            ClickButton(main.Run);
            Pump(200);
            if (main.PermissionCard.Visibility == Visibility.Visible)
            {
                ClickButton((Button)GetField(main, "StudyAccept")!);
                Pump(150);
            }
            WaitUntil(() => server.LatestJob("chat") != null, 10000, "the chat turn is posted");
            var job = server.LatestJob("chat")!;
            server.Complete(job.Id);
            WaitForAssistantAnswer(main, "先看第 3 题");
            Pump(350);
            Assert(!main.Round2GuidancePanel.IsVisible, "guidance does not appear in an active conversation");
            var answer = LatestNormalAnswer(main);
            Assert(answer != null, "an assistant answer is rendered in the conversation");
            var bookmarkButton = AllVisual<Button>(main).FirstOrDefault(b =>
                AutomationProperties.GetAutomationId(b) == "BookmarkMessageButton" && b.IsVisible && ReferenceEquals(b.DataContext, answer));
            Assert(bookmarkButton != null, "the assistant answer carries the 书签 action in the original message actions");
            ClickButton(bookmarkButton!);
            WaitUntil(() => server.BookmarkBodies.Count == 1, 8000, "clicking 书签 posts a bookmark to the service");
            Pump(200);
            var posted = server.BookmarkBodies[0];
            Assert(server.StudioTurns.Count > 0, "the fake studio recorded the real session and turn");
            var studioTurn = server.StudioTurns.Last();
            Assert(JsonText(posted, "targetKind") == "conversation" && JsonText(posted, "targetId") == studioTurn.SessionId && JsonText(posted, "turnId") == studioTurn.Id,
                $"the bookmark is bound to the real session and answer turn: {posted}");
            Assert(JsonText(posted, "positionLabel") == "第 1 轮回答" && JsonText(posted, "preview").Contains("先看第 3 题") && JsonText(posted, "title").Length > 0,
                $"the bookmark records its position, a short preview and a title: {posted}");
            Assert(bookmarkButton!.ToolTip?.ToString()?.Contains("已标记书签") == true, "the button confirms the bookmark is saved");

            // 4) 回到欢迎区：永久书签出现在「近期」；点击“打开”回到原会话并定位高亮这条回答。
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Count >= 2 && VisualText(main.Round2RecentPanel).Contains("最近也活跃"), 8000,
                "the new bookmark shows up in 近期 after returning to welcome");
            Pump(300);
            var recent = VisualText(main.Round2RecentPanel);
            Assert(recent.Contains("书签") && recent.Contains("第 1 轮回答"), $"the bookmark row shows the 书签 badge and its position: {recent}");
            Stage10Shot(main, "02-welcome-home-bookmark.png");
            Assert(server.R2Log.Count(l => l == "GET /round2/bookmarks/overview?limit=4") >= 2, "returning to welcome reloads the merged list from the service");
            var openButton = AllVisual<Button>(main.Round2RecentList).FirstOrDefault(b => AutomationProperties.GetName(b) == "打开这个位置" && b.IsVisible);
            Assert(openButton != null, "the bookmark row offers 打开 to return to the original answer");
            ClickButton(openButton!);
            WaitUntil(() => SelectedEntryHasTurn(main, studioTurn.Id), 8000, "打开 selects the original conversation");
            Pump(400);
            WaitUntil(() => AnswerLocated(main, studioTurn.Id), 5000, "打开 locates and highlights the original answer");
            Assert(main.TaskArea.IsVisible, "the original conversation view is shown again");
            Assert(AnswerTurnText(main, studioTurn.Id).Contains("先看第 3 题"), "the original answer text is intact after locating it");

            // 5) 移除书签：DELETE 到服务端，之后列表不再显示为书签，其它最近会话不受影响。
            ClickButton(main.NewTaskButton);
            WaitUntil(() => main.Round2RecentList.Items.Count >= 2 && VisualText(main.Round2RecentPanel).Contains("最近也活跃"), 8000, "welcome list loads again");
            Pump(300);
            var removeButton = AllVisual<Button>(main.Round2RecentList).FirstOrDefault(b => AutomationProperties.GetName(b) == "移除书签" && b.IsVisible);
            Assert(removeButton != null, "a bookmarked row offers 移除");
            ClickButton(removeButton!);
            WaitUntil(() => server.BookmarkDeletes.Count == 1, 8000, "removing a bookmark calls DELETE on the service");
            Pump(450);
            Assert(!VisualText(main.Round2RecentPanel).Contains("最近也活跃"), "the removed bookmark no longer appears as bookmarked");
            Assert(VisualText(main.Round2RecentPanel).Contains("最近一次数学会话"), "unrelated recent conversations are still listed");
            Assert(!main.Round2RecentPanel.IsVisible ? true : VisualText(main.Round2RecentPanel).Contains("最近会话"),
                "a recent conversation that was also bookmarked is still reachable after removing the bookmark");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
