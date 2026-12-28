using System.Collections;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 教学成果隔离检查：在途教案生成任务等待期间发生切同名课题 / 换账号 / 取消等待 / 自动保存失败时，
// 旧任务晚到的结果只能落在发起它的原课题，不能串到同名新课题或新账号；手改草稿不能被晚到重载吞掉。
internal static partial class Program
{
    private static void TeachingOutcomeStageIsolationChecks()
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
            string DraftText() => Draft().Text ?? "";
            string StageText(string stage) => Need<TextBlock>("TeachingOutcomeStageStatus_" + stage).Text ?? "";
            Dictionary<string, object?> StageRow(string pid, string stage) =>
                ((List<Dictionary<string, object?>>)server.OutcomeStageDependencies(pid)["stages"]!)
                .First(r => (string?)r["stage"] == stage);
            int LessonCount(string pid) => server.OutcomeVersions.Count(v => (string?)v["kind"] == "lesson" && (string?)v["projectId"] == pid);
            Dictionary<string, object?>? VersionOfTask(string taskId) =>
                server.OutcomeVersions.FirstOrDefault(v => (string?)v.GetValueOrDefault("generatedByTaskId") == taskId);
            string NewTaskId(string exclude = "")
            {
                var ids = server.OutcomeGenTasks.Keys.Where(k => k != exclude).ToList();
                return ids[^1];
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

            // ---------------- 原版工作台建课题 A，形成第 1 版手动教案
            CreateProject("一次函数图像");
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "first project created on the design stage");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "outcome overlay loads for project A");
            var pidA = desk.OutcomeRound2Id;
            Assert(pidA.Length > 0, "opening the overlay binds the first topic to a round2 project");
            var projectA = GetField(desk, "current") ?? throw new Exception("missing current project");

            const string v1Text = "第一版：认识一次函数（基础版）";
            Draft().Text = v1Text;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidA, out var d) && (string?)d["content"] == v1Text, 8000, "first draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => LessonCount(pidA) == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "first version formed");

            // ---------------- 重入防重：启动按钮连点两次，只创建一个在途任务、一条 /jobs 请求
            server.OutcomeLessonJobHold = true;
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "加入分层练习";
            Pump(60);
            var jobsBefore = server.JobPosts.Count;
            var genBtn = Need<Button>("TeachingOutcomeGenerateLesson");
            ClickButton(genBtn);
            ClickButton(genBtn); // 第二次落在启动/忙碌期间，必须被忽略而不是排成第二个任务
            Idle(() => server.OutcomeGenTasks.Count == 1 && server.JobPosts.Count == jobsBefore + 1 && HasId(desk, "TeachingOutcomeGenerateLesson"), 10000, "only one lesson generation task is registered from a double click");
            var t1 = NewTaskId();
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t1) && !desk.OutcomeBusy, 8000, "the in-flight task T1 is offered for waiting");
            Pump(350);
            Assert(server.OutcomeGenTasks.Count == 1 && server.JobPosts.Count == jobsBefore + 1 && LessonCount(pidA) == 1,
                $"re-entering generation while starting/busy is ignored: tasks={server.OutcomeGenTasks.Count} jobs={server.JobPosts.Count} lessons={LessonCount(pidA)}");
            Assert(desk.OutcomeMessage.Contains("在途任务") && !desk.OutcomeMessage.Contains(t1),
                $"the in-flight task is named by a learner-facing label only: {desk.OutcomeMessage}");

            // ---------------- 取消等待：之后 T1 才完成并落成第 2 版，但阶段保持未绑定、不发任何下游请求
            ClickId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t1);
            Idle(() => StageRow(pidA, "exercise")["status"] as string == "waiting" && (string?)StageRow(pidA, "exercise")["waitTaskId"] == t1, 8000, "exercise locks T1");
            Assert(StageText("exercise").Contains("锁定等待在途教案任务") && StageText("exercise").Contains("目标第2版") && !StageText("exercise").Contains(t1),
                $"the exercise card shows task-locked waiting without an internal id: {StageText("exercise")}");
            var jobsAtCancel = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeStageCancelWait_exercise");
            Idle(() => StageRow(pidA, "exercise")["status"] as string == "unbound" && desk.OutcomeMessage.Contains("已取消"), 8000, "waiting on T1 is cancelled");
            Assert(string.IsNullOrEmpty((string?)StageRow(pidA, "exercise")["waitTaskId"]) && string.IsNullOrEmpty((string?)StageRow(pidA, "exercise")["boundVersionId"]),
                "cancelling the wait leaves no task lock and no bound version");
            Assert(StageText("exercise").Contains("尚未选择教案依据"), $"a cancelled stage shows no basis: {StageText("exercise")}");
            Assert(!HasId(desk, "TeachingOutcomeStageConfirm_exercise") && !HasId(desk, "TeachingOutcomeStageGenerate_exercise"),
                "a stage with no basis offers no confirm/generate entry, so no downstream request can start");

            server.CompleteOutcomeJob(t1, "T1 晚到的新版教案：取消等待后不能被自动绑定");
            Idle(() => VersionOfTask(t1) != null && !desk.OutcomeBusy && desk.OutcomeMessage.Contains("AI 已生成教案第2版"), 12000, "T1's late completion still forms its own version on project A");
            Assert(LessonCount(pidA) == 2 && VersionOfTask(t1) is { } tv1 && Equals(tv1["adopted"], false),
                "the late task version is recorded as candidate 2 without adoption changes");
            Assert(StageRow(pidA, "exercise")["status"] as string == "unbound" && string.IsNullOrEmpty((string?)StageRow(pidA, "exercise")["boundVersionId"]) && string.IsNullOrEmpty((string?)StageRow(pidA, "exercise")["waitTaskId"]),
                "late completion after cancellation does not bind or re-lock the stage");
            Assert(server.JobPosts.Count == jobsAtCancel && server.OutcomeVersions.All(v => (string?)v["kind"] != "exercise"),
                "cancelled wait plus late arrival sends no downstream model request and forms no exercise version");
            Assert(StageText("exercise").Contains("尚未选择教案依据") && !StageText("exercise").Contains(t1) && !desk.OutcomeMessage.Contains(t1),
                $"the stage stays unbound with no internal id after the late result: {StageText("exercise")}");
            Assert(!HasId(desk, "TeachingOutcomeStageConfirm_exercise") && !HasId(desk, "TeachingOutcomeStageGenerate_exercise"),
                "after the late result there is still no confirm/generate entry for the cancelled stage");

            // ---------------- 自动保存失败：任务在途时手改草稿并保存失败；晚到结果形成新版，但手改仍在编辑框并提示重试
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "压缩导入，突出图像";
            Pump(60);
            var jobsBeforeT2 = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 2 && server.JobPosts.Count == jobsBeforeT2 + 1 && HasId(desk, "TeachingOutcomeGenerateLesson"), 10000, "second lesson task T2 is registered in flight");
            var t2 = NewTaskId(t1);
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t2) && !desk.OutcomeBusy, 8000, "T2 is offered for waiting");
            const string t2Answer = "T2 晚到的新版教案：AI 结果落成版本，但不能吞掉手改";
            var manualText = v1Text + "\n老师手改：保留这段，不被晚到的 AI 结果覆盖";
            server.OutcomeFailDraftSave = true;
            Draft().Text = manualText;
            Idle(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("自动保存失败") && HasId(desk, "TeachingOutcomeDraftBox"), 8000, "failed auto-save is reported while the AI task is in flight");
            Assert(DraftText() == manualText && desk.OutcomeMessage.Contains("手改内容仍在编辑框中"), $"failed auto-save keeps the manual edit and says so: {desk.OutcomeMessage}");
            Assert((string?)server.OutcomeDrafts[pidA]["content"] == v1Text && LessonCount(pidA) == 2, "failed auto-save leaves the stored draft and versions unchanged");

            server.CompleteOutcomeJob(t2, t2Answer);
            Idle(() => VersionOfTask(t2) != null && !desk.OutcomeBusy && desk.OutcomeMessage.Contains("AI 已生成教案第3版"), 12000, "T2 completion forms its version and reports the draft save state");
            Assert(desk.OutcomeMessage.Contains("自动保存失败") && desk.OutcomeMessage.Contains("仍保留在编辑框中") && desk.OutcomeMessage.Contains("保存草稿"),
                $"the completion message asks the teacher to retry saving the kept manual edit: {desk.OutcomeMessage}");
            Assert(DraftText() == manualText, $"the manual edit survives the late AI reload: [{DraftText()}]");
            Assert((string?)server.OutcomeDrafts[pidA]["content"] == v1Text, "the unconfirmed manual edit is not silently written to the server during the failed save");
            Assert(LessonCount(pidA) == 3 && VersionOfTask(t2) is { } tv2 && (int)tv2["number"]! == 3 && (string?)tv2["content"] == t2Answer,
                "the AI version itself is still formed and recorded as lesson version 3");
            Assert(!HasId(desk, "TeachingOutcomeStageGenerate_exercise"), "a failed-save completion does not silently restore a stage entry");

            server.OutcomeFailDraftSave = false;
            ClickId(desk, "TeachingOutcomeSaveDraft");
            Idle(() => !desk.OutcomeBusy && (string?)server.OutcomeDrafts[pidA]["content"] == manualText && desk.OutcomeMessage.Contains("草稿已保存"), 8000, "manual save retries and persists the kept edit");
            Assert(DraftText() == manualText && LessonCount(pidA) == 3, "retrying the save adds no version and keeps the editor content");

            // ---------------- 切同名课题：A 还有 T3 在途；关闭浮层后新建同名课题 B 并打开 B 的成果浮层
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "换个导入方式";
            Pump(60);
            var jobsBeforeT3 = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 3 && server.JobPosts.Count == jobsBeforeT3 + 1 && HasId(desk, "TeachingOutcomeGenerateLesson"), 10000, "third lesson task T3 is registered in flight on project A");
            var t3 = NewTaskId(t2);
            const string t3Answer = "T3 晚到的新版教案：属于同名课题 A，不能进入课题 B";

            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "outcome overlay closes back to the workbench");
            CreateProject("一次函数图像");
            var projectB = GetField(desk, "current") ?? throw new Exception("missing second project");
            Assert(!ReferenceEquals(projectB, projectA) && desk.ProjectPanel.Visibility == Visibility.Visible,
                "a second same-titled project B becomes current on the original workbench");

            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => desk.OutcomeRound2Id.Length > 0 && desk.OutcomeRound2Id != pidA && HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "the same-titled second project opens its own outcome overlay");
            var pidB = desk.OutcomeRound2Id;
            Assert(DraftText() == "" && LessonCount(pidB) == 0, "the same-titled second project starts with its own empty draft and versions");
            Assert(StageText("exercise").Contains("尚未选择教案依据"), "B's exercise stage starts unbound");
            Assert(!HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t3) && !HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t2) && !HasId(desk, "TeachingOutcomeStageWaitTask_exercise_" + t1),
                "project A's in-flight/completed tasks are not offered on the same-titled project B");
            var genBtnB = Need<Button>("TeachingOutcomeGenerateLesson");
            var genBtnBText = genBtnB.Content as string ?? "";
            Assert(genBtnBText.Contains("请 AI 生成新版教案") && !genBtnBText.Contains("个在途"),
                $"B's generation action does not count A's running task as its own: {genBtnBText}");
            Assert(!AllVisual<TextBlock>(desk).Any(t => (t.Text ?? "").Contains("当前有 1 个在途教案生成任务")),
                "B's header note does not report A's running task");

            const string bDraft = "B 课题自己的草稿：同名但不同内容，不能被 A 的晚到结果覆盖";
            Draft().Text = bDraft;
            Idle(() => server.OutcomeDrafts.TryGetValue(pidB, out var bd) && (string?)bd["content"] == bDraft && HasId(desk, "TeachingOutcomeDraftBox"), 8000, "B's draft auto-saves");
            var logAtT3Done = server.Log.Count;
            server.CompleteOutcomeJob(t3, t3Answer);
            Idle(() => VersionOfTask(t3) != null, 12000, "A's late task still lands its own version in A");
            Pump(800);
            var vA = VersionOfTask(t3)!;
            Assert((string?)vA["projectId"] == pidA && (string?)vA["content"] == t3Answer && (int)vA["number"]! == 4,
                $"the late result lands as A's fourth lesson version: project={vA["projectId"]} number={vA["number"]}");
            Assert(LessonCount(pidB) == 0 && LessonCount(pidA) == 4, "A's late result created no version in the same-titled B project");
            Assert((string?)server.OutcomeDrafts[pidB]["content"] == bDraft && DraftText() == bDraft,
                $"B's draft is not overwritten by A's late completion: [{DraftText()}]");
            Assert(StageRow(pidB, "exercise")["status"] as string == "unbound" && string.IsNullOrEmpty((string?)StageRow(pidB, "exercise")["boundVersionId"]),
                "A's late completion does not bind B's stage");
            Assert(desk.OutcomeRound2Id == pidB && StageText("exercise").Contains("尚未选择教案依据") && !desk.OutcomeMessage.Contains("AI 已生成教案"),
                $"B's UI is not refreshed with A's late result: {desk.OutcomeMessage}");
            var bRequestsAfter = server.Log.Skip(logAtT3Done).Where(l => l.Contains("/round2/outcomes/projects/" + pidB, StringComparison.Ordinal)).ToList();
            Assert(bRequestsAfter.Count == 0, $"no request was sent against B after A's task finished: {string.Join(" | ", bRequestsAfter)}");

            // ---------------- 切回同名课题 A：晚到的第 4 版已在 A 自己的版本清单里，手改草稿也还在
            ClickId(desk, "TeachingOutcomeClose");
            WaitUntil(() => !desk.OutcomeVisible, 4000, "B's outcome overlay closes");
            desk.ProjectList.SelectedItem = projectA;
            Pump(260);
            Assert(ReferenceEquals(GetField(desk, "current"), projectA), "switching back selects the original same-titled project A");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => desk.OutcomeRound2Id == pidA && HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "project A reopens its own outcome overlay");
            Assert(LessonCount(pidA) == 4 && DraftText() == manualText, $"A still has its four lesson versions and its kept manual draft: draft=[{DraftText()}]");
            Assert(StageText("exercise").Contains("尚未选择教案依据") && string.IsNullOrEmpty((string?)StageRow(pidA, "exercise")["boundVersionId"]),
                "A's stage stayed unbound after the cancelled wait and the later AI versions");
            Assert(LessonCount(pidB) == 0 && (string?)server.OutcomeDrafts[pidB]["content"] == bDraft, "B remains clean after switching back to A");
            Assert(!StageText("exercise").Contains(t3) && !desk.OutcomeMessage.Contains(t3), "no internal task id is shown after reopening A's overlay");

            Console.WriteLine($"      [2C-isolation] A.lessons={LessonCount(pidA)} B.lessons={LessonCount(pidB)} tasks={server.OutcomeGenTasks.Count} jobs={server.JobPosts.Count} draftKeptAfterFailingSave=true unboundAfterCancel=true");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void TeachingOutcomeAccountSwitchChecks()
    {
        using var server = new FakePracticeServer();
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
            Dictionary<string, object?>? VersionOfTask(string taskId) =>
                server.OutcomeVersions.FirstOrDefault(v => (string?)v.GetValueOrDefault("generatedByTaskId") == taskId);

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
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 10000, "outcome overlay loads for the teacher project");
            var pid = desk.OutcomeRound2Id;
            Assert(pid.Length > 0, "opening the overlay binds the teacher topic to a round2 project");
            const string draftText = "账号切换前的教师草稿：只属于原教师账号";
            Draft().Text = draftText;
            Idle(() => server.OutcomeDrafts.TryGetValue(pid, out var d) && (string?)d["content"] == draftText && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "teacher draft auto-saved");
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => server.OutcomeVersions.Count(v => (string?)v["projectId"] == pid) == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 8000, "teacher lesson version formed");
            server.OutcomeLessonJobHold = true;
            Need<TextBox>("TeachingOutcomeAiRequest").Text = "换一个更简洁的导入";
            Pump(60);
            var jobsBefore = server.JobPosts.Count;
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            Idle(() => server.OutcomeGenTasks.Count == 1 && server.JobPosts.Count == jobsBefore + 1 && HasId(desk, "TeachingOutcomeGenerateLesson"), 10000, "lesson task is registered under the original teacher account");
            var taskId = server.OutcomeGenTasks.Keys.Last();

            // ---------------- 换账号：后端会话改为 student，主窗口执行 ApplyAccountModes（学生首页会关闭备课台与浮层）
            SetProperty(service, "Username", "student");
            InvokePrivate(main, "ApplyAccountModes");
            Pump(500);
            Assert(!desk.OutcomeVisible, "the outcome overlay is closed when the session switches to the student account");
            Assert(GetField(desk, "backend") == null && GetField(desk, "current") == null, "the teaching desk drops the old-account session state on the switch");
            var logAfterSwitch = server.Log.Count;
            var messageAfterSwitch = desk.OutcomeMessage;
            var versionsAfterSwitch = server.OutcomeVersions.Count;

            server.CompleteOutcomeJob(taskId, "切换账号后才返回的旧账号新版教案");
            Pump(1600);
            Assert(VersionOfTask(taskId) == null && server.OutcomeVersions.Count == versionsAfterSwitch,
                "the old account's late result is not written anywhere after the account switch");
            Assert((string?)server.OutcomeGenTasks[taskId]["state"] == "running", "the old account's task is left untouched by the new account session");
            var requestsAfter = server.Log.Skip(logAfterSwitch).ToList();
            Assert(!requestsAfter.Any(l => l.Contains("/round2/outcomes", StringComparison.Ordinal) || l.Contains("/jobs/", StringComparison.Ordinal)),
                $"the new account never talks to the backend on behalf of the old in-flight task: {string.Join(" | ", requestsAfter.Take(6))}");
            Assert(desk.OutcomeMessage == messageAfterSwitch && (string?)server.OutcomeDrafts[pid]["content"] == draftText,
                "the closed old-account view and its stored draft are not touched by the late arrival");

            // 换回原账号：已经被丢弃的旧任务不会因为用户名恢复而复活写入
            SetProperty(service, "Username", "teacher");
            InvokePrivate(main, "ApplyAccountModes");
            Pump(1200);
            Assert(VersionOfTask(taskId) == null && server.OutcomeVersions.Count == versionsAfterSwitch && (string?)server.OutcomeGenTasks[taskId]["state"] == "running",
                "returning to the original account does not resurrect the dropped late result");
            Console.WriteLine($"      [2C-account] versions={server.OutcomeVersions.Count} tasks={server.OutcomeGenTasks.Count} jobs={server.JobPosts.Count} lateResultDropped=true");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
