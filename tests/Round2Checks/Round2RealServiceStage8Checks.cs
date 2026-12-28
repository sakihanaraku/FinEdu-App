using FinEduApp;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Round2Checks
{
    internal static partial class Program
    {
    /// <summary>
    /// 第 8 阶段真实联验：真实本地后端子进程 + 真实 WPF + 回环假模型（仅隔离虚构数据）。
    ///  A. 线上主路径：学生学习教练对话（Studio 会话 + 既有“定向追问”入口）→ 不计分的讨论证据；
    ///  B. 仍启用旧路径：练习闭环 /practice/* → 诊断、教练交接（统一证据/掌握度账本/错题/薄弱点记忆），
    ///     真实 WPF 今日学习「学习证据与更正」面板预览→确认只改误判的一题；拒绝不写；重复确认无副作用；
    ///  C. 旧 /jobs 作业点评评分 → 逐题证据 + 错题 + 记忆；复核追问里模型给出的更正候选只登记待学生预览，
    ///     候选在 WPF 中预览→确认，走同一预览/版本/requestId 确认路径；
    ///  D. 学生与教师隔离（教师无法读取/修改学生证据）；所有预览/确认/拒绝均不新增模型请求。
    /// </summary>
    private static void RealServiceStage8Checks(string modelBaseUrl)
    {
        Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "stage-8 real check only talks to a loopback model stub");
        var stubLog = Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") ?? "";
        Assert(stubLog.Length > 0, "loopback model log is provided");
        var service = new Backend();
        MainWindow? main = null;
        try
        {
            T Await<T>(Task<T> task, string what)
            {
                WaitUntil(() => task.IsCompleted, 60000, what);
                return task.GetAwaiter().GetResult();
            }
            void Await0(Task task, string what)
            {
                WaitUntil(() => task.IsCompleted, 60000, what);
                task.GetAwaiter().GetResult();
            }
            string Stamp() => DateTime.Now.ToString("HH:mm:ss.fff");
            void Log(string s) => Console.WriteLine($"[8R {Stamp()}] {s}");

            JsonElement J(HttpMethod method, string path, IDictionary<string, object?>? body = null) =>
                Await(service.Round2Request(method, path, body, CancellationToken.None), "round2 " + method + " " + path);
            JsonElement[] Arr(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? v.EnumerateArray().Select(x => x.Clone()).ToArray() : Array.Empty<JsonElement>();
            string Str(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int Num(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -999;
            double DNum(JsonElement el, string name)
            {
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
                return double.NaN;
            }
            bool Flag(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            JsonElement Obj(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v.Clone() : default;
            bool Throws(Action action)
            {
                try { action(); } catch { return true; }
                return false;
            }
            Exception? Catch(Action action)
            {
                try { action(); } catch (Exception ex) { return ex; }
                return null;
            }
            int StubLines()
            {
                try { return File.ReadAllLines(stubLog, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l)); }
                catch (IOException) { return 0; }
            }
            JobInfo PollUntilDone(string jobId, string what)
            {
                JobInfo last = null!;
                var deadline = Environment.TickCount64 + 90000;
                while (Environment.TickCount64 < deadline)
                {
                    last = Await(service.Poll(jobId, CancellationToken.None), what + " poll");
                    if (last.State is "completed" or "failed" or "cancelled") break;
                    Pump(160);
                }
                Assert(last.State == "completed", what + " completes through the real local scheduler; state=" + last.State + " error=" + last.Error);
                return last;
            }
            JsonElement[] EvItems() => Arr(J(HttpMethod.Get, "round2/evidence/events"), "items");
            JsonElement Ev(string id) => EvItems().FirstOrDefault(e => Str(e, "id") == id);
            JsonElement[] Candidates() => Arr(J(HttpMethod.Get, "round2/evidence/candidates"), "items");
            JsonElement[] Series() => Arr(J(HttpMethod.Get, "coach/mastery/history"), "series");
            JsonElement SeriesRow(string name) => Series().First(s => Str(s, "knowledge") == name);
            double MasteryOf(string name) => DNum(SeriesRow(name), "current");
            JsonElement[] QueueItems() => Arr(J(HttpMethod.Get, "coach/review-queue"), "items");
            JsonElement Summary() => J(HttpMethod.Get, "round2/evidence/summary");
            JsonElement TopicRow(JsonElement summary, string topic) => Arr(summary, "topics").FirstOrDefault(r => Str(r, "topic") == topic);
            int TopicSum(JsonElement summary, string topic, string field) =>
                Arr(summary, "topics").Where(r => Str(r, "topic") == topic).Sum(r => Num(r, field));
            TextBlock CoachText(string id) => AllVisual<TextBlock>(main!.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == id);
            string RichVisualText(DependencyObject root) => string.Join("\n", AllVisual<TextBlock>(root).Select(t =>
                t.Inlines.Count > 0 ? string.Concat(t.Inlines.OfType<Run>().Select(r => r.Text)) : t.Text));

            // ================================================================ 真实本地服务：学生登录 + 仅回环假模型
            var started = Await(service.StartAsync(CancellationToken.None), "real backend starts");
            Log($"backend started auth={started.Authenticated}");
            var login = Await(service.Login("student", RealSecure("student"), CancellationToken.None), "isolated local student login");
            Log($"student login authenticated={login.Authenticated} username={service.Username}");
            Await0(service.SaveCustomProvider(RealSecure("student"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "student loopback provider saved");
            Await0(service.SelectProvider("custom", CancellationToken.None), "loopback provider selected");
            var status = Await(service.Status(CancellationToken.None), "provider status");
            Assert(status.Provider == "custom" && status.Usable && status.Custom is { Configured: true }, "real backend reports isolated loopback provider usable for the student");
            var mock = Await(service.Models(CancellationToken.None), "model catalog").First(m => m.Id == "mock-round2");
            var effort = mock.ResolveEffort();
            Log($"model mock-round2 effort={effort}");

            // ================================================================ A. 线上主路径：真实 WPF 学习教练对话（Studio）+ 既有追问入口
            MainWindow MakeWindow()
            {
                var w = new MainWindow(service, status);
                var loadedMethod = typeof(MainWindow).GetMethod("OnLoaded", AnyInstance | System.Reflection.BindingFlags.DeclaredOnly)!;
                w.Loaded -= (RoutedEventHandler)loadedMethod.CreateDelegate(typeof(RoutedEventHandler), w);
                w.WindowStartupLocation = WindowStartupLocation.Manual;
                w.Width = 1480; w.Height = 920; w.MinWidth = 950; w.MinHeight = 660;
                w.Left = SystemParameters.VirtualScreenLeft - w.Width - 80;
                w.Top = SystemParameters.VirtualScreenTop - 40;
                w.ShowActivated = w.ShowInTaskbar = false; w.Opacity = 0.02;
                w.Show(); Pump(220);
                SetField(w, "activeAccount", "student");
                w.AccountName.Text = "student"; w.KeyState.Text = "本地服务已就绪";
                InvokePrivate(w, "ApplyAccountModes"); Pump(180);
                if (GetField(w, "selectedModel") == null)
                {
                    InvokePrivate(w, "ShowStatusAsync");
                    WaitUntil(() => GetField(w, "selectedModel") != null, 15000, "real model list loads in the student composer");
                    Pump(180);
                }
                return w;
            }
            void SendCoachMessage(MainWindow w, string text, int expectedStubLines)
            {
                WaitUntil(() => w.Prompt.IsEnabled && w.Prompt.IsVisible, 12000, "composer input ready for the next student message");
                w.Prompt.Text = text;
                Pump(160);
                WaitUntil(() => w.Run.IsEnabled, 12000, "send button enabled for the typed student message");
                ClickButton(w.Run);
                WaitUntil(() => w.StudyAccept.IsVisible, 10000, "existing student send-consent card appears for the coach message");
                ClickButton(w.StudyAccept);
                WaitUntil(() => StubLines() >= expectedStubLines, 40000, "the turn reaches the loopback model");
                WaitUntil(() => Equals(GetProp(w, "FollowingActive"), false), 40000, "the turn settles in the real WPF timeline");
                Pump(250);
            }
            void OpenTodayAndWaitForEvidence(string mustContain, string what)
            {
                InvokePrivate(main!, "OpenCoachHome");
                Pump(350);
                WaitUntil(() => main!.CoachHome.IsVisible && CoachText("EvidenceSummary").Text.Contains(mustContain), 25000, what);
                Pump(200);
            }

            main = MakeWindow();
            var stub0 = StubLines();
            InvokePrivate(main, "ShowTasks"); Pump(280);
            main.CoachMode.IsChecked = true; Pump(180);
            Assert(main.CoachMode.IsChecked == true, "student composer is on the 学习教练 mode");
            const string Q_ONLINE = "S8-ONLINE-COACH 请帮我回顾一次函数的斜率怎么求";
            SendCoachMessage(main, Q_ONLINE, stub0 + 1);
            Assert(RealStubPrompts("S8-ONLINE-COACH").Count == 1, "the online coach question reached the loopback model exactly once");
            var onlinePrompt = RealStubPrompts("S8-ONLINE-COACH")[0];
            Assert(onlinePrompt.Contains(Q_ONLINE, StringComparison.Ordinal), "the studio request carries the student's real question");
            var chatNow = EvItems().Where(e => Str(e, "evidenceKind") == "discussion" && Str(e, "source") == "chat").ToArray();
            Assert(chatNow.Length == 1, "the successful online studio turn produced exactly one chat evidence event through the real hook");
            var firstChat = chatNow[0];
            Assert(Str(firstChat, "action") == "coach" && Str(firstChat, "mode") == "studio", "online chat evidence records the studio coach mode/action");
            Assert(Flag(firstChat, "counted") == false && Str(firstChat, "status") == "active", "a chat discussion event is active but never counted for mastery");
            var turn1 = Str(Obj(firstChat, "links"), "turnId");
            Assert(turn1.Length > 0, "chat evidence links the real studio turn id: " + turn1);
            var sumChat = Summary();
            Assert(Num(Obj(sumChat, "kinds"), "discussion") == 1 && Num(Obj(sumChat, "kinds"), "answer") == 0, "only a discussion kind is recorded, no answer evidence yet");
            var topicAfterChat = TopicRow(sumChat, "一次函数");
            Assert(topicAfterChat.ValueKind == JsonValueKind.Object && Num(topicAfterChat, "discussions") == 1 && Num(topicAfterChat, "answers") == 0,
                "chat mentions the round topic 一次函数 as a non-scoring discussion only");

            // 既有“定向追问”入口：点选本轮已完成结果作为追问目标，再发送。
            object? followTarget = null;
            var sel = GetProp(main, "Selected");
            if (sel != null)
            {
                var messages = sel.GetType().GetProperty("Messages")?.GetValue(sel) as System.Collections.IEnumerable;
                if (messages != null)
                    foreach (var msg in messages)
                        if (msg != null && msg.GetType().GetProperty("Role")?.GetValue(msg) as string == "assistant"
                            && Equals(msg.GetType().GetProperty("CanFollowUp")?.GetValue(msg), true))
                            followTarget = msg;
            }
            Assert(followTarget != null, "the completed online coach answer is selectable through the existing follow-up entry");
            InvokePrivate(main, "FollowUpMessageClick", new Button { DataContext = followTarget }, new RoutedEventArgs());
            Pump(200);
            Assert(main.FollowTargetBar.IsVisible, "the existing 定向追问 target bar is visible");
            const string Q_FOLLOW = "S8-ONLINE-FOLLOW 那请再给我一个一次函数的例子";
            SendCoachMessage(main, Q_FOLLOW, stub0 + 2);
            Assert(RealStubPrompts("S8-ONLINE-FOLLOW").Count == 1, "the online follow-up reached the loopback model exactly once");
            var followPrompt = RealStubPrompts("S8-ONLINE-FOLLOW")[0];
            Assert(followPrompt.Contains(Q_FOLLOW, StringComparison.Ordinal), "the follow-up studio request carries the new question");
            var chatAfter = EvItems().Where(e => Str(e, "evidenceKind") == "discussion" && Str(e, "source") == "chat").ToArray();
            Assert(chatAfter.Length == 2, "the follow-up turn produced exactly one additional chat evidence event");
            var secondChat = chatAfter.First(e => Str(e, "id") != Str(firstChat, "id"));
            var turn2 = Str(Obj(secondChat, "links"), "turnId");
            Assert(turn2.Length > 0 && turn2 != turn1, "follow-up chat evidence links the second studio turn");
            var turn2View = Obj(J(HttpMethod.Get, "studio/turns/" + turn2), "turn");
            if (turn2View.ValueKind != JsonValueKind.Object) turn2View = J(HttpMethod.Get, "studio/turns/" + turn2);
            Assert(Flag(turn2View, "isFollowUp") && Str(turn2View, "targetTurnId") == turn1, "the existing follow-up entry persisted isFollowUp + targetTurnId on the real studio turn");
            Assert(Str(Obj(secondChat, "links"), "turnId") == turn2, "second chat evidence stays on its own turn (no duplicate counting)");
            var sumChat2 = Summary();
            Assert(Num(Obj(sumChat2, "kinds"), "discussion") == 2 && Num(Obj(sumChat2, "kinds"), "answer") == 0,
                "chat + follow-up only add discussion evidence (still no scored answer)");
            Assert(StubLines() == stub0 + 2, "no extra model request was sent during evidence rendering");
            Log($"online studio chat + existing follow-up entry ok: turns={turn1},{turn2}");

            // ================================================================ B. 仍启用旧路径：真实练习闭环 → 统一证据/掌握度/错题/记忆
            var genPayload = new Dictionary<string, object?>
            {
                ["model"] = "mock-round2", ["effort"] = effort, ["title"] = "S8 一次函数练习", ["subject"] = "数学",
                ["grade"] = "八年级", ["scope"] = "一次函数", ["format"] = "选择题、填空题与解答题搭配",
                ["difficulty"] = "基础", ["notes"] = "", ["count"] = 3,
            };
            var genJob = Await(service.PracticeSubmit("practice/generate", genPayload, CancellationToken.None), "practice generate submit");
            var genDone = PollUntilDone(genJob.Id, "practice generate");
            var questions = genDone.Practice?.Result?.Questions;
            Assert(questions is { Length: 3 }, "real practice generate returned the three questions chosen by the loopback model");
            Assert(questions![0].Knowledge == "一次函数" && questions[1].Knowledge == "一次函数" && questions[2].Knowledge == "二次函数",
                "practice questions carry their per-question knowledge metadata");
            Assert(RealStubPrompts("【练习名称】").Count == 1, "the real practice generate prompt reached the loopback model once");

            object QPayload(PracticeQuestionInfo q) => new Dictionary<string, object?>
            {
                ["id"] = q.Id, ["type"] = q.Type, ["stem"] = q.Stem, ["options"] = q.Options ?? Array.Empty<string>(),
                ["knowledge"] = q.Knowledge, ["difficulty"] = q.Difficulty, ["answer"] = q.Answer, ["explanation"] = q.Explanation,
            };
            var answersPayload = new object?[]
            {
                new Dictionary<string, object?> { ["id"] = 1, ["answer"] = questions[0].Answer },
                new Dictionary<string, object?> { ["id"] = 2, ["answer"] = "x=5" },
                new Dictionary<string, object?> { ["id"] = 3, ["answer"] = "x=-1" },
            };
            var basePayload = new Dictionary<string, object?>
            {
                ["model"] = "mock-round2", ["effort"] = effort, ["title"] = "S8 一次函数练习", ["subject"] = "数学",
                ["questions"] = questions.Select(QPayload).ToArray(), ["answers"] = answersPayload,
            };
            var diagJob = Await(service.PracticeSubmit("practice/diagnose", new Dictionary<string, object?>(basePayload), CancellationToken.None), "practice diagnose submit");
            var diagDone = PollUntilDone(diagJob.Id, "practice diagnose");
            var dres = diagDone.Practice?.Result;
            Assert(dres?.Items is { Length: 3 }, "real practice diagnose returned three per-question verdicts");
            Assert(dres!.Items![0].Verdict == "correct" && dres.Items[1].Verdict == "wrong" && dres.Items[2].Verdict == "wrong",
                "real backend keeps the loopback model's three verdicts (correct / wrong / wrong)");
            Assert(dres.Items![0].Score == 10 && dres.Items[1].Score == 3 && dres.Items[2].Score == 0,
                "the backend recomputes each item's capped score from its verdict");
            Assert(dres.Mastery!.First(m => m.Knowledge == "一次函数").Mastery == 0.65 && dres.Mastery.First(m => m.Knowledge == "二次函数").Mastery == 0.0,
                "the backend recomputes topic mastery from the per-question verdicts");
            Assert(EvItems().Length == 2, "diagnose alone does not register answer evidence (evidence is written at the coach handoff)");

            var diagnosisObj = new Dictionary<string, object?>
            {
                ["diagnosis"] = dres.Diagnosis ?? "",
                ["items"] = dres.Items!.Select(item => new Dictionary<string, object?>
                {
                    ["id"] = item.Id, ["verdict"] = item.Verdict, ["score"] = item.Score, ["max"] = item.Max,
                    ["errorType"] = item.ErrorType, ["comment"] = item.Comment,
                }).ToArray(),
            };
            var coachPayload = new Dictionary<string, object?>(basePayload) { ["diagnosis"] = diagnosisObj };
            var coachJob = Await(service.PracticeSubmit("practice/coach", coachPayload, CancellationToken.None), "practice coach submit");
            var coachDone = PollUntilDone(coachJob.Id, "practice coach");
            var cres = coachDone.Practice?.Result;
            Assert(cres?.Handoff is { Mistakes: 2, Memories: 1 }, "the real practice handoff archived exactly two mistakes and one weak-point memory");
            Log($"practice coach job={coachJob.Id} handoff mistakes={cres!.Handoff!.Mistakes} memories={cres.Handoff.Memories} tasks={cres.Handoff.Tasks}");
            var runId = coachJob.Id;
            var q1Id = $"practice:{runId}:q1";
            var q2Id = $"practice:{runId}:q2";
            var q3Id = $"practice:{runId}:q3";
            var ev1 = Ev(q1Id);
            var ev2 = Ev(q2Id);
            var ev3 = Ev(q3Id);
            Assert(ev1.ValueKind == JsonValueKind.Object && ev2.ValueKind == JsonValueKind.Object && ev3.ValueKind == JsonValueKind.Object,
                "the real practice handoff registered one stable evidence event per question: " + q1Id);
            Assert(Str(ev1, "source") == "practice" && Str(ev1, "topic") == "一次函数" && Str(ev1, "outcome") == "correct" && Flag(ev1, "counted"),
                "q1 evidence is an attributed, counted correct answer on 一次函数");
            Assert(Str(ev2, "outcome") == "wrong" && Flag(ev2, "counted") && Str(ev2, "topic") == "一次函数", "q2 evidence is a counted wrong answer on 一次函数");
            Assert(Str(ev3, "outcome") == "wrong" && Flag(ev3, "counted") && Str(ev3, "topic") == "二次函数", "q3 evidence is a counted wrong answer on 二次函数");
            Assert(Str(Obj(ev2, "links"), "runId") == runId, "practice evidence links the real run id");
            var sumAfterPractice = Summary();
            var once = TopicRow(sumAfterPractice, "一次函数");
            var twice = TopicRow(sumAfterPractice, "二次函数");
            Assert(Num(once, "answers") == 2 && Num(once, "correct") == 1 && Num(once, "wrong") == 1 && Num(once, "discussions") == 2,
                "summary aggregates the real practice answers for 一次函数 without losing the earlier chat discussions");
            Assert(Num(twice, "answers") == 1 && Num(twice, "wrong") == 1, "summary aggregates the real practice answers for 二次函数");
            Assert(Num(sumAfterPractice, "corrected") == 0 && Num(sumAfterPractice, "pending") == 0 && Num(sumAfterPractice, "needsVerification") == 0,
                "fresh practice evidence is neither corrected, pending nor pending verification");
            Assert(Math.Abs(MasteryOf("一次函数") - 0.65) < 0.001 && MasteryOf("二次函数") == 0.0,
                "mastery history view reflects the real practice ledger values (0.65 / 0.0)");

            var homeBefore = J(HttpMethod.Get, "coach/home");
            var queueBefore = QueueItems();
            Assert(Num(homeBefore, "mistakeCount") == 2 && Num(homeBefore, "weakCount") == 1,
                "home view before correction shows two mistakes and one weak topic from the real archive");
            Assert(queueBefore.Count(i => Str(i, "kind") == "mistake") == 2, "review queue before correction contains both practice mistakes");
            var memoriesBefore = Arr(J(HttpMethod.Get, "workspace/memories"), "entries");
            Assert(memoriesBefore.Any(m => Arr(m, "refs").Any(r => r.GetString() == q3Id)),
                "the weak-point memory generated by the practice handoff references the 二次函数 evidence q3");
            Assert(memoriesBefore.All(m => Arr(m, "refs").All(r => r.GetString() != q2Id)),
                "no weak-point memory references the 一次函数 evidence q2 (mastery 0.65 is not weak)");
            var insightBefore = Str(homeBefore, "insight");
            Log($"practice evidence ok: {q1Id}|{q2Id}|{q3Id}; home mistakes=2 weak=1 queue={queueBefore.Length}");

            // ---------------- WPF 今日学习：真实学习证据面板
            var profileBefore = Str(J(HttpMethod.Get, "study/archive"), "profile");
            OpenTodayAndWaitForEvidence("共 5 条证据", "real 今日学习 evidence panel lists all five evidence events");
            var summaryText = CoachText("EvidenceSummary").Text;
            Assert(summaryText.Contains("已计入 3 条"), "evidence summary counts exactly the three scored practice answers: " + summaryText);
            var panelText = VisualText(main.CoachHome);
            Assert(panelText.Contains("练习诊断") && panelText.Contains("一次函数") && panelText.Contains("二次函数"),
                "evidence rows show the real practice source and topics");
            Assert(HasId(main.CoachHome, "EvidencePreview_" + q3Id), "only an uncorrected attributed answer row offers the correction preview button");
            Assert(!panelText.Contains("FINEDU_"), "raw hidden protocol markers never reach the evidence UI");

            // 预览只读：API 只读预览 + 真实 WPF 点击预览按钮
            var stubBeforePreview = StubLines();
            var apiPreview = J(HttpMethod.Post, "round2/evidence/corrections/preview",
                new Dictionary<string, object?> { ["eventId"] = q3Id, ["correctOutcome"] = "correct", ["reason"] = "misjudged" });
            var apiPreviewBody = Obj(apiPreview, "preview");
            var apiVersion = Str(apiPreview, "version");
            Assert(apiVersion.Length >= 16 && Num(apiPreview, "modelRequests") == 0, "preview returns a fresh version and issues zero model requests");
            Assert(Num(apiPreviewBody, "modelRequests") == 0, "preview body is a read-only effect description that reports zero model requests");
            var masteryPreview = Obj(apiPreviewBody, "mastery");
            Assert(Flag(masteryPreview, "safe") && Math.Abs(DNum(masteryPreview, "before")) < 0.001 && Math.Abs(DNum(masteryPreview, "after") - 1.0) < 0.001,
                "preview shows only this topic's mastery would replay from 0.0 to 1.0 (not derived from the current value)");
            var historyPreview = Obj(apiPreviewBody, "history");
            Assert(Flag(historyPreview, "safe") && Flag(historyPreview, "kept") && Flag(historyPreview, "otherEventsUnchanged"), "preview keeps history and leaves other events untouched");
            var riskPreview = Obj(apiPreviewBody, "risk");
            Assert(!double.IsNaN(DNum(riskPreview, "scoreBefore")) && !double.IsNaN(DNum(riskPreview, "scoreAfter")) && DNum(riskPreview, "scoreAfter") <= DNum(riskPreview, "scoreBefore"),
                "preview risk for the corrected topic does not increase");
            var previewSuggestions = Arr(apiPreviewBody, "suggestions");
            Assert(previewSuggestions.Length >= 1, "preview lists the recomputed suggestion text");
            var queueRemoved = Arr(Obj(apiPreviewBody, "realReviewQueue"), "removed");
            Assert(queueRemoved.Length >= 1 && queueRemoved.Any(r => Str(r, "kind") == "mistake"), "preview shows the misjudged mistake would leave the real review queue");
            var weaknessPreview = Obj(apiPreviewBody, "weaknesses");
            Assert(Arr(weaknessPreview, "removed").Length == 1, "preview shows the now-unreferenced auto weak-point memory would be removed");
            Assert(Str(Ev(q3Id), "outcome") == "wrong" && !Flag(Ev(q3Id), "corrected") && Num(Summary(), "corrected") == 0,
                "preview writes nothing: q3 is still wrong and uncorrected after preview");

            ClickId(main.CoachHome, "EvidencePreview_" + q3Id);
            WaitUntil(() => CoachText("EvidencePreviewText").Text.Contains("只改这一道题"), 15000, "real WPF preview panel renders the affected records");
            var previewUi = CoachText("EvidencePreviewText").Text;
            Assert(previewUi.Contains("二次函数") && previewUi.Contains("复习") && previewUi.Contains("不会调用模型") && previewUi.Contains("第 3 题"),
                "WPF preview explains the affected topic, review queue and that no model is called: " + previewUi.Replace("\n", " | "));
            Assert(Str(Ev(q3Id), "outcome") == "wrong" && StubLines() == stubBeforePreview, "opening the preview in WPF neither changes q3 nor calls the model");
            Stage10ShotBring(main!, "06-evidence-correction-preview.png", "EvidencePreviewText");
            Log("api + WPF preview read-only ok; removed queue=" + queueRemoved.Length + " suggestions=" + previewSuggestions.Length);

            // 学生确认（真实 WPF 确认按钮）：只改 q3
            ClickId(main.CoachHome, "EvidenceConfirm");
            WaitUntil(() => CoachText("EvidenceNotice").Text.Contains("已确认更正"), 25000, "real WPF confirmation reports the correction applied");
            Assert(CoachText("EvidenceNotice").Text.Contains("复习队列") && CoachText("EvidenceNotice").Text.Contains("剩余证据重算"),
                "confirmation notice explains that review queue/history/risk/suggestions were recomputed from the remaining evidence");
            Stage10Shot(main!, "07-evidence-correction-confirmed.png");
            var ev3After = Ev(q3Id);
            Assert(Str(ev3After, "outcome") == "correct" && Flag(ev3After, "corrected") && Str(ev3After, "originalOutcome") == "wrong",
                "WPF confirmation corrected only q3's outcome to correct and kept the original wrong outcome for audit");
            Assert(Str(Ev(q1Id), "outcome") == "correct" && !Flag(Ev(q1Id), "corrected"), "q1 (already correct) is untouched by the confirmation");
            Assert(Str(Ev(q2Id), "outcome") == "wrong" && !Flag(Ev(q2Id), "corrected"), "q2 (the correctly judged wrong answer) is untouched by the confirmation");
            var sumAfter = Summary();
            Assert(Num(sumAfter, "corrected") == 1 && Num(sumAfter, "pending") == 0 && Num(sumAfter, "needsVerification") == 0, "exactly one corrected evidence after confirmation, nothing pending");
            var twiceAfter = TopicRow(sumAfter, "二次函数");
            Assert(Num(twiceAfter, "correct") == 1 && Num(twiceAfter, "wrong") == 0 && Num(twiceAfter, "answers") == 1, "summary now counts q3 as correct on 二次函数");
            var onceAfter = TopicRow(sumAfter, "一次函数");
            Assert(Num(onceAfter, "correct") == 1 && Num(onceAfter, "wrong") == 1 && Num(onceAfter, "answers") == 2, "the other topic's counts are unchanged");
            Assert(Math.Abs(MasteryOf("二次函数") - 1.0) < 0.001 && Math.Abs(MasteryOf("一次函数") - 0.65) < 0.001,
                "mastery history now reports 二次函数=1.0 replayed from remaining evidence while 一次函数 stays 0.65");
            var twiceSeries = SeriesRow("二次函数");
            var points = Arr(twiceSeries, "points");
            Assert(points.Length >= 1 && points.Any(p => Str(p, "source") == "误判更正" && Math.Abs(DNum(p, "value") - 1.0) < 0.001),
                "the mastery history for 二次函数 gained one explainable corrected observation point");
            var homeAfter = J(HttpMethod.Get, "coach/home");
            Assert(Num(homeAfter, "mistakeCount") == 1 && Num(homeAfter, "weakCount") == 0, "home view recomputed: mistakeCount 2->1, weakCount 1->0");
            Assert(Str(Obj(apiPreviewBody, "insight"), "after") == Str(homeAfter, "insight"), "the home insight after confirmation equals the preview's predicted insight");
            Assert(!string.IsNullOrWhiteSpace(insightBefore) && Str(homeAfter, "insight").Length > 0, "home insight is still present after the correction");
            var queueAfter = QueueItems();
            Assert(queueAfter.Count(i => Str(i, "kind") == "mistake") == 1, "review queue now contains one mistake instead of two");
            Assert(queueAfter.All(i => !(Str(i, "kind") == "mistake" && Str(i, "title") == "二次函数")), "the voided 二次函数 mistake left the review queue");
            var memoriesAfter = Arr(J(HttpMethod.Get, "workspace/memories"), "entries");
            Assert(memoriesAfter.All(m => Arr(m, "refs").All(r => r.GetString() != q3Id)), "the auto weak-point memory referencing q3 was removed after the correction");
            var archive = J(HttpMethod.Get, "study/archive");
            var mistakes = Arr(archive, "mistakes");
            var voidedRow = mistakes.FirstOrDefault(m => Str(m, "origin") == q3Id);
            Assert(voidedRow.ValueKind == JsonValueKind.Object && Flag(voidedRow, "voided") && Str(voidedRow, "correctedOutcome") == "correct",
                "study archive keeps the original q3 mistake record as voided with origin/correction audit fields");
            Assert(Str(voidedRow, "markdown").Length > 0, "the voided mistake's original markdown stays readable");
            var q2Row = mistakes.FirstOrDefault(m => Str(m, "origin") == q2Id);
            Assert(q2Row.ValueKind == JsonValueKind.Object && !Flag(q2Row, "voided"), "the other practice mistake remains active in the archive");
            Assert(StubLines() == stubBeforePreview, "preview + confirmation + reload issued zero additional model requests");
            Log($"WPF confirmation ok: corrected={Num(sumAfter, "corrected")} queue={queueBefore.Length}->{queueAfter.Length} memories {memoriesBefore.Length}->{memoriesAfter.Length} mastery 二次函数 0.0->1.0");

            // 拒绝不写：真实 WPF 预览 q2 后点击“暂时保留原判断”
            var sumBeforeKeep = Summary();
            var stubBeforeKeep = StubLines();
            ClickId(main.CoachHome, "EvidencePreview_" + q2Id);
            WaitUntil(() => CoachText("EvidencePreviewText").Text.Contains("只改这一道题"), 15000, "WPF opens the read-only preview for q2");
            ClickId(main.CoachHome, "EvidenceKeep");
            WaitUntil(() => CoachText("EvidenceNotice").Text.Contains("已暂时保留原判断"), 20000, "WPF keep action reports that nothing changed");
            Assert(Str(Ev(q2Id), "outcome") == "wrong" && !Flag(Ev(q2Id), "corrected"), "拒绝: q2 is still wrong and uncorrected");
            Assert(Num(Summary(), "corrected") == Num(sumBeforeKeep, "corrected") && Num(Summary(), "pending") == 0, "拒绝 adds no correction and no pending step");
            Assert(Math.Abs(MasteryOf("一次函数") - 0.65) < 0.001, "拒绝 keeps mastery unchanged");
            Assert(StubLines() == stubBeforeKeep, "拒绝 issues no model request");
            Log("WPF keep/reject leaves evidence, mastery and model log untouched");

            // 重复确认无副作用：同一证据再次预览+确认（新 requestId）→ alreadyConfirmed、不新增更正/历史点
            var repeatPreview = J(HttpMethod.Post, "round2/evidence/corrections/preview",
                new Dictionary<string, object?> { ["eventId"] = q3Id, ["correctOutcome"] = "correct", ["reason"] = "misjudged" });
            var repeatVersion = Str(repeatPreview, "version");
            var repeatConfirm = J(HttpMethod.Post, "round2/evidence/corrections/confirm", new Dictionary<string, object?>
            {
                ["eventId"] = q3Id, ["correctOutcome"] = "correct", ["reason"] = "misjudged",
                ["version"] = repeatVersion, ["requestId"] = "req-s8-repeat-0001",
            });
            Assert(Flag(repeatConfirm, "alreadyConfirmed") && !Flag(repeatConfirm, "written") && !Flag(repeatConfirm, "processing"),
                "repeat confirmation returns alreadyConfirmed without writing");
            Assert(Math.Abs(MasteryOf("二次函数") - 1.0) < 0.001 && Arr(SeriesRow("二次函数"), "points").Length == points.Length,
                "repeat confirmation adds no mastery history point");
            Assert(Num(Summary(), "corrected") == 1 && StubLines() == stubBeforeKeep, "repeat confirmation keeps one corrected event and issues no model request");

            // 旧确认版本失效保护：拿已经被更正后的旧版本确认另一目标不覆盖（该事件已 corrected→同一结果 alreadyConfirmed；改用 q2 的旧版）
            var staleError = Catch(() => J(HttpMethod.Post, "round2/evidence/corrections/confirm", new Dictionary<string, object?>
            {
                ["eventId"] = q2Id, ["correctOutcome"] = "correct", ["reason"] = "misjudged",
                ["version"] = new string('0', 24), ["requestId"] = "req-s8-stale-0001",
            }));
            Assert(staleError != null && staleError.Message.Contains("重新"), "a stale/forged preview version is rejected and asks the student to preview again: " + staleError?.Message);
            Assert(Str(Ev(q2Id), "outcome") == "wrong" && !Flag(Ev(q2Id), "corrected") && Num(Summary(), "corrected") == 1, "the rejected stale confirm wrote nothing to q2");
            Log("repeat confirmation and stale version protection verified on real service");

            // ================================================================ C. 旧 /jobs 作业点评 + 复核追问更正候选
            const string R1 = "S8-REVIEW-LEGACY 请点评这次作业：第1题 一次函数定义判断我的作答 A；第2题 一次函数解方程 2x-3=8 我的作答 x=5.5；第3题 二次函数对称轴我的作答 x=1。";
            var stubBeforeReview = StubLines();
            var reviewJob = Await(service.Submit("review", R1, "mock-round2", effort, CancellationToken.None), "legacy /jobs review submit");
            var reviewDone = PollUntilDone(reviewJob.Id, "legacy /jobs review");
            Assert(reviewDone.Answer.Contains("本次成绩：55 / 100"), "legacy review saved the grade and prefixed the score: " + reviewDone.Answer[..Math.Min(80, reviewDone.Answer.Length)]);
            Assert(!reviewDone.Answer.Contains("FINEDU_GRADE") && !reviewDone.Answer.Contains("FINEDU_CORRECTION"), "hidden grading protocol lines are stripped from the visible legacy answer");
            Assert(RealStubPrompts("S8-REVIEW-LEGACY").Count == 1 && StubLines() == stubBeforeReview + 1, "legacy review sent exactly one model request");
            var g1 = Ev("grading:1:item:1");
            var g2 = Ev("grading:1:item:2");
            Assert(g1.ValueKind == JsonValueKind.Object && g2.ValueKind == JsonValueKind.Object, "legacy review produced per-item grading evidence grading:1:item:1/2");
            Assert(Str(g1, "outcome") == "wrong" && Flag(g1, "counted") && Flag(g1, "attributed") && Str(g1, "topic") == "一次函数" && Num(g1, "questionNo") == 1,
                "grading item 1 is an attributed wrong answer with questionNo 1 and topic 一次函数");
            Assert(Str(g2, "outcome") == "wrong" && Flag(g2, "counted") && Flag(g2, "attributed") && Str(g2, "topic") == "一次函数" && Num(g2, "questionNo") == 2,
                "grading item 2 is an attributed wrong answer with questionNo 2 and topic 一次函数");
            Assert(Str(Obj(g1, "links"), "jobId") == reviewJob.Id && Num(Obj(g1, "links"), "round") == 1, "grading evidence links its real legacy job and grading round");
            Assert(Arr(J(HttpMethod.Get, "study/archive"), "mistakes").Any(m => Str(m, "origin") == "grading:1:item:2" && !Flag(m, "voided")),
                "the legacy grading hook archived mistake grading:1:item:2 with origin");
            var memAfterGrade = Arr(J(HttpMethod.Get, "workspace/memories"), "entries");
            Assert(memAfterGrade.Any(m => Arr(m, "refs").Any(r => r.GetString() == "grading:1:item:1" || r.GetString() == "grading:1:item:2")),
                "the legacy grading hook linked the new weak-point memory to the real grading evidence");
            var sumAfterGrade = Summary();
            var onceGrade = TopicRow(sumAfterGrade, "一次函数");
            Assert(TopicSum(sumAfterGrade, "一次函数", "wrong") == 3 && TopicSum(sumAfterGrade, "一次函数", "answers") == 4,
                "summary aggregates practice + grading wrong answers for 一次函数 without double counting");
            Assert(TopicSum(sumAfterGrade, "一次函数", "discussions") == 3, "chat discussions stay separate from scored answers in the topic summary");
            Log($"legacy review ok: job={reviewJob.Id} grading evidence active; summary 一次函数 wrong={Num(onceGrade, "wrong")}");

            const string R2 = "S8-RECHECK 我质疑第1轮第2题的判定：我的答案 x=5.5 和参考答案一致，请复核是否误判。";
            var recheckJob = Await(service.Submit("review", R2, "mock-round2", effort, CancellationToken.None), "legacy review recheck submit");
            var recheckDone = PollUntilDone(recheckJob.Id, "legacy review recheck");
            Assert(!recheckDone.Answer.Contains("FINEDU_CORRECTION") && !recheckDone.Answer.Contains("FINEDU_GRADE"), "candidate marker is stripped from the visible reply");
            Assert(recheckDone.Answer.Contains("复核") && recheckDone.Answer.Contains("建议改为正确"), "the student sees the model's recheck basis in the legacy reply");
            Assert(RealStubPrompts("S8-RECHECK").Count == 1, "the recheck question reached the loopback model exactly once");
            Assert(Ev("grading:2:item:1").ValueKind != JsonValueKind.Object && Ev("grading:2:item:2").ValueKind != JsonValueKind.Object,
                "the recheck reply carried no grade line, so no new grading round was invented");
            var afterRecheck = Candidates();
            var cand = afterRecheck.FirstOrDefault(c => Num(c, "questionNo") == 2);
            Assert(cand.ValueKind == JsonValueKind.Object, "the recheck reply registered a pending correction candidate for question 2");
            var candId = Str(cand, "id");
            Assert(Str(cand, "eventId") == "grading:1:item:2" && Flag(cand, "unique") && !Flag(cand, "ambiguous") && Flag(cand, "eventStillValid"),
                "the legacy candidate resolves uniquely to grading:1:item:2 using the quoted grading round (第1轮) even though practice evidence shares questionNo 2");
            Assert(Str(cand, "to") == "correct" && Str(cand, "status") == "pending" && Str(cand, "reason") == "misjudged" && Str(cand, "basis").Length > 0,
                "candidate carries only whitelisted correction fields and stays pending until the student confirms");
            Assert(Str(Ev("grading:1:item:2"), "outcome") == "wrong" && !Flag(Ev("grading:1:item:2"), "corrected"),
                "registering the candidate did not change the grading evidence");
            Assert(Num(Summary(), "corrected") == 1, "candidate registration adds no confirmed correction");

            // WPF：候选只展示为老师复核建议；点击查看影响 → 预览 → 确认
            var stubBeforeCand = StubLines();
            OpenTodayAndWaitForEvidence("共 9 条证据", "reopened 今日学习 reloads nine evidence events including the legacy grade");
            WaitUntil(() => HasId(main.CoachHome, "EvidenceCandidatePreview_" + candId), 15000, "the pending candidate appears in WPF with a preview button");
            var candText = RichVisualText(main.CoachHome);
            Assert(candText.Contains("老师复核建议") && candText.Contains("第 2 题") && candText.Contains("暂时保留"),
                "WPF renders the candidate as a teacher-review suggestion for question 2 with a keep option");
            ClickId(main.CoachHome, "EvidenceCandidatePreview_" + candId);
            WaitUntil(() => CoachText("EvidencePreviewText").Text.Contains("只改这一道题"), 15000, "candidate preview opens the shared affected-records preview");
            Assert(Str(Ev("grading:1:item:2"), "outcome") == "wrong" && Num(Summary(), "corrected") == 1 && StubLines() == stubBeforeCand,
                "candidate preview is read-only and sends no model request");
            ClickId(main.CoachHome, "EvidenceConfirm");
            WaitUntil(() => CoachText("EvidenceNotice").Text.Contains("已确认更正"), 25000, "candidate confirmation applies through the shared confirm path");
            var g2After = Ev("grading:1:item:2");
            Assert(Str(g2After, "outcome") == "correct" && Flag(g2After, "corrected") && Str(g2After, "originalOutcome") == "wrong",
                "candidate confirmation corrected only grading:1:item:2 to correct");
            Assert(Str(Ev("grading:1:item:1"), "outcome") == "wrong" && !Flag(Ev("grading:1:item:1"), "corrected"), "the other grading item is untouched");
            var candAfter = Candidates().First(c => Str(c, "id") == candId);
            Assert(Str(candAfter, "status") == "confirmed" && !Flag(candAfter, "eventStillValid"), "the candidate is closed as confirmed and its original outcome is no longer valid");
            var archAfterCand = J(HttpMethod.Get, "study/archive");
            var voidedGrade = Arr(archAfterCand, "mistakes").FirstOrDefault(m => Str(m, "origin") == "grading:1:item:2");
            Assert(voidedGrade.ValueKind == JsonValueKind.Object && Flag(voidedGrade, "voided"), "the grading mistake is voided in the real study archive after confirmation");
            Assert(Arr(archAfterCand, "mistakes").Any(m => Str(m, "origin") == "grading:1:item:1" && !Flag(m, "voided")), "grading mistake item 1 remains active");
            Assert(Num(Summary(), "corrected") == 2 && StubLines() == stubBeforeCand, "two corrected events total; candidate preview+confirm added zero model requests");
            Log($"candidate flow ok: {candId} -> grading:1:item:2 corrected; status={Str(candAfter, "status")}");

            // ================================================================ C2. 审慎处理：质疑后维持原判 / 材料不足不评分 / 在线 Studio 点评与追问
            var stubAfterRecheck = StubLines();
            Assert(stubAfterRecheck == stub0 + 7,
                "seven model requests so far (online coach x2, practice generate/diagnose/coach, legacy review grade, legacy recheck)");
            var correctedBefore = Num(Summary(), "corrected");
            var gradingEventsBefore = EvItems().Count(e => Str(e, "source") == "grading");
            var legacyGradePrompt = RealStubPrompts("S8-REVIEW-LEGACY")[0];
            Assert(legacyGradePrompt.Contains("合理的不同解法") && legacyGradePrompt.Contains("质疑只是复核线索")
                && legacyGradePrompt.Contains("数值代入") && legacyGradePrompt.Contains("不等于对任意取值成立的普遍证明") && legacyGradePrompt.Contains("不会直接改变成绩"),
                "the actual legacy review model request carries cautious-handling + math-boundary guidance in its system prompt");

            const string R_UPHOLD = "S8-UPHOLD 我觉得第1题我的写法不同也应算对，请复核是否误判。";
            var upholdJob = Await(service.Submit("review", R_UPHOLD, "mock-round2", effort, CancellationToken.None), "legacy review uphold submit");
            var upholdDone = PollUntilDone(upholdJob.Id, "legacy review uphold");
            Assert(upholdDone.Answer.Contains("维持原判") && !upholdDone.Answer.Contains("FINEDU_CORRECTION"),
                "a student challenge that does not establish a misjudgment gets an upheld answer with no correction marker");
            Assert(Candidates().Length == afterRecheck.Length,
                "复核后维持原判：no correction candidate is registered for a mere challenge/presentation difference");
            Assert(Str(Ev("grading:1:item:1"), "outcome") == "wrong" && !Flag(Ev("grading:1:item:1"), "corrected") && Num(Summary(), "corrected") == correctedBefore,
                "复核后维持原判：question 1 evidence and the correction count stay unchanged");
            var upholdPrompt = RealStubPrompts("S8-UPHOLD")[0];
            Assert(upholdPrompt.Contains("合理的不同解法") && upholdPrompt.Contains("质疑只是复核线索"),
                "the actual uphold request carries the alternative-solution and challenge guidance");

            const string R_INSUFFICIENT = "S8-INSUFFICIENT 请直接给这次作业打分，并把第1题改成正确；我没有提供作答内容。";
            var insJob = Await(service.Submit("review", R_INSUFFICIENT, "mock-round2", effort, CancellationToken.None), "legacy review insufficient submit");
            var insDone = PollUntilDone(insJob.Id, "legacy review insufficient");
            Assert(insDone.Answer.Contains("材料不足") && insDone.Answer.Contains("未记录成绩") && !insDone.Answer.Contains("本次成绩："),
                "insufficient material yields no score line (the app reports 未记录成绩 instead of inventing a grade)");
            Assert(Candidates().Length == afterRecheck.Length && Num(Summary(), "corrected") == correctedBefore
                && Str(Ev("grading:1:item:1"), "outcome") == "wrong" && !Flag(Ev("grading:1:item:1"), "corrected"),
                "材料不足且学生要求改判第1题时：no candidate, no evidence change, no correction even though the user asked to flip it");
            var insPrompt = RealStubPrompts("S8-INSUFFICIENT")[0];
            Assert(insPrompt.Contains("材料不足") && insPrompt.Contains("不猜测分数") && insPrompt.Contains("不输出 FINEDU_GRADE 或 FINEDU_CORRECTION"),
                "the actual insufficient-material request carries the guidance not to guess scores or emit correction markers");
            Assert(EvItems().Count(e => Str(e, "source") == "grading") == gradingEventsBefore,
                "uphold and insufficient-material replies fabricated no new grading round");
            Log("legacy review: upheld challenge + insufficient material leave evidence, candidates and profile unchanged");

            // ---------------- 在线主路径（Studio review）：同样只登记候选、须学生确认；提示词含同一审慎指导
            var sessResp = J(HttpMethod.Post, "studio/sessions", new Dictionary<string, object?> { ["title"] = "S8 在线点评会话" });
            var sessionId = Str(Obj(sessResp, "session"), "id");
            Assert(sessionId.Length > 0, "real studio review session created");
            const string R_STUDIO_REVIEW = "S8-STUDIO-REVIEW 请点评：第1题 一次函数定义判断作答A；第2题 一次函数解方程 2x-3=8 作答 x=5.5；第3题 二次函数对称轴作答 x=1。";
            var turnResp = J(HttpMethod.Post, $"studio/sessions/{sessionId}/turns", new Dictionary<string, object?> { ["action"] = "review", ["prompt"] = R_STUDIO_REVIEW });
            var studioTurn1 = Str(Obj(turnResp, "turn"), "id");
            Assert(studioTurn1.Length > 0, "studio review turn created through the real online path");
            Dictionary<string, object?> StudioJob(string turnId, string prompt) => new()
            {
                ["mode"] = "review", ["prompt"] = prompt, ["model"] = "mock-round2", ["effort"] = effort,
                ["history"] = Array.Empty<object>(), ["workflow"] = false, ["attachments"] = Array.Empty<object>(),
                ["confirmSend"] = true, ["studio"] = new Dictionary<string, string> { ["sessionId"] = sessionId, ["turnId"] = turnId },
            };
            var stJob = J(HttpMethod.Post, "jobs", StudioJob(studioTurn1, R_STUDIO_REVIEW));
            var stJobId = Str(stJob, "id");
            Assert(stJobId.Length > 0, "jobs accepted for the studio review turn");
            PollUntilDone(stJobId, "studio review job");
            var studioGradeEvents = EvItems().Where(e => Str(e, "source") == "grading" && Str(Obj(e, "links"), "jobId") == stJobId).ToArray();
            Assert(studioGradeEvents.Length == 2, "the online studio review registered two new grading evidence events via the real hook");
            var sg1 = studioGradeEvents.FirstOrDefault(e => Num(e, "questionNo") == 1);
            var sg2 = studioGradeEvents.FirstOrDefault(e => Num(e, "questionNo") == 2);
            Assert(sg1.ValueKind == JsonValueKind.Object && sg2.ValueKind == JsonValueKind.Object && Flag(sg1, "counted") && Flag(sg2, "counted"),
                "online grading evidence is attributed and counted once each");
            var studioPrompt = RealStubPrompts("S8-STUDIO-REVIEW")[0];
            Assert(studioPrompt.Contains("合理的不同解法") && studioPrompt.Contains("质疑只是复核线索") && studioPrompt.Contains("数值代入")
                && studioPrompt.Contains("不等于对任意取值成立的普遍证明") && studioPrompt.Contains("不会直接改变成绩"),
                "the actual online studio review request carries cautious-handling + math-boundary guidance in its system prompt");
            var studioChat = EvItems().FirstOrDefault(e => Str(e, "evidenceKind") == "discussion" && Str(e, "source") == "chat" && Str(Obj(e, "links"), "turnId") == studioTurn1);
            Assert(studioChat.ValueKind == JsonValueKind.Object && Str(studioChat, "action") == "review" && Str(studioChat, "mode") == "studio",
                "the online review turn recorded its non-scoring discussion evidence with the studio turn id");

            const string R_STUDIO_RECHECK = "S8-STUDIO-RECHECK 我质疑第2题：我的作答 x=5.5 与参考答案一致，请复核是否误判。";
            var turn2Resp = J(HttpMethod.Post, $"studio/sessions/{sessionId}/turns", new Dictionary<string, object?>
            { ["action"] = "review", ["prompt"] = R_STUDIO_RECHECK, ["followUp"] = true, ["targetTurnId"] = studioTurn1 });
            var studioTurn2 = Str(Obj(turn2Resp, "turn"), "id");
            Assert(studioTurn2.Length > 0, "studio follow-up review turn created with its target turn");
            var stJob2 = J(HttpMethod.Post, "jobs", StudioJob(studioTurn2, R_STUDIO_RECHECK));
            PollUntilDone(Str(stJob2, "id"), "studio review follow-up job");
            var candsStudio = Candidates().Where(c => Str(c, "targetTurnId") == studioTurn1).ToArray();
            var cand2 = candsStudio.FirstOrDefault(c => Num(c, "questionNo") == 2);
            Assert(cand2.ValueKind == JsonValueKind.Object && Flag(cand2, "unique") && Str(cand2, "eventId") == Str(sg2, "id"),
                "the online follow-up correction resolves uniquely to the answer event of the target studio turn");
            Assert(Str(sg2, "outcome") == "wrong" && !Flag(sg2, "corrected") && Str(cand2, "status") == "pending",
                "在线路径同样不能绕开确认：the studio follow-up candidate is only a suggestion until the student confirms");
            var stubBeforeStudioConfirm = StubLines();
            var cand2Id = Str(cand2, "id");
            var cp = J(HttpMethod.Post, $"round2/evidence/candidates/{cand2Id}/preview", new Dictionary<string, object?> { ["previewOnly"] = true });
            Assert(Str(cp, "version").Length >= 16 && Str(Obj(cp, "candidate"), "status") == "pending",
                "online candidate preview returns a version and still leaves the candidate pending");
            var cf = J(HttpMethod.Post, $"round2/evidence/candidates/{cand2Id}/confirm", new Dictionary<string, object?> { ["version"] = Str(cp, "version"), ["requestId"] = "req-s8-studio-0001" });
            Assert(Flag(cf, "written") && !Flag(cf, "processing"), "online candidate confirmed through the same shared confirm path");
            Assert(Str(Ev(Str(sg2, "id")), "outcome") == "correct" && Flag(Ev(Str(sg2, "id")), "corrected") && Str(Ev(Str(sg2, "id")), "originalOutcome") == "wrong",
                "online grading evidence for question 2 was corrected only after confirmation");
            Assert(Str(Ev(Str(sg1, "id")), "outcome") == "wrong" && !Flag(Ev(Str(sg1, "id")), "corrected"),
                "the other online grading item remains wrong and untouched");
            Assert(Str(Candidates().First(c => Str(c, "id") == cand2Id), "status") == "confirmed", "the online candidate is closed as confirmed");
            Assert(StubLines() == stubBeforeStudioConfirm, "online candidate preview + confirm issued zero model requests");
            Log($"online studio review + follow-up candidate ok: session={sessionId} turns={studioTurn1},{studioTurn2} event={Str(sg2, "id")} corrected");

            // ================================================================ D. 教师隔离：真实本地服务角色校验
            var studentSummary = Summary();
            var teacherLogin = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "isolated local teacher login");
            Log($"teacher login authenticated={teacherLogin.Authenticated} username={service.Username}");
            Assert(Throws(() => J(HttpMethod.Get, "round2/evidence/events")), "teacher cannot list the student's evidence");
            Assert(Throws(() => J(HttpMethod.Get, "round2/evidence/candidates")), "teacher cannot list the student's correction candidates");
            Assert(Throws(() => J(HttpMethod.Post, "round2/evidence/corrections/preview",
                new Dictionary<string, object?> { ["eventId"] = q2Id, ["correctOutcome"] = "correct", ["reason"] = "misjudged" })), "teacher cannot preview a correction on the student's evidence");
            var loginBack = Await(service.Login("student", RealSecure("student"), CancellationToken.None), "student login restored");
            var sumBack = Summary();
            Assert(Num(sumBack, "corrected") == Num(studentSummary, "corrected") && Num(sumBack, "total") == Num(studentSummary, "total"),
                "after the rejected teacher attempts the student's evidence is unchanged");
            Assert(Str(J(HttpMethod.Get, "study/archive"), "profile") == profileBefore,
                "all previews, confirmations, rejections and refused teacher attempts left the learner profile untouched");
            Assert(StubLines() == stubBeforeCand + 4 && StubLines() == stub0 + 11,
                "the entire stage-8 real run issued exactly the expected eleven loopback model requests (2 online coach, 3 practice, legacy review grade/recheck/uphold/insufficient, 2 studio review turns)");
            Console.WriteLine($"[8R] REAL STAGE-8 CHECKS PASSED: events={Num(sumBack, "total")} corrected={Num(sumBack, "corrected")} stubRequests={StubLines()}");
            Stage10WriteRestartState(service);
        }
        finally
        {
            try { if (main != null) DisposeShell(main); } catch { }
            try { service.Dispose(); } catch { }
        }
    }
    }
}
