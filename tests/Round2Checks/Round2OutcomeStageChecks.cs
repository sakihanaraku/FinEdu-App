using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 6A/2C：真实 WPF 工作台 + 隔离假服务联验教师阶段依据：
// 已采用第 2 版 → 发起在途教案生成任务 T1/T2 → 等待锁定选中的 T1（不按版本序号）→
// 同号的 T2 版本不能顶替、T1 失败/取消暂停且不发下游请求 → T1 产出后稳定绑定 →
// 手工新版本/课堂采用变化都不抢绑 → 独立阶段确认 → 只依据绑定版本生成练习/复测 → 生成失败不落版本。
internal static partial class Program
{
    private static void TeachingOutcomeStageChecks()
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
            string DraftText() => Draft().Text ?? "";
            string StageText(string stage) => Need<TextBlock>("TeachingOutcomeStageStatus_" + stage).Text ?? "";
            Dictionary<string, object?> StageRow(string stage) =>
                ((List<Dictionary<string, object?>>)server.OutcomeStageDependencies(desk.OutcomeRound2Id)["stages"]!)
                .First(r => (string?)r["stage"] == stage);
            int LessonCount() => server.OutcomeVersions.Count(v => (string?)v["kind"] == "lesson");
            int KindCount(string kind) => server.OutcomeVersions.Count(v => (string?)v["kind"] == kind);
            Dictionary<string, object?>? VersionOfTask(string taskId) =>
                server.OutcomeVersions.FirstOrDefault(v => (string?)v.GetValueOrDefault("generatedByTaskId") == taskId);
            string NewTaskId(string exclude = "")
            {
                var ids = server.OutcomeGenTasks.Keys.Where(k => k != exclude).ToList();
                return ids[^1];
            }

