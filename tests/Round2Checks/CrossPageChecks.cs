using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FinEduApp;

namespace Round2Checks;

/// <summary>
/// Round 2 stage 3 desktop checks: 3A (routing keeps the unsent draft, no implicit new
/// conversation or auto-submit) and 3B (smart practice reference, manual selection first,
/// source disambiguation, removal, old teaching version reference and switching).
/// Drives the real WPF controls against the isolated loopback stub.
/// </summary>
internal static partial class Program
{
    // ---------------------------------------------------------------- helpers

    private static void ClickRadio(RadioButton radio)
    {
        radio.IsChecked = true;
        radio.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Pump(140);
    }

    private static void SetPrompt(MainWindow main, string text)
    {
        main.Prompt.Text = text;
        InvokePrivate(main, "RefreshInput");
        Pump(60);
    }

    private static string JsonText(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static bool JsonFlag(string json, string name)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    private static List<Button> ReferenceChoiceButtons(MainWindow main) =>
        AllVisual<Button>(main)
            .Where(b => (AutomationProperties.GetAutomationId(b) ?? "").StartsWith("ReferenceChoice_", StringComparison.Ordinal))
            .ToList();

    private static IList EntriesOf(MainWindow main) => (IList)GetField(main, "entries")!;

    private static IList PracticeRecordsOf(MainWindow main) => (IList)GetField(main.PracticeLoop, "records")!;

    private static object RecordByTitle(MainWindow main, string title) =>
        PracticeRecordsOf(main).Cast<object>().First(r => (string)GetProp(r, "Title")! == title);

    private static string RecordIdOf(MainWindow main, string title) => (string)GetProp(RecordByTitle(main, title), "Id")!;

    private static IEnumerable<ChatMessage> MessagesOf(object entry) =>
        ((IEnumerable)GetProp(entry, "Messages")!).Cast<ChatMessage>();

    private static bool HasCompletedAnswer(MainWindow main, string contains)
    {
        foreach (var entry in EntriesOf(main))
            if (MessagesOf(entry).Any(m => m.Role == "assistant" && m.State == "normal" && m.Text.Contains(contains, StringComparison.Ordinal)))
                return true;
        return false;
    }

    private static string LastAssistantState(MainWindow main)
    {
        var last = EntriesOf(main).Cast<object>().FirstOrDefault();
        if (last == null) return "(no entry)";
        var messages = MessagesOf(last).ToList();
        var answer = messages.LastOrDefault(m => m.Role == "assistant");
        return answer == null ? "(no assistant message)" : $"{answer.State}|{answer.Text}";
    }

    private static void WaitForAssistantAnswer(MainWindow main, string contains, int timeoutMs = 12000)
    {
        try
        {
            WaitUntil(() => HasCompletedAnswer(main, contains), timeoutMs, "assistant answer completes");
        }
        catch (Exception ex)
        {
            throw new Exception(ex.Message + " (last: " + LastAssistantState(main) + ")");
        }
    }

    // ---------------------------------------------------------------- 3A prefill keeps draft

    private static void PrefillKeepsDraftChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            const string draft = "我的原稿：先复习一次函数的定义，再整理两道错题。";
            const string suggestion = "今日学习建议：复习一次函数并完成 3 道练习";
            SetPrompt(main, draft);

            InvokePrivate(main, "OpenCoachFromToday", suggestion);
            Pump(140);
            Assert(main.TaskArea.IsVisible && main.CoachMode.IsChecked == true, "今日学习 opens the 学习教练 conversation view");
            Assert(main.Prompt.Text == draft, $"the original draft is kept, got: {main.Prompt.Text}");
            Assert(main.PrefillBarVisible, "the prefill choice bar is visible while a draft exists");
            Assert(main.PendingPrefill == suggestion, "the suggestion is staged, not applied");
            Assert(main.PrefillText.Text.Contains("今日学习建议可填入"), $"prefill text explains the suggestion: {main.PrefillText.Text}");
            Assert(main.PrefillText.Text.Contains("当前原稿保持不变"), $"prefill text says the draft is kept: {main.PrefillText.Text}");
            Assert(main.PrefillBar.Visibility == Visibility.Visible, "PrefillBar element visible");
            Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                "opening 今日学习 never starts a conversation, a turn or a job");

            ClickId(main, "DismissPrefill");
            Pump(80);
            Assert(!main.PrefillBarVisible && main.PendingPrefill == "", "dismissing the prefill clears the choice");
            Assert(main.Prompt.Text == draft, "dismissing keeps the draft untouched");
            Assert(main.Run.IsEnabled, "the draft can still be submitted after dismissing the prefill");

