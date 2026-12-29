using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Text.Json;
using FinEduApp;

namespace Round2Checks;

// 7A/7B/7C：真实 WPF 控件 + 隔离假服务；覆盖入口、手动操作、独立采用、冲突保护、本地资源与导出联动。
internal static partial class Program
{
    private static void ReuseCreateProject(TeachingDeskView desk, string title)
    {
        ClickButton(desk.NewProjectButton);
        Pump(100);
        desk.NewTopicBox.Text = title;
        desk.NewSubjectBox.Text = "数学";
        desk.NewGradeBox.Text = "八年级";
        desk.NewDurationBox.Text = "45 分钟";
        desk.NewLearnerBox.Text = "通用学情：七阶段隔离虚构学情";
        InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
        Pump(250);
    }

    private static void TeachingOutcomeAdaptChecks()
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
            const string C3 = "cls-fake-7a-seven-3", C4 = "cls-fake-7a-eight-3", C5 = "cls-fake-7a-nine-5";
            server.TeachClasses.Add(new() { ["id"] = C3, ["name"] = "三班", ["grade"] = "七年级", ["schoolYear"] = "2026", ["background"] = "七年级三班独立背景：仅基础例题" });
            server.TeachClasses.Add(new() { ["id"] = C4, ["name"] = "三班", ["grade"] = "八年级", ["schoolYear"] = "2026", ["background"] = "八年级三班独立背景：小组实验" });
            server.TeachClasses.Add(new() { ["id"] = C5, ["name"] = "五班", ["grade"] = "九年级", ["schoolYear"] = "2026", ["background"] = "九年级五班独立背景：精简小结" });
            server.TeachProgress[C3] = new() { new() { ["topic"] = "七年级已确认一次函数描点", ["state"] = "mastered" } };
            server.TeachProgress[C4] = new() { new() { ["topic"] = "八年级已确认函数图像变换", ["state"] = "mastered" } };
            server.TeachProgress[C5] = new() { new() { ["topic"] = "九年级已确认二次函数预习", ["state"] = "mastered" } };
            server.TeachPrefs.Add(new() { ["id"] = "pref-fake-3", ["status"] = "confirmed", ["scope"] = "class", ["scopeValue"] = C3, ["key"] = "例题呈现", ["value"] = "七年级三班仅图形直观" });
            server.TeachPrefs.Add(new() { ["id"] = "pref-fake-4", ["status"] = "confirmed", ["scope"] = "class", ["scopeValue"] = C4, ["key"] = "例题呈现", ["value"] = "八年级三班小组实验" });
            server.TeachPrefs.Add(new() { ["id"] = "pref-fake-5", ["status"] = "confirmed", ["scope"] = "class", ["scopeValue"] = C5, ["key"] = "例题呈现", ["value"] = "九年级五班精简复盘" });
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => !desk.OutcomeBusy && cond(), timeoutMs, what);
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; msg=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            ReuseCreateProject(desk, "一次函数图像 · 复用联验");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeAdaptGenerate") && HasId(desk, "TeachingOutcomeLibrarySearch"), 12000, "outcome overlay with 7A-7C sections opens");
            var pid = desk.OutcomeRound2Id;
            const string V1 = "共同例题：一次函数描点。\n通用讲解：k 决定直线倾斜方向。\n课堂小结：同桌互查描点结果。";
            const string V2 = "共同例题（新版）：用两点确定一条直线。\n通用讲解（新版）：k 与 b 对图像的影响。\n课堂小结（新版）：分层巩固与订正。";
            void SaveDraft(string text) { Draft().Text = text; Pump(80); Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && (string?)d["content"] == text, 8000, "draft saved"); }
            void ConfirmNew() { ClickId(desk, "TeachingOutcomeConfirmDraft"); Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && HasId(desk, "TeachingOutcomeAdaptGenerate"), 8000, "draft confirmed and overlay reloaded"); }
            SaveDraft(V1); ConfirmNew();
            var v1 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson" && (int)v["number"]! == 1);
            var v1id = (string?)v1["id"] ?? "";
            ClickId(desk, "TeachingOutcomeAdopt_" + v1id);
            Idle(() => server.OutcomeVersions.Any(v => (string?)v["id"] == v1id && v.GetValueOrDefault("adopted") is true) && HasId(desk, "TeachingOutcomeAdaptGenerate"), 8000, "general v1 adopted");
            SaveDraft(V2); ConfirmNew();
            var v2 = server.OutcomeVersions.First(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson" && (int)v["number"]! == 2 && ((string?)v["classId"] ?? "").Length == 0);
            var v2id = (string?)v2["id"] ?? "";
            Assert(server.OutcomeVersions.Any(v => (string?)v["id"] == v1id && v.GetValueOrDefault("adopted") is true), "confirming v2 candidate does not replace adopted general v1");
            // 选从第 1 版通用教案适配，按需逐班生成；每个动作只发起一个目标班请求。
            ClickId(desk, "TeachingOutcomeAdaptSource_" + v1id);
            Pump(100);
            Idle(() => HasId(desk, "TeachingOutcomeAdaptGenerate"), 8000, "general v1 selected as adaptation source");
            string Adapt(string cid, string expectedLabel, string expectedGrade, string ownBackground, string ownProgress, string ownPref, string request, string localText)
            {
                var combo = Need<ComboBox>("TeachingOutcomeAdaptClass");
                var item = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == cid)
                    ?? throw new Exception("真实班级档案选项缺失：" + cid + "；界面=" + string.Join("|", combo.Items.OfType<ComboBoxItem>().Select(i => i.Content)));
                Assert(((string?)item.Content) == expectedLabel, "dropdown displays distinguishable grade+name archive label: " + expectedLabel);
                combo.SelectedItem = item;
                Pump(80);
                Assert((string?)(combo.SelectedItem as ComboBoxItem)?.Tag == cid, "dropdown selects stable archive id rather than class name");
                Need<TextBox>("TeachingOutcomeAdaptRequest").Text = request;
                Pump(80);
                var jobsBefore = server.JobPosts.Count;
                var beforeCount = server.OutcomeAdaptWork.Count(w => (string?)w["classId"] == cid);
                ClickId(desk, "TeachingOutcomeAdaptGenerate");
                WaitUntil(() => server.OutcomeAdaptWork.Count(w => (string?)w["classId"] == cid) == beforeCount + 1 && server.JobPosts.Count == jobsBefore + 1 && !desk.OutcomeAdaptPending && !desk.OutcomeBusy, 12000, "AI adaptation creates one candidate for target class only");
                var work = server.OutcomeAdaptWork.First(w => (string?)w["classId"] == cid);
                var did = (string?)work["id"] ?? "";
                Assert(((string?)work["baseSourceVersionId"]) == v1id && ((string?)work["content"])!.Contains("模拟班级适配稿") && (string?)work["classId"] == cid, "adaptation records stable archive id, general source, and model-generated content");
                var prompt = server.JobPosts[^1].Prompt.Replace("\r\n", "\n");
                Assert(server.JobPosts[^1].Mode == "lesson" && prompt.Contains("【班级适配稿生成｜" + expectedLabel + "】") && prompt.Contains(V1) && prompt.Contains(request), "AI adaptation uses original lesson job with general source and teacher request");
                Assert(prompt.Contains(expectedGrade) && prompt.Contains(ownBackground) && prompt.Contains(ownProgress) && prompt.Contains(ownPref), "prompt includes only selected archive's grade/background/confirmed progress/preference");
                if (cid != C3) Assert(!prompt.Contains("七年级三班独立背景：仅基础例题") && !prompt.Contains("七年级已确认一次函数描点") && !prompt.Contains("七年级三班仅图形直观"), "prompt excludes the same-name seven-grade class archive while using eight-grade C4");
                if (cid != C4) Assert(!prompt.Contains("八年级三班独立背景：小组实验") && !prompt.Contains("八年级已确认函数图像变换") && !prompt.Contains("八年级三班小组实验"), "prompt excludes the same-name eight-grade class archive");
                if (cid != C5) Assert(!prompt.Contains("九年级五班独立背景：精简小结") && !prompt.Contains("九年级已确认二次函数预习") && !prompt.Contains("九年级五班精简复盘"), "prompt excludes other class C5 archive");
                Assert(!prompt.Contains("通用学情"), "prompt does not inject the project's broad learner background");
                var box = Need<TextBox>("TeachingOutcomeAdaptDraft_" + did);
                box.Text = localText;
                Pump(80);
                ClickId(desk, "TeachingOutcomeAdaptSave_" + did);
                Idle(() => (string?)work["content"] == localText && HasId(desk, "TeachingOutcomeAdaptConfirm_" + did), 8000, "class working draft saved independently");
                var oldVersion = (string?)work["adaptationVersionId"] ?? "";
                ClickId(desk, "TeachingOutcomeAdaptConfirm_" + did);
                Idle(() => (string?)work["adaptationVersionId"] != oldVersion && HasId(desk, "TeachingOutcomeAdaptGenerate"), 8000, "manual confirmation creates adaptation candidate");
                Assert(!server.OutcomeVersions.Any(v => (string?)v["id"] == work["adaptationVersionId"] && v.GetValueOrDefault("adopted") is true), "new adaptation candidate is not auto adopted");
                Assert(server.JobPosts.Count == jobsBefore + 1, "saving/confirming a local adaptation draft calls no model");
                return did;
            }
            var threeDid = Adapt(C3, "七年级 · 三班 · 2026", "七年级", "七年级三班独立背景：仅基础例题", "七年级已确认一次函数描点", "七年级三班仅图形直观", "七年级三班只调整例题坡度", V1);
            Assert(server.OutcomeAdaptWork.Count == 1 && !server.OutcomeAdaptWork.Any(w => (string?)w["classId"] is C4 or C5), "adapting only archive C3 does not create work/request for same-name-eight-grade or other class");
            var threeVid = (string?)server.OutcomeAdaptWork.First(w => (string?)w["id"] == threeDid)["adaptationVersionId"] ?? "";
            ClickId(desk, "TeachingOutcomeAdopt_" + threeVid);
            Idle(() => server.OutcomeVersions.Any(v => (string?)v["id"] == threeVid && v.GetValueOrDefault("adopted") is true) && HasId(desk, "TeachingOutcomeAdaptGenerate"), 8000, "三班 adaptation adopted independently");
            Assert(server.OutcomeVersions.Any(v => (string?)v["id"] == v1id && v.GetValueOrDefault("adopted") is true), "adopting 三班 adaptation leaves general v1 adopted");
            var fourDid = Adapt(C4, "八年级 · 三班 · 2026", "八年级", "八年级三班独立背景：小组实验", "八年级已确认函数图像变换", "八年级三班小组实验", "八年级三班增加小组实验", "共同例题：一次函数描点。\n四班改写：增加小组实验与说明。\n课堂小结：同桌互查描点结果。\n四班独立拓展：分层挑战题。");
            var fiveDid = Adapt(C5, "九年级 · 五班 · 2026", "九年级", "九年级五班独立背景：精简小结", "九年级已确认二次函数预习", "九年级五班精简复盘", "九年级五班精简课堂小结", "共同例题：一次函数描点。\n通用讲解：k 决定直线倾斜方向。");
            var jobsAtImpact = server.JobPosts.Count;
            var beforeThreeCandidate = server.OutcomeVersions.First(v => (string?)v["id"] == threeVid)["content"];
            // 选通用新版 v2，本地定位三/四/五班，无冲突才批量；同步不调用模型、不改采用正式版。
            ClickId(desk, "TeachingOutcomeAdaptSource_" + v2id);
            Idle(() => HasId(desk, "TeachingOutcomeAdaptTarget_" + threeDid) && server.AdaptImpactFor(v2id)["targets"] is List<Dictionary<string, object?>> ts && ts.Count == 3 && !desk.OutcomeBusy, 12000, "selecting updated general v2 locates three classes");
            Assert(server.JobPosts.Count == jobsAtImpact, "local impact comparison calls no model");
            var imp = server.AdaptImpactFor(v2id);
            var t3 = ((List<Dictionary<string, object?>>)imp["targets"]!).First(t => (string?)t["classId"] == C3);
            var t4 = ((List<Dictionary<string, object?>>)imp["targets"]!).First(t => (string?)t["classId"] == C4);
            var t5 = ((List<Dictionary<string, object?>>)imp["targets"]!).First(t => (string?)t["classId"] == C5);
            Assert((int)t3["conflicts"]! == 0 && (int)t4["conflicts"]! == 1 && (int)t5["conflicts"]! == 1, "same worked example: 三班 unmodified, 四班 rewritten conflict, 五班 deleted conflict");
            // 只选三班第一、三段，不选第二段；批量只写选中且无冲突工作稿。
            var threeWork = server.OutcomeAdaptWork.First(w => (string?)w["id"] == threeDid);
            var threeRev = (int)threeWork["revision"]!;
            var cb1 = Need<CheckBox>("TeachingOutcomeAdaptItem_" + threeDid + "_1");
            cb1.IsChecked = false;
            Pump(80);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + threeDid);
            Idle(() => (int)threeWork["revision"]! == threeRev + 1 && HasId(desk, "TeachingOutcomeAdaptTarget_" + threeDid), 10000, "selected safe paragraphs synchronized");
            var partialThree = "共同例题（新版）：用两点确定一条直线。\n通用讲解：k 决定直线倾斜方向。\n课堂小结（新版）：分层巩固与订正。";
            Assert((string?)threeWork["baseSourceVersionId"] == v1id, "partial sync does not mark class as fully based on new general");
            var threePart = server.AdaptImpactFor(v2id);
            var p3 = ((List<Dictionary<string, object?>>)threePart["targets"]!).First(t => (string?)t["classId"] == C3);
            Assert((int)p3["pending"]! == 1 && (int)p3["conflicts"]! == 0, "partial sync records pending paragraph separately");
            Assert((string?)server.OutcomeVersions.First(v => (string?)v["id"] == threeVid)["content"] == (string?)beforeThreeCandidate, "syncing never mutates adopted 三班 adaptation version");
            Assert((string?)server.OutcomeVersions.First(v => (string?)v["id"] == v1id)["content"] == V1 && (string?)server.OutcomeVersions.First(v => (string?)v["id"] == v2id)["content"] == V2, "general v1/v2 remain unchanged");
            Assert(server.JobPosts.Count == jobsAtImpact, "paragraph sync is local and calls no model");
            // 关闭重开（快照状态重载）后部分同步内容仍在。
            ClickId(desk, "TeachingOutcomeClose");
            Pump(120);
            server.TeachClasses.First(k => (string?)k["id"] == C5)["name"] = "五班（档案改名）";
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeAdaptTarget_" + threeDid) && !desk.OutcomeBusy, 12000, "reopen reloads persisted adaptation work and impact");
            Assert(Need<TextBlock>("TeachingOutcomeAdaptTarget_" + threeDid).Text.StartsWith("七年级 · 三班 · 2026", StringComparison.Ordinal)
                && Need<TextBlock>("TeachingOutcomeAdaptTarget_" + fourDid).Text.StartsWith("八年级 · 三班 · 2026", StringComparison.Ordinal),
                "reopen displays distinguishable grade+name for same-named archive classes");
            Assert(Need<TextBlock>("TeachingOutcomeAdaptTarget_" + fiveDid).Text.StartsWith("九年级 · 五班（档案改名） · 2026", StringComparison.Ordinal)
                && ((string?)server.OutcomeAdaptWork.First(w => (string?)w["id"] == fiveDid)["classId"]) == C5,
                "renaming the archive updates its display label while persisted adaptation stays bound to the same stable class id");
            Assert((Need<TextBox>("TeachingOutcomeAdaptDraft_" + threeDid).Text ?? "") == partialThree, "partially synced working draft remains after reopening overlay");
            var threeWorkReloaded = server.OutcomeAdaptWork.First(w => (string?)w["id"] == threeDid);
            var revAfterReopen = (int)threeWorkReloaded["revision"]!;
            // 再点一次：未选第二段（默认只选剩余安全段，先取消勾选），已完成的第一/三段不重复应用。
            var cbRemaining = Need<CheckBox>("TeachingOutcomeAdaptItem_" + threeDid + "_1");
            Assert(cbRemaining.IsChecked == true, "reopen selects only remaining safe paragraph");
            cbRemaining.IsChecked = false;
            Pump(80);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + threeDid);
            WaitUntil(() => !desk.OutcomeBusy && (int)threeWorkReloaded["revision"]! == revAfterReopen && Need<TextBlock>("TeachingOutcomeAdaptMessage").Text.Contains("无需重复同步"), 8000, "repeated confirmation of already-applied paragraph is a no-op");
            // 选择剩余第二段并同步，随后撤销这一次同步：工作稿回到部分同步状态，采用版本不变。
            Need<CheckBox>("TeachingOutcomeAdaptItem_" + threeDid + "_1").IsChecked = true;
            Pump(80);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + threeDid);
            Idle(() => (string?)threeWorkReloaded["baseSourceVersionId"] == v2id && HasId(desk, "TeachingOutcomeAdaptUndo_" + threeDid), 10000, "remaining safe paragraph completes sync");
            Assert((string?)threeWorkReloaded["content"] == V2, "full safe sync replaces only selected changed paragraphs");
            ClickId(desk, "TeachingOutcomeAdaptUndo_" + threeDid);
            Idle(() => (string?)threeWorkReloaded["content"] == partialThree && (string?)threeWorkReloaded["baseSourceVersionId"] == v1id, 10000, "undo restores draft and base but not adopted versions");
            Assert((string?)server.OutcomeVersions.First(v => (string?)v["id"] == threeVid)["content"] == (string?)beforeThreeCandidate && server.OutcomeVersions.First(v => (string?)v["id"] == v1id).GetValueOrDefault("adopted") is true, "undo leaves adopted adaptation/general untouched");
            // 重新定位后，先手改再点同步：客户端先保存本班手改，旧预览修订被服务端拒绝，不覆盖手改。
            Idle(() => HasId(desk, "TeachingOutcomeAdaptTarget_" + threeDid), 10000, "undo reloads impacted class");
            var staleBox = Need<TextBox>("TeachingOutcomeAdaptDraft_" + threeDid);
            var handEdit = partialThree + "\n三班老师预览后手改：保留。";
            staleBox.Text = handEdit;
            Pump(100);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + threeDid);
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal) && desk.OutcomeMessage.Contains("变化"), 10000, "stale sync after hand edit is rejected");
            Assert((string?)threeWorkReloaded["content"] == handEdit, "hand edit after preview is preserved on stale sync rejection");
            // 刷新定位后再完成剩余同步，验证四班/五班冲突不进入批量且可逐项确认。
            ClickId(desk, "TeachingOutcomeAdaptRefresh");
            Idle(() => HasId(desk, "TeachingOutcomeAdaptItem_" + fourDid + "_0") && !desk.OutcomeBusy, 10000, "refresh impact after manual edit");
            var fourWork = server.OutcomeAdaptWork.First(w => (string?)w["id"] == fourDid);
            var fiveWork = server.OutcomeAdaptWork.First(w => (string?)w["id"] == fiveDid);
            var fourBeforeLocal = "四班改写：增加小组实验与说明。";
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + fourDid);
            Idle(() => (string?)fourWork["content"] == "共同例题（新版）：用两点确定一条直线。\n四班改写：增加小组实验与说明。\n课堂小结（新版）：分层巩固与订正。\n四班独立拓展：分层挑战题。", 10000, "四班 batch updates only safe paragraphs and preserves local rewrite");
            Assert(((string?)fourWork["content"])!.Contains(fourBeforeLocal) && !server.OutcomeVersions.Any(v => (string?)v["id"] == (string?)fourWork["adaptationVersionId"] && v.GetValueOrDefault("adopted") is true), "四班 local rewrite preserved as conflict and its candidate stays unadopted");
            Assert(HasId(desk, "TeachingOutcomeAdaptOverride_" + fourDid + "_1"), "conflict paragraph offers individual confirmation");
            ClickId(desk, "TeachingOutcomeAdaptOverride_" + fourDid + "_1");
            Idle(() => ((string?)fourWork["content"])!.Contains("通用讲解（新版）：k 与 b 对图像的影响。") && !desk.OutcomeBusy, 10000, "explicit single conflict confirmation overwrites only that paragraph");
            Assert(((string?)fourWork["content"])!.EndsWith("四班独立拓展：分层挑战题。"), "四班 unchanged local extension remains after conflict resolution");
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + fiveDid);
            Idle(() => ((string?)fiveWork["content"]) == "共同例题（新版）：用两点确定一条直线。\n通用讲解（新版）：k 与 b 对图像的影响。" && !desk.OutcomeBusy, 10000, "五班 safe paragraphs sync while local deletion stays pending/conflict");
            Assert(((string?)fiveWork["baseSourceVersionId"]) == v1id && HasId(desk, "TeachingOutcomeAdaptOverride_" + fiveDid + "_2"), "五班 deletion is excluded from batch and remains individually reviewable");
            var fiveBeforeEdit = (string?)fiveWork["content"] ?? "";
            var fiveRev = (int)fiveWork["revision"]!;
            Need<TextBox>("TeachingOutcomeAdaptDraft_" + fiveDid).Text = fiveBeforeEdit + "\n五班手改：只保留在草稿。";
            Pump(100);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + fiveDid);
            WaitUntil(() => !desk.OutcomeBusy && (int)fiveWork["revision"]! == fiveRev + 1 && desk.OutcomeMessage.Contains("变化"), 10000, "manual edit invalidates old preview; no overwrite");
            var fiveAfterEdit = ((List<Dictionary<string, object?>>)server.AdaptImpactFor(v2id)["targets"]!).First(t => (string?)t["classId"] == C5);
            Assert(((string?)fiveWork["content"])!.Contains("五班手改：只保留在草稿。") && (int)fiveAfterEdit["pending"]! >= 1, "五班 hand edit preserved; unselected conflict and pending remain");
            Assert(server.OutcomeVersions.First(v => (string?)v["id"] == threeVid).GetValueOrDefault("adopted") is true
                && server.JobPosts.Count == jobsAtImpact, "all sync/undo/conflict checks changed no adopted candidates and issued no model request");
            Console.WriteLine($"      [7A] classes=3 adaptJobs=3 syncJobs=0 threeAdopted=true conflictsProtected=true undo=true staleEditProtected=true");
        }
        finally { DisposeShell(main); }
    }

    private static void TeachingOutcomeLibraryChecks()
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
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => !desk.OutcomeBusy && cond(), timeoutMs, what);
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; lib=[{GetField(desk, "reuseMessage")}] outcome=[{desk.OutcomeMessage}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            ReuseCreateProject(desk, "函数归档与跨年复用 · 虚构联验");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeLibrarySearch") && HasId(desk, "TeachingOutcomeExportClass"), 12000, "outcome overlay with 7B/7C sections opens");
            var pid = desk.OutcomeRound2Id;
            Idle(() => server.R2Log.Count(l => l.StartsWith("GET /round2/teaching/classes", StringComparison.Ordinal)) > 0, 8000, "archive class list loaded into overlay");
            const string V1 = "函数教案第一版：一次函数定义与描点求值。\n关键词甲。";
            const string V2 = "函数教案第二版归档正文：一次函数图像与待定系数法。\n关键词乙；待归档。";
            const string V3 = "仅收藏快捷入口不应保存的正文：关键词丁。\n第三版。";
            void SaveDraft(string text) { Draft().Text = text; Pump(80); Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && ((string?)d["content"] ?? "").Replace("\r\n", "\n") == text, 8000, "draft saved"); }
            void ConfirmNew() { ClickId(desk, "TeachingOutcomeConfirmDraft"); Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && HasId(desk, "TeachingOutcomeLibrarySearch"), 8000, "draft confirmed and overlay reloaded"); }
            SaveDraft(V1); ConfirmNew();
            SaveDraft(V2); ConfirmNew();
            SaveDraft(V3); ConfirmNew();
            string VersionId(int number) => (string?)server.OutcomeVersions.First(v => (string?)v["projectId"] == pid && (string?)v["kind"] == "lesson" && (int)v["number"]! == number && ((string?)v["classId"] ?? "").Length == 0)["id"] ?? "";
            var vid1 = VersionId(1); var vid2 = VersionId(2); var vid3 = VersionId(3);
            Assert(server.OutcomeLibraryItems.Count == 0, "creating/confirming versions never auto-favorites or auto-archives");
            var jobs = server.JobPosts.Count;
            // 收藏 v2（仅入口），再归档 v2（升级同一记录为独立快照，仍保留收藏标记）。
            ClickId(desk, "TeachingOutcomeFavorite_" + vid2);
            Idle(() => server.OutcomeLibraryItems.Any(i => (string?)i["sourceVersionId"] == vid2 && i.GetValueOrDefault("favorite") is true), 8000, "manual favorite creates shortcut only");
            var aid = (string?)server.OutcomeLibraryItems.First(i => (string?)i["sourceVersionId"] == vid2)["id"] ?? "";
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["content"]) == "", "favorite-only does not copy version body");
            Assert(HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && !HasId(desk, "TeachingOutcomeConfirmReuse_" + aid), "favorite-only is listed but has no archived reuse entry");
            ClickId(desk, "TeachingOutcomeArchive_" + vid2);
            Idle(() => server.OutcomeLibraryItems.Any(i => (string?)i["id"] == aid && i.GetValueOrDefault("archived") is true && i.GetValueOrDefault("favorite") is true), 8000, "archive upgrades same item to independent snapshot");
            Assert(server.OutcomeLibraryItems.Count(i => (string?)i["sourceVersionId"] == vid2) == 1, "favorite then archive deduplicates to one resource record");
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["content"] ?? "").Replace("\r\n", "\n") == V2, "archive saves full independent body snapshot");
            Assert(HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && HasId(desk, "TeachingOutcomePreviewReuse_" + aid) && HasId(desk, "TeachingOutcomeAiTags_" + aid), "archived item offers local preview/reuse and opt-in AI tags");
            // 仅收藏 v3：入口可列，但正文不外露/不入索引。
            ClickId(desk, "TeachingOutcomeFavorite_" + vid3);
            Idle(() => server.OutcomeLibraryItems.Any(i => (string?)i["sourceVersionId"] == vid3 && i.GetValueOrDefault("favorite") is true), 8000, "favorite-only v3 created");
            var fid = (string?)server.OutcomeLibraryItems.First(i => (string?)i["sourceVersionId"] == vid3)["id"] ?? "";
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == fid)["content"]) == "", "favorite-only v3 stores no body");
            Idle(() => HasId(desk, "TeachingOutcomeLibraryItem_" + fid) && !HasId(desk, "TeachingOutcomePreviewReuse_" + fid) && !HasId(desk, "TeachingOutcomeAiTags_" + fid), 8000, "favorite-only row has neither reuse preview nor AI classification button");
            Assert(server.OutcomeLibraryItems.Count == 2 && server.JobPosts.Count == jobs, "manual favorites/archive are local and call no model");
            // AI 分类仅显式归档触发；建议先填框，不自动写标签、不改正文，不把仅收藏条目送入提示词。
            var tagsBefore = string.Join(",", (string[])(server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["tags"] ?? Array.Empty<string>()));
            ClickId(desk, "TeachingOutcomeAiTags_" + aid);
            WaitUntil(() => !desk.OutcomeClassifyPending && server.JobPosts.Count == jobs + 1 && Need<TextBox>("TeachingOutcomeTags_" + aid).Text.Contains("待定系数法"), 12000, "AI classification suggestion filled into editable tag box only");
            var classifyPrompt = server.JobPosts[^1].Prompt;
            Assert(server.JobPosts[^1].Mode == "lesson" && classifyPrompt.Contains("【教学资源分类】") && classifyPrompt.Contains(V2), "AI classification explicitly sends archived body through original AI job pipeline");
            Assert(classifyPrompt.Contains("只输出 JSON") && !classifyPrompt.Contains("仅收藏快捷入口") && !classifyPrompt.Contains(V1) && !classifyPrompt.Contains("一次函数定义与描点求值"), "tag prompt includes selected archived item only, not favorite-only or other versions");
            Assert(string.Join(",", (string[])(server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["tags"] ?? Array.Empty<string>())) == tagsBefore, "AI tag suggestion is not auto-saved");
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["content"] ?? "").Replace("\r\n", "\n") == V2
                && ((string?)server.OutcomeVersions.First(v => (string?)v["id"] == vid2)["content"] ?? "").Replace("\r\n", "\n") == V2, "AI classification does not alter archive or source version body");
            var tagBox = Need<TextBox>("TeachingOutcomeTags_" + aid);
            tagBox.Text = "一次函数，待定系数法，自定义检索词";
            Pump(80);
            ClickId(desk, "TeachingOutcomeSaveTags_" + aid);
            Idle(() => ((string[])(server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["tags"] ?? Array.Empty<string>())).Contains("自定义检索词"), 8000, "teacher-edited tags saved locally");
            Assert(server.JobPosts.Count == jobs + 1, "saving tags makes no model request");
            // 本地检索含自改标签，且不调用模型；仅收藏不提供正文检索。
            var countBeforeSearch = server.OutcomeLibraryItems.Count;
            Need<TextBox>("TeachingOutcomeLibraryQuery").Text = "自定义检索词";
            Pump(80);
            ClickId(desk, "TeachingOutcomeLibrarySearch");
            WaitUntil(() => !desk.OutcomeBusy && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("本地检索", StringComparison.Ordinal) && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("完成", StringComparison.Ordinal), 8000, "local search by corrected tag completes");
            Assert(server.JobPosts.Count == jobs + 1 && server.OutcomeLibraryItems.Count == countBeforeSearch, "local tag search calls no model and mutates no records");
            Assert(HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && !HasId(desk, "TeachingOutcomeLibraryItem_" + fid), "tag search returns archived match and excludes favorite-only");
            Need<TextBox>("TeachingOutcomeLibraryQuery").Text = "关键词丁";
            Pump(80);
            ClickId(desk, "TeachingOutcomeLibrarySearch");
            WaitUntil(() => !desk.OutcomeBusy && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("关键词丁", StringComparison.Ordinal) && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("完成", StringComparison.Ordinal), 8000, "local search for favorite-only body completes");
            Assert(!HasId(desk, "TeachingOutcomeLibraryItem_" + fid) && !HasId(desk, "TeachingOutcomeLibraryItem_" + aid), "favorite-only body is not indexed/searchable and archive content has no accidental hit");
            Assert(server.JobPosts.Count == jobs + 1, "searches never issue a model request");
            ClickId(desk, "TeachingOutcomeLibraryClearSearch");
            Idle(() => HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && HasId(desk, "TeachingOutcomeLibraryItem_" + fid), 8000, "clearing local query restores both library entries");
            // 取消收藏：归档记录只去收藏标记保留正文；仅收藏入口删除记录，原成果版本仍在。
            ClickId(desk, "TeachingOutcomeUnfavorite_" + aid);
            Idle(() => server.OutcomeLibraryItems.Any(i => (string?)i["id"] == aid && i.GetValueOrDefault("favorite") is not true && i.GetValueOrDefault("archived") is true) && !desk.OutcomeBusy, 8000, "unfavorite archived keeps archive record");
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["content"] ?? "").Replace("\r\n", "\n") == V2 && HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && !HasId(desk, "TeachingOutcomeUnfavorite_" + aid), "archive body survives unfavorite with favorite marker removed");
            ClickId(desk, "TeachingOutcomeUnfavorite_" + fid);
            Idle(() => server.OutcomeLibraryItems.All(i => (string?)i["id"] != fid) && !desk.OutcomeBusy, 8000, "unfavorite-only removes resource record");
            Assert(server.OutcomeVersions.Count(v => (string?)v["id"] == vid3) == 1 && ((string?)server.OutcomeVersions.First(v => (string?)v["id"] == vid3)["content"] ?? "").Replace("\r\n", "\n") == V3, "unfavorite-only leaves original version intact");
            Assert(server.JobPosts.Count == jobs + 1, "unfavorite actions call no model");
            // 跨年复用先预览、可取消；确认后是独立新课题/未采用新版本，不继承班级背景或采用标记。
            ClickId(desk, "TeachingOutcomePreviewReuse_" + aid);
            WaitUntil(() => HasId(desk, "TeachingOutcomeReusePreview") && !desk.OutcomeBusy, 8000, "reuse preview opens with archived body");
            Assert((Need<TextBox>("TeachingOutcomeReusePreview").Text ?? "").Replace("\r\n", "\n") == V2 && VisualText(desk).Contains("不继承旧班背景") && VisualText(desk).Contains("请先核对正文中的姓名"), "reuse preview shows body plus privacy/context warning before confirmation");
            ClickId(desk, "TeachingOutcomeCancelReuse");
            Assert(!HasId(desk, "TeachingOutcomeReusePreview") && server.OutcomeReuseProjects.Count == 0 && server.OutcomeVersions.Count(v => (string?)v["source"] == "reuse") == 0, "cancel reuse creates neither project nor version");
            ClickId(desk, "TeachingOutcomePreviewReuse_" + aid);
            WaitUntil(() => HasId(desk, "TeachingOutcomeReuseTitle") && !desk.OutcomeBusy, 8000, "reuse preview reopened");
            var titleBox = Need<TextBox>("TeachingOutcomeReuseTitle");
            titleBox.Text = "跨年复用独立课题（虚构2027）";
            Pump(80);
            ClickId(desk, "TeachingOutcomeConfirmReuse_" + aid);
            Idle(() => server.OutcomeReuseProjects.Count == 1 && !HasId(desk, "TeachingOutcomeReusePreview"), 10000, "confirmed reuse creates independent project");
            var newProject = server.OutcomeReuseProjects[0];
            var newVersion = server.OutcomeVersions.First(v => (string?)v["projectId"] == (string?)newProject["id"] && (string?)v["source"] == "reuse");
            Assert(((string?)newProject["title"]) == "跨年复用独立课题（虚构2027）" && ((string?)newProject["classId"]) == "" && ((string?)newProject["background"]) == ""
                && newVersion.GetValueOrDefault("adopted") is false && ((string?)newVersion["classId"]) == "" && ((string?)newVersion["content"] ?? "").Replace("\r\n", "\n") == V2, "reused project/version are independent, unadopted, no class or background copied");
            Assert(server.JobPosts.Count == jobs + 1, "reuse preview/cancel/confirm are deterministic local operations with no model call");
            var copy = server.OutcomeLibraryItems.FirstOrDefault(i => (string?)i["reusedFrom"] == aid);
            Assert(copy != null && copy.GetValueOrDefault("archived") is true && (string?)copy["content"] == V2, "reuse creates editable archived copy in library");
            var copyId = (string?)copy!["id"] ?? "";
            Idle(() => HasId(desk, "TeachingOutcomeLibraryCopy_" + copyId), 8000, "reused copy editor visible after reload");
            var copyBox = Need<TextBox>("TeachingOutcomeLibraryCopy_" + copyId);
            copyBox.Text = "跨年复用副本已改正文：只修改副本，不影响归档原文。";
            Pump(80);
            ClickId(desk, "TeachingOutcomeLibrarySaveCopy_" + copyId);
            Idle(() => ((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == copyId)["content"]) == "跨年复用副本已改正文：只修改副本，不影响归档原文。" && !desk.OutcomeBusy, 8000, "copy edit saved locally");
            Assert(((string?)server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)["content"] ?? "").Replace("\r\n", "\n") == V2
                && ((string?)server.OutcomeVersions.First(v => (string?)v["id"] == (string?)newVersion["id"])["content"] ?? "").Replace("\r\n", "\n") == V2
                && server.OutcomeLibraryPuts == 1 && server.JobPosts.Count == jobs + 1, "editing copied archive changes neither original archive nor new version and makes no model call");
            // 原工作台真实删除课题：经确认后成果/草稿/适配工作稿移入回收站；仅收藏入口失效清理，独立归档保持原样，新复用课题保留。
            ClickId(desk, "TeachingOutcomeFavorite_" + vid1);
            Idle(() => server.OutcomeLibraryItems.Any(i => (string?)i["sourceVersionId"] == vid1 && i.GetValueOrDefault("favorite") is true), 8000, "favorite-only v1 created for deletion invalidation");
            var staleFavoriteId = (string?)server.OutcomeLibraryItems.First(i => (string?)i["sourceVersionId"] == vid1)["id"] ?? "";
            ClickId(desk, "TeachingOutcomeClose");
            Pump(200);
            var archiveBeforeDelete = JsonSerializer.Serialize(server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid));
            var dialogThread = AnswerDeleteDialog("移到回收站");
            var deleteButton = AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingDelete")
                ?? throw new Exception("original workbench TeachingDelete button missing");
            ClickButton(deleteButton);
            dialogThread.Join(8000);
            WaitUntil(() => !server.OutcomeVersions.Any(v => (string?)v["projectId"] == pid) && !server.OutcomeDrafts.ContainsKey(pid) && !server.OutcomeAdaptWork.Any(w => (string?)w["projectId"] == pid), 12000, "original workbench deletion cleans outcome versions, draft and adaptation work through real service route");
            Assert(server.OutcomeLibraryItems.All(i => (string?)i["id"] != staleFavoriteId) && server.OutcomeLibraryItems.All(i => (string?)i["sourceVersionId"] != vid1), "deleting original project removes favorite-only shortcut and local index");
            Assert(JsonSerializer.Serialize(server.OutcomeLibraryItems.First(i => (string?)i["id"] == aid)) == archiveBeforeDelete, "deleting original project leaves independent archive body, tags, flags and source link untouched");
            Assert(server.TrashItems.Any(i => i.SourceKind == "outcome_project" && i.SourceId == pid && i.ClientPayload is not null && i.Payload?.GetValueOrDefault("versions") is List<Dictionary<string, object?>> && i.Payload?.GetValueOrDefault("favoriteItems") is List<Dictionary<string, object?>>), "deleted project and desktop form enter the existing recycle bin with its snapshot");
            Assert(server.OutcomeLibraryItems.Any(i => (string?)i["id"] == copyId && i.GetValueOrDefault("archived") is true) && server.OutcomeReuseProjects.Count == 1 && server.JobPosts.Count == jobs + 1, "deletion preserves reused independent project/copy and issues no model request");
            Console.WriteLine($"      [7B] manualSnapshot=true favoriteOnlyNoBody=true aiExplicitOnce=true localSearchJobs=0 reuseIndependent=true originalIntact=true deleteCleansFavorite=true archivesPreserved=true");
        }
        finally { DisposeShell(main); }
    }

    private static void TeachingOutcomeExportChecks()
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
            const string C7 = "cls-fake-7c-seven-exp", C8 = "cls-fake-7c-eight-exp";
            server.TeachClasses.Add(new() { ["id"] = C7, ["name"] = "实验班", ["grade"] = "七年级", ["schoolYear"] = "2026", ["background"] = "七年级实验班独立背景" });
            server.TeachClasses.Add(new() { ["id"] = C8, ["name"] = "实验班", ["grade"] = "八年级", ["schoolYear"] = "2026", ["background"] = "八年级实验班独立背景" });
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => !desk.OutcomeBusy && cond(), timeoutMs, what);
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; export=[{GetField(desk, "outcomeExportMessage")}] outcome=[{desk.OutcomeMessage}] pending={desk.OutcomeCompanionPending} busy={desk.OutcomeBusy}");
            CheckBox Pick(string id) => Need<CheckBox>("TeachingOutcomeExportPick_" + id);
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            string ExportMsg() => Need<TextBlock>("TeachingOutcomeExportMessage").Text;
            ReuseCreateProject(desk, "一次函数配套 · 主动更新与导出联验");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass"), 12000, "outcome overlay opens");
            var pid = desk.OutcomeRound2Id;
            const string V1 = "第1版教案正文：仅供版本历史，不进入导出。";
            const string V2 = "第2版教案正文：一次函数与待定系数法旧讲法。";
            const string V3 = "第3版教案正文：一次函数图像与分层任务。\n第二段：课堂检测改为图形解释。";
            const string V4 = "第4版教案正文：一次函数图像与错例诊断。\n第二段：课堂检测加入错例辨析。";
            const string DRAFT = "未采用草稿：绝不应导出。";
            const string E1 = "旧练习正文：依据第2版教案的巩固题与配套变式。";
            void SaveDraft(string text) { Draft().Text = text; Pump(80); Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && ((string?)d["content"] ?? "").Replace("\r\n", "\n") == text, 8000, "draft saved"); }
            void ConfirmNew() { ClickId(desk, "TeachingOutcomeConfirmDraft"); Idle(() => HasId(desk, "TeachingOutcomeConfirmDraft") && HasId(desk, "TeachingOutcomeExportClass"), 8000, "draft confirmed and overlay reloaded"); }
            void Adopt(string vid) { ClickId(desk, "TeachingOutcomeAdopt_" + vid); Idle(() => server.OutcomeVersions.Any(v => (string?)v["id"] == vid && v.GetValueOrDefault("adopted") is true) && HasId(desk, "TeachingOutcomeExportClass"), 10000, "version adopted and overlay reloaded"); }
            string Vid(string kind, int number) => (string?)server.OutcomeVersions.First(v => (string?)v["projectId"] == pid && (string?)v["kind"] == kind && (int)v["number"]! == number && ((string?)v["classId"] ?? "").Length == 0)["id"] ?? "";
            SaveDraft(V1); ConfirmNew();
            SaveDraft(V2); ConfirmNew();
            var v2id = Vid("lesson", 2);
            Adopt(v2id);
            // 第一套配套成果已在真实工作台流程生成并采用，明确基于第2版教案。
            var e1 = server.OutcomeCreateVersion(pid, "exercise", "第一套配套练习", E1, "generated", true, "", "", "", v2id);
            var e1id = (string?)e1["id"] ?? "";
            server.OutcomeCreateVersion("prj-other-7c-isolated", "lesson", "其他课题", "其他课题绝密正文：不进入当前课题的组合导出。", "generated", true);
            Assert(((string?)e1["basedOnLessonVersionId"]) == v2id && (int)e1["basedOnLessonNumber"]! == 2 && e1.GetValueOrDefault("adopted") is true, "setup: first adopted exercise is explicitly based on lesson v2");
            // 重开：重启/重载后采用关系从持久层恢复；没有来源差异不误报。
            ClickId(desk, "TeachingOutcomeClose"); Pump(120);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeExportClass") && HasId(desk, "TeachingOutcomeDraftBox"), 12000, "reopen reloads adopted pair");
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice") && server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is true), "lesson v2 + exercise based on v2 shows no false paired-version notice after reload");
            var jobsBeforeV3 = server.JobPosts.Count;
            SaveDraft(V3); ConfirmNew();
            var v3id = Vid("lesson", 3);
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice") && server.JobPosts.Count == jobsBeforeV3, "generating a trial v3 candidate without adopting it does not replace v2 or raise a false notice");
            jobsBeforeV3 = server.JobPosts.Count;
            Adopt(v3id);
            Idle(() => HasId(desk, "TeachingOutcomeAdoptionNotice") && HasId(desk, "TeachingOutcomeUpdateCompanion_" + v3id), 10000, "adopting v3 raises local pairing notice with active-update action");
            var noticeText = Need<TextBlock>("TeachingOutcomeAdoptionNotice").Text;
            Assert(noticeText.Contains("轻提示") && noticeText.Contains("第3版") && noticeText.Contains("第2版") && noticeText.Contains("第一套配套练习") && noticeText.Contains("不阻断导出"), "notice identifies current lesson v3 and exercise still based on earlier v2");
            Assert(server.JobPosts.Count == jobsBeforeV3 && server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is true), "notice is local only and adoption leaves exercise adoption untouched");
            // 逐项勾选：默认不勾选；教师只勾教案/练习需要的项，绝不全项目自动打包。
            Assert(!Pick(v3id).IsChecked == true && !Pick(e1id).IsChecked == true, "default export checkboxes are unchecked for deliberate per-item selection");
            Assert(!HasId(desk, "TeachingOutcomeExportPick_" + v2id), "replaced old lesson v2 is not offered as an export candidate");
            var jobsBeforeExport = server.JobPosts.Count;
            Draft().Text = DRAFT; Pump(100);
            Pick(v3id).IsChecked = true; Pick(e1id).IsChecked = true; Pump(120);
            Assert(server.JobPosts.Count == jobsBeforeExport && server.OutcomeVersions.Any(v => (string?)v["id"] == v3id && v.GetValueOrDefault("adopted") is true), "selecting export items is local and does not change adoption");
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportMarkdown") && ExportMsg().Contains("预览已更新"), 10000, "explicit selection previews");
            var md1 = (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Replace("\r\n", "\n");
            Assert(md1.Contains(V3) && md1.Contains(E1), "preview Markdown includes selected adopted lesson v3 and paired exercise bodies");
            Assert(!md1.Contains(V2) && !md1.Contains(DRAFT) && !md1.Contains("其他课题绝密正文") && !md1.Contains("轻提示") && !md1.Contains("仍基于"), "preview body excludes old adopted lesson, unsaved draft, other project, notices and meta text");
            Assert(!HasId(desk, "TeachingOutcomeExportFallback_0") && Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("通用已采用") && Need<TextBlock>("TeachingOutcomeExportPreviewItem_1").Text.Contains("通用已采用"), "general scope preview explicitly labels general-adopted items and no fallback");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => server.OutcomeExports.Count == 1 && HasId(desk, "TeachingOutcomeExportSaveDocx") && HasId(desk, "TeachingOutcomeExportSaveMd"), 10000, "export record created with download actions");
            var ex1 = server.OutcomeExports[0];
            Assert(((List<Dictionary<string, object?>>)ex1["items"]!).Select(i => (string?)i["versionId"]).SequenceEqual(new[] { v3id, e1id }.OrderBy(x => x, StringComparer.Ordinal)), "created export contains only the two deliberately ticked adopted versions, not whole-project items");
            Assert((int)ex1.GetValueOrDefault("fallbackCount", -1)! == 0 && server.JobPosts.Count == jobsBeforeExport, "general export has no fallback marker and makes zero model requests");
            // 持久化失败保护：已有记录/采用清单/勾选不丢，页面仍可保存上次成功导出。
            server.OutcomeExportFail = true;
            ClickId(desk, "TeachingOutcomeExportCreate");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("模拟导出写入失败", StringComparison.Ordinal), 8000, "simulated export persistence failure is surfaced");
            Assert(server.OutcomeExports.Count == 1 && HasId(desk, "TeachingOutcomeExportSaveDocx") && Pick(v3id).IsChecked == true && Pick(e1id).IsChecked == true && HasId(desk, "TeachingOutcomeAdoptionNotice"), "failed export preserves previous document, selections, notice and adoptions");
            server.OutcomeExportFail = false;
            // 预览后手改草稿产生 v4（仍是候选），确认前选择不变。
            SaveDraft(V4); ConfirmNew();
            var v4id = Vid("lesson", 4);
            Assert(Pick(v3id).IsChecked == true && Pick(e1id).IsChecked == true && !HasId(desk, "TeachingOutcomeExportPick_" + v4id), "new unadopted v4 candidate is not offered; existing explicit picks are not auto changed");
            // 教师再采用 v4：旧 v3 不再 adopted；原勾选必须原样保留，不能自动改选 v4。
            Adopt(v4id);
            Assert(Pick(v3id).IsChecked == true && Pick(e1id).IsChecked == true && Pick(v4id).IsChecked == false, "post-preview adoption change leaves old tick intact and does not auto-tick replacement");
            Assert(VisualText(desk).Contains("已失效") && Pick(v3id).Foreground is System.Windows.Media.SolidColorBrush sbrush && sbrush.Color == System.Windows.Media.Color.FromRgb(0xB4, 0x3C, 0x3C), "invalid retained pick is explicitly marked as stale/out-of-scope without silent substitution");
            var staleMd = (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Replace("\r\n", "\n");
            ClickId(desk, "TeachingOutcomeExportPreview");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("操作未完成", StringComparison.Ordinal) && Pick(v3id).IsChecked == true && Pick(e1id).IsChecked == true && Pick(v4id).IsChecked == false, 10000, "stale preview rejected without auto-changing checked list");
            Assert(server.OutcomeExports.Count == 1 && (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Replace("\r\n", "\n") == staleMd && server.JobPosts.Count == jobsBeforeExport, "stale failure creates nothing, keeps preview and issues no model call");
            ClickId(desk, "TeachingOutcomeExportCreate");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("操作未完成", StringComparison.Ordinal), 8000, "stale create rejected");
            Assert(server.OutcomeExports.Count == 1 && Pick(v3id).IsChecked == true && Pick(v4id).IsChecked == false, "failed create does not auto swap old lesson pick for v4");
            // 教师手动取消旧项并勾选新版后，才可再次预览/创建。
            Pick(v3id).IsChecked = false; Pump(60); Pick(v4id).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => ExportMsg().Contains("预览已更新") && (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Contains(V4), 10000, "manual re-selection previews v4 with old exercise");
            Assert(!(Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Contains(V3) && !(Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Contains(V2), "manually reselected preview contains v4 only, no old lesson");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => server.OutcomeExports.Count == 2 && !desk.OutcomeBusy, 10000, "manually reselected v4 export created");
            var ex2 = server.OutcomeExports[1];
            Assert(((List<Dictionary<string, object?>>)ex2["items"]!).Select(i => (string?)i["versionId"]).SequenceEqual(new[] { v4id, e1id }.OrderBy(x => x, StringComparer.Ordinal)), "new export contains manually ticked v4 and retained exercise, not auto-substituted");
            Assert(server.JobPosts.Count == jobsBeforeExport, "all preview/create/stale/export operations issue no model request");
            // 班级范围：真实档案同名的七八年级可区分；没有本班采用版时只列明确通用回落，其他班采用稿不可选。
            var c8Lesson = server.OutcomeCreateVersion(pid, "lesson", "八年级专属适配教案", "其他班适配正文：八年级专属，不应进入七年级导出。", "adapt", true, "", C8, v4id);
            var c8id = (string?)c8Lesson["id"] ?? "";
            ClickId(desk, "TeachingOutcomeClose"); Pump(120);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeExportClass") && !desk.OutcomeBusy, 12000, "reopen loads archive classes including distinct same-name grades");
            var exportCombo = Need<ComboBox>("TeachingOutcomeExportClass");
            var c7Item = exportCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == C7) ?? throw new Exception("C7 real archive option missing");
            var c8Item = exportCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == C8) ?? throw new Exception("C8 real archive option missing");
            Assert(((string?)c7Item.Content) == "七年级 · 实验班 · 2026" && ((string?)c8Item.Content) == "八年级 · 实验班 · 2026", "export scope shows distinguishable grade+name+year for same-name real archive ids");
            exportCombo.SelectedItem = c7Item; Pump(150);
            Assert(HasId(desk, "TeachingOutcomeExportPick_" + v4id) && HasId(desk, "TeachingOutcomeExportPick_" + e1id) && !HasId(desk, "TeachingOutcomeExportPick_" + c8id), "七年级 scope lists only its general fallback candidates, never 八年级 class-specific adopted lesson");
            Assert(!Pick(v4id).IsChecked == true && !Pick(e1id).IsChecked == true && ExportMsg().Contains("重新逐项勾选"), "switching export scope explicitly clears selection/preview and asks teacher to re-tick; never carries other scope choices");
            Assert(((string?)c7Item.Content).Contains("通用") == false && VisualText(desk).Contains("通用回落（本班无此类型已采用版）"), "fallback candidates are visibly marked in checkbox labels for the chosen class");
            Pick(v4id).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportFallback_0") && ExportMsg().Contains("通用回落"), 10000, "fallback preview explicitly flagged");
            var md3 = (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Replace("\r\n", "\n");
            Assert(md3.Contains(V4) && !md3.Contains(E1) && !md3.Contains("其他班适配正文") && !md3.Contains("其他课题绝密正文") && !md3.Contains("通用回落") && !md3.Contains("明确回落"), "fallback preview includes ticked general lesson only, excludes unticked exercise/other classes/other project and fallback label stays out of body");
            Assert(Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("通用已采用") && Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("明确回落") && Need<TextBlock>("TeachingOutcomeExportFallback_0").Text.Contains("明确回落"), "preview item and fallback explanation explicitly identify general adoption fallback");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => server.OutcomeExports.Count == 3 && !desk.OutcomeBusy, 10000, "explicit fallback export record created");
            var ex3 = server.OutcomeExports[2];
            Assert(((string?)ex3["classId"]) == C7 && ((List<Dictionary<string, object?>>)ex3["items"]!).Count == 1
                && ((List<Dictionary<string, object?>>)ex3["items"]!)[0]["adoptionScope"] as string == "generalFallback"
                && (int)ex3.GetValueOrDefault("fallbackCount", 0)! == 1 && server.JobPosts.Count == jobsBeforeExport, "fallback scope is stored as explicit metadata, other class/unticked items excluded, zero model calls");
            // 主动更新：只新增未采用的练习候选，保留原采用与导出选择；取消/失败不破坏采用和列表。
            var versionsBeforeCompanion = server.OutcomeVersions.Count;
            server.OutcomeCompanionHold = true;
            ClickId(desk, "TeachingOutcomeUpdateCompanion_" + v4id);
            WaitUntil(() => desk.OutcomeCompanionPending && ((string?)GetField(desk, "outcomeCompanionJobId") ?? "").Length > 0 && server.JobPosts.Count == jobsBeforeExport + 1, 10000, "active update submits explicit AI job and shows stop action");
            var heldJobId = (string?)GetField(desk, "outcomeCompanionJobId") ?? "";
            Assert(server.FindJob(heldJobId)?.State == "running" && HasId(desk, "TeachingOutcomeCancelCompanion"), "held active-update job stays running with visible cancel control");
            ClickId(desk, "TeachingOutcomeCancelCompanion");
            WaitUntil(() => !desk.OutcomeCompanionPending && desk.OutcomeBusy == false, 12000, "cancel settles active update without creating candidate");
            Assert(server.OutcomeVersions.Count == versionsBeforeCompanion && server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is true) && server.OutcomeVersions.Any(v => (string?)v["id"] == v4id && v.GetValueOrDefault("adopted") is true), "cancel active update creates no candidate and leaves both adopted versions unchanged");
            Assert(server.OutcomeExports.Count == 3 && HasId(desk, "TeachingOutcomeAdoptionNotice"), "cancel active update leaves prior export list and notice intact");
            server.OutcomeCompanionHold = false; server.OutcomeCompanionFail = true;
            ClickId(desk, "TeachingOutcomeUpdateCompanion_" + v4id);
            WaitUntil(() => server.JobPosts.Count == jobsBeforeExport + 2 && !desk.OutcomeCompanionPending && !desk.OutcomeBusy && ExportMsg().Contains("未能完成", StringComparison.Ordinal), 12000, "failed AI active update reports without version");
            Assert(server.OutcomeVersions.Count == versionsBeforeCompanion && server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is true) && HasId(desk, "TeachingOutcomeAdoptionNotice"), "failed active update creates no version and leaves adoptions/notice unchanged");
            server.OutcomeCompanionFail = false;
            ClickId(desk, "TeachingOutcomeUpdateCompanion_" + v4id);
            WaitUntil(() => !desk.OutcomeCompanionPending && server.OutcomeVersions.Count == versionsBeforeCompanion + 1 && !desk.OutcomeBusy, 12000, "successful active update creates one candidate");
            var prompt = server.JobPosts[^1].Prompt.Replace("\r\n", "\n");
            Assert(server.JobPosts[^1].Mode == "lesson" && prompt.Contains("【配套练习主动更新】") && prompt.Contains(V4) && prompt.Contains(E1), "active update uses current adopted lesson v4 and old exercise only as reference through original AI job pipeline");
            Assert(!prompt.Contains(V2) && !prompt.Contains("其他班适配正文") && !prompt.Contains(V1), "active update prompt excludes older lessons and other classes' adaptation");
            var candidate = server.OutcomeVersions.Last();
            var candId = (string?)candidate["id"] ?? "";
            Assert(((string?)candidate["kind"]) == "exercise" && ((string?)candidate["content"])!.Contains("模拟配套更新练习候选")
                && ((string?)candidate["basedOnLessonVersionId"]) == v4id && (int)candidate["basedOnLessonNumber"]! == 4
                && candidate.GetValueOrDefault("adopted") is false && ((string?)candidate["classId"]) == "", "active update candidate is unadopted exercise explicitly based on adopted v4");
            Assert(server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is true) && server.OutcomeVersions.Any(v => (string?)v["id"] == v4id && v.GetValueOrDefault("adopted") is true), "generating candidate does not automatically adopt/replace old exercise or lesson");
            Assert(HasId(desk, "TeachingOutcomeAdoptionNotice") && server.OutcomeExports.Count == 3 && Pick(v4id).IsChecked == true && Pick(e1id).IsChecked == false, "candidate generation preserves notice, export record and exact selection (lesson ticked, exercise unticked); old list not auto rewritten");
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => ExportMsg().Contains("预览已更新"), 10000, "preview still uses adopted versions after candidate creation");
            var mdAfterCand = (Need<TextBox>("TeachingOutcomeExportMarkdown").Text ?? "").Replace("\r\n", "\n");
            Assert(mdAfterCand.Contains(V4) && !mdAfterCand.Contains("模拟配套更新练习候选") && !mdAfterCand.Contains(E1), "export preview excludes unadopted active-update candidate and unticked exercise");
            // 只有教师明确采用新候选后，对应轻提示才消失（真实版本差异被解决）。
            Adopt(candId);
            Idle(() => !HasId(desk, "TeachingOutcomeAdoptionNotice") && server.OutcomeVersions.Any(v => (string?)v["id"] == candId && v.GetValueOrDefault("adopted") is true), 10000, "manual adoption of candidate resolves pairing notice");
            Assert(server.OutcomeVersions.Any(v => (string?)v["id"] == e1id && v.GetValueOrDefault("adopted") is not true) && server.OutcomeVersions.Any(v => (string?)v["id"] == v4id && v.GetValueOrDefault("adopted") is true), "adopting new exercise only replaces exercise of same kind; lesson v4 remains adopted");
            jobsBeforeExport = server.JobPosts.Count;
            // 独立/来源未知的练习：不推断依据、不误报，也不调用模型。
            var independent = server.OutcomeCreateVersion(pid, "exercise", "独立教研练习", "独立来源未知的练习正文：没有绑定教案依据。", "manual", true);
            ClickId(desk, "TeachingOutcomeClose"); Pump(120);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeExportClass") && HasId(desk, "TeachingOutcomeDraftBox"), 12000, "reopen reloads independent adopted exercise");
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice") && server.JobPosts.Count == jobsBeforeExport, "unknown-source independent exercise does not cause false paired-version notice or model request");
            Console.WriteLine($"      [7C] noticesLocal=true picksExplicit=true fallbackLabelled=true stalePickKept=true failSafe=true companionCandidateUnadopted=true cancelFailSafe=true exports={server.OutcomeExports.Count} jobs={server.JobPosts.Count}");
        }
        finally { DisposeShell(main); }
    }
}