            // 原版工作台建课题并打开已有的「成果与版本」浮层（不另建入口）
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
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "outcome overlay loads versions, draft and stage cards");
            var pid = desk.OutcomeRound2Id;
            Assert(pid.Length > 0, "opening the overlay binds the current topic to one round2 project");
            Assert(StageText("exercise").Contains("尚未选择教案依据"), $"fresh stage starts unbound: {StageText("exercise")}");

            // ---------------- 形成第 1、2 版并采用第 2 版
            var v1Text = "第一版：认识一次函数";
            Draft().Text = v1Text;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && (string?)d["content"] == v1Text, 8000, "first draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount() == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "first version formed");
            var v2Text = "第2版：压缩导入，紧贴课标，强调图像与解析式对应";
            Draft().Text = v2Text;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && (string?)d["content"] == v2Text, 8000, "second draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount() == 2 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "second version formed");
            var v1 = server.OutcomeVersions.First(v => (string?)v["kind"] == "lesson" && (int)v["number"]! == 1);
            var v2 = server.OutcomeVersions.First(v => (string?)v["kind"] == "lesson" && (int)v["number"]! == 2);
            var v1id = (string?)v1["id"] ?? "";
            var v2id = (string?)v2["id"] ?? "";
            Idle(() => HasId(desk, "TeachingOutcomeAdopt_" + v2id), 8000, "second version offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v2id);
            Idle(() => Equals(v2["adopted"], true) && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeGenerateLesson"), 8000, "second version adopted and stage actions visible");
            Assert(!HasId(desk, "TeachingOutcomeStageWaitTask_exercise_job-1") && server.OutcomeGenTasks.Count == 0, "with no in-flight lesson task there is nothing to wait on by number alone");

            // ---------------- 2C：发起在途教案生成任务 T1、T2（原 /jobs；T2 与 T1 目标序号不同但可能产出同号版本）
            server.OutcomeLessonJobHold = true;
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "加入分层练习与变式训练";
            Pump(60);
            var jobsBeforeGen = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 1 && server.JobPosts.Count == jobsBeforeGen + 1 && HasId(desk, "TeachingOutcomeGenerateLesson"), 10000, "first lesson generation task registered in flight");
            var t1 = NewTaskId();
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t1) && !desk.OutcomeBusy, 8000, "stage cards offer waiting for the in-flight task");
            var t1Doc = server.OutcomeGenTasks[t1];
            Assert((string?)t1Doc["state"] == "running" && (int)t1Doc["targetNumber"]! == 3, $"T1 targets the third lesson version and is genuinely in flight: state={t1Doc["state"]} target={t1Doc["targetNumber"]}");
            var genPrompt = server.JobPosts[^1].Prompt;
            Assert(server.JobPosts[^1].Mode == "lesson" && genPrompt.Contains("【教案新版生成】") && genPrompt.Contains(v2Text) && genPrompt.Contains("加入分层练习与变式训练"),
                $"lesson generation uses the original AI pipeline and carries the draft and teacher request: {genPrompt[..Math.Min(200, genPrompt.Length)]}");
            Assert(LessonCount() == 2 && StageRow("exercise")["status"] as string == "unbound", "in-flight task alone forms no version and does not silently bind a stage");
            Assert(desk.OutcomeMessage.Contains("在途任务") && desk.OutcomeMessage.Contains("第3版") && !desk.OutcomeMessage.Contains(t1), $"UI reports the in-flight task by its learner-facing label without internal ids: {desk.OutcomeMessage}");

            // 发起第二个在途任务 T2（目标第 4 版），用于“同号其它任务不能顶替”的验证
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "另一份并行方案";
            Pump(60);
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 2 && server.JobPosts.Count == jobsBeforeGen + 2 && HasId(desk, "TeachingOutcomeGenerateLesson") && !desk.OutcomeBusy, 10000, "second lesson generation task registered in flight");
            var t2 = NewTaskId(t1);
            Assert((int)server.OutcomeGenTasks[t2]["targetNumber"]! == 4 && (string?)server.OutcomeGenTasks[t2]["state"] == "running", "T2 is a separate in-flight task targeting the fourth version");

            // ---------------- 2C：练习锁定等待选中的 T1（不是“第 3 版”这个序号）；等待不产生任何模型请求
            var jobsBeforeWait = server.JobPosts.Count;
            var tasksBeforeWait = server.OutcomeGenTasks.Count;
            ClickId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t1);
            Idle(() => StageRow("exercise")["status"] as string == "waiting" && desk.OutcomeMessage.Contains("已锁定等待在途教案任务") && desk.OutcomeMessage.Contains("目标第3版"), 8000, "exercise locks the selected in-flight task T1");
            Assert((string?)StageRow("exercise")["waitTaskId"] == t1 && (int)StageRow("exercise")["expectedNumber"]! == 3 && (string?)StageRow("exercise")["boundVersionId"] == "",
                "waiting records T1 as the locked task and no bound version yet");
            Assert(StageText("exercise").Contains("锁定等待在途教案任务") && StageText("exercise").Contains("目标第3版") && StageText("exercise").Contains("暂不能确认") && !StageText("exercise").Contains(t1) && !desk.OutcomeMessage.Contains(t1), $"stage card states task-locked waiting without exposing internal ids: {StageText("exercise")}");
            Assert(server.JobPosts.Count == jobsBeforeWait && server.OutcomeGenTasks.Count == tasksBeforeWait && LessonCount() == 2,
                "selecting a waiting dependency submits no request, creates no task and occupies no slot");

            // 等待中：确认按钮不可用；直接触发也被服务端 409 拒绝且不写确认记录
            var confirmWaiting = Need<Button>("TeachingOutcomeStageConfirm_exercise");
            Assert(!confirmWaiting.IsEnabled, "confirm is disabled while the stage is waiting");
            ClickButton(confirmWaiting);
            Idle(() => desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal) && desk.OutcomeMessage.Contains("尚未就绪"), 8000, "server rejects confirming a waiting stage");
            Assert(!server.OutcomeStageConfirms.TryGetValue(pid, out var confs1) || !confs1.ContainsKey("exercise"), "a waiting stage carries no confirmed record");
            Assert(StageRow("exercise")["status"] as string == "waiting" && LessonCount() == 2, "rejected confirm leaves the waiting record and versions unchanged");

            // 等待中：生成按钮不可用；直接触发也只提示未就绪，绝不提交 /jobs
            var generateWaiting = Need<Button>("TeachingOutcomeStageGenerate_exercise");
            Assert(!generateWaiting.IsEnabled, "generate is disabled while the stage is waiting");
            var jobsWhileWaiting = server.JobPosts.Count;
            ClickButton(generateWaiting);
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("尚未就绪，不能生成练习版"), 4000, "waiting stage refuses to start generation");
            Assert(server.JobPosts.Count == jobsWhileWaiting && KindCount("exercise") == 0, "a waiting stage never submits a downstream model request or forms a version");
            Assert(StageRow("exercise")["status"] as string == "waiting", "the waiting record is unchanged after the refused generation");

            // ---------------- 2C：同号其它任务不能顶替——T2 先完成并产出编号 3 的教案，T1 的等待仍不动
            const string t2Answer = "T2 产出的新版教案：另一份并行方案正文";
            server.CompleteOutcomeJob(t2, "T2 产出的新版教案：另一份并行方案正文");
            Idle(() => VersionOfTask(t2) != null && !desk.OutcomeBusy && desk.OutcomeMessage.Contains("AI 已生成教案第3版") && (string?)server.OutcomeGenTasks[t2]["state"] == "completed" && HasId(desk, "TeachingOutcomeGenerateLesson"), 12000, "T2 completion posts its own lesson version through the original service");
            var t2Ver = VersionOfTask(t2)!;
            var t2VerId = (string?)t2Ver["id"] ?? "";
            Assert((int)t2Ver["number"]! == 3 && (string?)t2Ver["content"] == t2Answer && (string?)t2Ver["source"] == "generated" && Equals(t2Ver["adopted"], false),
                $"T2 produced candidate lesson version 3 from its answer: number={t2Ver["number"]}");
            Assert((string?)StageRow("exercise")["status"] == "waiting" && (string?)StageRow("exercise")["waitTaskId"] == t1 && (string?)StageRow("exercise")["boundVersionId"] == "",
                "same-number version 3 from another task T2 cannot substitute for the locked task T1");
            Assert(StageText("exercise").Contains("锁定等待在途教案任务") && StageText("exercise").Contains("目标第3版"), $"exercise card still waits on T1 after T2's version 3 appears: {StageText("exercise")}");
            Assert(LessonCount() == 3 && Equals(v2["adopted"], true) && KindCount("exercise") == 0, "T2's completion forms only its own candidate version; adoption and downstream versions stay unchanged");
            Assert(server.JobPosts.Count == jobsWhileWaiting, "only T2's already-submitted job completed; waiting and late arrival sent no extra model request");

            // ---------------- T1 真正完成并产出自己的版本（编号变成 4）才就绪；不要求被采用
            const string t1Answer = "T1 产出的新版教案：分层练习与变式训练正文";
            server.CompleteOutcomeJob(t1, "T1 产出的新版教案：分层练习与变式训练正文");
            Idle(() => VersionOfTask(t1) != null && StageRow("exercise")["status"] as string == "ready" && !desk.OutcomeBusy && desk.OutcomeMessage.Contains("AI 已生成教案第4版") && StageText("exercise").Contains("教案第4版"), 12000, "T1 completion releases the waiting exercise stage and the card shows the produced version");
            var t1Ver = VersionOfTask(t1)!;
            var t1VerId = (string?)t1Ver["id"] ?? "";
            var t1Number = (int)t1Ver["number"]!;
            Assert(t1Number == 4 && (string?)t1Ver["content"] == t1Answer && (string?)t1Ver["source"] == "generated" && Equals(t1Ver["adopted"], false),
                "T1's own version gets the next sequential number 4 and stays a candidate");
            Assert((string?)StageRow("exercise")["boundVersionId"] == t1VerId && (int)StageRow("exercise")["boundVersionNumber"]! == t1Number,
                "exercise binds T1's own version by task identity, not by the originally guessed number 3");
            Assert(StageText("exercise").Contains("教案第4版") && StageText("exercise").Contains("候选版，尚未采用") && StageText("exercise").Contains("未确认"),
                $"exercise card shows T1's version 4 waiting for explicit confirmation: {StageText("exercise")}");
            Assert(Equals(t2Ver["adopted"], false) && Equals(v2["adopted"], true) && KindCount("exercise") == 0, "T1's completion changes neither adoption nor downstream versions");

            // 复测改用「已采用第 2 版」：与练习等待/绑定互不影响
            ClickId(desk, "TeachingOutcomeStageUseAdopted_review");
            Idle(() => StageRow("review")["status"] as string == "ready" && (string?)StageRow("review")["boundVersionId"] == v2id, 8000, "review binds the adopted second version");
            Assert((int)StageRow("review")["boundVersionNumber"]! == 2 && StageText("review").Contains("教案第2版") && StageText("review").Contains("已采用原版"),
                $"review card shows adopted second version as its basis: {StageText("review")}");
            Assert((string?)StageRow("exercise")["boundVersionId"] == t1VerId, "binding review does not touch the exercise stage");

            // ---------------- 独立阶段确认：只记录练习阶段确认，不改采用、不改另一阶段
            var draftBeforeConfirm = DraftText();
            ClickId(desk, "TeachingOutcomeStageConfirm_exercise");
            Idle(() => server.OutcomeStageConfirms.TryGetValue(pid, out var confs) && confs.TryGetValue("exercise", out var c) && Equals(((Dictionary<string, object?>)c!)["confirmed"], true), 8000, "exercise stage confirmed");
            var exConfirm = (Dictionary<string, object?>)server.OutcomeStageConfirms[pid]["exercise"]!;
            Assert((string?)exConfirm["withVersionId"] == t1VerId && Equals(t1Ver["adopted"], false) && Equals(v2["adopted"], true), "stage confirmation pins the task-produced version without changing adoption");
            Assert(!server.OutcomeStageConfirms[pid].ContainsKey("review"), "confirming exercise does not confirm review");
            Assert(StageText("exercise").Contains("阶段已确认") && desk.OutcomeMessage.Contains("阶段已确认") && desk.OutcomeMessage.Contains("第4版"),
                $"confirm message names the bound version: {desk.OutcomeMessage}");
            Assert(server.OutcomeVersions.Count == 4 && Equals(server.OutcomeAdoptionsFor(pid)["exercise"], null), "stage confirmation forms no version and adopts nothing");

            // 取消阶段确认：只撤该阶段确认，依据与采用保持不变
            ClickId(desk, "TeachingOutcomeStageUnconfirm_exercise");
            Idle(() => server.OutcomeStageConfirms.TryGetValue(pid, out var confs2) && confs2.TryGetValue("exercise", out var c2) && Equals(((Dictionary<string, object?>)c2!)["confirmed"], false), 8000, "exercise stage confirmation cancelled");
            Assert((string?)StageRow("exercise")["boundVersionId"] == t1VerId && Equals(v2["adopted"], true) && StageText("exercise").Contains("未确认"),
                "cancelling stage confirmation keeps the bound version and adoption");
            ClickId(desk, "TeachingOutcomeStageConfirm_exercise");
            Idle(() => server.OutcomeStageConfirms.TryGetValue(pid, out var confs3) && confs3.TryGetValue("exercise", out var c3) && Equals(((Dictionary<string, object?>)c3!)["confirmed"], true), 8000, "exercise stage confirmed again");

            // ---------------- 6A：依据绑定版本（T1 的第 4 版）生成练习——只发送绑定版本原文
            var draftBeforeGenerate = DraftText();
            var jobsBeforeExercise = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeStageGenerate_exercise");
            Idle(() => KindCount("exercise") == 1 && desk.OutcomeMessage.Contains("AI 已生成练习第1版") && HasId(desk, "TeachingOutcomeStageGenerate_exercise"), 15000, "exercise version generated from the bound lesson version");
            Assert(server.JobPosts.Count == jobsBeforeExercise + 1, "exercise generation submits exactly one job through the original AI pipeline");
            var exPost = server.JobPosts[^1];
            Assert(exPost.Mode == "quiz", $"exercise stage uses the quiz mode of the original pipeline: {exPost.Mode}");
            var exPrompt = exPost.Prompt;
            Assert(exPrompt.Contains($"【阶段成果生成｜练习｜依据教案第{t1Number}版】") && exPrompt.Contains($"【练习唯一依据的教案（第{t1Number}版）】")
                && exPrompt.Contains($"请仅依据以上第{t1Number}版教案生成完整练习成果"),
                $"exercise prompt names the bound T1 version as its sole basis: {exPrompt[..Math.Min(260, exPrompt.Length)]}");
            Assert(exPrompt.Contains(t1Answer), "exercise prompt carries the complete bound T1 version text");
            Assert(!exPrompt.Contains(t2Answer) && !exPrompt.Contains(v1Text) && !exPrompt.Contains(v2Text),
                "exercise prompt carries neither the same-number T2 version nor other lesson versions");
            var exVer = server.OutcomeVersions.Last();
            Assert((string?)exVer["kind"] == "exercise" && (int)exVer["number"]! == 1 && (string?)exVer["source"] == "generated" && Equals(exVer["adopted"], false),
                "generated exercise is candidate version 1 with generated source");
            Assert((string?)exVer["basedOnLessonVersionId"] == t1VerId && (int)exVer["basedOnLessonNumber"]! == t1Number,
                "generated exercise records T1's version as its generation source");
            Assert(Equals(v2["adopted"], true) && Equals(t1Ver["adopted"], false) && Equals(server.OutcomeAdoptionsFor(pid)["exercise"], null),
                "generating an exercise changes neither lesson adoption nor exercise adoption");
            Assert(((Dictionary<string, object?>)server.OutcomeStageConfirms[pid]["exercise"]!)["confirmed"] is true, "generating does not clear the stage confirmation");
            Assert(DraftText() == draftBeforeGenerate && (string?)server.OutcomeDrafts[pid]["content"] == draftBeforeGenerate, "generating an exercise leaves the draft untouched");
            Idle(() => HasId(desk, "TeachingOutcomeStageVersions_exercise"), 4000, "stage card lists the generated exercise");
            Assert(Need<TextBlock>("TeachingOutcomeStageVersions_exercise").Text!.Contains($"第1版（依据教案第{t1Number}版）"),
                $"stage card records the generation source: {Need<TextBlock>("TeachingOutcomeStageVersions_exercise").Text}");
            Assert(desk.OutcomeMessage.Contains("不改变课堂采用"), $"generation message states independence from adoption: {desk.OutcomeMessage}");

            // ---------------- 课堂改用 T2 的第 3 版：已有绑定不漂移，生成来源与课堂采用互相独立
            ClickId(desk, "TeachingOutcomeAdopt_" + t2VerId);
            Idle(() => Equals(t2Ver["adopted"], true) && Equals(v2["adopted"], false) && !desk.OutcomeBusy && HasId(desk, "TeachingOutcomeStageGenerate_exercise"), 8000, "T2's lesson adopted in class");
            Assert((string?)StageRow("exercise")["boundVersionId"] == t1VerId && (string?)StageRow("review")["boundVersionId"] == v2id,
                "changing classroom adoption does not drift already-bound stage bases");
            Assert(StageText("review").Contains("候选版，尚未采用") && StageText("review").Contains("教案第2版"),
                $"review card keeps version 2 as a candidate basis after adoption moved: {StageText("review")}");
            var jobsBeforeSecondExercise = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeStageGenerate_exercise");
            Idle(() => KindCount("exercise") == 2 && desk.OutcomeMessage.Contains("AI 已生成练习第2版") && HasId(desk, "TeachingOutcomeStageGenerate_exercise"), 15000, "second exercise generated from the still-bound T1 version");
            Assert(server.JobPosts.Count == jobsBeforeSecondExercise + 1, "second exercise generation submits exactly one job");
            var exPrompt2 = server.JobPosts[^1].Prompt;
            Assert(exPrompt2.Contains($"【阶段成果生成｜练习｜依据教案第{t1Number}版】") && exPrompt2.Contains(t1Answer),
                "second exercise is generated from bound T1 version even though classroom adoption is T2's version");
            Assert(!exPrompt2.Contains(t2Answer) && !exPrompt2.Contains(v2Text) && !exPrompt2.Contains(v1Text),
                "second exercise prompt carries neither the adopted T2 version nor older versions");
            var exVer2 = server.OutcomeVersions.Last();
            Assert((int)exVer2["number"]! == 2 && (string?)exVer2["basedOnLessonVersionId"] == t1VerId && (int)exVer2["basedOnLessonNumber"]! == t1Number,
                "second exercise records T1's version as its source, independent of the adopted T2 version");
            Assert(Equals(exVer2["adopted"], false) && Equals(t2Ver["adopted"], true), "generation source and classroom adoption stay independent");

            // ---------------- 2C：复测等待新在途任务 T3；被等任务失败 → paused，确认与下游生成都被拒绝且不发请求
            var lessonVersionsBeforeFailure = LessonCount();
            var jobsBeforeT3 = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 3 && server.JobPosts.Count == jobsBeforeT3 + 1 && HasId(desk, "TeachingOutcomeGenerateLesson") && !desk.OutcomeBusy, 10000, "third lesson task T3 registered in flight");
            var t3 = NewTaskId(t2);
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageWaitTask_review_" + t3), 8000, "review card offers waiting for T3");
            ClickId(desk, "TeachingOutcomeStageWaitTask_review_" + t3);
            Idle(() => StageRow("review")["status"] as string == "waiting" && (string?)StageRow("review")["waitTaskId"] == t3, 8000, "review locks T3");
            Assert(desk.OutcomeMessage.Contains("已锁定等待在途教案任务") && !desk.OutcomeMessage.Contains(t3) && !StageText("review").Contains(t3), $"review wait message names no internal task id: {desk.OutcomeMessage}");
            var jobsWhileT3Waiting = server.JobPosts.Count;
            var confirmReviewWaiting = Need<Button>("TeachingOutcomeStageConfirm_review");
            Assert(!confirmReviewWaiting.IsEnabled, "review confirm disabled while waiting on T3");
            var generateReviewWaiting = Need<Button>("TeachingOutcomeStageGenerate_review");
            Assert(!generateReviewWaiting.IsEnabled, "review generate disabled while waiting on T3");
            ClickButton(generateReviewWaiting);
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("尚未就绪，不能生成复测版"), 4000, "waiting review refuses to generate");
            Assert(server.JobPosts.Count == jobsWhileT3Waiting && KindCount("review") == 0, "waiting review sends no downstream request and forms no review version");

            server.EndOutcomeJob(t3, "failed");
            Idle(() => StageRow("review")["status"] as string == "paused" && desk.OutcomeMessage.Contains("未能完成新版教案生成") && HasId(desk, "TeachingOutcomeGenerateLesson"), 12000, "T3 failure pauses the waiting review stage");
            Assert((string?)server.OutcomeGenTasks[t3]["state"] == "failed", "the desktop reports T3's failure to the outcome service");
            var reviewPaused = StageRow("review");
            Assert((string?)reviewPaused["pauseReason"] is { } pr && pr.Contains("已失败") && (string?)reviewPaused["waitTaskId"] == t3 && (string?)reviewPaused["boundVersionId"] == "",
                $"failed task leaves the review wait paused with a reason: {reviewPaused["pauseReason"]}");
            Assert(StageText("review").Contains("等待已暂停") && StageText("review").Contains("已失败"), $"review card reports the pause: {StageText("review")}");
            Assert(server.JobPosts.Count == jobsWhileT3Waiting && LessonCount() == lessonVersionsBeforeFailure && KindCount("review") == 0,
                "T3 failure sends no model request and forms no version");
            var confirmPaused = Need<Button>("TeachingOutcomeStageConfirm_review");
            Assert(!confirmPaused.IsEnabled, "paused review confirm stays disabled");
            ClickButton(confirmPaused);
            Idle(() => desk.OutcomeMessage.StartsWith("操作未完成：", StringComparison.Ordinal) && desk.OutcomeMessage.Contains("尚未就绪"), 8000, "server rejects confirming a paused stage");
            var generatePaused = Need<Button>("TeachingOutcomeStageGenerate_review");
            Assert(!generatePaused.IsEnabled, "paused review generate stays disabled");
            ClickButton(generatePaused);
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("尚未就绪，不能生成复测版"), 4000, "paused review refuses to generate");
            Assert(server.JobPosts.Count == jobsWhileT3Waiting && KindCount("review") == 0 && !server.OutcomeStageConfirms[pid].ContainsKey("review"),
                "a failed predecessor never triggers a downstream request, version or confirmation");
            Assert(Equals(t2Ver["adopted"], true) && (string?)StageRow("exercise")["boundVersionId"] == t1VerId, "T3 failure leaves adoption and the exercise basis untouched");

            // ---------------- 2C：取消在途任务 T4 同样暂停等待，不发下游请求
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 4 && HasId(desk, "TeachingOutcomeGenerateLesson") && !desk.OutcomeBusy, 10000, "fourth lesson task T4 registered in flight");
            var t4 = NewTaskId(t3);
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageWaitTask_review_" + t4), 8000, "review card offers waiting for T4");
            ClickId(desk, "TeachingOutcomeStageWaitTask_review_" + t4);
            Idle(() => StageRow("review")["status"] as string == "waiting" && (string?)StageRow("review")["waitTaskId"] == t4, 8000, "review re-locks T4 after explicit choice");
            var jobsBeforeT4Cancel = server.JobPosts.Count;
            server.EndOutcomeJob(t4, "cancelled");
            Idle(() => StageRow("review")["status"] as string == "paused" && StageText("review").Contains("已取消"), 12000, "T4 cancellation pauses the waiting review stage");
            Assert((string?)StageRow("review")["pauseReason"] is { } cr && cr.Contains("已取消") && server.JobPosts.Count == jobsBeforeT4Cancel && KindCount("review") == 0,
                "cancelled predecessor leaves a paused wait and sends no downstream request");

            // ---------------- 教师显式改选：复测改用已完成的 T2 产出（第 3 版），不出手替教师换版
            var waitT2 = Need<Button>("TeachingOutcomeStageWaitTask_review_" + t2);
            Assert(waitT2.IsEnabled, "completed task T2 is offered for an explicit re-selection");
            ClickId(desk, "TeachingOutcomeStageWaitTask_review_" + t2);
            Idle(() => StageRow("review")["status"] as string == "ready" && (string?)StageRow("review")["boundVersionId"] == t2VerId, 8000, "review explicitly re-bound to T2's produced version");
            Assert(StageText("review").Contains("教案第3版") && StageText("review").Contains("已采用原版"), $"review card now names T2's adopted version 3: {StageText("review")}");
            Assert((string?)StageRow("exercise")["boundVersionId"] == t1VerId && Equals(t2Ver["adopted"], true), "explicit review re-selection leaves exercise binding and adoption unchanged");

            // ---------------- 复测依据 T2 第 3 版生成；失败保护不落版本、不改草稿/采用/确认
            var proj = GetField(desk, "current") ?? throw new Exception("missing current teaching project");
            SetProperty(proj, "StudentWork", "学生作答：第1题正确，第2题斜率符号写错，第3题未完成");
            Pump(60);
            var draftBeforeReview = DraftText();
            var jobsBeforeReview = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeStageGenerate_review");
            Idle(() => KindCount("review") == 1 && desk.OutcomeMessage.Contains("AI 已生成复测第1版") && HasId(desk, "TeachingOutcomeStageGenerate_review"), 15000, "review version generated from the explicitly chosen T2 version");
            Assert(server.JobPosts.Count == jobsBeforeReview + 1 && server.JobPosts[^1].Mode == "review",
                "review generation submits exactly one review job through the original pipeline");
            var reviewPrompt = server.JobPosts[^1].Prompt;
            Assert(reviewPrompt.Contains("【阶段成果生成｜复测｜依据教案第3版】") && reviewPrompt.Contains("【复测唯一依据的教案（第3版）】"),
                $"review prompt names its explicitly bound T2 version: {reviewPrompt[..Math.Min(260, reviewPrompt.Length)]}");
            Assert(reviewPrompt.Contains(t2Answer), "review prompt carries the complete T2 version text");
            Assert(!reviewPrompt.Contains(t1Answer) && !reviewPrompt.Contains(v1Text) && !reviewPrompt.Contains(v2Text),
                "review prompt carries no other lesson version text");
            var rvVer = server.OutcomeVersions.Last(v => (string?)v["kind"] == "review");
            Assert((string?)rvVer["kind"] == "review" && (int)rvVer["number"]! == 1 && (string?)rvVer["source"] == "generated" && Equals(rvVer["adopted"], false),
                "generated review is candidate version 1 with generated source");
            Assert((string?)rvVer["basedOnLessonVersionId"] == t2VerId && (int)rvVer["basedOnLessonNumber"]! == 3,
                "generated review records T2's third lesson version as its source");
            Assert(Equals(t2Ver["adopted"], true) && Equals(v2["adopted"], false) && !server.OutcomeVersions.Any(v => (string?)v["kind"] == "review" && Equals(v["adopted"], true)),
                "review generation does not change lesson adoption or adopt the review");
            Assert(DraftText() == draftBeforeReview && (string?)server.OutcomeDrafts[pid]["content"] == draftBeforeReview, "review generation leaves the draft untouched");
            Assert(((Dictionary<string, object?>)server.OutcomeStageConfirms[pid]["exercise"]!)["confirmed"] is true
                && (string?)StageRow("exercise")["boundVersionId"] == t1VerId && (string?)StageRow("review")["boundVersionId"] == t2VerId,
                "review generation leaves exercise confirmation and both bindings untouched");

            // 生成失败保护：不形成版本，草稿、采用与阶段确认均不变
            server.OutcomeStageAiFail = true;
            var jobsBeforeFail = server.JobPosts.Count;
            var draftBeforeFail = DraftText();
            var reviewCountBeforeFail = KindCount("review");
            ClickId(desk, "TeachingOutcomeStageGenerate_review");
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("未能完成复测版生成") && HasId(desk, "TeachingOutcomeStageGenerate_review"), 15000, "failed stage generation is reported");
            Assert(server.JobPosts.Count == jobsBeforeFail + 1, "failed generation reached the model job exactly once and is not retried silently");
            Assert(KindCount("review") == reviewCountBeforeFail && LessonCount() == lessonVersionsBeforeFailure, "failed generation forms no version");
            Assert(desk.OutcomeMessage.Contains("未形成版本") && desk.OutcomeMessage.StartsWith("操作失败：", StringComparison.Ordinal),
                $"failure message states that no version was formed: {desk.OutcomeMessage}");
            Assert(DraftText() == draftBeforeFail && (string?)server.OutcomeDrafts[pid]["content"] == draftBeforeFail, "failed generation leaves the draft untouched");
            Assert(Equals(t2Ver["adopted"], true) && Equals(rvVer["adopted"], false), "failed generation leaves adoption untouched");
            Assert(((Dictionary<string, object?>)server.OutcomeStageConfirms[pid]["exercise"]!)["confirmed"] is true, "failed generation leaves stage confirmation untouched");
            server.OutcomeStageAiFail = false;

            // 关闭浮层回到原工作台
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "outcome overlay closes back to the workbench");
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "closing the overlay returns to the original workbench");

            Console.WriteLine($"      [6A] lessons={LessonCount()} exercises={KindCount("exercise")} reviews={KindCount("review")} jobs={server.JobPosts.Count} tasks={server.OutcomeGenTasks.Count} adopt=(lesson=T2v3, exercise=none) basis=(exercise=T1v{t1Number}, review=T2v3)");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
