using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 6C 专项：基于同一成果草稿的修改审阅（WPF 原工作台 + 隔离假服务）。
// 覆盖：四处增删改的逐项勾选/合并预览变化、先忽略一处再接受其余、全部接受、全部忽略、取消预览、
// 重复接受幂等、建议重叠拒绝、预览后手改原段被拒且保留手改、同文第二处只改第二处、
// 局部选段 AI 替换/插入（保留原段、不夹带解释）、等待 AI 回复期间手改/切同名课题迟到结果丢弃、撤销并重开。
internal static partial class Program
{
    private static void TeachingOutcomeEditChecks()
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
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; msg=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            TextBox Edits() => Need<TextBox>("TeachingOutcomeEditsInput");
            TextBox AiReq() => Need<TextBox>("TeachingOutcomeAiRequest");
            string DraftText() => Draft().Text ?? "";
            string Preview() => Need<TextBox>("TeachingOutcomeMergePreview").Text ?? "";
            int LessonCount(string pid) => server.OutcomeVersions.Count(v => (string?)v["kind"] == "lesson" && (string?)v["projectId"] == pid);
            int ProposalCount(string pid) => server.OutcomeProposals.Count(p => (string?)p["projectId"] == pid);
            var Dismissed = (Func<bool>)(() => !HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal") && !desk.OutcomeBusy);

            // ---------------- 建课题、写五段草稿并手动确认第 1 版后采用（后续审阅都不改变它）
            ClickButton(desk.NewProjectButton);
            Pump(100);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：基础较弱";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(220);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "outcome overlay loads");
            var pid = desk.OutcomeRound2Id;
            var projectA = GetField(desk, "current") ?? throw new Exception("missing current project");
            var idA = (string)GetProp(projectA, "Id")!;

            const string p0 = "段落一：复习函数概念";
            const string p1 = "段落二：画出一次函数图像";
            const string p2 = "段落三：分析斜率与截距";
            const string p3 = "段落四：求解析式例题";
            const string p4 = "段落五：课堂小结与作业";
            var baseFive = string.Join("\n", p0, p1, p2, p3, p4);
            Draft().Text = baseFive;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d0) && (string?)d0["content"] == baseFive && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "base five-paragraph draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount(pid) == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "first formal version formed");
            var v1 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson");
            var v1id = (string?)v1["id"] ?? "";
            WaitUntil(() => HasId(desk, "TeachingOutcomeAdopt_" + v1id), 8000, "version offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v1id);
            Idle(() => Equals(v1["adopted"], true) && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "first version adopted");
            Assert((string?)v1["content"] == baseFive && LessonCount(pid) == 1, "adopted original is the five-paragraph base draft");

            // ---------------- 6C：整篇四处（改、增、删、改）差异预览；合并预览随勾选实时变化
            var lines = new[]
            {
                "replace|0|" + p0 + "|段落一：复习函数概念与坐标系",
                "insert|0||插入：图像平移的小练习",
                "delete|2|" + p2 + "|",
                "replace|3|" + p3 + "|段落四：待定系数法求解析式例题（含变式）",
            };
            Edits().Text = string.Join("\n", lines);
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 8000, "whole-draft diff preview shown before applying");
            Assert(ProposalCount(pid) == 1 && (string?)server.OutcomeProposals[0]["status"] == "preview" && (string?)server.OutcomeProposals[0]["mode"] == "whole",
                "four edits form a preview whole-draft proposal only");
            var edits = (List<Dictionary<string, object?>>)server.OutcomeProposals[0]["edits"]!;
            Assert(edits.Count == 4 && edits.Select(e => (string)e["op"]!).SequenceEqual(new[] { "replace", "insert", "delete", "replace" }),
                "the proposal contains four add/delete/modify edits in order");
            var ids = edits.Select(e => (string)e["id"]!).ToList();
            var expectedAll = string.Join("\n", "段落一：复习函数概念与坐标系", "插入：图像平移的小练习", p1,
                "段落四：待定系数法求解析式例题（含变式）", p4);
            Assert(Preview() == expectedAll, $"merge preview with all four accepted equals the expected merged draft: {Preview()}");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseFive && LessonCount(pid) == 1 && Equals(v1["adopted"], true),
                "preview alone changes neither the stored draft nor versions/adoption");

            Need<CheckBox>("TeachingOutcomeAccept_" + ids[2]).IsChecked = false;
            Pump(80);
            var expectedPartial = string.Join("\n", "段落一：复习函数概念与坐标系", "插入：图像平移的小练习", p1, p2,
                "段落四：待定系数法求解析式例题（含变式）", p4);
            Assert(Preview() == expectedPartial, $"unchecking the delete restores its original paragraph in the preview: {Preview()}");
            Need<CheckBox>("TeachingOutcomeAccept_" + ids[1]).IsChecked = false;
            Pump(80);
            Assert(!Preview().Contains("插入：图像平移的小练习", StringComparison.Ordinal) && Preview().Contains(p2, StringComparison.Ordinal),
                "unchecking the insert removes it from the preview too");
            Need<CheckBox>("TeachingOutcomeAccept_" + ids[1]).IsChecked = true;
            Need<CheckBox>("TeachingOutcomeAccept_" + ids[2]).IsChecked = true;
            Pump(80);
            Assert(Preview() == expectedAll, "re-checking returns the preview to the full merged result");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseFive, "toggling checkboxes never writes the draft");
            Need<CheckBox>("TeachingOutcomeAccept_" + ids[2]).IsChecked = false;
            Pump(80);
            Assert(Preview() == expectedPartial, "the confirmed partial preview equals the expected partial draft");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[0]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "selected edits applied and undo offered");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedPartial && DraftText() == expectedPartial,
                "partial apply matches the confirmed preview exactly; the ignored paragraph stays original");
            Assert(((List<string>)server.OutcomeProposals[0]["appliedIds"]!).SequenceEqual(new[] { ids[0], ids[1], ids[3] })
                && ((List<string>)server.OutcomeProposals[0]["ignoredIds"]!).SequenceEqual(new[] { ids[2] }),
                "applied/ignored ids are recorded as chosen");
            Assert(desk.OutcomeMessage.Contains("已应用 3 项") && desk.OutcomeMessage.Contains("忽略 1 项") && desk.OutcomeMessage.Contains("尚未形成新版"),
                $"apply message reports counts and that no version was formed: {desk.OutcomeMessage}");
            Assert(LessonCount(pid) == 1 && Equals(v1["adopted"], true) && (string?)v1["content"] == baseFive,
                "applying review edits does not form versions or change adoption");

            // 撤销并重开草稿：恢复原草稿，采用与版本不变
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[0]["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "undo restores the pre-apply draft");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseFive && DraftText() == baseFive && LessonCount(pid) == 1,
                "undo restores the original draft and keeps versions/adoption");
            Assert(AllVisual<TextBlock>(desk).Any(t => AutomationProperties.GetAutomationId(t) == "TeachingOutcomeProposalHead" && (t.Text ?? "").Contains("已撤销")),
                "proposal head reports the undo");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "undone preview dismissed");
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "outcome overlay closes");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && desk.OutcomeRound2Id == pid, 10000, "outcome overlay reopens");
            Assert(DraftText() == baseFive && LessonCount(pid) == 1 && Equals(v1["adopted"], true),
                "reopening the draft after undo keeps the restored text and the adopted original");

            // ---------------- 先做一次老师手改（此前手改），整篇四处全部接受 + 重复接受仅一次 + 撤销保留此前手改
            const string manualLine = "老师手改：审阅前的提醒";
            var baseWithManual = baseFive + "\n" + manualLine;
            Draft().Text = baseWithManual;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var dm) && (string?)dm["content"] == baseWithManual && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "manual line auto-saved before the next review");
            Edits().Text = string.Join("\n", lines);
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 8000, "second four-edit preview shown");
            Assert(Preview() == expectedAll + "\n" + manualLine, "the preview of all four edits keeps the teacher's earlier manual line");
            Assert(ProposalCount(pid) == 2 && (string?)server.OutcomeProposals[1]["status"] == "preview", "second proposal waits in preview");
            var propAll = server.OutcomeProposals[1];
            var acceptAllButton = Need<Button>("TeachingOutcomeAcceptAll");
            ClickButton(acceptAllButton);
            ClickButton(acceptAllButton); // 第二次落在忙碌期间，必须被忽略
            Idle(() => !desk.OutcomeBusy && (string?)propAll["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "accept-all applied once from a double click");
            var expectedAllWithManual = expectedAll + "\n" + manualLine;
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedAllWithManual && DraftText() == expectedAllWithManual,
                "accept-all applies insert/delete/replace and keeps the earlier manual line");
            Assert(((List<string>)propAll["appliedIds"]!).Count == 4 && ((List<string>)propAll["ignoredIds"]!).Count == 0,
                "all four edits recorded as applied");
            Assert(LessonCount(pid) == 1 && Equals(v1["adopted"], true) && DraftText() == expectedAllWithManual,
                "accept-all forms no new version and keeps the adopted original");
            // 再次触发同一“全部接受”（旧按钮对象仍指向该建议）：服务端返回已应用，草稿/版本不变
            ClickButton(acceptAllButton);
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("该修改已应用过，未重复应用"), 8000, "repeating accept-all is idempotent");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedAllWithManual && DraftText() == expectedAllWithManual
                && LessonCount(pid) == 1 && Equals(v1["adopted"], true),
                "repeat accept-all leaves the applied draft byte-identical, adds no version and keeps adoption");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)propAll["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "undo after all-accept restores the pre-apply draft");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseWithManual && DraftText() == baseWithManual,
                "undo restores the draft including the earlier manual line");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "undone all-accept preview dismissed");

            // ---------------- 全部忽略：草稿原文保留，状态 ignored
            Edits().Text = "replace|4|" + p4 + "|段落五：课堂小结（含作业清单）";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeIgnoreAll") && HasId(desk, "TeachingOutcomeApplySelected"), 8000, "proposal shown for all-ignore");
            var ignoreIdx = server.OutcomeProposals.Count - 1;
            ClickId(desk, "TeachingOutcomeIgnoreAll");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[ignoreIdx]["status"] == "ignored" && desk.OutcomeMessage.Contains("已忽略全部建议"), 8000, "all-ignore recorded");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseWithManual && DraftText() == baseWithManual
                && LessonCount(pid) == 1 && Equals(v1["adopted"], true), "ignoring every suggestion leaves the draft and adopted version unchanged");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "ignored preview dismissed");

            // ---------------- 取消预览：无改动
            Edits().Text = "replace|4|" + p4 + "|段落五：课堂小结（含作业清单）";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeCancelProposal") && HasId(desk, "TeachingOutcomeApplySelected"), 8000, "proposal shown for cancellation");
            var cancelIdx = server.OutcomeProposals.Count - 1;
            ClickId(desk, "TeachingOutcomeCancelProposal");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[cancelIdx]["status"] == "cancelled" && desk.OutcomeMessage.Contains("已取消预览"), 8000, "preview cancelled without change");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseWithManual && DraftText() == baseWithManual && LessonCount(pid) == 1,
                "cancelling a preview leaves draft and versions unchanged");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "cancelled preview dismissed");

            // ---------------- 建议位置重叠：服务端 409，拒绝整批，不生成预览、不改草稿
            var proposalsBeforeOverlap = server.OutcomeProposals.Count;
            Edits().Text = "replace|0|" + p0 + "|第一种改写\nreplace|0|" + p0 + "|第二种改写";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal) && desk.OutcomeMessage.Contains("重叠"), 8000, "overlapping suggestions are rejected by the service");
            Assert(server.OutcomeProposals.Count == proposalsBeforeOverlap && !HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeCreateProposal"),
                "overlapping suggestions create no proposal and no preview");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == baseWithManual && DraftText() == baseWithManual,
                "overlap rejection changes nothing in the draft");

            // ---------------- 预览后改写原段（审阅中手改）：应用被拒、手改保留、取消预览不改稿
            Edits().Text = "replace|0|" + p0 + "|段落一：被预览的改写";
            Pump(80);
            ClickId(desk, "TeachingOutcomeCreateProposal");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 8000, "preview shown before the manual re-edit");
            var conflictIdx = server.OutcomeProposals.Count - 1;
            var manualEdited = string.Join("\n", "段落一：老师手改后的导语（预览已过期）", p1, p2, p3, p4, manualLine);
            Draft().Text = manualEdited;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var dc) && (string?)dc["content"] == manualEdited, 8000, "manual re-edit of the anchored paragraph auto-saved");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal) && desk.OutcomeMessage.Contains("草稿在预览后已被手动修改"), 8000, "stale preview is rejected after the original paragraph was edited");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualEdited && DraftText() == manualEdited,
                "rejected stale preview preserves the manual edit");
            Assert((string?)server.OutcomeProposals[conflictIdx]["status"] == "preview", "rejected preview stays open until cancelled");
            ClickId(desk, "TeachingOutcomeCancelProposal");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[conflictIdx]["status"] == "cancelled", 8000, "stale preview cancelled");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualEdited && DraftText() == manualEdited && LessonCount(pid) == 1,
                "cancelling the stale preview keeps the manual text and versions");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "stale preview dismissed");

            // ---------------- 同文第二处：AI 发现同文两处时只改第 2 处（occurrence=2），第一处原文保留
            const string dup = "同文段落：用待定系数法求二次函数解析式。";
            var dupDraft = string.Join("\n", dup, "第二段：设解析式为一般式。", "第三段：回顾交点与对称轴。", dup, "第五段：完成课堂练习。");
            Draft().Text = dupDraft;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var dd) && (string?)dd["content"] == dupDraft && HasId(desk, "TeachingOutcomeAiRequest"), 8000, "duplicate-paragraph draft auto-saved");
            server.OutcomeAiOccurrence = true;
            AiReq().Text = "同一段原文出现了两次，只改写第二处，让它用交点式思路";
            Pump(80);
            var jobsBeforeOcc = server.JobPosts.Count;
            var proposalsBeforeOcc = server.OutcomeProposals.Count;
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 12000, "AI occurrence suggestion becomes a diff preview");
            Assert(server.JobPosts.Count == jobsBeforeOcc + 1 && server.JobPosts[^1].Mode == "lesson"
                && server.JobPosts[^1].Prompt.Contains("成果修改建议", StringComparison.Ordinal) && server.JobPosts[^1].Prompt.Contains(dup, StringComparison.Ordinal),
                "the occurrence suggestion uses the original AI job pipeline with the current draft");
            Assert(server.OutcomeProposals.Count == proposalsBeforeOcc + 1 && (string?)server.OutcomeProposals[^1]["status"] == "preview"
                && (string?)server.OutcomeProposals[^1]["mode"] == "local", "one occurrence edit forms a single-edit preview only");
            var occEdits = (List<Dictionary<string, object?>>)server.OutcomeProposals[^1]["edits"]!;
            Assert(occEdits.Count == 1 && (string?)occEdits[0]["op"] == "replace" && (int)occEdits[0]["index"]! == 3 && (int)occEdits[0]["occurrence"]! == 2,
                "the AI suggestion targets occurrence 2 at paragraph index 3");
            var expectedOcc = string.Join("\n", dup, "第二段：设解析式为一般式。", "第三段：回顾交点与对称轴。", "同文段落（第二处）：先设交点式，再代入已知点求解。", "第五段：完成课堂练习。");
            Assert(Preview() == expectedOcc, $"the merge preview replaces only the second identical paragraph:\n{Preview()}");
            Assert(Edits().Text.Contains("|2", StringComparison.Ordinal), $"the editable suggestion line records the occurrence: {Edits().Text}");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == dupDraft && DraftText() == dupDraft && LessonCount(pid) == 1,
                "the occurrence preview leaves the draft unchanged");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "occurrence-2 replacement applied");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedOcc && DraftText() == expectedOcc
                && expectedOcc.StartsWith(dup + "\n", StringComparison.Ordinal),
                "only the second identical paragraph is replaced; the first occurrence stays verbatim");
            Assert(LessonCount(pid) == 1 && Equals(v1["adopted"], true), "occurrence review does not change versions/adoption");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "occurrence review undone");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == dupDraft && DraftText() == dupDraft, "undo restores both identical paragraphs");
            server.OutcomeAiOccurrence = false;
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "occurrence preview dismissed");

            // ---------------- 局部选段 AI 替换：选中同文第二处，只改该段
            var selDraft = string.Join("\n", dup, "中间段：注意交点坐标的符号。", dup, "尾巴段：完成课堂练习。");
            Draft().Text = selDraft;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var ds) && (string?)ds["content"] == selDraft, 8000, "selection draft auto-saved");
            var dupStart = selDraft.LastIndexOf(dup, StringComparison.Ordinal);
            Assert(dupStart > 0, "the second identical paragraph starts later in the draft");
            var selBox = Draft();
            selBox.SelectionStart = dupStart + 2;
            selBox.SelectionLength = 6;
            Pump(80);
            Assert(Need<Button>("TeachingOutcomeReplaceSelection").IsEnabled && Need<Button>("TeachingOutcomeInsertAfterSelection").IsEnabled,
                "selecting text inside one paragraph enables the local AI replace/insert actions");
            Assert(Need<TextBlock>("TeachingOutcomeSelectionStatus").Text!.Contains("已选第3段", StringComparison.Ordinal),
                $"the selection status names the selected paragraph: {Need<TextBlock>("TeachingOutcomeSelectionStatus").Text}");
            AiReq().Text = "把这一段改写得更具体";
            Pump(80);
            var jobsBeforeSelReplace = server.JobPosts.Count;
            var proposalsBeforeSelReplace = server.OutcomeProposals.Count;
            ClickId(desk, "TeachingOutcomeReplaceSelection");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 12000, "local selection replace becomes a diff preview");
            Assert(server.JobPosts.Count == jobsBeforeSelReplace + 1 && server.JobPosts[^1].Prompt.Contains("【局部选段修改｜replace】", StringComparison.Ordinal)
                && server.JobPosts[^1].Prompt.Contains("目标段落下标：2", StringComparison.Ordinal) && server.JobPosts[^1].Prompt.Contains("把这一段改写得更具体", StringComparison.Ordinal),
                "the local replace uses the original AI pipeline and names the selected paragraph index and requirement");
            Assert(!server.JobPosts[^1].Prompt.Contains("通用学情", StringComparison.Ordinal), "the local AI prompt sends only draft, requirement and subject/grade labels");
            Assert(server.OutcomeProposals.Count == proposalsBeforeSelReplace + 1, "the local replace creates one preview");
            var selRepEdits = (List<Dictionary<string, object?>>)server.OutcomeProposals[^1]["edits"]!;
            Assert(selRepEdits.Count == 1 && (string?)selRepEdits[0]["op"] == "replace" && (int)selRepEdits[0]["index"]! == 2
                && (string?)selRepEdits[0]["find"] == dup && (string?)selRepEdits[0]["text"] == dup + "（AI局部改写）",
                "the selection replace suggestion is anchored at paragraph 2 with that paragraph's full text");
            var expectedSelReplace = string.Join("\n", dup, "中间段：注意交点坐标的符号。", dup + "（AI局部改写）", "尾巴段：完成课堂练习。");
            Assert(Preview() == expectedSelReplace, $"the local replace preview rewrites only the selected second paragraph: {Preview()}");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == selDraft, "local selection preview leaves the draft unchanged");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "local replace applied");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedSelReplace && DraftText() == expectedSelReplace
                && expectedSelReplace.StartsWith(dup + "\n", StringComparison.Ordinal),
                "the local replace changes only the selected second occurrence; the first occurrence and other paragraphs stay");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "local replace undone");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == selDraft && DraftText() == selDraft, "undo after local replace restores the draft");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "local replace preview dismissed");

            // ---------------- 局部选段 AI 插入：在选段下方插入新段，保留原段，不夹带 AI 解释
            var insertBox = Draft();
            insertBox.SelectionStart = selDraft.IndexOf("中间段", StringComparison.Ordinal) + 1;
            insertBox.SelectionLength = 4;
            Pump(80);
            Assert(Need<TextBlock>("TeachingOutcomeSelectionStatus").Text!.Contains("已选第2段", StringComparison.Ordinal),
                $"the selection status names the selected paragraph: {Need<TextBlock>("TeachingOutcomeSelectionStatus").Text}");
            AiReq().Text = "在选段下方补一条变式题提醒";
            Pump(80);
            var jobsBeforeSelInsert = server.JobPosts.Count;
            var proposalsBeforeSelInsert = server.OutcomeProposals.Count;
            ClickId(desk, "TeachingOutcomeInsertAfterSelection");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 12000, "local selection insert becomes a diff preview");
            Assert(server.JobPosts.Count == jobsBeforeSelInsert + 1 && server.JobPosts[^1].Prompt.Contains("【局部选段修改｜insert】", StringComparison.Ordinal)
                && server.JobPosts[^1].Prompt.Contains("目标段落下标：1", StringComparison.Ordinal), "the local insert uses the original AI pipeline and names the selected paragraph index");
            Assert(server.OutcomeProposals.Count == proposalsBeforeSelInsert + 1, "the local insert creates one preview");
            var selInsEdits = (List<Dictionary<string, object?>>)server.OutcomeProposals[^1]["edits"]!;
            Assert(selInsEdits.Count == 1 && (string?)selInsEdits[0]["op"] == "insert" && (int)selInsEdits[0]["index"]! == 1
                && (string?)selInsEdits[0]["text"] == "AI局部插入：用待定系数法解一道变式题",
                "the selection insert suggestion inserts right after paragraph 1 with only the new paragraph text");
            var expectedInsert = string.Join("\n", dup, "中间段：注意交点坐标的符号。", "AI局部插入：用待定系数法解一道变式题", dup, "尾巴段：完成课堂练习。");
            Assert(Preview() == expectedInsert, $"the local insert preview keeps the original paragraph and adds the new one below it: {Preview()}");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == selDraft, "local insert preview leaves the draft unchanged");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "applied" && HasId(desk, "TeachingOutcomeUndo"), 8000, "local insert applied");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == expectedInsert && DraftText() == expectedInsert,
                "the local insert keeps the original paragraph and adds exactly the AI new paragraph");
            var insertedLines = DraftText().Split('\n');
            Assert(insertedLines.Length == 5 && insertedLines[1] == "中间段：注意交点坐标的符号。" && insertedLines[2] == "AI局部插入：用待定系数法解一道变式题"
                && insertedLines[0] == dup && insertedLines[3] == dup && insertedLines[4] == "尾巴段：完成课堂练习。",
                $"the inserted paragraph lands right below the selected paragraph, original intact, no explanation text: {DraftText()}");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeProposals[^1]["status"] == "undone" && HasId(desk, "TeachingOutcomeDismissProposal"), 8000, "local insert undone");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == selDraft && DraftText() == selDraft, "undo after local insert restores the draft");
            ClickId(desk, "TeachingOutcomeDismissProposal");
            Idle(Dismissed, 4000, "local insert preview dismissed");

            // ---------------- 等待 AI 回复期间手改原段：迟到结果被丢弃，不生成预览、不覆盖手改
            var waitDraft = string.Join("\n", "等待草稿第一段：导入 15 分钟。", "等待草稿第二段：例题讲解。", "等待草稿第三段：课堂小结。");
            Draft().Text = waitDraft;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var dw0) && (string?)dw0["content"] == waitDraft, 8000, "waiting-scenario draft auto-saved");
            server.OutcomeAiHold = true;
            AiReq().Text = "把第一段导入时间缩短到 8 分钟";
            Pump(80);
            var jobsBeforeWait = server.JobPosts.Count;
            var proposalsBeforeWait = server.OutcomeProposals.Count;
            ClickId(desk, "TeachingOutcomeAiSuggest");
            WaitUntil(() => server.JobPosts.Count == jobsBeforeWait + 1 && desk.OutcomeAiPending, 8000, "the AI suggestion job is in flight");
            Pump(120);
            var waitJobId = server.LatestJob("chat")!.Id;
            var manualWhileWaiting = string.Join("\n", "等待草稿第一段：导入 8 分钟（老师手改）。", "等待草稿第二段：例题讲解。", "等待草稿第三段：课堂小结。");
            Draft().Text = manualWhileWaiting;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var dw) && (string?)dw["content"] == manualWhileWaiting, 8000, "manual edit during the AI wait auto-saves");
            server.Complete(waitJobId);
            WaitUntil(() => !desk.OutcomeAiPending && desk.OutcomeMessage.Contains("AI 结果返回时草稿已被修改"), 12000, "the late AI reply after a manual edit is discarded");
            Assert(server.OutcomeProposals.Count == proposalsBeforeWait && (string?)server.OutcomeDrafts[pid]["content"] == manualWhileWaiting && DraftText() == manualWhileWaiting,
                "the late AI reply creates no proposal and does not overwrite the manual edit");
            Assert(!HasId(desk, "TeachingOutcomeApplySelected") && LessonCount(pid) == 1 && Equals(v1["adopted"], true),
                "the discarded late reply forms no preview and changes no version/adoption");
            Assert(desk.OutcomeMessage.Contains("为避免覆盖手改") && desk.OutcomeMessage.Contains("未生成预览"),
                $"the discarded late reply is reported to the teacher: {desk.OutcomeMessage}");

            // ---------------- 等待 AI 回复期间切换同名课题：迟到结果不落到任何课题；切回原课题手改仍在
            var jobsBeforeSwitch = server.JobPosts.Count;
            var proposalsBeforeSwitch = server.OutcomeProposals.Count;
            AiReq().Text = "只调整第一段导入为 5 分钟";
            Pump(80);
            ClickId(desk, "TeachingOutcomeAiSuggest");
            WaitUntil(() => server.JobPosts.Count == jobsBeforeSwitch + 1 && desk.OutcomeAiPending, 8000, "the second held AI suggestion is in flight");
            Pump(120);
            var holdJobId = server.LatestJob("chat")!.Id;
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "overlay closes while the AI reply is pending");
            Assert(!desk.OutcomeAiPending, "closing the overlay cancels the pending suggestion token");
            ClickButton(desk.NewProjectButton);
            Pump(100);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：基础较弱";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(220);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && desk.OutcomeRound2Id.Length > 0 && desk.OutcomeRound2Id != pid, 10000, "the same-named second topic opens its own outcome overlay");
            var pidB = desk.OutcomeRound2Id;
            Assert(DraftText() == "" && !server.OutcomeDrafts.ContainsKey(pidB), "the same-named second topic has no draft from the first one");
            server.Complete(holdJobId);
            Pump(1000);
            Assert(server.OutcomeProposals.Count == proposalsBeforeSwitch && ProposalCount(pidB) == 0 && ProposalCount(pid) == proposalsBeforeWait,
                "the late AI reply creates no proposal in either topic");
            Assert((string?)server.OutcomeDrafts[pid]["content"] == manualWhileWaiting && !server.OutcomeDrafts.ContainsKey(pidB),
                "the first topic's manual draft is preserved and the second topic received nothing");
            Assert(DraftText() == "" && !HasId(desk, "TeachingOutcomeApplySelected") && !desk.OutcomeAiPending,
                "the second topic's overlay shows no draft or preview from the first topic's late reply");
            server.OutcomeAiHold = false;
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "second topic's overlay closes");
            var backA = desk.ProjectList.Items.Cast<object>().FirstOrDefault(p => (string?)GetProp(p, "Id") == idA)
                ?? throw new Exception("first topic is missing from the project list");
            desk.ProjectList.SelectedItem = backA;
            Pump(260);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => desk.OutcomeRound2Id == pid && HasId(desk, "TeachingOutcomeDraftBox"), 10000, "the first topic reopens after the topic switch");
            Assert(DraftText() == manualWhileWaiting && LessonCount(pid) == 1 && Equals(v1["adopted"], true) && (string?)v1["content"] == baseFive,
                "switching topics during the wait loses neither the manual edit nor the adopted version");
            Assert(!HasId(desk, "TeachingOutcomeApplySelected") && !desk.OutcomeAiPending, "no stray preview from the discarded AI reply appears after reopening");
            Console.WriteLine($"      [6C] proposals={server.OutcomeProposals.Count} lessons={LessonCount(pid)} jobs={server.JobPosts.Count} adopted=v1 occurrences=2 localSelection=replace+insert lateDiscarded=true sameNameIsolated=true");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
