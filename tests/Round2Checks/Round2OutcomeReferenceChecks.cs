using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using FinEduApp;

namespace Round2Checks;

// 6B 专项：草稿来源 → 原聊天追问（15 分钟 → 8 分钟 → 发送后改 5 分钟；切回原版 15；移除；手动选段；
// 无关提问；切同名课题；切页/重启后继续编辑；未确认不改版本；重复确认仅新增一版）。
internal static partial class Program
{
    private static void TeachingOutcomeReferenceChecks()
    {
        using var server = new FakePracticeServer();
        OutcomeReferenceStore.Clear();
        var (main, service) = CreateShell(server, teacher: true);
        try
        {
            main.LessonMode.IsChecked = true;
            Pump(120);
            WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
            Pump(250);
            var desk = main.TeachingDesk;
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.OutcomeBusy, timeoutMs, what);
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; msg=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            string DraftText() => Draft().Text ?? "";
            void ToDesk()
            {
                main.LessonMode.IsChecked = true;
                Pump(120);
                WaitUntil(() => desk.IsVisible, 8000, "teaching workbench visible again");
                Pump(260);
            }
            void ToChat()
            {
                main.TutorMode.IsChecked = true;
                WaitUntil(() => main.TaskArea.IsVisible && !desk.IsVisible, 6000, "back to the chat timeline");
                Pump(160);
            }
            void SelectProject(string id)
            {
                var item = desk.ProjectList.Items.Cast<object>().FirstOrDefault(p => (string?)GetProp(p, "Id") == id)
                    ?? throw new Exception($"project {id} not listed in the workbench");
                var cur = GetField(desk, "current");
                if (cur == null || (string?)GetProp(cur, "Id") != id)
                {
                    desk.ProjectList.SelectedItem = item;
                    Pump(260);
                }
                Assert((string?)GetProp(GetField(desk, "current") ?? new object(), "Id") == id, $"project {id} is selected in the workbench");
            }
            void OpenOutcome()
            {
                ClickId(desk, "TeachingOutcomeOpen");
                Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "outcome overlay loads versions and draft");
            }
            void CreateProject(string title)
            {
                ClickButton(desk.NewProjectButton);
                Pump(100);
                desk.NewTopicBox.Text = title;
                desk.NewSubjectBox.Text = "数学";
                desk.NewGradeBox.Text = "八年级";
                desk.NewDurationBox.Text = "45 分钟";
                desk.NewLearnerBox.Text = "通用学情：基础较弱";
                InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
                Pump(220);
            }
            void SettleChat()
            {
                Pump(140);
                var job = server.LatestJob("chat");
                if (job != null) server.Complete(job.Id);
                WaitUntil(() => Equals(GetProp(main, "FollowingActive"), false), 12000, "the chat reply settles before the next question");
                Pump(180);
            }
            int LessonCount(string pid) => server.OutcomeVersions.Count(v => (string?)v["kind"] == "lesson" && (string?)v["projectId"] == pid);