            // A second entry offers the choice again; filling it is the user's explicit decision.
            InvokePrivate(main, "OpenCoachFromToday", suggestion);
            Pump(80);
            Assert(main.PrefillBarVisible, "the choice is offered again");
            ClickId(main, "FillPrefill");
            Pump(80);
            Assert(main.Prompt.Text == suggestion, $"filling replaces the draft with the suggestion, got: {main.Prompt.Text}");
            Assert(!main.PrefillBarVisible && main.PendingPrefill == "", "after filling the prefill bar hides");
            Assert(main.Run.IsEnabled, "the filled suggestion can be submitted");
            Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0,
                "filling still does not send or create a conversation");

            // An empty composer takes the suggestion directly without asking.
            const string suggestion2 = "今日学习建议：回顾昨天的错题并复述思路";
            main.Prompt.Text = "";
            InvokePrivate(main, "RefreshInput");
            InvokePrivate(main, "OpenCoachFromToday", suggestion2);
            Pump(80);
            Assert(main.Prompt.Text == suggestion2, $"an empty composer is filled directly, got: {main.Prompt.Text}");
            Assert(!main.PrefillBarVisible, "no choice bar is needed for an empty composer");
            Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0, "still nothing sent");

            // Small window: the choice bar and its buttons stay inside the window and the draft stays editable.
            main.Width = 1000;
            main.Height = 680;
            Pump(300);
            SetPrompt(main, draft);
            InvokePrivate(main, "OpenCoachFromToday", suggestion);
            Pump(160);
            Assert(main.PrefillBarVisible, "prefill bar visible in the small window");
            var origin = main.PrefillBar.TransformToAncestor(main).Transform(new Point(0, 0));
            Assert(origin.X >= -0.5 && origin.Y >= -0.5, $"prefill bar starts inside the window: {origin}");
            Assert(origin.X + main.PrefillBar.ActualWidth <= main.ActualWidth + 0.5,
                $"prefill bar right edge inside window: {origin.X + main.PrefillBar.ActualWidth} <= {main.ActualWidth}");
            Assert(origin.Y + main.PrefillBar.ActualHeight <= main.ActualHeight + 0.5,
                $"prefill bar bottom edge inside window: {origin.Y + main.PrefillBar.ActualHeight} <= {main.ActualHeight}");
            Assert(main.PrefillBar.ActualWidth > 200 && main.PrefillBar.ActualHeight > 20,
                $"prefill bar has a real size: {main.PrefillBar.ActualWidth}x{main.PrefillBar.ActualHeight}");
            foreach (var id in new[] { "FillPrefill", "DismissPrefill" })
            {
                var button = AllVisual<Button>(main).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == id);
                Assert(button != null && button.IsVisible && button.ActualWidth > 0 && button.ActualHeight > 0,
                    $"{id} is visible and clickable in the small window");
                var point = button!.TransformToAncestor(main).Transform(new Point(0, 0));
                Assert(point.X >= -0.5 && point.Y >= -0.5 && point.X + button.ActualWidth <= main.ActualWidth + 0.5 &&
                       point.Y + button.ActualHeight <= main.ActualHeight + 0.5, $"{id} stays inside the small window: {point}");
            }
            Assert(main.Prompt.IsVisible && main.Prompt.ActualHeight > 0 && main.Prompt.Text == draft,
                "the original draft stays in the editor in the small window");
            Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                "layout checks did not trigger any request");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- 3A navigation keeps draft

    private static void NavigationKeepsDraftChecks()
    {
        using (var server = new FakePracticeServer())
        {
            var (main, service) = CreateShell(server, teacher: false);
            try
            {
                const string draft = "未发送的草稿：先别丢，我还没想好怎么问。";
                SetPrompt(main, draft);
                EnterPractice(main);
                Assert(main.Prompt.Text == draft, $"opening 练习生成 keeps the unsent draft: {main.Prompt.Text}");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                    "opening 练习生成 posts nothing");

                // Selecting the already active mode again reopens the page without touching the draft.
                ClickRadio(main.QuizMode);
                Pump(200);
                Assert(main.PracticeLoop.IsVisible, "clicking the active 练习生成 item keeps the page open");
                Assert(main.Prompt.Text == draft, "the draft survives repeated selection of the current page");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                    "repeated selection posts nothing");

                ClickRadio(main.CoachMode);
                Pump(150);
                Assert(main.TaskArea.IsVisible && !main.PracticeLoop.IsVisible, "普通返回 shows the chat timeline");
                Assert(main.Prompt.Text == draft, $"coming back keeps the unsent draft: {main.Prompt.Text}");
                Assert(EntriesOf(main).Count == 0, "coming back does not create a new conversation");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0,
                    "coming back does not auto-submit or create a server session");
                Assert(main.Run.IsEnabled, "the restored draft is still submittable");

                // The page's own back button now follows the upstream home hierarchy:
                // 练习生成 → 今日学习（学生主页）→ 学习教练对话. The draft must survive both legs.
                EnterPractice(main);
                Assert(main.Prompt.Text == draft, "re-entering the page again keeps the draft");
                ClickId(main.PracticeLoop, "PracticeClose");
                Pump(200);
                WaitUntil(() => main.CoachHome.IsVisible && !main.PracticeLoop.IsVisible && !main.TaskArea.IsVisible,
                    5000, "practice page back button returns to 今日学习");
                Pump(120);
                Assert(main.Prompt.Text == draft, $"the page back button keeps the draft on 今日学习: {main.Prompt.Text}");
                Assert(EntriesOf(main).Count == 0, "returning to 今日学习 creates no conversation");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                    "returning to 今日学习 triggers no request");
                Assert(main.Run.IsEnabled, "the draft is still ready to send after returning to 今日学习");

                // The upstream home's real WPF button enters the coach conversation; it must not
                // consume the draft, create a conversation, send anything, or start generation.
                ClickId(main.CoachHome, "CoachHomeClose");
                Pump(200);
                WaitUntil(() => main.TaskArea.IsVisible && !main.CoachHome.IsVisible, 5000,
                    "今日学习 enters the coach conversation");
                Pump(120);
                Assert(main.CoachMode.IsChecked == true, "entering from 今日学习 selects 学习教练");
                Assert(main.Prompt.Text == draft, $"entering 学习教练 keeps the unsent draft: {main.Prompt.Text}");
                Assert(EntriesOf(main).Count == 0, "entering 学习教练 creates no conversation");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0 && server.Generations == 0,
                    "entering 学习教练 triggers no request, auto-submit or generation");
                Assert(main.Run.IsEnabled, "the draft is still ready to send in 学习教练");
            }
            finally
            {
                DisposeShell(main);
            }
        }

        using (var server = new FakePracticeServer())
        {
            var (main, _) = CreateShell(server, teacher: true);
            try
            {
                const string draft = "教师未发送的草稿：先比较两版导入的差异。";
                SetPrompt(main, draft);
                ClickRadio(main.LessonMode);
                WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "备课设计 page opens");
                Pump(160);
                Assert(main.Prompt.Text == draft, $"opening 备课设计 keeps the teacher draft: {main.Prompt.Text}");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0, "opening 备课设计 posts nothing");

                ClickRadio(main.LessonMode);
                Pump(220);
                Assert(main.TeachingDesk.IsVisible, "clicking the active 备课设计 item keeps the page open");
                Assert(main.Prompt.Text == draft, "the teacher draft survives repeated selection");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0, "repeated selection posts nothing");

                ClickRadio(main.TutorMode);
                Pump(200);
                WaitUntil(() => main.TaskArea.IsVisible && !main.TeachingDesk.IsVisible, 6000, "备课讨论 returns to chat");
                Pump(120);
                Assert(main.Prompt.Text == draft, $"returning keeps the teacher draft: {main.Prompt.Text}");
                Assert(EntriesOf(main).Count == 0, "returning does not create a new conversation");
                Assert(server.JobPostCount == 0 && server.TurnBodies.Count == 0 && server.SessionPosts == 0,
                    "returning does not auto-submit or create a session");
                Assert(main.Run.IsEnabled, "the teacher draft can still be sent");
            }
            finally
            {
                DisposeShell(main);
            }
        }
    }

    // ---------------------------------------------------------------- 3B practice reference round trip

    private static void PracticeReferenceRoundTripChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var view = main.PracticeLoop;
            var jobId = CreatePracticeAndStart(main, server, "引用练习");
            server.Complete(jobId);
            WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeReferenceSummary"), 15000, "practice result is ready with its reference action");
            Pump(200);
            var turnsBefore = server.TurnBodies.Count;
            var jobsBefore = server.JobPostCount;
            var sessionsBefore = server.SessionPosts;

            ClickId(view, "PracticeReferenceSummary");
            Pump(200);
            WaitUntil(() => main.TaskArea.IsVisible && !main.PracticeLoop.IsVisible, 6000, "referencing a practice returns to the coach conversation");
            Pump(200);
            Assert(main.CoachMode.IsChecked == true, "the 学习教练 mode is selected");
            Assert(main.ReferenceBarVisible, "the reference bar is visible after bringing the practice back");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeSummary }, "the whole practice summary is pinned as the reference");
            Assert(main.ReferenceText.Text.StartsWith("手动引用：", StringComparison.Ordinal), $"pinned reference is labeled as manual: {main.ReferenceText.Text}");
            Assert(main.ReferenceText.Text.Contains("引用练习"), $"the reference names its source: {main.ReferenceText.Text}");
            Assert(main.EffectiveQuoteText.Contains("来源ID：") && main.EffectiveQuoteText.Contains("引用练习"),
                "the frozen quote text carries the source id and title");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore && server.SessionPosts == sessionsBefore,
                "bringing a practice reference back sends nothing and creates no conversation");
            Assert(main.Prompt.Text.Length == 0, "no question text is pre-filled");

            const string question = "这份练习的知识点帮我梳理一下";
            SetPrompt(main, question);
            Assert(main.ReferenceBarVisible, "the pinned reference stays visible with the question");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeSummary }, "the pinned reference is kept while drafting");
            Assert(main.ReferenceText.Text.StartsWith("手动引用：", StringComparison.Ordinal), $"still labeled manual: {main.ReferenceText.Text}");
            var quoteBefore = main.EffectiveQuoteText;
            Assert(quoteBefore.Contains("来源ID：") && quoteBefore.Contains("引用练习"), "quote content ready for sending");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore && server.SessionPosts == sessionsBefore,
                "drafting with a reference sends nothing");

            ClickButton(main.Run);
            Pump(150);
            Assert(main.PermissionCard.Visibility == Visibility.Visible, "the first student coach send asks for permission before sending study material");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore, "nothing is posted before the student confirms");
            Assert(main.Prompt.Text == question, "the question is intact while waiting for consent");

            ClickButton((Button)GetField(main, "StudyAccept")!);
            WaitUntil(() => server.TurnBodies.Count == turnsBefore + 1, 10000, "the coach turn is posted after consent");
            WaitUntil(() => server.JobPostCount == jobsBefore + 1, 10000, "the coach job is posted after consent");
            Pump(120);
            var turnBody = server.TurnBodies.Last();
            Assert(JsonText(turnBody, "action") == "coach", $"turn action: {JsonText(turnBody, "action")}");
            Assert(JsonText(turnBody, "prompt") == question, $"turn prompt: {JsonText(turnBody, "prompt")}");
            var sentQuote = JsonText(turnBody, "quote");
            Assert(sentQuote.Contains("【引用 · 练习《引用练习》"), $"the quote channel carries the practice reference: {sentQuote}");
            Assert(sentQuote.Contains("来源ID："), "the quote channel carries the practice source id");
            Assert(server.JobBodies.Last().Contains("\"studio\"", StringComparison.Ordinal), "the job is a studio turn job");
            Assert(main.Prompt.Text.Length == 0, "the composer is cleared after sending");
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0,
                "the reference is cleared after sending and never lingers on the next question");

            var chatJob = server.LatestJob("chat")!.Id;
            server.Complete(chatJob);
            WaitForAssistantAnswer(main, "先看第 3 题");

            InvokePrivate(main, "OpenCoachFromToday", "");
            Pump(120);
            SetPrompt(main, "光合作用的过程是怎样的？");
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0 && main.CurrentReference == null,
                "an unrelated question after sending carries no practice reference");

            SetPrompt(main, "刚才那份练习的错题帮我看看");
            Assert(main.ReferenceBarVisible, "a directly related question resolves the practice reference automatically");
            Assert(main.CurrentReference != null, "an automatic reference is resolved for a related question");
            Assert(main.ReferenceText.Text.StartsWith("本次提问将引用：", StringComparison.Ordinal), $"automatic reference wording: {main.ReferenceText.Text}");
            Assert(main.EffectiveQuoteText.Contains("引用练习"), "the automatic reference points at the practice just captured");
            Assert(server.TurnBodies.Count == turnsBefore + 1, "automatic reference never sends by itself");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- 3B ambiguous third question across two practices

    private static void PracticeAmbiguousSourceChecks()
    {
        using var server = new FakePracticeServer { GenerateResultJson = ThreeQuestionJson };
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var view = main.PracticeLoop;
            var jobA = CreatePracticeAndStart(main, server, "集合练习A");
            server.Complete(jobA);
            WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeToSubmit"), 15000, "practice A result is ready");
            Pump(200);

            var jobB = CreatePracticeAndStart(main, server, "函数练习B");
            Assert(server.Generations == 2, "second practice requested its own generation");
            server.Complete(jobB);
            WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeToSubmit"), 15000, "practice B result is ready");
            Pump(250);

            var idA = RecordIdOf(main, "集合练习A");
            var idB = RecordIdOf(main, "函数练习B");
            Assert(idA.Length > 0 && idB.Length > 0 && idA != idB, "both practices have distinct local records");
            var records = PracticeRecordsOf(main).Cast<object>().ToList();
            Assert(records.Count(r => (string)GetProp(r, "Title")! is "集合练习A" or "函数练习B") == 2, "both practices are stored");
            Assert(((IEnumerable)GetProp(RecordByTitle(main, "函数练习B"), "Questions")!).Cast<object>().Count() == 3, "practice B has 3 questions");
            Assert(((IEnumerable)GetProp(RecordByTitle(main, "集合练习A"), "Questions")!).Cast<object>().Count() == 3, "practice A has 3 questions");

            LeavePractice(main);
            var turnsBefore = server.TurnBodies.Count;
            var jobsBefore = server.JobPostCount;

            // "刚才" narrows to the current practice (B) even though both sets have a question 3.
            SetPrompt(main, "刚才第 3 题我为什么做错了？");
            Assert(main.ReferenceBarVisible, "the current-practice reference is resolved for 刚才第 3 题");
            Assert(main.CurrentReference != null, "current-practice question 3 is resolved without asking");
            Assert(main.CurrentReference!.Kind == ChatReferenceKind.PracticeItem, $"kind: {main.CurrentReference.Kind}");
            Assert(main.CurrentReference.SourceId == idB, $"刚才 narrows to the current practice B: {main.CurrentReference.SourceId}");
            Assert(main.CurrentReference.QuestionNo == 3, "question number 3");
            Assert(main.EffectiveQuoteText.Contains("第 3 题") && main.EffectiveQuoteText.Contains("函数练习B"),
                "the quote text names question 3 of practice B");
            Assert(ReferenceChoiceButtons(main).Count == 0, "no source choice is shown when 刚才 disambiguates");

            // Without a current-word hint both sets match: ask the student which source to use.
            SetPrompt(main, "第 3 题我为什么做错了？");
            Assert(main.ReferenceBarVisible, "the bar appears for the ambiguous question");
            Assert(main.CurrentReference == null, "no source is guessed for an ambiguous question");
            Assert(main.ReferenceChoices.Visibility == Visibility.Visible, "the source choice list is visible");
            Assert(main.ReferenceText.Text.Contains("请选择要引用的来源"), $"the notice asks to pick a source: {main.ReferenceText.Text}");
            var choices = ReferenceChoiceButtons(main);
            Assert(choices.Count == 2, $"two sources are offered, got {choices.Count}");
            var labels = choices.Select(c => c.Content as string ?? "").ToList();
            Assert(labels[0].Contains("函数练习B"), $"current practice is listed first: {labels[0]}");
            Assert(labels[1].Contains("集合练习A"), $"the other practice is listed second: {labels[1]}");
            Assert(labels[0].Contains("第 3 题") && labels[1].Contains("第 3 题"), "both choices name question 3");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore, "choosing a source never sends by itself");

            ClickId(main, "ReferenceChoice_1");
            Pump(120);
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeItem }, "the picked question becomes the reference");
            Assert(main.CurrentReference!.SourceId == idA, $"the explicit pick is practice A: {main.CurrentReference.SourceId}");
            Assert(main.CurrentReference.QuestionNo == 3, "the picked item is question 3");
            Assert(main.ReferenceText.Text.StartsWith("手动引用：", StringComparison.Ordinal), $"explicit pick is labeled manual: {main.ReferenceText.Text}");
            Assert(main.ReferenceText.Text.Contains("集合练习A") && !main.ReferenceText.Text.Contains("函数练习B"),
                $"the reference text names only the picked practice: {main.ReferenceText.Text}");
            var picked = main.EffectiveQuoteText;
            Assert(picked.Contains("集合练习A") && picked.Contains("第 3 题") && picked.Contains("来源ID：" + idA),
                "the quote text is built from the picked practice A question 3");
            Assert(!picked.Contains("函数练习B"), "the quote text never mixes in the other practice");
            Assert(picked.Contains("m-1"), $"picked quote carries practice A question 3 stem: {picked}");
            Assert(ReferenceChoiceButtons(main).Count == 0, "the choice list closes after picking");

            // Changing the question keeps the explicit pick; a manual pick always wins over auto-resolution.
            SetPrompt(main, "刚才第 3 题我还是不明白");
            Assert(main.CurrentReference != null && main.CurrentReference!.SourceId == idA,
                "the manually picked source stays even when the question would resolve to B");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore, "no send after source selection");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- 3B manual selection first, removal

    private static void ManualQuoteAndRemovalChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var view = main.PracticeLoop;
            var jobId = CreatePracticeAndStart(main, server, "手动引用练习");
            server.Complete(jobId);
            WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeReferenceSummary"), 15000, "practice result ready");
            Pump(160);
            LeavePractice(main);

            const string question = "刚才这份练习帮我梳理一下";
            SetPrompt(main, question);
            Assert(main.ReferenceBarVisible, "an automatic practice reference is resolved before the manual selection");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeSummary }, "the automatic reference is the practice summary");
            Assert(main.ReferenceText.Text.StartsWith("本次提问将引用：", StringComparison.Ordinal), $"automatic wording: {main.ReferenceText.Text}");

            const string manual = "手动选中的句子：一次函数的定义要抓住 k≠0 这个条件。";
            var pendingType = typeof(MainWindow).GetNestedType("PendingQuote", BindingFlags.NonPublic)
                ?? throw new Exception("PendingQuote nested type not found");
            var snapshot = new TextSelectionSnapshot { Text = manual };
            var pending = Activator.CreateInstance(pendingType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, new object?[] { snapshot, manual }, null) ?? throw new Exception("PendingQuote could not be created");
            SetField(main, "pendingQuote", pending);
            InvokePrivate(main, "RefreshInput");
            Pump(80);

            Assert(!main.ReferenceBarVisible, "a manual selection hides the automatic reference bar");
            Assert(main.CurrentReference == null, "no automatic reference is claimed while a manual selection is active");
            Assert(main.EffectiveQuoteText == manual, $"the manual selection is the quote text: {main.EffectiveQuoteText}");

            // Same phrase typed again still lets the manual selection win.
            SetPrompt(main, question);
            Assert(main.EffectiveQuoteText == manual, "the manual selection still wins over auto-resolution");
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null, "the automatic reference stays hidden while a manual selection exists");

            // Dropping the manual selection lets the automatic reference resolve again.
            InvokePrivate(main, "ClearPendingQuote");
            InvokePrivate(main, "RefreshInput");
            Pump(80);
            Assert(main.ReferenceBarVisible, "clearing the manual selection brings the automatic reference back");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeSummary }, "the practice summary resolves again");
            Assert(main.EffectiveQuoteText.Contains("来源ID："), "the automatic reference text is active again");

            // Removing the reference for this question suppresses it until the question changes.
            ClickId(main, "RemoveReference");
            Pump(80);
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0,
                "removing the reference clears it");
            InvokePrivate(main, "RefreshInput");
            Pump(80);
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "the removed reference is not re-added for the same question");

            // A different, related question resolves on its own again.
            SetPrompt(main, "这道题我不会做");
            Assert(main.ReferenceBarVisible && main.CurrentReference != null, "a new related question resolves the reference again");
            Assert(main.EffectiveQuoteText.Contains("手动引用练习"), "the new automatic reference points at the current practice");
            ClickId(main, "RemoveReference");
            Pump(80);
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "removal works for the new question too");
            InvokePrivate(main, "RefreshInput");
            Pump(80);
            Assert(!main.ReferenceBarVisible, "the removal still holds for that question");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- 3B unrelated questions

    private static void UnrelatedQuestionChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: false);
        try
        {
            var view = main.PracticeLoop;
            var jobId = CreatePracticeAndStart(main, server, "无关问题练习");
            server.Complete(jobId);
            WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeReferenceSummary"), 15000, "practice result ready");
            Pump(160);
            LeavePractice(main);
            var turnsBefore = server.TurnBodies.Count;
            var jobsBefore = server.JobPostCount;

            SetPrompt(main, "光合作用的过程是怎样的？");
            Assert(!main.ReferenceBarVisible, "an unrelated question shows no reference bar");
            Assert(main.CurrentReference == null, "an unrelated question resolves no reference");
            Assert(main.EffectiveQuoteText.Length == 0, "an unrelated question carries no practice content");
            Assert(main.ReferenceChoices.Visibility != Visibility.Visible, "no source choice is shown for an unrelated question");
            Assert(ReferenceChoiceButtons(main).Count == 0, "no choice buttons for an unrelated question");
            Assert(main.Run.IsEnabled, "the unrelated question can still be sent without a reference");

            SetPrompt(main, "这道题我不会做");
            Assert(main.ReferenceBarVisible, "a directly related question shows the reference bar");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.PracticeSummary }, "the practice summary is resolved");
            Assert(main.ReferenceText.Text.StartsWith("本次提问将引用：", StringComparison.Ordinal), $"automatic reference wording: {main.ReferenceText.Text}");
            Assert(main.EffectiveQuoteText.Contains("无关问题练习") && main.EffectiveQuoteText.Contains("来源ID："),
                "the automatic quote names the current practice");
            Assert(server.TurnBodies.Count == turnsBefore && server.JobPostCount == jobsBefore, "reference resolution never sends by itself");

            SetPrompt(main, "请用英语翻译这句话");
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "switching back to an unrelated question drops the reference again");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    // ---------------------------------------------------------------- 3B teacher follows up on the old lesson version

    private static void TeacherOldVersionReferenceChecks()
    {
        using var server = new FakePracticeServer();
        server.SeedTeacherLessonHistory();
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            WaitUntil(() => EntriesOf(main).Count > 0 && GetProp(main, "Selected") != null, 12000,
                "teacher history loads and the lesson conversation is selected");
            Pump(300);

            Button? oldButton = null;
            WaitUntil(() =>
            {
                oldButton = AllVisual<Button>(main).FirstOrDefault(b =>
                    AutomationProperties.GetAutomationId(b) == "FollowUpMessageButton" && b.DataContext is ChatMessage m &&
                    m.Text.Contains("旧版教案正文", StringComparison.Ordinal));
                return oldButton != null;
            }, 8000, "the old lesson version exposes its follow-up action");
            Assert(oldButton != null, "old version follow-up button exists");
            Assert(oldButton!.IsVisible, "the old version follow-up button is visible");
            Assert(AllVisual<Button>(main).Count(b => AutomationProperties.GetAutomationId(b) == "FollowUpMessageButton") >= 2,
                "both lesson versions expose follow-up actions");

            ClickButton(oldButton);
            Pump(160);
            Assert(GetProp(main, "SelectedFollowTarget") != null, "the old version becomes the explicit follow-up target");
            Assert(main.FollowTargetBar.Visibility == Visibility.Visible, "the follow target bar is visible");
            Assert(main.FollowTargetText.Text.Contains("定向追问") && main.FollowTargetText.Text.Contains("备课设计结果"),
                $"follow target text: {main.FollowTargetText.Text}");

            const string question = "请对照旧版教案，把导入环节调整得更有趣一些";
            SetPrompt(main, question);
            Assert(main.ReferenceBarVisible, "a related follow-up shows the reference bar");
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.TeachingResult }, "the reference is a teaching result");
            Assert(main.CurrentReference!.SourceId == "turn-old", $"the old version is auto-referenced, got: {main.CurrentReference.SourceId}");
            Assert(main.ReferenceText.Text.StartsWith("本次提问将引用：", StringComparison.Ordinal), $"automatic reference wording: {main.ReferenceText.Text}");
            Assert(main.ReferenceText.Text.Contains("旧版") || main.EffectiveQuoteText.Contains("旧版教案正文"), "the reference names the old version content");
            var autoQuote = main.EffectiveQuoteText;
            Assert(autoQuote.Contains("旧版教案正文"), $"the automatic quote carries the old version body: {autoQuote}");
            Assert(!autoQuote.Contains("新版教案正文"), "the automatic quote never takes the newer version instead");
            Assert(autoQuote.Contains("turn-old"), "the automatic quote names the old turn id");
            Assert(main.ReferenceSwitchOptions.Count > 1, $"other versions are offered for switching: {main.ReferenceSwitchOptions.Count}");
            Assert(main.SwitchReference.Visibility == Visibility.Visible, "the switch action is available");

            // Switch to the newer version explicitly.
            ClickId(main, "SwitchReference");
            Pump(100);
            Assert(main.ReferenceChoices.Visibility == Visibility.Visible, "switching opens the version list");
            var options = ReferenceChoiceButtons(main);
            Assert(options.Count == 2, $"two versions are listed, got {options.Count}");
            var tagOld = options[0].Tag as ChatReference;
            var tagNew = options[1].Tag as ChatReference;
            Assert(tagOld != null && tagOld.SourceId == "turn-old" && (options[0].Content as string ?? "").StartsWith("✓", StringComparison.Ordinal),
                $"the current old version is checked first: {options[0].Content} ({tagOld?.SourceId})");
            Assert(tagNew != null && tagNew.SourceId == "turn-new", $"the newer version is the alternative: {options[1].Content} ({tagNew?.SourceId})");
            ClickId(main, "ReferenceChoice_1");
            Pump(120);
            Assert(main.CurrentReference != null && main.CurrentReference!.SourceId == "turn-new", "the picked newer version becomes the reference");
            Assert(main.ReferenceText.Text.StartsWith("手动引用：", StringComparison.Ordinal), $"an explicit switch is labeled manual: {main.ReferenceText.Text}");
            var newQuote = main.EffectiveQuoteText;
            Assert(newQuote.Contains("新版教案正文") && !newQuote.Contains("旧版教案正文"), "the quote now carries only the newer version");
            Assert(newQuote.Contains("turn-new"), "the switched quote names the newer turn id");

            // Switch back to the old version.
            ClickId(main, "SwitchReference");
            Pump(100);
            var back = ReferenceChoiceButtons(main);
            Assert(back.Count == 2, $"two versions are still listed, got {back.Count}");
            ClickId(main, "ReferenceChoice_1");
            Pump(120);
            Assert(main.CurrentReference != null && main.CurrentReference!.SourceId == "turn-old", "the old version is selected again");
            Assert(main.EffectiveQuoteText.Contains("旧版教案正文") && !main.EffectiveQuoteText.Contains("新版教案正文"),
                "the quote returns to the old version");
            Assert(main.Prompt.Text == question, "switching versions never rewrites the question");

            var turnsBefore = server.TurnBodies.Count;
            var jobsBefore = server.JobPostCount;
            ClickButton(main.Run);
            Pump(200);
            if (main.PermissionCard.Visibility == Visibility.Visible)
            {
                Assert(false, "a teacher follow-up must not ask for student consent");
            }
            WaitUntil(() => server.TurnBodies.Count == turnsBefore + 1, 10000, "the teacher follow-up turn is posted");
            WaitUntil(() => server.JobPostCount == jobsBefore + 1, 10000, "the teacher follow-up job is posted");
            Pump(150);

            var body = server.TurnBodies.Last();
            Assert(JsonText(body, "action") == "discussion", $"follow-up action: {JsonText(body, "action")}");
            Assert(JsonText(body, "prompt") == question, $"follow-up prompt: {JsonText(body, "prompt")}");
            Assert(JsonFlag(body, "followUp"), "the turn is marked as a directed follow-up");
            Assert(JsonText(body, "targetTurnId") == "turn-old", $"the follow-up targets the old version: {JsonText(body, "targetTurnId")}");
            var sentQuote = JsonText(body, "quote");
            Assert(sentQuote.Contains("旧版教案正文") && !sentQuote.Contains("新版教案正文"), "the sent quote carries the old version only");
            Assert(sentQuote.Contains("turn-old") && sentQuote.Contains("备课设计结果"), $"the quote names the old result: {sentQuote}");
            var jobBody = server.JobBodies.Last();
            Assert(jobBody.Contains("\"mode\":\"tutor\"", StringComparison.Ordinal), "the job is sent as a 备课讨论 tutor turn");
            Assert(jobBody.Contains("\"studio\"", StringComparison.Ordinal), "the job is bound to the studio turn");

            var turnPath = server.Log.LastOrDefault(l => l.StartsWith("POST /studio/sessions/", StringComparison.Ordinal) && l.Contains("/turns", StringComparison.Ordinal)) ?? "";
            Assert(turnPath.Contains("ss-teacher-1"), $"the follow-up reuses the existing lesson conversation: {turnPath}");
            Assert(server.SessionPosts == 0 && server.StudioSessions.Count == 1, "no new conversation is created for a follow-up");
            Assert(server.Turns("ss-teacher-1").Count == 3, "the new turn is appended to the original lesson conversation");
            Assert(main.Prompt.Text.Length == 0, "the composer is cleared after sending");
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null, "the reference is cleared after sending");

            var chatJob = server.LatestJob("chat")!.Id;
            server.Complete(chatJob);
            WaitForAssistantAnswer(main, "备课讨论结论");
            Assert(server.Turns("ss-teacher-1").Count == 3, "the new turn is appended to the original lesson conversation");
            Assert(server.Turns("ss-teacher-1").Last().TargetTurnId == "turn-old", "the server-side turn keeps the old version target");
            Assert(main.FollowTargetBar.Visibility != Visibility.Visible, "the follow target is cleared after sending");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
