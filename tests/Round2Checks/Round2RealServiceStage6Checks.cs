using FinEduApp;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 6A/6B/6C + 2C：真实本地服务（真实 backend 子进程）+ 真实 WPF 桌面 + 回环假模型联验。
// 隔离：TestProfile 把 LOCALAPPDATA 指向临时目录（backend 继承），所有内容为虚构；
// 模型只访问 127.0.0.1 的 tests/round2_real_model_stub.py，请求逐条写入 ROUND2_MODEL_STUB_LOG。
// 入口：Round2Checks.exe --real <baseUrl> 6（由 tests/round2_real_desktop_check_stage6.py 启动）。
internal static partial class Program
{
    private static void RealServiceStage6Checks(string modelBaseUrl)
    {
        Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "the real stage-6 check only talks to a loopback model stub");
        var stubLog = Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") ?? "";
        Assert(stubLog.Length > 0, "ROUND2_MODEL_STUB_LOG is set so the stub request log can be inspected");
        var service = new Backend();
        MainWindow? main = null;
        try
        {
            T Await<T>(Task<T> task, string what)
            {
                WaitUntil(() => task.IsCompleted, 60000, what);
                return task.GetAwaiter().GetResult();
            }

            var started = Await(service.StartAsync(CancellationToken.None), "real backend process starts");
            Console.WriteLine($"[6R] real backend started (auth={started.Authenticated}, accounts={started.Accounts?.Length ?? 0})");
            var login = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "local teacher login on the real backend");
            Console.WriteLine($"[6R] login ok (auth={login.Authenticated})");
            Await(service.SaveCustomProvider(RealSecure("teacher"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "custom loopback provider saved");
            Await(service.SelectProvider("custom", CancellationToken.None), "custom provider selected");
            var status = Await(service.Status(CancellationToken.None), "provider status loaded");
            var models = Await(service.Models(CancellationToken.None), "model list loaded");
            Console.WriteLine($"[6R] provider={status.Provider} usable={status.Usable} custom={status.Custom?.Configured} source={status.Custom?.Source} models={string.Join(",", models.Select(m => m.Id))}");
            Assert(status.Provider == "custom" && status.Usable && status.Custom is { Configured: true }, "real backend reports the custom loopback provider as usable");
            Assert(models.Any(m => m.Id == "mock-round2"), "real backend exposes the local mock model");

            main = new MainWindow(service, status);
            var loadedMethod = typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | System.Reflection.BindingFlags.DeclaredOnly)!;
            main.Loaded -= (RoutedEventHandler)loadedMethod.CreateDelegate(typeof(RoutedEventHandler), main);
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            main.Width = 1480;
            main.Height = 920;
            main.MinWidth = 950;
            main.MinHeight = 660;
            main.Left = SystemParameters.VirtualScreenLeft - main.Width - 80;
            main.Top = SystemParameters.VirtualScreenTop - 40;
            main.ShowActivated = main.ShowInTaskbar = false;
            main.Opacity = 0.02;
            main.Show();
            Pump(220);
            SetField(main, "activeAccount", "teacher");
            main.AccountName.Text = "teacher";
            main.KeyState.Text = "本地服务已就绪";
            InvokePrivate(main, "ApplyAccountModes");
            Pump(150);
            if (GetField(main, "selectedModel") == null)
            {
                InvokePrivate(main, "ShowStatusAsync");
                WaitUntil(() => GetField(main, "selectedModel") != null, 12000, "real model list loads for the composer");
                Pump(150);
            }
            main.LessonMode.IsChecked = true;
            Pump(150);
            WaitUntil(() => main.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
            Pump(250);
            var desk = main.TeachingDesk;
            Assert((bool)(GetProp(desk, "HasModel") ?? false), "teaching desk has the real model loaded");

            // ------------------------------------------------------------ helpers
            int StubLines()
            {
                // 回环假模型在第一笔请求到达时才创建日志文件；此前计为 0 笔请求。
                try { return File.ReadAllLines(stubLog, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l)); }
                catch (IOException) { return 0; }
            }
            JsonElement Outcome(string method, string path, IDictionary<string, object?>? body = null) =>
                service.Round2Request(new HttpMethod(method), "round2/outcomes" + path, body, CancellationToken.None).GetAwaiter().GetResult();
            JsonElement OutcomeGet(string path) => Outcome("GET", path);
            JsonElement[] Arr(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? v.EnumerateArray().Select(x => x.Clone()).ToArray() : Array.Empty<JsonElement>();
            string Str(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int Num(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -999;
            bool Flag(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            JsonElement[] Versions(string pid) => Arr(OutcomeGet($"/projects/{pid}/versions"), "items");
            JsonElement LessonVersion(string pid, int number) => Versions(pid).First(v => Str(v, "kind") == "lesson" && Num(v, "number") == number);
            JsonElement[] StageRows(string pid) => Arr(OutcomeGet($"/projects/{pid}/stages"), "stages");
            JsonElement StageRow(string pid, string stage) => StageRows(pid).First(s => Str(s, "stage") == stage);
            JsonElement TasksState(string pid) => OutcomeGet($"/projects/{pid}/stages");
            JsonElement DraftDoc(string pid)
            {
                var got = OutcomeGet($"/projects/{pid}/draft");
                return got.ValueKind == JsonValueKind.Object && got.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
            }
            string StoredDraft(string pid)
            {
                try { var d = DraftDoc(pid); return d.ValueKind == JsonValueKind.Object ? Str(d, "content") : ""; }
                catch (Exception) { return ""; }
            }
            bool Saved(string pid, string text) => StoredDraft(pid) == text && !desk.OutcomeBusy;
            TextBox DraftBox() => AllVisual<TextBox>(desk).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "TeachingOutcomeDraftBox")
                ?? throw new InvalidOperationException("outcome draft box missing; msg=[" + desk.OutcomeMessage + "] busy=" + desk.OutcomeBusy);
            TextBox AiReqBox() => AllVisual<TextBox>(desk).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "TeachingOutcomeAiRequest")
                ?? throw new InvalidOperationException("outcome AI request box missing; msg=[" + desk.OutcomeMessage + "]");
            TextBox PreviewBox() => AllVisual<TextBox>(desk).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "TeachingOutcomeMergePreview")
                ?? throw new InvalidOperationException("merge preview box missing; msg=[" + desk.OutcomeMessage + "]");
            JsonElement ProposalDoc()
            {
                var raw = GetField(desk, "outcomeProposal");
                if (raw is JsonElement je) return je;
                throw new InvalidOperationException("outcomeProposal is not a JsonElement; msg=[" + desk.OutcomeMessage + "]");
            }
            string ProposalId() => Str(ProposalDoc(), "id");
            JsonElement ServerProposal() => OutcomeGet("/proposals/" + Uri.EscapeDataString(ProposalId())).GetProperty("proposal").Clone();
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.OutcomeBusy, timeoutMs, what);
            var curPid = "";
            void DraftSave(string text)
            {
                var box = DraftBox();
                box.Text = text;
                Pump(80);
                Idle(() => Saved(curPid, text), 15000, "draft auto-saved through the real outcome service");
            }
            void DismissIfOpen()
            {
                if (HasId(desk, "TeachingOutcomeDismissProposal"))
                {
                    ClickId(desk, "TeachingOutcomeDismissProposal");
                    Idle(() => !HasId(desk, "TeachingOutcomeApplySelected") && !HasId(desk, "TeachingOutcomeMergePreview"), 8000, "preview dismissed");
                }
            }

            // ============================================================ 建课题 + 打开 6A–6C 成果浮层（真实服务）
            ClickButton(desk.NewProjectButton);
            Pump(100);
            desk.NewTopicBox.Text = "一次函数图像（六阶段联验）";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：六阶段隔离虚构学情";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(250);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeStageStatus_exercise"), 20000, "real outcome overlay opens and loads");
            var pid = desk.OutcomeRound2Id;
            curPid = pid;
            Assert(pid.Length > 0, "real outcome project bound for the current topic");
            Console.WriteLine($"[6R] outcome project={pid}");

            const string V1 = "S6-V1：初版教案正文（仅第一版）。\nS6-V1：导入环节：用生活情境引入一次函数。";
            const string V2 = "S6-V2：第二版教案正文（已采用）。\nS6-V2：教学目标：理解一次函数 y=kx+b 的图像是一条直线。\nS6-V2：互动时间 12 分钟：同桌互查描点结果。";

            // ============================================================ 6A：v1 手写确认 → 采用；v2 手写确认 → 采用
            DraftSave(V1);
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => Versions(pid).Count(v => Str(v, "kind") == "lesson") == 1 && HasId(desk, "TeachingOutcomeConfirmDraft"), 15000, "real draft confirmed as lesson v1");
            var v1Id = Str(LessonVersion(pid, 1), "id");
            WaitUntil(() => HasId(desk, "TeachingOutcomeAdopt_" + v1Id), 12000, "real lesson v1 offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v1Id);
            Idle(() => Flag(LessonVersion(pid, 1), "adopted"), 15000, "real lesson v1 adopted");
            Assert(Str(LessonVersion(pid, 1), "content") == V1 && Str(LessonVersion(pid, 1), "source") == "edit", "real lesson v1 is the confirmed v1 draft (source=edit)");

            DraftSave(V2);
            ClickId(desk, "TeachingOutcomeConfirmDraft");
            Idle(() => Versions(pid).Count(v => Str(v, "kind") == "lesson") == 2 && HasId(desk, "TeachingOutcomeConfirmDraft"), 15000, "real draft confirmed as lesson v2");
            var v2Id = Str(LessonVersion(pid, 2), "id");
            Assert(v2Id.Length > 0 && v2Id != v1Id, "lesson v2 has its own real id");
            WaitUntil(() => HasId(desk, "TeachingOutcomeAdopt_" + v2Id), 12000, "real lesson v2 offers adopt");
            ClickId(desk, "TeachingOutcomeAdopt_" + v2Id);
            Idle(() => Flag(LessonVersion(pid, 2), "adopted"), 15000, "real lesson v2 adopted");
            Assert(!Flag(LessonVersion(pid, 1), "adopted") && Str(LessonVersion(pid, 2), "content") == V2, "adopting v2 replaces v1 as the adopted lesson; both real versions stay intact");
            Assert(StageRow(pid, "exercise").GetProperty("status").GetString() == "unbound" && StageRow(pid, "review").GetProperty("status").GetString() == "unbound", "both stages start unbound in the real service");
            Stage10Shot(main!, "09-teacher-adopted-versions.png");
            Console.WriteLine($"[6R] 6A setup: lesson v1={v1Id} v2={v2Id} adopted=v2");

            // ============================================================ 6A：练习阶段显式选择“使用已采用的教案第2版” → 就绪（不调用模型）
            var stubBeforeBind = StubLines();
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageUseAdopted_exercise"), 12000, "real exercise stage offers the adopted-version option");
            ClickId(desk, "TeachingOutcomeStageUseAdopted_exercise");
            Idle(() => Str(StageRow(pid, "exercise"), "status") == "ready" && Str(StageRow(pid, "exercise"), "boundVersionId") == v2Id, 15000, "exercise stage binds the adopted lesson v2 in the real service");
            Assert(Num(StageRow(pid, "exercise"), "boundVersionNumber") == 2 && !Flag(StageRow(pid, "exercise"), "confirmed") && Str(StageRow(pid, "review"), "status") == "unbound", "exercise bound to lesson #2, not yet confirmed; review stage stays unbound");
            Assert(StubLines() == stubBeforeBind, "selecting the adopted lesson v2 for a stage makes no model request");

            // ============================================================ 6A：只依据绑定版本生成练习版（真实 /jobs + 回环假模型）
            var stubBeforeExercise = StubLines();
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageGenerate_exercise"), 12000, "real exercise stage offers generate-by-bound-version");
            ClickId(desk, "TeachingOutcomeStageGenerate_exercise");
            Idle(() => Versions(pid).Any(v => Str(v, "kind") == "exercise"), 40000, "real model produces the exercise version");
            var exVersion = Versions(pid).First(v => Str(v, "kind") == "exercise");
            var exText = Str(exVersion, "content");
            Assert(Num(exVersion, "number") == 1 && Str(exVersion, "source") == "generated" && !Flag(exVersion, "adopted"), "real exercise v1 is an AI-generated version, not adopted");
            Assert(Str(exVersion, "basedOnLessonVersionId") == v2Id && Num(exVersion, "basedOnLessonNumber") == 2, "exercise version records the bound lesson v2 as its only basis");
            Assert(Str(exVersion, "generatedByTaskId").Length > 0, "exercise version records the generation task that produced it");
            Assert(exText.Contains("【S6 假模型生成练习版】", StringComparison.Ordinal) && exText.Contains("y=2x-1", StringComparison.Ordinal), "exercise version content is the loopback model's fictitious answer");
            Assert(StubLines() == stubBeforeExercise + 1, "generating the exercise version makes exactly one real model request");
            var exPrompts = RealStubPrompts("【阶段成果生成｜练习｜依据教案第2版】");
            Assert(exPrompts.Count == 1, "the real model request names the bound lesson #2 as the exercise basis");
            var exPrompt = exPrompts[0];
            Assert(exPrompt.Contains(V2, StringComparison.Ordinal) && !exPrompt.Contains("S6-V1：", StringComparison.Ordinal), "the exercise request carries the full v2 content and no sentence from the unbound v1");
            Assert(exPrompt.Contains("【练习唯一依据的教案（第2版）】", StringComparison.Ordinal) && exPrompt.Contains("请仅依据以上第2版教案生成完整练习成果", StringComparison.Ordinal), "the exercise request declares v2 as the sole basis");
            Assert(Versions(pid).Count(v => Str(v, "kind") == "lesson") == 2 && Flag(LessonVersion(pid, 2), "adopted") && !Flag(LessonVersion(pid, 1), "adopted"), "generating the exercise version changes no lesson version nor adoption");
            Console.WriteLine($"[6R] 6A exercise v1={Str(exVersion, "id")} basedOn=v2 content={exText.Length} chars prompt={exPrompt.Length} chars");

            // 阶段独立确认：确认练习阶段，不改采用、不确认复测。
            WaitUntil(() => HasId(desk, "TeachingOutcomeStageConfirm_exercise"), 12000, "exercise stage offers its own confirmation");
            ClickId(desk, "TeachingOutcomeStageConfirm_exercise");
            Idle(() => Flag(StageRow(pid, "exercise"), "confirmed"), 15000, "exercise stage independently confirmed in the real service");
            Assert(Str(StageRow(pid, "exercise"), "confirmedWithVersionId") == v2Id && !Flag(StageRow(pid, "review"), "confirmed"), "exercise confirmation records its bound lesson v2 as the confirmed basis; review stage stays unconfirmed");
            Assert(Flag(LessonVersion(pid, 2), "adopted") && Versions(pid).Count(v => Str(v, "kind") == "exercise") == 1, "stage confirmation changes no adoption and forms no new version");

            // ============================================================ 2C：发起在途新版教案（真实 /jobs；S6-HOLD 让假模型等待 6 秒）→ 复测阶段锁定等待该任务
            const string HOLD_REQ = "S6-HOLD 请把互动时间改为 6 分钟";
            AiReqBox().Text = HOLD_REQ;
            Pump(80);
            var stubBeforeLessonGen = StubLines();
            WaitUntil(() => HasId(desk, "TeachingOutcomeGenerateLesson"), 12000, "real outcome offers new lesson generation");
            ClickId(desk, "TeachingOutcomeGenerateLesson");
            string taskId = "";
            WaitUntil(() =>
            {
                var found = AllVisual<Button>(desk).FirstOrDefault(b => (AutomationProperties.GetAutomationId(b) ?? "").StartsWith("TeachingOutcomeStageWaitTask_review_", StringComparison.Ordinal));
                if (found == null) return false;
                var aid = AutomationProperties.GetAutomationId(found);
                taskId = aid["TeachingOutcomeStageWaitTask_review_".Length..];
                return true;
            }, 4000, "in-flight lesson task appears as a selectable wait target for the review stage");
            Assert(taskId.Length > 0, "the wait target carries the real job id");
            var tasksWhileRunning = TasksState(pid);
            var taskRow = Arr(tasksWhileRunning, "lessonTasks").FirstOrDefault(t => Str(t, "taskId") == taskId);
            Assert(taskRow.ValueKind == JsonValueKind.Object && Str(taskRow, "state") == "running" && Num(taskRow, "targetNumber") == 3, "the real backend registered the selected in-flight task as running with target number 3");
            WaitUntil(() => StubLines() == stubBeforeLessonGen + 1, 1500, "starting the lesson generation reaches the loopback model exactly once");
            var stubBeforeWait = StubLines();
            var jobsBeforeWait = Versions(pid).Length;
            ClickId(desk, "TeachingOutcomeStageWaitTask_review_" + taskId);
            Idle(() => Str(StageRow(pid, "review"), "waitTaskId") == taskId && Str(StageRow(pid, "review"), "mode") == "version", 3000, "review stage locks waiting for the selected task id");
            var waitingRow = StageRow(pid, "review");
            Assert(Str(waitingRow, "status") == "waiting" && Num(waitingRow, "expectedNumber") == 3, "review stage is waiting for the selected task (expected #3), not bound yet");
            Assert(!Flag(waitingRow, "confirmed") && Str(StageRow(pid, "exercise"), "status") == "ready" && Flag(StageRow(pid, "exercise"), "confirmed"), "review waiting does not disturb the exercise stage binding/confirmation");
            Assert(StubLines() == stubBeforeWait && Versions(pid).Length == jobsBeforeWait, "waiting on the in-flight task makes no new model request and forms no new version");
            string confirmWhileWaiting = "";
            try
            {
                Outcome("POST", $"/projects/{pid}/stages/review/confirm", new Dictionary<string, object?> { ["confirmed"] = true });
            }
            catch (Exception ex) { confirmWhileWaiting = ex.Message; }
            Assert(confirmWhileWaiting.Length > 0 && confirmWhileWaiting.Contains("尚未就绪", StringComparison.Ordinal), "the real service refuses to confirm a stage while it is still waiting (got: " + confirmWhileWaiting + ")");
            Assert(!Flag(StageRow(pid, "review"), "confirmed"), "a refused early confirmation leaves the review stage unconfirmed");
            Console.WriteLine($"[6R] 2C waiting locked on task={taskId} target=3; waiting itself made no model request and early confirm was refused");

            // 等到该任务真正产出第3版：只有它的版本会回填绑定。
            Idle(() => Versions(pid).Count(v => Str(v, "kind") == "lesson" && Num(v, "number") == 3) == 1, 40000, "real in-flight task produces lesson v3 after its hold");
            var v3 = LessonVersion(pid, 3);
            var v3Id = Str(v3, "id");
            Assert(Str(v3, "generatedByTaskId") == taskId && Str(v3, "source") == "generated" && !Flag(v3, "adopted"), "lesson v3 records the awaited task id, is AI-generated and not adopted");
            Assert(Str(v3, "content").Contains("新版教案（S6 假模型生成）", StringComparison.Ordinal) && Str(v3, "content").Contains("互动时间 6 分钟", StringComparison.Ordinal), "lesson v3 content is the loopback model's fictitious answer to the held request");
            Idle(() => Str(StageRow(pid, "review"), "status") == "ready" && Str(StageRow(pid, "review"), "boundVersionId") == v3Id, 30000, "review stage becomes ready only when the awaited task produced its own version");
            var readyRow = StageRow(pid, "review");
            Assert(Num(readyRow, "boundVersionNumber") == 3 && Num(readyRow, "expectedNumber") == 3 && Str(readyRow, "waitTaskId") == taskId && !Flag(readyRow, "confirmed"), "review bound to the awaited task's lesson v3, still awaiting explicit confirmation");
            var lessonPrompts = RealStubPrompts("【教案新版生成】");
            Assert(lessonPrompts.Count == 1, "exactly one real model request was sent for the held lesson generation");
            Assert(lessonPrompts[0].Contains(HOLD_REQ, StringComparison.Ordinal) && lessonPrompts[0].Contains(V2, StringComparison.Ordinal), "the held lesson request carries the teacher requirement and the saved draft");
            Assert(Flag(LessonVersion(pid, 2), "adopted") && !Flag(v3, "adopted") && !Flag(LessonVersion(pid, 1), "adopted"), "producing lesson v3 never changes the classroom adoption (still v2)");
            Assert(Str(StageRow(pid, "exercise"), "boundVersionId") == v2Id && Flag(StageRow(pid, "exercise"), "confirmed"), "exercise stage keeps its own lesson v2 basis and confirmation while review binds v3");
            WaitUntil(() => AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingOutcomeStageConfirm_review") is { IsEnabled: true }, 15000, "UI offers an enabled confirmation for the ready review stage");
            Pump(120);
            ClickId(desk, "TeachingOutcomeStageConfirm_review");
            Idle(() => Flag(StageRow(pid, "review"), "confirmed"), 15000, "review stage independently confirmed against its awaited v3 basis");
            Assert(Str(StageRow(pid, "review"), "confirmedWithVersionId") == v3Id && Flag(StageRow(pid, "exercise"), "confirmed") && Str(StageRow(pid, "exercise"), "confirmedWithVersionId") == v2Id, "review confirmation is recorded with the awaited v3; exercise confirmation with its own v2 basis stays");
            Assert(Flag(LessonVersion(pid, 2), "adopted") && Versions(pid).Count(v => Str(v, "kind") == "review") == 0, "confirming the review stage forms no review version and changes no adoption");
            Console.WriteLine($"[6R] 6A/2C done: exercise confirmed on lesson v2; review waited task={taskId} then confirmed on v3; adopted lesson still v2");

            // ============================================================ 6C：AI 整篇修改建议（真实 /jobs → 回环假模型 JSON → 真实 proposal）
            const string S6A1 = "S6-A：复习一次函数的概念";
            const string S6B1 = "S6-B：用描点法画出一次函数的图像";
            const string S6C1 = "S6-C：分析斜率与截距";
            const string S6DEL = "S6-DEL：旧版补充阅读材料（待删除）";
            const string S6E1 = "S6-E：课堂小结与分层作业";
            const string S6A2 = "S6-A：复习一次函数的概念与平面直角坐标系";
            const string S6INS = "S6-INS：随堂小练：画出 y=2x+1 的图像。";
            const string S6C2 = "S6-C：分析斜率与截距对图像的影响";
            const string S6DUP = "S6-同文：用待定系数法求一次函数解析式。";
            const string S6SUFFIX = "（S6局部改写：补充追问与变式）";
            const string S6LOCALINS = "S6局部插入：用待定系数法解一道变式题。";
            var s6Draft = string.Join("\n", S6A1, S6B1, S6C1, S6DEL, S6E1);
            var expectedAll = string.Join("\n", S6A2, S6INS, S6B1, S6C2, S6E1);
            DraftSave(s6Draft);
            DismissIfOpen();
            var stubBeforeSuggest = StubLines();
            AiReqBox().Text = "请按建议修改：补充坐标系、替换C段、删除旧阅读材料，并增加随堂小练";
            Pump(80);
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 40000, "real AI suggestion becomes a diff preview");
            Assert(StubLines() == stubBeforeSuggest + 1, "one AI suggestion click makes exactly one real model request");
            var wholeProposal = ServerProposal();
            var wholeEdits = Arr(wholeProposal, "edits");
            Assert(wholeProposal.ValueKind == JsonValueKind.Object && Str(wholeProposal, "projectId") == pid && Str(wholeProposal, "status") == "preview" && Str(wholeProposal, "mode") == "whole", "the real service stored the whole-draft proposal in preview only");
            Assert(wholeEdits.Length == 4, "the AI suggestion yields four edits (replace, insert, delete, replace)");
            Assert(wholeEdits.Count(e => Str(e, "op") == "replace") == 2 && wholeEdits.Count(e => Str(e, "op") == "insert") == 1 && wholeEdits.Count(e => Str(e, "op") == "delete") == 1, "the AI suggestion contains two replaces, one insert and one delete");
            Assert(PreviewBox().Text == expectedAll, $"merged preview of all four AI edits equals expected: {PreviewBox().Text}");
            Assert(StoredDraft(pid) == s6Draft, "the AI preview leaves the real saved draft unchanged");
            var delEdit = wholeEdits.First(e => Str(e, "op") == "delete");
            var delEditId = Str(delEdit, "id");
            Assert(delEditId.Length > 0 && Str(delEdit, "find") == S6DEL, "the delete edit is anchored to the old reading-material paragraph");
            var suggestPrompts = RealStubPrompts("【成果修改建议】");
            Assert(suggestPrompts.Count == 1, "exactly one whole-draft suggestion request reached the loopback model");
            Assert(suggestPrompts[0].Contains("教师要求：请按建议修改：补充坐标系、替换C段、删除旧阅读材料，并增加随堂小练", StringComparison.Ordinal)
                && suggestPrompts[0].Contains("当前草稿（共 5 段）：", StringComparison.Ordinal) && suggestPrompts[0].Contains("[3] " + S6DEL, StringComparison.Ordinal)
                && suggestPrompts[0].Contains("[4] " + S6E1, StringComparison.Ordinal), "the suggestion request carries the teacher requirement and the five-paragraph saved draft");
            Assert(!suggestPrompts[0].Contains("S6-V1：", StringComparison.Ordinal) && !suggestPrompts[0].Contains("S6-V2：", StringComparison.Ordinal) && !suggestPrompts[0].Contains("新版教案（S6 假模型生成）", StringComparison.Ordinal),
                "the suggestion request carries no older/other version text (only the current draft)");
            // 逐项勾选：取消“删除旧阅读材料”这一项 → 预览保留原段，其余仍生效；重新勾选恢复。
            CheckBox AcceptBox(string editId) => AllVisual<CheckBox>(desk).FirstOrDefault(c => AutomationProperties.GetAutomationId(c) == "TeachingOutcomeAccept_" + editId)
                ?? throw new InvalidOperationException("accept checkbox missing: " + editId + "; msg=[" + desk.OutcomeMessage + "]");
            var delBox = AcceptBox(delEditId);
            Assert(delBox.IsChecked == true, "every AI edit starts checked (accepted) in the preview");
            delBox.IsChecked = false;
            WaitUntil(() => PreviewBox().Text != expectedAll, 8000, "unchecking the delete edit updates the merged preview");
            var expectedIgnoreDel = string.Join("\n", S6A2, S6INS, S6B1, S6C2, S6DEL, S6E1);
            Assert(PreviewBox().Text == expectedIgnoreDel, $"unchecking one edit keeps the ignored paragraph in the preview: {PreviewBox().Text}");
            Assert(StoredDraft(pid) == s6Draft, "toggling an edit never writes the real draft");
            AcceptBox(delEditId).IsChecked = true;
            WaitUntil(() => PreviewBox().Text == expectedAll, 8000, "rechecking the edit restores the full merged preview");
            DismissIfOpen();
            Console.WriteLine($"[6R] 6C AI suggestion #1: 4 edits previewed, toggling checked, server draft untouched");

            // 重新让 AI 提出四条建议 → 接受全部 → 撤销；接受的是服务端合并后的剩余项。
            DismissIfOpen();
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 40000, "second real AI suggestion becomes a diff preview");
            var prop2 = ServerProposal();
            Assert(Str(prop2, "status") == "preview" && Arr(prop2, "edits").Length == 4 && PreviewBox().Text == expectedAll, "second AI preview again offers the four edits and the same merged result");
            var stubBeforeApply = StubLines();
            ClickId(desk, "TeachingOutcomeAcceptAll");
            Idle(() => Str(ServerProposal(), "status") == "applied" && StoredDraft(pid) == expectedAll, 15000, "real service accepts and stores all four AI edits");
            Assert(StubLines() == stubBeforeApply, "accepting the preview makes no model request");
            Assert(Arr(ServerProposal(), "appliedIds").Length == 4 && Arr(ServerProposal(), "ignoredIds").Length == 0 && DraftBox().Text == expectedAll, "all four AI edits are recorded as applied and the draft box shows the merged draft");
            Assert(Versions(pid).Count(v => Str(v, "kind") == "review") == 0 && !Arr(ServerProposal(), "edits").Any(e => Str(e, "op") == "insert" && !expectedAll.Contains(Str(e, "text"), StringComparison.Ordinal)), "applying a proposal forms no formal version and inserts the AI paragraph as given");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => Str(ServerProposal(), "status") == "undone" && StoredDraft(pid) == s6Draft, 15000, "undoing the real proposal restores the pre-apply draft");
            Assert(DraftBox().Text == s6Draft, "the draft box shows the restored pre-apply draft after undo");
            DismissIfOpen();
            Console.WriteLine("[6R] 6C whole proposal #2: accept-all applied 4 edits then undo restored the saved draft");

            // ============================================================ 6C：同文第二处（occurrence=2）只改第二处
            const string S6X = "S6-X：设一次函数解析式为 y=kx+b。";
            const string S6Y = "S6-Y：代入已知点坐标解方程组。";
            const string S6Z = "S6-Z：检验并写出结论。";
            var dup2 = "S6-同文（第二处）：先设 y=kx+b，再代入两点坐标求出 k 与 b。";
            var occDraft = string.Join("\n", S6DUP, S6X, S6Y, S6DUP, S6Z);
            var expectedOcc = string.Join("\n", S6DUP, S6X, S6Y, dup2, S6Z);
            DraftSave(occDraft);
            DismissIfOpen();
            var stubBeforeOcc = StubLines();
            AiReqBox().Text = "只改同文第二处：把第二处改成先设一般式再代入";
            Pump(80);
            ClickId(desk, "TeachingOutcomeAiSuggest");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 40000, "occurrence-2 real AI suggestion becomes a diff preview");
            Assert(StubLines() == stubBeforeOcc + 1, "the occurrence-2 suggestion makes exactly one real model request");
            var occEdits = Arr(ServerProposal(), "edits");
            Assert(occEdits.Length == 1 && Str(occEdits[0], "op") == "replace" && Num(occEdits[0], "index") == 3 && Num(occEdits[0], "occurrence") == 2
                && Str(occEdits[0], "find") == S6DUP && Str(occEdits[0], "text") == dup2, "the real proposal replaces paragraph index 3 only, anchored to occurrence 2");
            Assert(PreviewBox().Text == expectedOcc && expectedOcc.StartsWith(S6DUP + "\n", StringComparison.Ordinal), $"only the second identical paragraph is replaced in the preview: {PreviewBox().Text}");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => Str(ServerProposal(), "status") == "applied" && StoredDraft(pid) == expectedOcc, 15000, "occurrence-2 replacement is applied and saved");
            Assert(StoredDraft(pid) == expectedOcc && DraftBox().Text == expectedOcc && expectedOcc.Split('\n')[0] == S6DUP && expectedOcc.Split('\n')[3] == dup2, "the first identical paragraph stays verbatim; only the second changes");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => Str(ServerProposal(), "status") == "undone" && StoredDraft(pid) == occDraft, 15000, "occurrence-2 review undone, both identical paragraphs restored");
            Assert(DraftBox().Text == occDraft, "the draft box shows both identical paragraphs again after undo");
            DismissIfOpen();
            Console.WriteLine("[6R] 6C occurrence-2: only the second identical paragraph replaced, then undone");

            // ============================================================ 6C：局部选段 AI 替换（选中同文第二处 → 只改选中段）
            var dupStart = occDraft.LastIndexOf(S6DUP, StringComparison.Ordinal);
            Assert(dupStart > 0, "the second identical paragraph starts later in the draft");
            var selBox = DraftBox();
            selBox.SelectionStart = dupStart + 2;
            selBox.SelectionLength = 6;
            Pump(150);
            Assert(AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingOutcomeReplaceSelection") is { IsEnabled: true }
                && AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingOutcomeInsertAfterSelection") is { IsEnabled: true },
                "selecting text inside one paragraph enables the local AI replace/insert actions; msg=[" + desk.OutcomeMessage + "]");
            AiReqBox().Text = "把选中段落改写得更具体";
            Pump(80);
            var stubBeforeSelRep = StubLines();
            ClickId(desk, "TeachingOutcomeReplaceSelection");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 40000, "real local-selection replace becomes a diff preview");
            Assert(StubLines() == stubBeforeSelRep + 1, "the local-selection replace makes exactly one real model request");
            var selReplacePrompts = RealStubPrompts("【局部选段修改｜replace】");
            Assert(selReplacePrompts.Count == 1 && selReplacePrompts[0].Contains("目标段落下标：3", StringComparison.Ordinal) && selReplacePrompts[0].Contains("选中原文（整段）：" + S6DUP, StringComparison.Ordinal)
                && selReplacePrompts[0].Contains("教师要求：把选中段落改写得更具体", StringComparison.Ordinal), "the local replace request names paragraph index 3, the selected full paragraph text and the teacher requirement");
            Assert(!selReplacePrompts[0].Contains("S6-V2：", StringComparison.Ordinal) && !selReplacePrompts[0].Contains("S6-V1：", StringComparison.Ordinal) && !selReplacePrompts[0].Contains("新版教案（S6 假模型生成）", StringComparison.Ordinal),
                "the local replace request carries none of the older versions or generated lesson");
            var selRepEdits = Arr(ServerProposal(), "edits");
            Assert(selRepEdits.Length == 1 && Str(selRepEdits[0], "op") == "replace" && Num(selRepEdits[0], "index") == 3 && Str(selRepEdits[0], "find") == S6DUP && Str(selRepEdits[0], "text") == S6DUP + S6SUFFIX,
                "the local replace suggestion is anchored at paragraph 3 with the selected paragraph's full text plus the rewritten text");
            var expectedSelReplace = string.Join("\n", S6DUP, S6X, S6Y, S6DUP + S6SUFFIX, S6Z);
            Assert(PreviewBox().Text == expectedSelReplace, $"the local replace preview rewrites only the selected second paragraph: {PreviewBox().Text}");
            Assert(StoredDraft(pid) == occDraft, "the local replace preview leaves the real draft unchanged");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => Str(ServerProposal(), "status") == "applied" && StoredDraft(pid) == expectedSelReplace, 15000, "local replace proposal applied and saved");
            Assert(DraftBox().Text == expectedSelReplace && expectedSelReplace.Split('\n')[0] == S6DUP && expectedSelReplace.Split('\n')[3] == S6DUP + S6SUFFIX,
                "the local replace changes only the selected second occurrence; the first occurrence and other paragraphs stay");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => Str(ServerProposal(), "status") == "undone" && StoredDraft(pid) == occDraft, 15000, "local replace undone");
            Assert(DraftBox().Text == occDraft, "undo after the local replace restores the draft");
            DismissIfOpen();
            Console.WriteLine("[6R] 6C local selection replace: only the selected paragraph rewritten via real model, undone");

            // ============================================================ 6C：局部选段 AI 插入（保留原段，在其下新增一段）
            var insertBox = DraftBox();
            insertBox.SelectionStart = occDraft.IndexOf(S6X, StringComparison.Ordinal) + 1;
            insertBox.SelectionLength = 4;
            Pump(150);
            AiReqBox().Text = "在选段下方插入一道变式题提醒";
            Pump(80);
            var stubBeforeSelIns = StubLines();
            ClickId(desk, "TeachingOutcomeInsertAfterSelection");
            Idle(() => HasId(desk, "TeachingOutcomeApplySelected") && HasId(desk, "TeachingOutcomeMergePreview"), 40000, "real local-selection insert becomes a diff preview");
            Assert(StubLines() == stubBeforeSelIns + 1, "the local-selection insert makes exactly one real model request");
            var selInsertPrompts = RealStubPrompts("【局部选段修改｜insert】");
            Assert(selInsertPrompts.Count == 1 && selInsertPrompts[0].Contains("目标段落下标：1", StringComparison.Ordinal) && selInsertPrompts[0].Contains("选中原文（整段）：" + S6X, StringComparison.Ordinal)
                && selInsertPrompts[0].Contains("教师要求：在选段下方插入一道变式题提醒", StringComparison.Ordinal), "the local insert request names paragraph index 1, the selected paragraph and the teacher requirement");
            Assert(!selInsertPrompts[0].Contains("S6-V2：", StringComparison.Ordinal) && !selInsertPrompts[0].Contains("新版教案（S6 假模型生成）", StringComparison.Ordinal), "the local insert request carries no older lesson version or generated lesson text");
            var selInsEdits = Arr(ServerProposal(), "edits");
            Assert(selInsEdits.Length == 1 && Str(selInsEdits[0], "op") == "insert" && Num(selInsEdits[0], "index") == 1 && Str(selInsEdits[0], "text") == S6LOCALINS && Str(selInsEdits[0], "find").Length == 0,
                "the local insert suggestion inserts right after paragraph 1 with only the new paragraph text");
            var expectedInsert = string.Join("\n", S6DUP, S6X, S6LOCALINS, S6Y, S6DUP, S6Z);
            Assert(PreviewBox().Text == expectedInsert, $"the local insert preview keeps the original paragraph and adds the new one below it: {PreviewBox().Text}");
            Assert(StoredDraft(pid) == occDraft, "the local insert preview leaves the real draft unchanged");
            ClickId(desk, "TeachingOutcomeApplySelected");
            Idle(() => Str(ServerProposal(), "status") == "applied" && StoredDraft(pid) == expectedInsert, 15000, "local insert proposal applied and saved");
            var insertedLines = DraftBox().Text.Split('\n');
            Assert(insertedLines.Length == 6 && insertedLines[1] == S6X && insertedLines[2] == S6LOCALINS && insertedLines[0] == S6DUP && insertedLines[3] == S6Y && insertedLines[4] == S6DUP && insertedLines[5] == S6Z,
                $"the inserted paragraph lands right below the selected paragraph, original intact, no explanation text: {DraftBox().Text}");
            ClickId(desk, "TeachingOutcomeUndo");
            Idle(() => Str(ServerProposal(), "status") == "undone" && StoredDraft(pid) == occDraft, 15000, "local insert undone");
            Assert(DraftBox().Text == occDraft, "undo after the local insert restores the draft");
            DismissIfOpen();
            Console.WriteLine("[6R] 6C local selection insert: new paragraph below the selected paragraph only, original intact, undone");

            // ============================================================ 6B：草稿自动保存为聊天引用 → 真实聊天追问请求带 8 分钟草稿；无关问题不带
            const string CHAT_DRAFT = "S6-CHAT：一次函数图像教案草稿。\nS6-CHAT：互动时间：8 分钟（同桌互查描点结果）。\nS6-CHAT：作业：完成课本第 32 页第 1、2 题。";
            DraftSave(CHAT_DRAFT);
            var stubBeforeChat = StubLines();
            WaitUntil(() => HasId(desk, "TeachingOutcomeAskChat"), 12000, "outcome overlay offers bringing the saved draft back to chat");
            ClickId(desk, "TeachingOutcomeAskChat");
            WaitUntil(() => main.TaskArea.IsVisible && !desk.IsVisible, 12000, "bringing the draft to chat opens the original chat timeline");
            Assert(main.Prompt.Text == "", "bringing the draft to chat does not auto-send a question");
            const string Q8 = "请帮我检查这份教案草稿的互动时间安排是否合理";
            main.Prompt.Text = Q8;
            Pump(150);
            Assert(main.ReferenceBarVisible && main.CurrentReference is { Kind: ChatReferenceKind.OutcomeDocument }, $"the saved draft is offered as the chat reference source: visible={main.ReferenceBarVisible} msg={desk.OutcomeMessage}");
            var quote = main.EffectiveQuoteText;
            Assert(quote.Contains("互动时间：8 分钟", StringComparison.Ordinal) && quote.Contains("S6-CHAT：作业：完成课本第 32 页第 1、2 题。", StringComparison.Ordinal)
                && quote.Contains(CHAT_DRAFT, StringComparison.Ordinal), $"the chat reference carries the whole saved 8-minute draft: {quote}");
            Assert(main.CurrentReference!.SourceId == pid && main.ReferenceText.Text.Contains("教案草稿", StringComparison.Ordinal), "the reference source is the bound outcome project's saved draft");
            Assert(StubLines() == stubBeforeChat, "showing the chat reference sends no model request");
            var draftsAtChat = Versions(pid);
            Assert(draftsAtChat.Length == 4 && draftsAtChat.Count(v => Str(v, "kind") == "lesson") == 3 && draftsAtChat.Count(v => Str(v, "kind") == "exercise") == 1,
                "the outcome versions (3 lessons + 1 exercise) stay unchanged when the draft is brought to chat");
            ClickButton(main.Run);
            WaitUntil(() =>
            {
                try { return RealStubPrompts(Q8).Any(p => p.Contains("互动时间：8 分钟", StringComparison.Ordinal)); }
                catch (IOException) { return false; }
            }, 40000, "the real chat turn reaches the loopback model with the 8-minute draft quote");
            var chatPrompt = RealStubPrompts(Q8).First(p => p.Contains("互动时间：8 分钟", StringComparison.Ordinal));
            Console.WriteLine($"[6R] 6B chat prompt length={chatPrompt.Length}; head={chatPrompt[..Math.Min(400, chatPrompt.Length)].Replace('\n', ' ')}");
            Assert(chatPrompt.Contains(Q8, StringComparison.Ordinal) && chatPrompt.Contains(CHAT_DRAFT, StringComparison.Ordinal), "the real tutor request carries the teacher's question and the whole 8-minute saved draft");
            Assert(!chatPrompt.Contains("S6-V2：", StringComparison.Ordinal) && !chatPrompt.Contains("S6-DEL：", StringComparison.Ordinal) && !chatPrompt.Contains("S6-同文：", StringComparison.Ordinal), "the tutor request does not carry older versions or previous unpublished review drafts");
            WaitUntil(() => Equals(GetProp(main, "FollowingActive"), false), 40000, "the real tutor job completes and the chat reply settles");
            Pump(300);
            Assert(StoredDraft(pid) == CHAT_DRAFT && Versions(pid).Length == draftsAtChat.Length, "sending the chat follow-up changes neither the saved outcome draft nor any version");
            Assert(main.Prompt.Text == "", "the sent question is cleared from the composer");
            // 无关问题：不带草稿引用，真实请求里也不出现草稿正文。
            const string QWEATHER = "今天天气怎么样？";
            main.Prompt.Text = QWEATHER;
            Pump(200);
            Assert(!main.ReferenceBarVisible && main.CurrentReference == null && main.EffectiveQuoteText.Length == 0, "an unrelated question carries no outcome draft reference");
            var stubBeforeWeather = StubLines();
            WaitUntil(() => main.Run.IsEnabled, 12000, "composer ready for the unrelated question");
            ClickButton(main.Run);
            WaitUntil(() =>
            {
                try { return RealStubPrompts(QWEATHER).Count == 1; }
                catch (IOException) { return false; }
            }, 40000, "the real unrelated question reaches the loopback model");
            var weatherPrompt = RealStubPrompts(QWEATHER)[0];
            Assert(!weatherPrompt.Contains("互动时间：8 分钟", StringComparison.Ordinal) && !weatherPrompt.Contains("S6-CHAT：", StringComparison.Ordinal), "the real unrelated tutor request carries no sentence from the saved outcome draft");
            WaitUntil(() => Equals(GetProp(main, "FollowingActive"), false), 40000, "the real unrelated tutor job completes");
            Assert(StubLines() == stubBeforeWeather + 1, "the unrelated question makes exactly one more model request");
            Console.WriteLine($"[6R] 6B done: chat request carried the saved 8-minute draft; unrelated request carried none of it");

            Console.WriteLine("[6R] REAL STAGE-6 CHECKS PASSED");
        }
        finally
        {
            try { if (main != null) DisposeShell(main); } catch { }
            try { service.Dispose(); } catch { }
        }
    }
}