            // ---------------- 形成第 1 版（12 分钟）与第 2 版（15 分钟），采用第 2 版
            CreateProject("一次函数图像");
            OpenOutcome();
            var pidA = desk.OutcomeRound2Id;
            var projectA = GetField(desk, "current") ?? throw new Exception("missing current project");
            var idA = (string)GetProp(projectA, "Id")!;
            const string v1Text = "第一版：认识一次函数。互动时间 12 分钟。";
            const string v2Text = "第2版：认识一次函数图像。互动时间 15 分钟；强调图像与解析式对应。";
            Draft().Text = v1Text;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var d) && (string?)d["content"] == v1Text, 8000, "first draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount(pidA) == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "version 1 formed");
            var v1 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pidA && (int)v["number"]! == 1);
            Draft().Text = v2Text;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var d2) && (string?)d2["content"] == v2Text, 8000, "second draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount(pidA) == 2 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "version 2 formed");
            var v2 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pidA && (int)v["number"]! == 2);
            var v2id = (string?)v2["id"] ?? "";
            WaitUntil(() => HasId(desk, "TeachingOutcomeAdopt_" + v2id), 8000, "version 2 offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v2id);
            Idle(() => Equals(v2["adopted"], true) && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeAdopt_" + ((string?)v1["id"] ?? "")), 8000, "version 2 adopted");
            Assert(Equals(v1["adopted"], false) && (string?)v2["content"] == v2Text && (string?)v1["content"] == v1Text, "adoption keeps both originals intact");

            // ---------------- 6B：把已在编草稿的互动时间由 15 分钟改成 8 分钟，带回聊天追问
            const string draft8 = "第2版：认识一次函数图像。互动时间 8 分钟；强调图像与解析式对应。";
            Draft().Text = draft8;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var d8) && (string?)d8["content"] == draft8 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "edited draft auto-saved");
            Assert(LessonCount(pidA) == 2 && (string?)server.OutcomeDrafts[pidA]["content"] == draft8, "editing the draft auto-saves without forming a new version");
            ClickId(desk, "TeachingOutcomeAskChat");
            Pump(250);
            Assert(main.TaskArea.IsVisible && !desk.IsVisible, "bringing the draft to chat opens the original chat timeline");
            Assert(main.Prompt.Text == "", "bringing the draft to chat does not auto-send a question");

            const string q8 = "请针对这份教案草稿说明互动时间安排是否合理";
            SetPrompt(main, q8);
            Assert(main.ReferenceBarVisible && main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument },
                $"the outcome draft is visible as the chat reference source: visible={main.ReferenceBarVisible} msg={desk.OutcomeMessage}");
            Assert(main.ReferenceText.Text.Contains("手动引用") && main.ReferenceText.Text.Contains("教案草稿") && main.ReferenceText.Text.Contains("一次函数图像"),
                $"the source label names the explicitly brought outcome draft: {main.ReferenceText.Text}");
            Assert(main.CurrentReference!.SourceId == pidA, $"the source belongs to the opened outcome project: {main.CurrentReference.SourceId}");
            var quote8 = main.EffectiveQuoteText;
            Assert(quote8.Contains("互动时间 8 分钟") && !quote8.Contains("15 分钟") && !quote8.Contains("12 分钟"),
                $"the reference uses the 8-minute draft: {quote8[..Math.Min(160, quote8.Length)]}");
            Assert(quote8.Contains("教案成果草稿") && !quote8.Contains("已采用原版"), "the source is the draft, not a formed version");

            // ---------------- 切回原版（已采用第 2 版，15 分钟）
            Assert(main.ReferenceSwitchOptions.Count >= 2 && main.SwitchReference.Visibility == Visibility.Visible, "the source switcher offers the original version");
            ClickId(main, "SwitchReference");
            Pump(100);
            var choices = ReferenceChoiceButtons(main);
            var original = choices.FirstOrDefault(b => (b.Tag as ChatReference)?.Title.Contains("第2版", StringComparison.Ordinal) == true)
                ?? throw new Exception("no original version option in the reference switcher");
            ClickButton(original);
            Pump(150);
            Assert(main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument } picked && picked.Title.Contains("第2版", StringComparison.Ordinal) && picked.Text.Contains("已采用原版"),
                $"the original adopted version 2 is now the reference: {main.CurrentReference?.Title}");
            var quote15 = main.EffectiveQuoteText;
            Assert(quote15.Contains("互动时间 15 分钟") && !quote15.Contains("8 分钟") && !quote15.Contains("12 分钟"),
                $"switching back to the original uses its 15 minutes: {quote15[..Math.Min(160, quote15.Length)]}");
            Assert(quote15.Contains("已采用原版") && quote15.Contains("第2版"), "the quote is labelled as the adopted version 2");

            // ---------------- 移除引用：当前问题不带来源，也不自动重新挂上
            ClickId(main, "RemoveReference");
            Pump(100);
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0, "removing the reference clears it");
            InvokePrivate(main, "RefreshInput");
            Pump(100);
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "the removed outcome reference is not re-added for the same question");
            SetPrompt(main, "再帮我看看这份教案的作业环节");
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "after removal a related question carries no outcome content");
            var turnsBefore = server.TurnBodies.Count;
            var jobsBefore = server.JobPostCount;
            ClickButton(main.Run);
            WaitUntil(() => server.TurnBodies.Count == turnsBefore + 1 && server.JobPostCount == jobsBefore + 1, 10000, "the reference-free follow-up is posted");
            Pump(180);
            Assert(JsonText(server.TurnBodies.Last(), "quote") == "", "a removed reference sends no quote to the model turn");
            Assert(JsonText(server.TurnBodies.Last(), "prompt") == "再帮我看看这份教案的作业环节", "the question itself is sent unchanged");
            SettleChat();

            // ---------------- 6B：完整草稿（8 分钟）再次带回原聊天追问并真正发送
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            Assert(desk.OutcomeRound2Id == pidA, $"reopening the project reuses its round2 outcome project: {desk.OutcomeRound2Id} vs {pidA}");
            Assert(DraftText() == draft8 && LessonCount(pidA) == 2 && Equals(v2["adopted"], true),
                $"the auto-saved 8-minute draft persists across the page switch without forming a version: [{DraftText()}]");
            ClickId(desk, "TeachingOutcomeAskChat");
            Pump(250);
            Assert(main.TaskArea.IsVisible && !desk.IsVisible, "the second bring-to-chat returns to the original chat timeline");
            SetPrompt(main, q8);
            Assert(main.ReferenceBarVisible && main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument } && main.EffectiveQuoteText.Contains("互动时间 8 分钟"),
                $"the brought draft is again the 8-minute reference: visible={main.ReferenceBarVisible}");
            Assert(main.Run.IsEnabled, "a teacher can send the outcome follow-up in the original chat composer");
            var turnsBefore8 = server.TurnBodies.Count;
            var jobsBefore8 = server.JobPostCount;
            ClickButton(main.Run);
            WaitUntil(() => server.TurnBodies.Count == turnsBefore8 + 1 && server.JobPostCount == jobsBefore8 + 1, 10000, "the 8-minute draft follow-up is posted");
            Pump(220);
            var sent8 = server.TurnBodies.Last();
            var sent8Quote = JsonText(sent8, "quote");
            Assert(JsonText(sent8, "prompt") == q8 && sent8Quote.Contains("互动时间 8 分钟") && !sent8Quote.Contains("15 分钟") && !sent8Quote.Contains("12 分钟"),
                $"the actual sent turn carries the 8-minute draft and nothing older: {sent8Quote[..Math.Min(120, sent8Quote.Length)]}");
            Assert(sent8Quote.Contains("教案成果草稿") && !sent8Quote.Contains("已采用原版"), "the sent source is the draft, not an adopted version");
            Assert(server.JobBodies.Last().Contains("\"mode\":\"tutor\"", StringComparison.Ordinal), "the follow-up goes through the teacher's original tutor job pipeline");
            Assert(main.Prompt.Text.Length == 0 && !main.ReferenceBarVisible && main.CurrentReference == null, "the composer and the reference are cleared after sending");
            Assert(LessonCount(pidA) == 2 && Equals(v2["adopted"], true) && (string?)v2["content"] == v2Text, "sending a follow-up changes neither versions nor adoption");
            SettleChat();

            // ---------------- 6B：切换同名课题后，旧课题的成果引用不得带进提问
            ToDesk();
            SelectProject(idA);
            CreateProject("一次函数图像");
            var projectB = GetField(desk, "current") ?? throw new Exception("missing same-named second project");
            var idB = (string)GetProp(projectB, "Id")!;
            Assert(idB != idA && (string?)GetProp(projectB, "Title") == "一次函数图像" && (string?)GetProp(projectB, "Topic") == "一次函数图像",
                "a second project with the same title becomes current");
            ToChat();
            SetPrompt(main, q8);
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0,
                $"switching to a same-named topic drops the old outcome reference: visible={main.ReferenceBarVisible} quoteLength={main.EffectiveQuoteText.Length}");
            var turnsBeforeB = server.TurnBodies.Count;
            var jobsBeforeB = server.JobPostCount;
            Assert(main.Run.IsEnabled, "the clean same-named-topic question can be sent");
            ClickButton(main.Run);
            WaitUntil(() => server.TurnBodies.Count == turnsBeforeB + 1 && server.JobPostCount == jobsBeforeB + 1, 10000, "the same-named-topic question is posted");
            Pump(180);
            Assert(JsonText(server.TurnBodies.Last(), "prompt") == q8 && JsonText(server.TurnBodies.Last(), "quote") == "",
                "a related question asked on the same-named second topic carries no draft from the first topic");
            Assert(server.JobPostCount == jobsBeforeB + 1, "exactly one job is posted for the clean question");
            SettleChat();

            // ---------------- 发送后再改为 5 分钟：已发送请求冻结在 8 分钟，已采用第 2 版与版本数不变
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            Assert(desk.OutcomeRound2Id == pidA && DraftText() == draft8 && LessonCount(pidA) == 2,
                "the original topic's draft survived the same-name switch and the clean question");
            const string draft5 = "第2版：认识一次函数图像。互动时间 5 分钟；强调图像与解析式对应。";
            Draft().Text = draft5;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var d5) && (string?)d5["content"] == draft5 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "edited draft with 5 minutes auto-saved");
            Assert(LessonCount(pidA) == 2 && Equals(v2["adopted"], true) && (string?)v2["content"] == v2Text && (string?)v1["content"] == v1Text,
                "editing after sending keeps the version count and the adopted second version");
            Assert(JsonText(sent8, "quote").Contains("互动时间 8 分钟") && !JsonText(sent8, "quote").Contains("5 分钟")
                && !JsonText(sent8, "quote").Contains("认识一次函数图像。互动时间 5"),
                "the already-sent request body remains frozen at 8 minutes after the draft changes to 5");

            // ---------------- 切页返回：未确认的 5 分钟草稿还在，版本数不变
            ToChat();
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            Assert(desk.OutcomeRound2Id == pidA && DraftText() == draft5 && LessonCount(pidA) == 2 && Equals(v2["adopted"], true),
                $"after leaving and returning, the unconfirmed 5-minute draft is still editable and no third version exists: [{DraftText()}]");

            // ---------------- 重启（新的真实 WPF 主窗口 + 新的 Backend 实例，同一隔离本地服务）：草稿可继续编辑
            DisposeShell(main);
            (main, service) = CreateShell(server, teacher: true);
            desk = main.TeachingDesk;
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            Assert(desk.OutcomeRound2Id == pidA, $"the restarted shell maps project A to the same outcome project ({desk.OutcomeRound2Id} vs {pidA})");
            Assert(DraftText() == draft5 && LessonCount(pidA) == 2 && Equals(v2["adopted"], true) && (string?)v1["content"] == v1Text,
                $"after restarting the shell the unconfirmed 5-minute draft is recovered and versions stay at 2: [{DraftText()}]");

            // ---------------- 连续点击确认只新增一个第 3 版；原文与采用标记仍为第 2 版
            var confirmButton = Need<Button>("TeachingOutcomeConfirmDraft");
            ClickButton(confirmButton);
            ClickButton(confirmButton); // 第二次落在第一次确认的忙碌期间，必须被忽略
            Idle(() => LessonCount(pidA) == 3 && HasId(desk, "TeachingOutcomeConfirmDraft") && !desk.OutcomeBusy, 12000, "a double click forms exactly one new third version");
            Pump(250);
            var v3 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pidA && (string?)v["kind"] == "lesson" && (int)v["number"]! == 3);
            Assert((string?)v3["content"] == draft5 && !Equals(v3["adopted"], true) && (string?)v3["source"] is "manual" or "edit",
                $"third version is formed from the 5-minute draft as a candidate: content=[{v3["content"]}] source={v3["source"]}");
            Assert(LessonCount(pidA) == 3 && Equals(v2["adopted"], true) && (string?)v2["content"] == v2Text && (string?)v1["content"] == v1Text,
                "confirming keeps the adopted second version and both originals unchanged");
            Assert(DraftText() == draft5, "the editor content is unchanged by confirm");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("未重复生成版本") && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "confirming the unchanged draft again is idempotent");
            Pump(200);
            Assert(LessonCount(pidA) == 3 && Equals(v2["adopted"], true) && !Equals(v3["adopted"], true),
                "an idempotent repeated confirm adds no fourth version and does not adopt the new candidate");

            // ---------------- 6B：手动选段优先——只把选中的原文带给聊天，不夹带整稿甚至同段其它文字
            const string multi = "第2版：认识一次函数图像。互动时间 5 分钟；强调图像与解析式对应。\n第二段：例题讲解与分层练习安排。\n第三段：课堂小结与作业布置。";
            Draft().Text = multi;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var dm) && (string?)dm["content"] == multi && HasId(desk, "TeachingOutcomeDraftBox"), 8000, "multi-paragraph draft auto-saved");
            const string selectedText = "例题讲解与分层练习安排";
            var selectedIndex = multi.IndexOf(selectedText, StringComparison.Ordinal);
            Assert(selectedIndex > multi.IndexOf('\n'), "the selected passage sits in the second paragraph");
            var draftBox = Draft();
            draftBox.SelectionStart = selectedIndex;
            draftBox.SelectionLength = selectedText.Length;
            ClickId(desk, "TeachingOutcomeAskChat");
            Pump(250);
            const string qSelection = "请帮我调整这个环节的练习安排";
            SetPrompt(main, qSelection);
            Assert(main.ReferenceBarVisible && main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument },
                $"the manual draft selection is visible as the chat source: visible={main.ReferenceBarVisible}");
            var selectionReference = main.CurrentReference!;
            Assert(selectionReference.Title.Contains("选段", StringComparison.Ordinal) && selectionReference.Title.Contains("第2段", StringComparison.Ordinal)
                && selectionReference.SourceLabel.Contains("选段", StringComparison.Ordinal),
                $"the source label names the selected passage: {selectionReference.Title} / {selectionReference.SourceLabel}");
            var selectionQuote = main.EffectiveQuoteText;
            Assert(selectionQuote.Contains(selectedText, StringComparison.Ordinal) && selectionQuote.Contains("选段", StringComparison.Ordinal),
                $"the quote carries the selected passage: {selectionQuote[..Math.Min(160, selectionQuote.Length)]}");
            Assert(!selectionQuote.Contains("强调图像与解析式对应", StringComparison.Ordinal) && !selectionQuote.Contains("课堂小结与作业布置", StringComparison.Ordinal)
                && !selectionQuote.Contains("第二段：例题讲解", StringComparison.Ordinal),
                $"the selection quote carries neither the whole draft nor surrounding text: {selectionQuote[..Math.Min(200, selectionQuote.Length)]}");
            var turnsBeforeSel = server.TurnBodies.Count;
            var jobsBeforeSel = server.JobPostCount;
            Assert(main.Run.IsEnabled, "the selection-only follow-up can be sent");
            ClickButton(main.Run);
            WaitUntil(() => server.TurnBodies.Count == turnsBeforeSel + 1 && server.JobPostCount == jobsBeforeSel + 1, 10000, "the selection-only follow-up is posted");
            Pump(180);
            var selSentQuote = JsonText(server.TurnBodies.Last(), "quote");
            Assert(JsonText(server.TurnBodies.Last(), "prompt") == qSelection && selSentQuote.Contains(selectedText, StringComparison.Ordinal)
                && !selSentQuote.Contains("强调图像与解析式对应", StringComparison.Ordinal) && !selSentQuote.Contains("课堂小结与作业布置", StringComparison.Ordinal),
                "the sent request carries only the selected passage, not the whole draft");
            SettleChat();

            // ---------------- 6B：无关提问不夹带整稿；问回成果时同一显式来源仍可用
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            Assert(DraftText() == multi && LessonCount(pidA) == 3, "reopening after the selection send still loads the saved draft and three versions");
            ClickId(desk, "TeachingOutcomeAskChat");
            Pump(250);
            const string qUnrelated = "今天天气怎么样？";
            SetPrompt(main, qUnrelated);
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0,
                $"an unrelated question carries no outcome draft: visible={main.ReferenceBarVisible}");
            var turnsBeforeUnrelated = server.TurnBodies.Count;
            var jobsBeforeUnrelated = server.JobPostCount;
            Assert(main.Run.IsEnabled, "the unrelated question can still be sent");
            ClickButton(main.Run);
            WaitUntil(() => server.TurnBodies.Count == turnsBeforeUnrelated + 1 && server.JobPostCount == jobsBeforeUnrelated + 1, 10000, "the unrelated question is posted");
            Pump(180);
            Assert(JsonText(server.TurnBodies.Last(), "prompt") == qUnrelated && JsonText(server.TurnBodies.Last(), "quote") == "",
                "the unrelated question is sent without any outcome quote");
            SettleChat();

            // 同一显式来源在问题重新指向成果时自动恢复；发送前始终可见、可核对。
            ToDesk();
            SelectProject(idA);
            OpenOutcome();
            ClickId(desk, "TeachingOutcomeAskChat");
            Pump(250);
            SetPrompt(main, qUnrelated);
            Assert(!main.ReferenceBarVisible && main.EffectiveQuoteText.Length == 0, "a question that does not point at the outcome shows no source");
            SetPrompt(main, "请把这份教案的课堂小结改短一些");
            Assert(main.ReferenceBarVisible && main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument }
                && main.EffectiveQuoteText.Contains("课堂小结与作业布置", StringComparison.Ordinal),
                "asking back about the outcome restores the same explicit frozen source");
            Assert(main.EffectiveQuoteText.Contains("互动时间 5 分钟", StringComparison.Ordinal) && !main.EffectiveQuoteText.Contains("8 分钟", StringComparison.Ordinal),
                "the restored source is the latest frozen draft (5 minutes), not an older snapshot");
            Console.WriteLine($"      [6B] versions={LessonCount(pidA)} adopted=v2 jobs={server.JobPostCount} turns={server.TurnBodies.Count} draft5Kept=true sameNameIsolated=true");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
