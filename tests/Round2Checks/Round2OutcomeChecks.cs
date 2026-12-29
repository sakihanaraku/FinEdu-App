using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 6A/6B/6C 在真实 WPF 工作台中的隔离联验：成果版本与采用、草稿自动保存/手动确认/回退、
// 差异预览、部分/全部接受、整批撤销，以及预览后手改冲突。假服务只记录与回放契约，不代替后端测试。
internal static partial class Program
{
    private static void TeachingOutcomeChecks()
    {
        using var server = new FakePracticeServer();
        var (main, _) = CreateShell(server, teacher: true);
        try
        {
            main.LessonMode.IsChecked = true;
            Pump(120);
            WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
            Pump(250);
            var desk = main.TeachingDesk;
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.OutcomeBusy, timeoutMs, what);
            string Ids() => string.Join(",", AllVisual<FrameworkElement>(desk).Select(AutomationProperties.GetAutomationId).Where(s => !string.IsNullOrEmpty(s)));
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; msg=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy} ids=[{Ids()}]");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            TextBox Edits() => Need<TextBox>("TeachingOutcomeEditsInput");
            string DraftText() => Draft().Text ?? "";

            ClickButton(desk.NewProjectButton);
            Pump(80);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：基础较弱";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "project created on the design stage");
            Assert(HasId(desk, "TeachingOutcomeOpen"), "成果与版本 entry sits in the original workbench header");

            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => desk.OutcomeVisible, 5000, "outcome overlay opens");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeCreateProposal"), 10000, "outcome overlay loads versions and draft");
            var pid = desk.OutcomeRound2Id;
            Assert(pid.Length > 0 && server.TeachProjects.Count == 1, "opening the overlay binds the current topic to one round2 project");
            Assert(server.OutcomeVersions.Count == 0 && DraftText() == "", "a fresh topic starts with no formal version and an empty draft");

            // ---------------- 6A/6B：自动保存草稿不形成版本；手动确认才形成第 1、2 版；采用第 2 版
            var v1Text = "第一版：认识一次函数\n第二次：画图像\n第三次：求解析式";
            Draft().Text = v1Text;
            Idle(() => server.OutcomeDrafts.ContainsKey(pid) && (int)server.OutcomeDrafts[pid]["revision"]! >= 1, 8000, "first draft edit auto-saved");
            Assert(server.OutcomeVersions.Count == 0, "auto-saving a draft does not create a formal version");
            Assert(server.OutcomeDrafts[pid]["autoSaved"] is true, "auto-save is marked as automatic");
            var putsBeforeConfirm = server.OutcomeDraftPuts;
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => server.OutcomeVersions.Count == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "first version formed by manual confirm");
            Assert(server.OutcomeDraftPuts == putsBeforeConfirm, "confirming an already auto-saved draft does not save it twice");
            Assert((string?)server.OutcomeVersions[0]["content"] == v1Text && (string?)server.OutcomeVersions[0]["source"] == "edit", "first version keeps the draft text and edit source");
            Assert(Equals(server.OutcomeVersions[0]["adopted"], false) && desk.OutcomeMessage.Contains("第1版"), $"confirming forms a candidate version and reports it: {desk.OutcomeMessage}");

            var v2Text = "第2版：压缩导入，紧贴课标";
            Draft().Text = v2Text;
            Idle(() => (string?)server.OutcomeDrafts[pid]["content"] == v2Text, 8000, "second draft edit auto-saved");
            Assert(server.OutcomeVersions.Count == 1, "editing the draft alone adds no version");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => server.OutcomeVersions.Count == 2 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "second version formed");
            var v2 = server.OutcomeVersions[1];
            var v2id = (string?)v2["id"] ?? "";
            Assert(v2id.Length > 0 && (string?)v2["content"] == v2Text, "second version has the edited content");
            Idle(() => HasId(desk, "TeachingOutcomeAdopt_" + v2id), 8000, "candidate second version offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v2id);
            Idle(() => Equals(v2["adopted"], true) && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "second version adopted");
            Assert(Equals(server.OutcomeVersions[0]["adopted"], false), "adopting the second version clears the first version's adoption mark");
            Assert(desk.OutcomeMessage.Contains("第2版"), $"adopt message names the chosen version: {desk.OutcomeMessage}");

            // ---------------- 6A：第 3、4 版是候选，不覆盖已采用第 2 版
            var v3Text = "第3版：加入分层练习";
            Draft().Text = v3Text;
            Idle(() => (string?)server.OutcomeDrafts[pid]["content"] == v3Text, 8000, "third draft edit auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => server.OutcomeVersions.Count == 3 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "third version formed");
            Assert(Equals(v2["adopted"], true) && Equals(server.OutcomeVersions[2]["adopted"], false), "forming the third version does not overwrite the adopted second version");
            Assert((string?)server.OutcomeVersions[2]["content"] == v3Text && (string?)server.OutcomeVersions[2]["id"] != v2id, "third version is a separate candidate document");

            var v4Text = "第4版：加入课堂检测";
            Draft().Text = v4Text;
            Idle(() => (string?)server.OutcomeDrafts[pid]["content"] == v4Text, 8000, "fourth draft edit auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => server.OutcomeVersions.Count == 4 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "fourth version formed");
            Assert(Equals(v2["adopted"], true) && Equals(server.OutcomeVersions[2]["adopted"], false) && Equals(server.OutcomeVersions[3]["adopted"], false),
                "adoption stays on the chosen second version even after a fourth version is confirmed");
            Assert(desk.OutcomeMessage.Contains("第4版"), $"confirmation names the new candidate: {desk.OutcomeMessage}");

            // 采用标记可改选：第 4 版暂用后改回第 2 版，内容与版本数不变
            var v4id = (string?)server.OutcomeVersions[3]["id"] ?? "";
            Idle(() => HasId(desk, "TeachingOutcomeAdopt_" + v4id), 8000, "fourth version offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v4id);
            Idle(() => Equals(server.OutcomeVersions[3]["adopted"], true) && Equals(v2["adopted"], false), 8000, "adopting the fourth version moves the adoption mark");
            Idle(() => HasId(desk, "TeachingOutcomeAdopt_" + v2id), 8000, "second version offers adopt again");
            ClickId(desk, "TeachingOutcomeAdopt_" + v2id);
            Idle(() => Equals(v2["adopted"], true) && Equals(server.OutcomeVersions[3]["adopted"], false), 8000, "second version adopted again");
            Assert(server.OutcomeVersions.Count == 4 && (string?)server.OutcomeVersions[3]["content"] == v4Text && (string?)v2["content"] == v2Text,
                "switching the adopted version leaves both documents intact");

            // ---------------- 6B：重复确认不新增；撤销确认/切换底稿不改版本与采用
            var countBefore = server.OutcomeVersions.Count;
            var putsBeforeRepeat = server.OutcomeDraftPuts;
            // 连续两次触发同一确认按钮：第二次落在忙碌重绘期间，必须被忽略而不是排队成第二个版本请求。
            var confirmBtn = Need<Button>("TeachingOutcomeConfirmDraft");
            ClickButton(confirmBtn);
            ClickButton(confirmBtn);
            Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && desk.OutcomeMessage.Contains("未重复生成版本"), 8000, "repeated confirm is idempotent");
            Assert(server.OutcomeVersions.Count == countBefore, "clicking confirm twice on the same draft adds no version");
            Assert(server.OutcomeDraftPuts == putsBeforeRepeat, "repeated confirm of an unchanged draft does not save it again");

            Idle(() => HasId(desk, "TeachingOutcomeRevert_" + v2id), 8000, "version row offers set-as-draft-base");
            ClickId(desk, "TeachingOutcomeRevert_" + v2id);
            Idle(() => !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeConfirmDraft") && DraftText() == v2Text, 8000, "draft switched back to the adopted second version content");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == v2Text && (string?)server.OutcomeDrafts[pid]["baseVersionId"] == v2id,
                "reverting the draft records the second version as its base");
            Assert(server.OutcomeVersions.Count == countBefore && Equals(v2["adopted"], true), "reverting the draft changes no version and keeps adoption");

            // ---------------- 6B：自动保存失败保留手改，重试保存不形成版本
            server.OutcomeFailDraftSave = true;
            var manualText = v2Text + "\n手改段落：保留";
            Draft().Text = manualText;
            Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && desk.OutcomeMessage.Contains("自动保存失败"), 8000, "failed auto-save is reported");
            Assert(DraftText() == manualText, "failed auto-save keeps the manual text in the editor");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == v2Text && server.OutcomeVersions.Count == countBefore, "failed auto-save leaves the stored draft and versions unchanged");
            server.OutcomeFailDraftSave = false;
            ClickId(desk, "TeachingOutcomeSaveDraft");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeDrafts[pid]["content"] == manualText && HasId(desk, "TeachingOutcomeConfirmDraft") && desk.OutcomeMessage.Contains("草稿已保存"), 8000, "retry save persists the manual text");
            Assert(server.OutcomeVersions.Count == countBefore, "saving the draft still adds no version");

            // ---------------- 6C：整篇四条建议的合并预览、部分接受、忽略保留
            var baseDraft = string.Join("\n", new[]
            {
                "段落一：复习函数概念",
                "段落二：画出一次函数图像",
                "段落三：分析斜率与截距",
                "段落四：求解析式例题",
                "段落五：课堂小结与作业",
            });
            Draft().Text = baseDraft;
            Idle(() => (string?)server.OutcomeDrafts[pid]["content"] == baseDraft && HasId(desk, "TeachingOutcomeCreateProposal"), 8000, "base draft auto-saved before review");
            var editsText = string.Join("\n", new[]
            {
                "replace|0|段落一：复习函数概念|段落一：复习函数概念与坐标系",
                "insert|0||插入：图像平移的小练习",
                "delete|2|段落三：分析斜率与截距|",
                "replace|3|段落四：求解析式例题|段落四：待定系数法求解析式例题（含变式）",
            });
            Edits().Text = editsText;
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 8000, "whole-draft preview shown before applying");
            Assert(server.OutcomeProposals.Count == 1 && (string?)server.OutcomeProposals[0]["status"] == "preview", "preview is created in preview state only");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseDraft, "preview alone does not change the draft");
            var firstEdits = (List<Dictionary<string, object?>>)server.OutcomeProposals[0]["edits"]!;
            Assert((string?)server.OutcomeProposals[0]["mode"] == "whole" && firstEdits.Count == 4, "four edits form a whole-draft proposal");
            var editIds = firstEdits.Select(e => (string)e["id"]!).ToList();
            Assert(editIds.SequenceEqual(new[] { "e1", "e2", "e3", "e4" }), $"each edit carries a stable id: {string.Join(",", editIds)}");
            var previewText = Need<TextBox>("TeachingOutcomeMergePreview").Text ?? "";
            Assert(previewText.Contains("段落一：复习函数概念与坐标系") && previewText.Contains("待定系数法求解析式例题（含变式）"), $"merge preview shows accepted replacements: {previewText}");
            Assert(!previewText.Contains("段落三：分析斜率与截距") && previewText.Contains("段落二：画出一次函数图像") && previewText.Contains("段落五：课堂小结与作业"),
                $"merge preview drops the deleted paragraph and keeps the untouched ones: {previewText}");
            Assert(previewText.IndexOf("段落一：复习函数概念与坐标系", StringComparison.Ordinal) < previewText.IndexOf("插入：图像平移的小练习", StringComparison.Ordinal)
                && previewText.IndexOf("插入：图像平移的小练习", StringComparison.Ordinal) < previewText.IndexOf("段落二：画出一次函数图像", StringComparison.Ordinal),
                $"insert lands right after the chosen paragraph: {previewText}");

            // 先忽略删除项（取消勾选），再接受其余三条
            var ignoreBox = Need<CheckBox>("TeachingOutcomeAccept_" + editIds[2]);
            ignoreBox.IsChecked = false;
            Pump(60);
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[0]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "selected edits applied and undo offered");
            var expectedPartial = string.Join("\n", new[]
            {
                "段落一：复习函数概念与坐标系",
                "插入：图像平移的小练习",
                "段落二：画出一次函数图像",
                "段落三：分析斜率与截距",
                "段落四：待定系数法求解析式例题（含变式）",
                "段落五：课堂小结与作业",
            });
            var afterPartial = (string?)server.OutcomeDrafts[pid]["content"] ?? "";
            Assert(afterPartial == expectedPartial, $"partial apply keeps the ignored paragraph original:\n{afterPartial}");
            Assert(DraftText() == expectedPartial, "editor shows the partially applied draft");
            Assert(((List<string>)server.OutcomeProposals[0]["appliedIds"]!).Count == 3 && ((List<string>)server.OutcomeProposals[0]["ignoredIds"]!).SequenceEqual(new[] { "e3" }),
                "report records three accepted edits and one ignored edit");
            Assert(desk.OutcomeMessage.Contains("忽略 1 项") && desk.OutcomeMessage.Contains("尚未形成新版"),
                $"apply message states ignored count and that no version was formed: {desk.OutcomeMessage}");
            Assert(server.OutcomeVersions.Count == countBefore, "applying a proposal does not form a formal version");
            var draftStatusText = AllVisual<TextBlock>(desk).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "TeachingOutcomeDraftStatus")?.Text ?? "";
            Assert(draftStatusText.Contains("当前正式版本数 " + countBefore), $"draft status reports the version count after apply: {draftStatusText}");

            // 整批撤销：恢复为应用前内容，之前的手改（baseDraft）保留，采用不变
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[0]["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "undo restores the draft");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseDraft, "undo restores the pre-apply draft content");
            Assert(DraftText() == baseDraft, "editor shows the restored draft after undo");
            Assert(Equals(v2["adopted"], true) && server.OutcomeVersions.Count == countBefore, "undoing changes no version and keeps adoption");

            // ---------------- 6C：局部单条建议、全部接受
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(() => !HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal"), 4000, "closed preview returns to the edit box");
            Edits().Text = "replace|4|段落五：课堂小结与作业|段落五：课堂小结、分层作业与预习任务";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeAcceptAll") && !desk.OutcomeBusy, 8000, "local proposal preview shown");
            Assert(server.OutcomeProposals.Count == 2 && (string?)server.OutcomeProposals[1]["mode"] == "local", "single edit is a local proposal");
            Assert(((List<Dictionary<string, object?>>)server.OutcomeProposals[1]["edits"]!).Count == 1, "local proposal carries one edit");
            ClickId(desk, "TeachingOutcomeAcceptAll");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[1]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "accept-all applied");
            var afterAll = (string?)server.OutcomeDrafts[pid]["content"] ?? "";
            Assert(afterAll == string.Join("\n", new[]
            {
                "段落一：复习函数概念",
                "段落二：画出一次函数图像",
                "段落三：分析斜率与截距",
                "段落四：求解析式例题",
                "段落五：课堂小结、分层作业与预习任务",
            }), $"accept-all applies the single local replacement only:\n{afterAll}");
            Assert(DraftText() == afterAll, "editor shows the fully accepted draft");

            // ---------------- 6C：预览后手改草稿 → 应用被拒，手改保留；取消预览不改变草稿
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(() => !HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal"), 4000, "applied preview closed");
            Edits().Text = "replace|0|段落一：复习函数概念|段落一：被拒绝的替换";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && !desk.OutcomeBusy, 8000, "third preview shown");
            Assert(server.OutcomeProposals.Count == 3 && (string?)server.OutcomeProposals[2]["status"] == "preview", "third proposal waits in preview");
            var manualAfterPreview = afterAll + "\n预览后手改：新增易错提醒";
            Draft().Text = manualAfterPreview;
            Idle(() => (string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview, 8000, "manual edit after preview auto-saved");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("草稿在预览后已被手动修改"), 8000, "stale preview is rejected");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview, "rejected apply does not touch the manual draft");
            Assert(DraftText() == manualAfterPreview, "manual text remains in the editor after the rejected apply");
            Assert((string?)server.OutcomeProposals[2]["status"] == "preview", "rejected preview stays open for cancellation");
            Assert(desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal), $"conflict is reported as a failed action: {desk.OutcomeMessage}");
            ClickId(desk, "TeachingOutcomeCancelProposal");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[2]["status"] == "cancelled" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "preview cancelled");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview && DraftText() == manualAfterPreview, "cancelling a preview leaves the manual draft unchanged");
            Assert(server.OutcomeVersions.Count == countBefore && Equals(v2["adopted"], true), "review actions never changed the formal versions or adoption");

            // ---------------- 6C：AI 提出修改建议（走应用原有 AI 任务链路 /jobs，假模型；只生成差异预览，不直接写草稿）
            var jobsBeforeAi = server.JobPosts.Count;
            var proposalsBeforeAi = server.OutcomeProposals.Count;
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "把课堂小结那段写得更具体，并补一条用待定系数法解变式题的提醒";
            Pump(80);
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 12000, "AI-suggested edits become a diff preview");
            Assert(server.JobPosts.Count == jobsBeforeAi + 1 && server.JobPosts[^1].Mode == "lesson", "AI outcome suggestion goes through the app AI job pipeline (mode=lesson)");
            var aiPrompt = server.JobPosts[^1].Prompt;
            Assert(aiPrompt.Contains("成果修改建议") && aiPrompt.Contains("把课堂小结那段写得更具体"), "AI prompt carries the teacher's change request");
            Assert(aiPrompt.Contains("[0] 段落一：复习函数概念") && aiPrompt.Contains("[5] 预览后手改：新增易错提醒"), $"AI prompt carries the current draft paragraphs: {aiPrompt}");
            Assert(!aiPrompt.Contains("通用学情") && !aiPrompt.Contains("本次只讲例题") && !aiPrompt.Contains("模板新背景") && !aiPrompt.Contains("已确认进度"), "AI prompt sends only the draft, request and subject/grade labels—not learner profile, preferences, template or teaching progress");
            Assert(server.OutcomeProposals.Count == proposalsBeforeAi + 1 && (string?)server.OutcomeProposals[^1]["status"] == "preview", "AI edits only form a preview; the draft is untouched before teacher review");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview, "AI suggestion does not change the draft before confirmation");
            var aiEdits = (List<Dictionary<string, object?>>)server.OutcomeProposals[^1]["edits"]!;
            Assert(aiEdits.Count == 2 && (string?)aiEdits[0]["op"] == "replace" && (int)aiEdits[0]["index"]! == 4 && (string?)aiEdits[1]["op"] == "insert" && (int)aiEdits[1]["index"]! == 3,
                $"only well-anchored AI edits are kept; the bogus anchor is dropped: {aiEdits.Count}");
            Assert(desk.OutcomeMessage.Contains("AI 已提出") && desk.OutcomeMessage.Contains("尚未改变"), $"UI reports AI suggestions awaiting review: {desk.OutcomeMessage}");
            Assert(Edits().Text.Contains("replace|4|段落五：课堂小结、分层作业与预习任务|段落五：课堂小结（含易错提醒）、分层作业与预习任务") && Edits().Text.Contains("insert|3||插入：用待定系数法解一道变式题"), $"AI edits are shown as editable suggestion lines: {Edits().Text}");
            var aiEditIds = aiEdits.Select(e => (string)e["id"]!).ToList();
            Need<CheckBox>("TeachingOutcomeAccept_" + aiEditIds[1]).IsChecked = false; // 忽略 AI 插入项，只接受替换
            Pump(60);
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "AI suggestion applied selectively");
            var expectedAfterAi = string.Join("\n", new[]
            {
                "段落一：复习函数概念",
                "段落二：画出一次函数图像",
                "段落三：分析斜率与截距",
                "段落四：求解析式例题",
                "段落五：课堂小结（含易错提醒）、分层作业与预习任务",
                "预览后手改：新增易错提醒",
            });
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedAfterAi, $"AI replacement accepted, AI insert ignored, untouched paragraphs kept:\n{server.OutcomeDrafts[pid]["content"]}");
            Assert(DraftText() == expectedAfterAi, "editor shows the draft after applying the accepted AI suggestion");
            Assert(((List<string>)server.OutcomeProposals[^1]["ignoredIds"]!).Count == 1 && server.OutcomeVersions.Count == countBefore, "ignored AI edit is recorded and no version was formed");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "undone", 8000, "undoing the AI suggestion restores the pre-apply draft");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview && DraftText() == manualAfterPreview, "undo restores the draft that existed before the AI suggestion was applied");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(() => !HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal"), 4000, "AI preview dismissed");

            // AI 返回无法解析的内容：不猜测、不生成预览、不改草稿
            server.OutcomeAiGarbage = true;
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "再把作业减少一点";
            Pump(80);
            var proposalsBeforeBadAi = server.OutcomeProposals.Count;
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("AI 未能给出可用的修改建议"), 12000, "unparseable AI reply is reported without guessing");
            Assert(server.OutcomeProposals.Count == proposalsBeforeBadAi && (string?)server.OutcomeDrafts[pid]["content"] == manualAfterPreview, "unparseable AI reply creates no proposal and changes no draft");
            Assert(!HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal"), "unparseable AI reply shows no diff preview");
            server.OutcomeAiGarbage = false;

            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "outcome overlay closes back to the workbench");
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "closing the overlay returns to the original workbench");

            Console.WriteLine($"      [6A-C] versions={server.OutcomeVersions.Count} proposals={server.OutcomeProposals.Count} draftPuts={server.OutcomeDraftPuts} adopted={(string?)v2["id"]}");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
