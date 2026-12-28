using FinEduApp;
using System.Collections;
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
        /// 第 9 阶段真实联验：真实本地后端子进程 + 真实 WPF + 回环假模型（仅隔离虚构数据）。
        /// 9A：新用户只浏览不判能力；真实 WPF 练习闭环（生成→查看提示→作答→诊断→交教练）经真实 /practice/*
        ///     产生带 difficulty/hintUsed 的可比证据；成长反馈在 WPF 展示真实变化与依据；跳过验证 / 忽略提醒 /
        ///     停止提醒真实生效且不改证据、自评、整理本或触发模型；自评差异只提示。
        /// 9B：个人成长地图默认、只显示有效接触；浏览简介不入图；局部拓展只读；真实 Studio 教练讨论自动纳入；
        ///     修改归类 / 移除记录 / 重建不复活；学习档案快捷入口直达同一张地图；窄窗可读。
        /// </summary>
        private static void RealServiceStage9Checks(string modelBaseUrl)
        {
            Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "stage-9 real check only talks to a loopback model stub");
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
                void Log(string s) => Console.WriteLine($"[9R {Stamp()}] {s}");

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
                int StubLines()
                {
                    try { return File.ReadAllLines(stubLog, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l)); }
                    catch (IOException) { return 0; }
                }
                Dictionary<string, int> StubKinds()
                {
                    var counts = new Dictionary<string, int>();
                    try
                    {
                        foreach (var line in File.ReadAllLines(stubLog, Encoding.UTF8))
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            try
                            {
                                using var doc = JsonDocument.Parse(line);
                                if (doc.RootElement.TryGetProperty("s9Kind", out var k) && k.ValueKind == JsonValueKind.String)
                                {
                                    var key = k.GetString() ?? "?";
                                    counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
                                }
                            }
                            catch (JsonException) { }
                        }
                    }
                    catch (IOException) { }
                    return counts;
                }
                JsonElement[] EvItems() => Arr(J(HttpMethod.Get, "round2/evidence/events"), "items");
                string EvSnap() => string.Join("\n", EvItems().Select(e => $"{Str(e, "id")}|{Str(e, "outcome")}|{Flag(e, "corrected")}|{Str(e, "topic")}"));
                string ProfileText() => Str(J(HttpMethod.Get, "study/archive"), "profile");
                JsonElement GrowthFeedback() => J(HttpMethod.Get, "round2/growth/feedback");
                JsonElement GrowthMap() => J(HttpMethod.Get, "round2/growth/map");
                JsonElement GrowthNodeBy(string topic) => Arr(GrowthMap(), "nodes").FirstOrDefault(n => Str(n, "topic") == topic);
                JsonElement GrowthTopic(string topic) => Arr(GrowthFeedback(), "topics").FirstOrDefault(t => Str(t, "topic") == topic);
                JsonElement[] GrowthObs(string topic) => Arr(GrowthTopic(topic), "observations");
                void StubUnchanged(int before, string what) => Assert(StubLines() == before, what + "：不应新增模型请求");

                TextBlock CText(string id) => AllVisual<TextBlock>(main!.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == id);
                FrameworkElement CEl(string id) => AllVisual<FrameworkElement>(main!.CoachHome).First(e => AutomationProperties.GetAutomationId(e) == id);
                // MarkdownView 用 Inlines/Runs 渲染正文（TextBlock.Inlines），另把 MarkdownView.Text 也计入，
                // 避免“解析没有提前出现”这类否定断言因为普通 VisualText 读不到正文而空过。
                string RichVisualText(DependencyObject root) => string.Join("\n",
                    AllVisual<TextBlock>(root).Select(t => t.Inlines.Count > 0 ? string.Concat(t.Inlines.OfType<Run>().Select(r => r.Text)) : t.Text)
                        .Concat(AllVisual<MarkdownView>(root).Select(m => m.Text)));
                Button? CButton(string id) => AllVisual<Button>(main!.CoachHome).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == id);
                Button CButtonPrefix(string prefix) => AllVisual<Button>(main!.CoachHome).FirstOrDefault(b => AutomationProperties.GetAutomationId(b).StartsWith(prefix, StringComparison.Ordinal))
                    ?? throw new Exception("CoachHomeView button with AutomationId prefix not found: " + prefix);
                void ClickC(string id) => ClickId(main!.CoachHome, id);
                int CoachNodeCount() => AllVisual<Button>(main!.CoachHome).Count(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthNode_", StringComparison.Ordinal));
                void OpenCoachHomeAndWait(string summaryContains)
                {
                    InvokePrivate(main!, "OpenCoachHome");
                    Pump(350);
                    WaitUntil(() => main!.CoachHome.IsVisible && CText("GrowthSummary").Text.Contains(summaryContains, StringComparison.Ordinal),
                        30000, "CoachHome growth feedback loaded (" + summaryContains + ")");
                    Pump(250);
                }
                void GoGraphTab()
                {
                    if ((string?)GetField(main!.CoachHome, "activeTab") != "graph")
                    {
                        ClickC("CoachTab_graph");
                        Pump(300);
                    }
                    WaitUntil(() => GetField(main!.CoachHome, "GraphPage") is FrameworkElement page && page.Visibility == Visibility.Visible,
                        8000, "知识图谱 tab visible");
                }
                Expander BasisExpander(string headerPart) =>
                    AllVisual<Expander>(main!.CoachHome).FirstOrDefault(e => e.Header is string h && h.Contains(headerPart, StringComparison.Ordinal))
                    ?? throw new Exception("growth basis expander not found: " + headerPart);

                // ======================================================= 真实本地服务 + 仅回环假模型
                var started = Await(service.StartAsync(CancellationToken.None), "real backend starts");
                Log($"backend started auth={started.Authenticated}");
                var login = Await(service.Login("student", RealSecure("student"), CancellationToken.None), "isolated local student login");
                Assert(login.Authenticated, "isolated local student login succeeds");
                Await0(service.SaveCustomProvider(RealSecure("student"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                    new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "student loopback provider saved");
                Await0(service.SelectProvider("custom", CancellationToken.None), "loopback provider selected");
                var status = Await(service.Status(CancellationToken.None), "provider status");
                Assert(status.Provider == "custom" && status.Usable && status.Custom is { Configured: true }, "real backend reports isolated loopback provider usable");
                var mock = Await(service.Models(CancellationToken.None), "model catalog").First(m => m.Id == "mock-round2");
                var effort = mock.ResolveEffort();
                var stubStart = StubLines();
                Assert(stubStart == 0, "fresh loopback model log starts empty: " + stubStart);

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

                main = MakeWindow();

                // ======================================================= 9A-0 新用户只浏览：不判能力、不请求模型、不改记录
                var evSnap0 = EvSnap();
                var prof0 = ProfileText();
                InvokePrivate(main, "OpenCoachHome"); Pump(400);
                WaitUntil(() => main.CoachHome.IsVisible && CText("GrowthSummary").Text.Contains("真实作答 0 次"), 25000, "new-user growth feedback loads with zero answers");
                Pump(200);
                Assert(CText("GrowthSummary").Text.Contains("有效讨论 0 次") && CText("GrowthSummary").Text.Contains("自评 0 条"), "new user growth summary shows zero facts");
                var newUserText = VisualText(main.CoachHome);
                Assert(newUserText.Contains("个人成长反馈") && newUserText.Contains("暂时没有足够可比较的记录来判断变化"), "new user sees honest insufficient-data feedback");
                Assert(newUserText.Contains("未记录是否使用提示") && newUserText.Contains("不称“独立完成”"), "new user is not called independent; missing hint records stay unknown");
                Assert(newUserText.Contains("还没有可据以判断的学习证据") || newUserText.Contains("先积累几次真实作答"), "new user feedback explains how evidence accumulates");
                Assert(StubLines() == stubStart && EvSnap() == evSnap0 && ProfileText() == prof0, "opening growth feedback on empty data writes nothing and requests no model");
                Log("empty new-user growth feedback ok: honest insufficient-data, no writes, no model requests");

                // 停止提醒 / 恢复提醒在真实本地服务与真实 WPF 上生效，不改证据/自评/整理本、不请求模型
                ClickC("GrowthStopReminders");
                WaitUntil(() => CText("GrowthNotice").Text.Contains("已停止全部提醒"), 15000, "WPF stop-reminders reports applied");
                WaitUntil(() => Flag(GrowthFeedback(), "remindersStopped"), 8000, "backend persists remindersStopped after WPF click");
                Assert(Arr(GrowthFeedback(), "reminders").Length == 0, "stopped reminders: feedback returns no reminders");
                Assert(StubLines() == stubStart && EvSnap() == evSnap0 && ProfileText() == prof0, "stopping reminders changed no evidence/profile and issued no model request");
                InvokePrivate(main, "OpenCoachHome"); Pump(350);
                WaitUntil(() => main.CoachHome.IsVisible && CButton("GrowthResumeReminders") is { IsVisible: true } && CText("GrowthSummary").Text.Contains("真实作答 0 次"), 25000, "stop-reminders state persists across reopening CoachHome");
                ClickC("GrowthResumeReminders");
                WaitUntil(() => CText("GrowthNotice").Text.Contains("已恢复提醒"), 15000, "WPF resume-reminders reports applied");
                WaitUntil(() => !Flag(GrowthFeedback(), "remindersStopped"), 8000, "backend persists reminders resumed");
                Assert(StubLines() == stubStart && EvSnap() == evSnap0 && ProfileText() == prof0, "resuming reminders changed no evidence/profile and issued no model request");
                Log("stop/resume reminders real WPF + backend ok: persisted, evidence/profile/model untouched");

                // ======================================================= 9B-0 默认个人成长地图（空）与完整学科视图只读
                GoGraphTab();
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible && CEl("SubjectGraphPanel").Visibility == Visibility.Collapsed, 8000, "知识图谱 defaults to 个人成长地图");
                WaitUntil(() => VisualText(main.CoachHome).Contains("你的个人成长地图还是空的"), 8000, "empty personal map explains valid contact rule");
                Assert(CoachNodeCount() == 0, "new user's personal map shows no invented concept nodes");
                var emptyMapText = VisualText(main.CoachHome);
                Assert(emptyMapText.Contains("只有真实作答或围绕知识点的有效讨论才会入图") && emptyMapText.Contains("不会记为学会"), "empty map states valid-contact rule and preview is not learning");
                Assert(HasId(main.CoachHome, "GrowthEmptyAsk"), "empty map offers the existing coach question entry");
                var stubBeforeViews = StubLines();
                ClickC("GrowthView_subject");
                WaitUntil(() => CEl("SubjectGraphPanel").Visibility == Visibility.Visible && CEl("PersonalGraphPanel").Visibility == Visibility.Collapsed, 8000, "switch to 学科知识图谱");
                ActuallySubjectViewLoaded();
                void ActuallySubjectViewLoaded()
                {
                    // 原学科列表/详情沿用上游 CoachGraph，不在此新写数据
                    WaitUntil(() => AllVisual<Button>(main!.CoachHome).Any(b => AutomationProperties.GetAutomationId(b).StartsWith("CoachSubject_", StringComparison.Ordinal)), 8000, "upstream subject list visible in subject view");
                }
                Pump(250);
                var subjectChips = AllVisual<Button>(main.CoachHome).Count(b => AutomationProperties.GetAutomationId(b).StartsWith("CoachSubject_", StringComparison.Ordinal));
                Assert(subjectChips >= 4, "subject view shows 全部 + 3 subject chips from upstream graph: " + subjectChips);
                Assert(VisualText(main.CoachHome).Contains("知识点关联与前置追溯"), "original subject graph heading is preserved");
                Assert(StubLines() == stubBeforeViews && EvSnap() == evSnap0 && ProfileText() == prof0, "switching to full subject view adds no learning evidence or model request");
                ClickC("GrowthView_personal");
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible, 8000, "switch back to 个人成长地图");
                Assert(CoachNodeCount() == 0 && StubLines() == stubBeforeViews, "switching back keeps the personal map empty and issues no model request");
                Log("graph default personal / subject view read-only switching ok; subject chips=" + subjectChips);

                // ======================================================= 9A-1 真实 WPF 练习闭环：生成→提示→作答→诊断→交教练
                int Exercise(string title, bool useHints, string answerPrefix, int expectedAnswersAfter)
                {
                    // 从今日学习/成长反馈返回练习：界面里用户点击已选中的「练习生成」入口（ModeItemClick）即可回到练习页。
                    if (!main!.PracticeLoop.IsVisible && main.QuizMode.IsChecked == true)
                    {
                        InvokePrivate(main, "ModeItemClick", main.QuizMode, new RoutedEventArgs());
                        Pump(250);
                    }
                    EnterPractice(main!);
                    var view = main!.PracticeLoop;
                    WaitUntil(() => view.WelcomePanel.Visibility == Visibility.Visible || view.RecordPanel.Visibility == Visibility.Visible, 12000, "practice page loaded for " + title);
                    if (view.WelcomePanel.Visibility == Visibility.Visible && view.WelcomeNewButton.IsEnabled)
                    {
                        ClickButton(view.WelcomeNewButton); Pump(150);
                    }
                    if (view.CreatePanel.Visibility != Visibility.Visible)
                    {
                        ClickButton(view.NewRecordButton); Pump(150);
                    }
                    view.NewTitleBox.Text = title;
                    view.NewSubjectBox.Text = "数学";
                    view.NewGradeBox.Text = "八年级";
                    Pump(120);
                    ClickButton(view.CreateConfirmButton);
                    Pump(200);
                    WaitUntil(() => view.RecordPanel.Visibility == Visibility.Visible && HasId(view, "PracticeStartGenerate"), 8000, "practice record created: " + title);
                    WaitUntil(() => AllVisual<Button>(view).Any(b => AutomationProperties.GetAutomationId(b) == "PracticeStartGenerate" && b.IsEnabled), 15000, "practice generate enabled (models loaded)");
                    var before = StubLines();
                    ClickId(view, "PracticeStartGenerate");
                    WaitUntil(() => view.IsGenerating, 8000, "practice generating: " + title);
                    WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeToSubmit"), 90000, "practice generation finished: " + title);
                    Assert(StubLines() == before + 1, "practice generation sent exactly one loopback model request");
                    Pump(200);
                    ClickId(view, "PracticeToSubmit");
                    WaitUntil(() => HasId(view, "PracticeHint_1"), 6000, "submit stage shows the per-question hint control");
                    var submitRec = GetField(view, "current");
                    var qItems = (submitRec?.GetType().GetProperty("Questions")?.GetValue(submitRec) as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
                    Assert(qItems.Count == 4, "practice record holds the four generated questions");
                    string QText(int idx, string name) => qItems[idx - 1].GetType().GetProperty(name)?.GetValue(qItems[idx - 1]) as string ?? "";
                    var submitText = RichVisualText(view);
                    for (int i = 1; i <= 4; i++)
                    {
                        var explanation = QText(i, "Explanation");
                        Assert(explanation.Length > 5 && !submitText.Contains(explanation),
                            "generated explanation that contains the reference answer is NOT shown in the submit stage before diagnosis: q" + i);
                    }
                    Assert(submitText.Contains("没打开只表示没看本应用提示，不代表独立完成"),
                        "submit stage states that not opening the app hint does not mean independent completion");
                    if (useHints)
                    {
                        for (int i = 1; i <= 4; i++)
                        {
                            int qid = i;
                            WaitUntil(() => FindButton(view, $"PracticeHint_{qid}") is { IsEnabled: true }, 6000, "hint button enabled before use: " + qid);
                            ClickId(view, $"PracticeHint_{qid}");
                            Pump(160);
                            WaitUntil(() => HasId(view, $"PracticeHintText_{qid}"), 6000, "hint content appears after clicking: " + qid);
                            var hintBox = AllVisual<Border>(view).First(b => AutomationProperties.GetAutomationId(b) == $"PracticeHintText_{qid}");
                    var hintText = RichVisualText(hintBox);
                            Assert(hintText.Contains("思路提示") && hintText.Contains("不包含标准答案或完整解析") && hintText.Length > 12,
                                "hint is a local knowledge/step hint that states it is not the answer or full explanation");
                            Assert(!hintText.Contains(QText(qid, "Explanation")) && !hintText.Contains(QText(qid, "Answer")),
                                "clicked hint never reveals the question's standard answer or full explanation: q" + qid);
                            var usedBtn = FindButton(view, $"PracticeHint_{qid}");
                            Assert(usedBtn != null && !usedBtn.IsEnabled && Equals(usedBtn.Content, "已使用提示"), "after clicking, the question is marked as used-hint in the real UI");
                        }
                    }
                    for (int i = 1; i <= 4; i++)
                    {
                        var answerBox = AllVisual<TextBox>(view).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == $"PracticeAnswer_{i}");
                        Assert(answerBox != null, "answer box exists for question " + i);
                        answerBox!.Text = answerPrefix + i;
                        Pump(50);
                    }
                    Pump(150);
                    before = StubLines();
                    ClickId(view, "PracticeSubmitDiagnose");
                    WaitUntil(() => view.IsGenerating || HasId(view, "PracticeSubmitDiagnose"), 8000, "practice diagnose started: " + title);
                    WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeSubmitDiagnose"), 90000, "practice diagnosis finished: " + title);
                    Assert(StubLines() == before + 1, "practice diagnosis sent exactly one loopback model request");
                    // 真实用户点击阶段条上的「03 诊断结果」查看诊断，再交给教练
                    var diagnoseTab = AllVisual<Button>(view).FirstOrDefault(b => (b.Tag as string) == "diagnose");
                    Assert(diagnoseTab != null, "stage strip offers the diagnose stage after the diagnosis completes");
                    ClickButton(diagnoseTab!);
                    Pump(200);
                    WaitUntil(() => HasId(view, "PracticeSubmitCoach"), 6000, "diagnose stage shows the coach handoff button");
                    var diagnoseText = RichVisualText(view);
                    for (int i = 1; i <= 4; i++)
                        Assert(diagnoseText.Contains(QText(i, "Explanation")),
                            "after submitting, the original diagnose-stage ReviewCard still shows the full explanation: q" + i);
                    ClickId(view, "PracticeSubmitCoach");
                    WaitUntil(() => !view.IsGenerating && HasId(view, "PracticeToCoach"), 90000, "practice handoff/coach analysis finished: " + title);
                    Assert(StubLines() == before + 2, "practice handoff sent exactly one loopback model request");
                    // 桌面练习记录里保存了真实的逐题提示状态（不是填问卷，而是点击“查看提示”的行为记录）
                    var rec = GetField(view, "current");
                    var hintList = (rec?.GetType().GetProperty("HintUsed")?.GetValue(rec) as IEnumerable)?.Cast<object?>().ToList();
                    Assert(hintList != null && hintList.Count == 4, "desktop practice record stores per-question hint state");
                    if (useHints) Assert(hintList!.All(h => Equals(h, true)), "all four questions persist hintUsed=true after clicking their hints");
                    else Assert(hintList!.All(h => Equals(h, false)), "answers submitted through the new UI explicitly record hintUsed=false when no hint was opened");
                    WaitUntil(() => Num(Obj(GrowthFeedback(), "counts"), "answers") == expectedAnswersAfter, 20000, "feedback counts real practice answers: " + expectedAnswersAfter);
                    return 0;
                }

                // A：一次函数 4 题都答错，未使用提示 → 真实证据带 difficulty/hintUsed
                Exercise("S9-COMPARE-A", false, "S9-WRONG-", 4);
                var fbA = GrowthFeedback();
                var obsA = GrowthObs("一次函数");
                Assert(obsA.Length == 4, "attempt A produced four real answer observations for 一次函数");
                Assert(obsA.All(o => Flag(o, "hintRecorded") && Str(o, "hintLabel") == "未使用提示" && Str(o, "difficultyLabel") == "基础" && Str(o, "questionType") == "choice"),
                    "real practice evidence carries recorded difficulty/hint/question type from the desktop UI");
                Assert(obsA.All(o => Flag(o, "comparisonEligible")), "attempt A observations are eligible for guarded comparison");
                Assert(Arr(fbA, "stuck").Any(s => Str(s, "topic") == "一次函数" && Str(s, "kind") == "recent_wrong"), "attempt A explains the stuck point as specific facts, not ability loss");
                Log("practice attempt A ok: 4 wrong answers with explicit hintUsed=false / difficulty 基础 / choice");

                // B：一次函数 4 题都答对，未使用提示 → 同条件可比：0% → 100%
                Exercise("S9-COMPARE-B", false, "S9-RIGHT-", 8);
                var fbB = GrowthFeedback();
                var topicB = GrowthTopic("一次函数");
                Assert(Flag(topicB, "comparable"), "with two same-condition real attempts the topic becomes comparable");
                var changeB = Obj(topicB, "change");
                Assert(Str(changeB, "kind") == "accuracy" && Math.Abs(DNum(changeB, "from")) < 0.001 && Math.Abs(DNum(changeB, "to") - 1.0) < 0.001,
                    "real evidence shows a 0% → 100% change (not full-chapter mastery)");
                var noteB = Str(changeB, "note");
                Assert(noteB.Contains("前 4 次 0% → 后 4 次 100%", StringComparison.Ordinal), "change note states the concrete compared halves: " + noteB);
                var basisB = Obj(changeB, "basis");
                Assert(Str(basisB, "difficulty") == "基础" && Str(basisB, "questionType") == "choice" && Str(basisB, "source") == "练习诊断"
                    && Str(basisB, "hintBefore") == "未使用提示" && Str(basisB, "hintAfter") == "未使用提示"
                    && Num(basisB, "sampleBefore") == 4 && Num(basisB, "sampleAfter") == 4, "change basis carries same difficulty/type/source + recorded hint condition + sample sizes");
                Assert(Str(changeB, "scope").Contains("不代表整章掌握") && Str(changeB, "scope").Contains("不推断为独立完成") && Flag(topicB, "comparable") && !Flag(topicB, "inferredMastery"),
                    "the comparison is scoped to these items, never claims chapter mastery, and not opening the app hint is never read as independent completion");
                var stubBeforeReading = StubLines();
                var evBeforeReading = EvSnap();
                OpenCoachHomeAndWait("真实作答 8 次");
                WaitUntil(() => VisualText(main.CoachHome).Contains("前 4 次 0% → 后 4 次 100%", StringComparison.Ordinal), 15000, "WPF growth feedback shows the real evidence-based change");
                var growthTextB = VisualText(main.CoachHome);
                Assert(growthTextB.Contains("这次有哪些变化") && growthTextB.Contains("未使用提示 → 未使用提示") && growthTextB.Contains("不代表整章掌握"),
                    "WPF shows change, same hint condition and scope; not a mastery verdict");
                Assert(growthTextB.Contains("比较依据") && growthTextB.Contains("练习诊断") && growthTextB.Contains("基础") && growthTextB.Contains("choice"),
                    "WPF shows comparison basis (source/type/difficulty/sample sizes)");
                var expB = BasisExpander("一次函数");
                expB.IsExpanded = true; Pump(250);
                var expBText = VisualText(expB);
                Assert(expBText.Contains("S9-COMPARE") && expBText.Contains("难度：基础") && expBText.Contains("未使用提示"), "expanded basis shows original questions, date/hint/difficulty records");
                Assert(growthTextB.Contains("不推断为独立完成"), "WPF shows that 未使用提示 only means the app hint was not opened, not independent completion");
                Assert(!growthTextB.Contains("已掌握整章") && growthTextB.Split('\n').Where(l => l.Contains("能力退步", StringComparison.Ordinal))
                        .All(l => l.Contains('不') || l.Contains('未') || l.Contains("没有", StringComparison.Ordinal)),
                    "WPF avoids claiming whole-chapter mastery or ability regression; any mention of 能力退步 is only an explicit negation");
                Assert(StubLines() == stubBeforeReading && EvSnap() == evBeforeReading, "reading/expanding growth feedback issues no model request and writes no evidence");
                Log("practice attempt B ok: WPF shows real 0%→100% guarded change with basis, zero model requests on read");

                // C：一元二次方程 4 题，主动查看每题提示后答对 → 真实“使用了提示”记录
                Exercise("S9-HINT-C", true, "S9-RIGHT-", 12);
                var fbC = GrowthFeedback();
                var obsC = GrowthObs("一元二次方程");
                Assert(obsC.Length == 4, "attempt C produced four real answer observations for 一元二次方程");
                Assert(obsC.All(o => Flag(o, "hintRecorded") && o.TryGetProperty("hintUsed", out var hu) && hu.ValueKind == JsonValueKind.True && Str(o, "hintLabel") == "使用了提示"),
                    "clicking the real hint button produces hintUsed=true evidence (not fabricated)");
                Assert(obsC.All(o => Str(o, "difficultyLabel") == "基础" && Str(o, "questionType") == "choice" && Flag(o, "comparisonEligible")),
                    "attempt C evidence also carries difficulty/type and stays comparison-eligible");
                var rawC = EvItems().First(e => Str(e, "id").StartsWith("practice:", StringComparison.Ordinal) && Str(e, "topic") == "一元二次方程");
                Assert(Flag(rawC, "hintUsed") && Flag(rawC, "counted"), "the real stored practice evidence event has hintUsed=true and is counted");
                var savedPractice = JsonDocument.Parse(File.ReadAllText(Path.Combine(service.AccountRoot, "practice-loops.json"), Encoding.UTF8));
                var recC = savedPractice.RootElement.EnumerateArray().First(r => Str(r, "Title") == "S9-HINT-C");
                var hintArrC = recC.TryGetProperty("HintUsed", out var hArr) ? hArr.EnumerateArray().ToList() : new List<JsonElement>();
                Assert(hintArrC.Count == 4 && hintArrC.All(h => h.ValueKind == JsonValueKind.True), "desktop record persisted HintUsed=true for all four hinted questions");
                var stubBeforeC = StubLines();
                var evBeforeC = EvSnap();
                OpenCoachHomeAndWait("真实作答 12 次");
                WaitUntil(() => VisualText(main.CoachHome).Contains("使用了提示", StringComparison.Ordinal), 15000, "WPF growth feedback shows the recorded hint usage");
                var expC = BasisExpander("一元二次方程");
                expC.IsExpanded = true; Pump(250);
                var expCText = VisualText(expC);
                Assert(expCText.Contains("使用了提示") && expCText.Contains("S9-HINT") && expCText.Contains("难度：基础"),
                    "expanded basis for attempt C shows the real hint label, question and difficulty");
                Assert(StubLines() == stubBeforeC && EvSnap() == evBeforeC, "reading attempt C feedback issued no extra model request");
                Log("practice attempt C ok: real WPF hint clicks → hintUsed=true evidence → growth feedback shows 使用了提示");

                // ======================================================= 9B-1 个人成长地图只含有效接触，局部拓展/筛选只读
                var stubBeforeMap = StubLines();
                var evBeforeMap = EvSnap();
                GoGraphTab();
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible, 8000, "personal map visible");
                var mapNodes = Arr(GrowthMap(), "nodes");
                Assert(mapNodes.Length == 2 && mapNodes.Any(n => Str(n, "topic") == "一次函数") && mapNodes.Any(n => Str(n, "topic") == "一元二次方程"),
                    "personal map only shows the two topics with real effective contact (一次函数 answers, 一元二次方程 answers)");
                Assert(!mapNodes.Any(n => Str(n, "topic") == "二次函数"), "二次函数 is not in the personal map before any effective contact");
                Assert(CoachNodeCount() == mapNodes.Length, "WPF personal map renders exactly the valid-contact nodes: " + CoachNodeCount());
                Stage10Shot(main!, "04-growth-evidence.png");
                var onceId = Str(GrowthNodeBy("一次函数"), "id");
                var quadId = Str(GrowthNodeBy("一元二次方程"), "id");
                Assert(String.IsNullOrEmpty(Str(GrowthNodeBy("一次函数"), "masteryClaim")) && !Flag(GrowthNodeBy("一次函数"), "inferredMastery"),
                    "map nodes never carry inferred mastery claims");
                // 个人过滤：本地筛选不发请求、不改地图
                var queryBox = AllVisual<TextBox>(main.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == "GrowthQuery");
                queryBox.Text = "一元二次";
                WaitUntil(() => CoachNodeCount() == 1 && HasId(main.CoachHome, "GrowthNode_" + quadId), 6000, "personal keyword filter narrows nodes locally");
                Assert(StubLines() == stubBeforeMap, "keyword filtering issues no model request");
                ClickC("GrowthClearQuery");
                WaitUntil(() => CoachNodeCount() == mapNodes.Length, 6000, "clear filter restores all personal nodes");
                ClickC("GrowthSubject_物理");
                WaitUntil(() => VisualText(main.CoachHome).Contains("当前筛选下没有已接触的知识点"), 6000, "subject filter with no contacts shows honest empty filter state");
                Assert(CoachNodeCount() == 0, "no fabricated physics node appears from filtering");
                ClickC("GrowthSubject_all");
                WaitUntil(() => CoachNodeCount() == mapNodes.Length, 6000, "subject filter 全部 restores personal nodes");
                Assert(StubLines() == stubBeforeMap && EvSnap() == evBeforeMap, "personal filtering issued no model request and wrote no evidence");

                // 选中节点 一次函数：时间线 + 可回到原回答/记录
                ClickC("GrowthNode_" + onceId);
                WaitUntil(() => VisualText(main.CoachHome).Contains("学习经历（8 条）"), 15000, "node detail timeline shows the eight real 一次函数 answers");
                var detailText = VisualText(main.CoachHome);
                Assert(detailText.Contains("S9-COMPARE") && detailText.Contains("难度：基础") && detailText.Contains("未使用提示") && detailText.Contains("一次函数"),
                    "node detail shows question/date/source/difficulty/hint facts from real evidence");
                Assert(detailText.Contains("原作答保存在这条证据中"), "practice record offers its inline original answer label");
                // 切换节点：上一组内容收起，只有新节点的经历
                ClickC("GrowthNode_" + quadId);
                WaitUntil(() => VisualText(main.CoachHome).Contains("学习经历（4 条）"), 15000, "switching node replaces detail with 一元二次方程 timeline (4 records)");
                var detailText2 = VisualText(main.CoachHome);
                Assert(!detailText2.Contains("学习经历（8 条）"), "previous node's detail is collapsed on switching node");
                Assert(detailText2.Contains("使用了提示") && detailText2.Contains("S9-HINT") && detailText2.Contains("局部拓展"),
                    "new node detail shows its own hint-used timeline and local expansion");
                Assert(StubLines() == stubBeforeMap && EvSnap() == evBeforeMap, "selecting/switching nodes only reads local endpoint: no model, no evidence write");

                // 局部拓展：点开 二次函数 简介只读本地，不入图
                var suggestions = AllVisual<Button>(main.CoachHome)
                    .Where(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthSuggest_", StringComparison.Ordinal)).ToList();
                var twoSuggest = suggestions.FirstOrDefault(b => AutomationProperties.GetAutomationId(b).EndsWith("_二次函数", StringComparison.Ordinal));
                Assert(twoSuggest != null, "local expansion near 一元二次方程 offers 二次函数 as a suggestion");
                ClickButton(twoSuggest!);
                Pump(250);
                var previewText = VisualText(main.CoachHome);
                Assert(previewText.Contains("建议了解：二次函数") && previewText.Contains("不会记为学过") && previewText.Contains("开始学习"),
                    "suggestion preview explains relation, that it is not learning, and offers start-learning entry");
                Assert(VisualText(CEl("GrowthNodeDetail")).Contains("建议了解"), "suggestion carries the 建议了解 label distinct from real nodes");
                Stage10ShotScrolled(main!, "05-growth-map-expanded.png");
                Assert(CoachNodeCount() == mapNodes.Length && !Arr(GrowthMap(), "nodes").Any(n => Str(n, "topic") == "二次函数"),
                    "opening 二次函数 preview does not add a node to the personal map");
                Assert(StubLines() == stubBeforeMap && EvSnap() == evBeforeMap, "previewing a suggestion issues no model request and writes no evidence");

                // 切换视图再回来：保留节点视角（仍是同一张地图）
                ClickC("GrowthView_subject");
                WaitUntil(() => CEl("SubjectGraphPanel").Visibility == Visibility.Visible, 6000, "switch to subject view from map");
                ClickC("GrowthView_personal");
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible && VisualText(main.CoachHome).Contains("学习经历（4 条）"), 8000, "returning to personal view keeps the same selected node and detail");
                Assert(StubLines() == stubBeforeMap && EvSnap() == evBeforeMap, "view switching keeps zero model requests and zero writes");
                Log("personal map valid-contact/filter/node detail/local suggestion preview ok; no 二次函数 node before effective contact");

                // ======================================================= 9B-2 真实 WPF 教练提问 → 有效讨论 → 自动纳入（不推断掌握）
                InvokePrivate(main, "ShowTasks"); Pump(300);
                main.CoachMode.IsChecked = true; Pump(200);
                Assert(main.CoachMode.IsChecked == true, "student composer is on 学习教练 mode for the real discussion");
                WaitUntil(() => main.Prompt.IsEnabled && main.Prompt.IsVisible, 12000, "composer input ready for real coach question");
                const string Q9 = "S9-STUDIO 请讲讲二次函数的图像和对称轴";
                var stubBeforeChat = StubLines();
                main.Prompt.Text = Q9; Pump(160);
                WaitUntil(() => main.Run.IsEnabled, 12000, "send button enabled for the real coach question");
                ClickButton(main.Run);
                WaitUntil(() => main.StudyAccept.IsVisible, 10000, "existing send-consent card appears for the coach message");
                ClickButton(main.StudyAccept);
                WaitUntil(() => StubLines() >= stubBeforeChat + 1, 40000, "the real discussion question reaches the loopback model");
                WaitUntil(() => Equals(GetProp(main, "FollowingActive"), false), 40000, "the real studio turn settles in WPF");
                Pump(300);
                Assert(StubLines() == stubBeforeChat + 1, "the student's explicit send caused exactly one model request");
                var chatEvs = EvItems().Where(e => Str(e, "evidenceKind") == "discussion" && Str(e, "source") == "chat").ToArray();
                Assert(chatEvs.Length == 1, "the real studio turn created exactly one discussion evidence event");
                var chatEv = chatEvs[0];
                Assert(Str(chatEv, "topic") == "二次函数" && Str(chatEv, "subject") == "数学" && Str(chatEv, "outcome") == "discussed",
                    "effective discussion evidence is attached to the explicitly asked 二次函数");
                var chatLinks = Obj(chatEv, "links");
                var chatSession = Str(chatLinks, "sessionId");
                var chatTurn = Str(chatLinks, "turnId");
                Assert(chatSession.Length > 0 && chatTurn.Length > 0, "effective discussion evidence links the real studio session and turn: " + chatSession + "/" + chatTurn);
                Assert(!Flag(chatEv, "counted"), "discussion evidence is not counted as a scored answer");
                var stubAfterChat = StubLines();
                var evAfterChat = EvSnap();
                InvokePrivate(main, "OpenCoachHome"); Pump(400);
                WaitUntil(() => main.CoachHome.IsVisible && CText("GrowthSummary").Text.Contains("有效讨论 1 次"), 30000, "CoachHome feedback reloads with the real effective discussion");
                Pump(250);
                GoGraphTab();
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible, 6000, "personal map visible after discussion");
                var twoAfterChat = Arr(GrowthMap(), "nodes").FirstOrDefault(n => Str(n, "topic") == "二次函数");
                Assert(twoAfterChat.ValueKind == JsonValueKind.Object, "real effective discussion automatically adds 二次函数 to the personal map");
                Assert(Str(twoAfterChat, "state") == "discussed" && Num(twoAfterChat, "answers") == 0 && Num(twoAfterChat, "discussions") == 1
                    && !Flag(twoAfterChat, "inferredMastery") && Str(twoAfterChat, "masteryClaim") == "",
                    "二次函数 is only marked discussed/pending verification — no answers, no inferred mastery");
                var twoId = Str(twoAfterChat, "id");
                Assert(HasId(main.CoachHome, "GrowthNode_" + twoId), "WPF personal map now shows the 二次函数 node");
                ClickC("GrowthNode_" + twoId);
                WaitUntil(() => VisualText(main.CoachHome).Contains("学习经历（1 条）"), 15000, "二次函数 detail shows the one real discussion");
                var twoDetail = VisualText(main.CoachHome);
                Assert(twoDetail.Contains("已讨论，掌握情况待验证") && twoDetail.Contains("S9-STUDIO") && twoDetail.Contains("只记接触，不计分"),
                    "detail timeline shows the discussion as contact only with pending-verification wording");
                var backBtn = AllVisual<Button>(main.CoachHome).FirstOrDefault(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthReviewTurn_", StringComparison.Ordinal));
                Assert(backBtn != null && backBtn.IsEnabled, "discussion timeline offers 回到原对话");
                Assert(StubLines() == stubAfterChat && EvSnap() == evAfterChat, "reloading map/detail after the chat issued no additional model request");
                Log("real WPF studio discussion → automatic 二次函数 map node (discussed, pending verification) ok");

                // 回到原对话：只定位已有会话/轮次，不发新消息、不请示模型
                ClickButton(backBtn!);
                Pump(400);
                WaitUntil(() => main.TaskArea.IsVisible && !main.CoachHome.IsVisible, 15000, "回到原对话 leaves CoachHome and shows the existing chat timeline");
                WaitUntil(() =>
                {
                    var sel = GetProp(main, "Selected");
                    if (sel == null) return false;
                    var link = InvokePrivate(main, "ChatLinkFor", sel);
                    // ChatEntryLink.SessionId 是 public 字段（不是属性）
                    var sid = link == null ? "" : (GetField(link, "SessionId") as string ?? "");
                    if (sid != chatSession) return false;
                    var msgs = sel.GetType().GetProperty("Messages")?.GetValue(sel) as IEnumerable;
                    if (msgs == null) return false;
                    foreach (var m in msgs)
                    {
                        if (m != null && (m.GetType().GetProperty("TurnId")?.GetValue(m) as string) == chatTurn) return true;
                    }
                    return false;
                }, 15000, "回到原对话 selects the original studio session/turn in WPF history");
                Assert(StubLines() == stubAfterChat, "returning to the original conversation issues no model request");
                Log("回到原对话 located the original studio session/turn without new model requests");

                // ======================================================= 9A-2 验证可跳过 / 忽略提醒 / 停止提醒（真实 WPF+后端）
                OpenCoachHomeAndWait("有效讨论 1 次");
                ClickC("CoachTab_today");
                WaitUntil(() => CText("GrowthSummary").IsVisible, 8000, "Today growth feedback visible before skip/remind checks");
                var fbBeforeSkip = GrowthFeedback();
                var verifySteps = Arr(fbBeforeSkip, "nextSteps").Where(n => Str(n, "kind") == "verify").ToArray();
                Assert(verifySteps.Length >= 1 && verifySteps.Any(n => Str(n, "topic") == "二次函数"),
                    "a topic with only a discussion (not comparable) gets a voluntary verification suggestion");
                var skipBtn = AllVisual<Button>(main.CoachHome).FirstOrDefault(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthSkipVerify_", StringComparison.Ordinal));
                Assert(skipBtn != null && skipBtn.IsEnabled && skipBtn.IsVisible, "WPF verification suggestion offers an enabled 跳过这次验证 button");
                var evBeforeSkip = EvSnap();
                var profileBeforeSkip = ProfileText();
                var stubBeforeSkip = StubLines();
                ClickButton(skipBtn!);
                WaitUntil(() => CText("GrowthNotice").Text.Contains("已跳过这次验证", StringComparison.Ordinal), 15000, "WPF skip verification reports applied");
                WaitUntil(() => Flag(GrowthFeedback(), "skippedVerification"), 8000, "backend persists verification skip");
                var fbSkip = GrowthFeedback();
                Assert(!Arr(fbSkip, "nextSteps").Any(n => Str(n, "kind") == "verify"), "after skipping, no verification invitation is pushed");
                Assert(!Arr(fbSkip, "reminders").Any(r => Str(r, "kind") == "verify"), "after skipping, verification reminders are withdrawn");
                Assert(EvSnap() == evBeforeSkip && ProfileText() == profileBeforeSkip && StubLines() == stubBeforeSkip,
                    "skipping verification changes no evidence/self-report/profile and issues no model request");
                Assert(HasId(main.CoachHome, "GrowthUnskipVerify"), "WPF offers restoring verification invitations after a skip");
                OpenCoachHomeAndWait("有效讨论 1 次");
                WaitUntil(() => HasId(main.CoachHome, "GrowthUnskipVerify") && CButton("GrowthUnskipVerify") is { IsVisible: true }, 15000, "skipped verification choice persists across reopening CoachHome");
                ClickC("GrowthUnskipVerify");
                WaitUntil(() => !Flag(GrowthFeedback(), "skippedVerification"), 10000, "restoring verification invitations persisted");
                WaitUntil(() => AllVisual<Button>(main.CoachHome).Any(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthSkipVerify_", StringComparison.Ordinal) && b.IsEnabled),
                    10000, "verification suggestions appear again after restore");
                Assert(EvSnap() == evBeforeSkip && ProfileText() == profileBeforeSkip && StubLines() == stubBeforeSkip, "restoring verification invitations touched no evidence/profile/model");
                Log("verification skip/restore real WPF + backend ok: persisted, no evidence/profile/model changes");

                // 忽略单条提醒
                var fbRem = GrowthFeedback();
                var remindersBefore = Arr(fbRem, "reminders");
                Assert(remindersBefore.Length >= 1, "there is at least one reminder to dismiss");
                var dismissKey = Str(remindersBefore[0], "key");
                Assert(dismissKey.Length > 0, "reminder carries a stable key");
                var evBeforeDismiss = EvSnap();
                var stubBeforeDismiss = StubLines();
                ClickC("GrowthDismissReminder_1");
                WaitUntil(() => CText("GrowthNotice").Text.Contains("已忽略这条提醒", StringComparison.Ordinal), 15000, "WPF dismiss reminder reports applied");
                WaitUntil(() => !Arr(GrowthFeedback(), "reminders").Any(r => Str(r, "key") == dismissKey), 10000, "dismissed reminder is not repeated");
                Assert(EvSnap() == evBeforeDismiss && StubLines() == stubBeforeDismiss, "dismissing a reminder touches no evidence and issues no model request");
                OpenCoachHomeAndWait("有效讨论 1 次");
                Assert(!Arr(GrowthFeedback(), "reminders").Any(r => Str(r, "key") == dismissKey), "dismissed reminder stays dismissed after reopening CoachHome");

                // 停止全部提醒 / 恢复
                var fbBeforeStop = GrowthFeedback();
                var stopKeySnapshot = Arr(fbBeforeStop, "reminders").Select(r => Str(r, "key")).ToArray();
                WaitUntil(() => CButton("GrowthStopReminders") is { IsVisible: true }, 8000, "WPF offers 不再提醒");
                ClickC("GrowthStopReminders");
                WaitUntil(() => CText("GrowthNotice").Text.Contains("已停止全部提醒", StringComparison.Ordinal), 15000, "WPF stop all reminders reports applied");
                WaitUntil(() => Flag(GrowthFeedback(), "remindersStopped") && Arr(GrowthFeedback(), "reminders").Length == 0, 10000, "stopped reminders: backend persists and returns no reminders");
                Assert(EvSnap() == evBeforeDismiss && StubLines() == stubBeforeDismiss, "stopping all reminders touches no evidence and issues no model request");
                OpenCoachHomeAndWait("有效讨论 1 次");
                WaitUntil(() => CButton("GrowthResumeReminders") is { IsVisible: true }, 15000, "stopped reminders state persists across reopening CoachHome");
                ClickC("GrowthResumeReminders");
                WaitUntil(() => !Flag(GrowthFeedback(), "remindersStopped"), 10000, "resuming reminders persisted");
                var afterResume = Arr(GrowthFeedback(), "reminders").Select(r => Str(r, "key")).ToArray();
                Assert(afterResume.All(k => k != dismissKey), "the previously dismissed reminder does not return after resuming reminders");
                Assert(EvSnap() == evBeforeDismiss && StubLines() == stubBeforeDismiss, "resuming reminders touches no evidence and issues no model request");
                Log($"reminders real WPF + backend ok: dismissed key stays hidden; stop/resume persisted; keys before={stopKeySnapshot.Length} after resume={afterResume.Length}");

                // 自评与实际作答有差异：只温和提示，不改整理本/自评/画像
                var profileBeforeSelfReport = ProfileText();
                var evCountBeforeSelfReport = EvItems().Length;
                var selfReportResp = J(HttpMethod.Post, "round2/evidence/events", new Dictionary<string, object?>
                {
                    ["sourceKey"] = "s9-real-selfreport-1", ["source"] = "chat", ["subject"] = "数学", ["topic"] = "一次函数",
                    ["outcome"] = "correct", ["selfReport"] = true, ["question"] = "S9 自评：我觉得一次函数已经掌握", ["answer"] = "",
                });
                Assert(Str(Obj(selfReportResp, "event"), "id").Length > 0, "a real self-report record is accepted separately from answers");
                var fbSelf = GrowthFeedback();
                var gaps = Arr(fbSelf, "selfReportGaps");
                Assert(gaps.Length >= 1 && Str(gaps[0], "text").Contains("自评只是你的主观记录") && Str(gaps[0], "text").Contains("不会改写你的自评、整理本或档案"),
                    "self-report/actual-answer difference is described gently as two kinds of facts, no rewrite");
                Assert(Num(Obj(fbSelf, "counts"), "selfReports") == 1 && Num(Obj(fbSelf, "counts"), "answers") == 12,
                    "adding a self-report changes neither the answer count nor the actual answer evidence");
                Assert(ProfileText() == profileBeforeSelfReport, "self-report and its difference do not rewrite the learner profile");
                Assert(EvItems().Length == evCountBeforeSelfReport + 1, "self-report is stored as its own evidence record only");
                OpenCoachHomeAndWait("自评 1 条");
                WaitUntil(() => VisualText(main.CoachHome).Contains("你在自评里记录了「一次函数」"), 15000, "WPF shows the self-report difference hint");
                var selfText = VisualText(main.CoachHome);
                Assert(selfText.Contains("selfReportGaps".Length > 0 ? "自评只是你的主观记录" : "自评") && selfText.Contains("个人自评：1 条自评记录"),
                    "WPF shows self-report as its own subjective record and the gentle difference hint");
                Assert(ProfileText() == profileBeforeSelfReport, "WPF reading the self-report difference leaves the profile untouched");
                Log("self-report vs actual answers: gentle WPF hint only, no rewrite of self-report/profile");

                // ======================================================= 9B-3 手动改归属 / 移除这条 / 重建不复活（真实 WPF+后端）
                GoGraphTab();
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible, 8000, "personal map visible before corrections");
                Assert(HasId(main.CoachHome, "GrowthNode_" + quadId), "一元二次方程 node still visible for correction");
                ClickC("GrowthNode_" + quadId);
                WaitUntil(() => VisualText(main.CoachHome).Contains("学习经历（4 条）"), 15000, "一元二次方程 detail timeline loaded with four records");
                var stubBeforeCorrection = StubLines();
                var evBeforeCorrection = EvSnap();
                var profileBeforeCorrection = ProfileText();
                var excludeId = "";
                var evCountAtCorrection = EvItems().Length;
                {
                    var detailNow = J(HttpMethod.Get, "round2/growth/map/nodes/" + quadId);
                    var tl = Arr(detailNow, "timeline");
                    excludeId = Str(tl[0], "id");
                }
                ClickC("GrowthMove_1");
                WaitUntil(() => HasId(main.CoachHome, "GrowthMoveSubject") && HasId(main.CoachHome, "GrowthMoveTopic"), 8000, "改归属 opens the inline editor");
                var moveSubjectBox = AllVisual<TextBox>(main.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == "GrowthMoveSubject");
                var moveTopicBox = AllVisual<TextBox>(main.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == "GrowthMoveTopic");
                moveSubjectBox.Text = "数学";
                moveTopicBox.Text = "方程与不等式";
                Pump(120);
                ClickC("GrowthMovePreview");
                WaitUntil(() => CButton("GrowthCorrectionConfirm") is { IsEnabled: true }, 15000, "改归属 preview shows confirm button");
                var previewTextB = VisualText(CEl("GrowthCorrectionPanel"));
                Assert(previewTextB.Contains("修改归类的影响") && previewTextB.Contains("方程与不等式") && previewTextB.Contains("原知识点剩余 3 条记录"),
                    "correction preview explains affected node and record counts: " + previewTextB.Replace("\n", " | "));
                Assert(GrowthNodeBy("方程与不等式").ValueKind != JsonValueKind.Object && Num(GrowthNodeBy("一元二次方程"), "answers") == 4
                    && EvSnap() == evBeforeCorrection && StubLines() == stubBeforeCorrection,
                    "correction preview is read-only: map, evidence and model log unchanged");
                ClickC("GrowthCorrectionConfirm");
                WaitUntil(() => CText("GrowthMapNotice").Text.Contains("已确认修正归类", StringComparison.Ordinal), 20000, "WPF confirms the classification correction");
                WaitUntil(() => GrowthNodeBy("方程与不等式").ValueKind == JsonValueKind.Object, 15000, "confirmed mapping creates the target map node");
                Assert(Num(GrowthNodeBy("方程与不等式"), "answers") == 1 && Num(GrowthNodeBy("一元二次方程"), "answers") == 3,
                    "confirmed classification correction moves only one record (4 -> 3 / new 1)");
                var rawMoved = EvItems().First(e => Str(e, "id") == excludeId);
                Assert(Str(rawMoved, "topic") == "一元二次方程" && Str(rawMoved, "subject") == "数学" && Flag(rawMoved, "counted"),
                    "the original evidence document is kept unchanged by a map-level classification correction");
                Assert(ProfileText() == profileBeforeCorrection && StubLines() == stubBeforeCorrection,
                    "classification correction leaves profile untouched and issues no model request");
                var rawBeforeExclude = EvSnap();
                ClickC("GrowthNode_" + quadId);
                WaitUntil(() => HasId(main.CoachHome, "GrowthExclude_1") && VisualText(main.CoachHome).Contains("学习经历（3 条）"), 15000, "node detail refreshed to three records after moving one");
                var detailAfterMove = J(HttpMethod.Get, "round2/growth/map/nodes/" + quadId);
                var willExcludeId = Str(Arr(detailAfterMove, "timeline")[0], "id");
                ClickC("GrowthExclude_1");
                WaitUntil(() => CButton("GrowthCorrectionConfirm") is { IsEnabled: true }, 15000, "移除这条 preview shows confirm button");
                var previewTextE = VisualText(CEl("GrowthCorrectionPanel"));
                Assert(previewTextE.Contains("移除这条记录的影响") && previewTextE.Contains("原知识点剩余 2 条记录"), "exclude preview explains exactly which record/node is affected");
                Assert(Num(GrowthNodeBy("一元二次方程"), "answers") == 3 && EvSnap() == rawBeforeExclude && StubLines() == stubBeforeCorrection,
                    "exclude preview is read-only: evidence and map unchanged before confirmation");
                ClickC("GrowthCorrectionConfirm");
                WaitUntil(() => CText("GrowthMapNotice").Text.Contains("已移除这条误收记录", StringComparison.Ordinal), 20000, "WPF confirms removing one wrongly collected record");
                WaitUntil(() => Num(GrowthNodeBy("一元二次方程"), "answers") == 2, 15000, "map now counts two remaining records for 一元二次方程");
                Assert(EvSnap() == rawBeforeExclude && EvItems().Length == evCountAtCorrection && ProfileText() == profileBeforeCorrection && StubLines() == stubBeforeCorrection,
                    "removing one map record never deletes original evidence, self-report, profile or issues a model request");
                Assert(EvItems().Any(e => Str(e, "id") == willExcludeId), "the excluded evidence still exists for audit and can be corrected again elsewhere");
                // 重建地图：保留排除与映射，不复活同一证据
                ClickC("GrowthRebuild");
                WaitUntil(() => CText("GrowthMapNotice").Text.Contains("已按现有证据重建地图", StringComparison.Ordinal), 20000, "WPF rebuild map completes");
                WaitUntil(() => Num(GrowthNodeBy("一元二次方程"), "answers") == 2 && Num(GrowthNodeBy("方程与不等式"), "answers") == 1, 15000, "rebuild keeps moved record and excluded record out");
                var rebuiltFeedback = GrowthFeedback();
                Assert(Num(Obj(rebuiltFeedback, "counts"), "answers") == 12, "rebuild does not change the underlying answer evidence count");
                Assert(EvSnap() == rawBeforeExclude && ProfileText() == profileBeforeCorrection && StubLines() == stubBeforeCorrection,
                    "rebuilding the map keeps evidence/profile unchanged and issues no model request");
                Log("classification correction → exclude record → rebuild: map updated, excluded evidence not revived, originals kept, zero model");

                // ======================================================= 9B-3 密集个人地图（真实 WPF 练习闭环到 30+ 节点）
                // 不直接往后端塞假事件：继续走上一段同一个真实练习入口（出题→提示/作答→诊断→交教练），
                // 每轮 4 道不同知识点的模拟题，七轮后个人地图共 30+ 个真实接触节点，供窄屏布局与交互验证。
                var stubBeforeDense = StubLines();
                for (int round = 1; round <= 7; round++)
                    Exercise($"S9-DENSE-{round}", false, "S9-RIGHT-", 12 + round * 4);
                var denseMap = GrowthMap();
                var denseNodes = Arr(denseMap, "nodes");
                Assert(denseNodes.Length >= 30, $"real practice evidence built a dense personal map of at least 30 nodes (actual={denseNodes.Length})");
                Assert(denseNodes.Select(n => Str(n, "topic")).Distinct().Count() == denseNodes.Length && denseNodes.Select(n => Str(n, "id")).Distinct().Count() == denseNodes.Length,
                    "dense personal map nodes are distinct by topic and node id");
                Assert(denseNodes.Any(n => Str(n, "topic") == "概率初步") && denseNodes.Any(n => Str(n, "topic") == "圆") && denseNodes.Any(n => Str(n, "topic") == "用样本估计总体"),
                    "dense map includes built-in math concepts produced by the real dense practice rounds");
                Assert(StubLines() == stubBeforeDense + 21, "seven dense practice rounds added exactly 21 loopback requests (3 each)");
                Assert(Num(Obj(GrowthFeedback(), "counts"), "answers") == 40, "all dense practice answers are real counted evidence (40 answers)");
                var denseMapBeforeReading = denseMap.GetRawText();
                var evBeforeDenseReading = EvSnap();
                OpenCoachHomeAndWait("真实作答 40 次");
                GoGraphTab();
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible && CoachNodeCount() == denseNodes.Length, 20000, "WPF renders all dense map nodes after reopening from the real practice page");
                Assert(StubLines() == stubBeforeDense + 21 && EvSnap() == evBeforeDenseReading && GrowthMap().GetRawText() == denseMapBeforeReading,
                    "rendering/opening the dense personal map adds no model request and writes no evidence");
                Log("dense personal map ready from real WPF practice: nodes=" + denseNodes.Length + " extraStubRequests=21 answers=40");

                // ======================================================= 9B-4 学习档案快捷入口 → 同一张个人地图
                var stubBeforeArchive = StubLines();
                var mapBeforeArchive = GrowthMap().GetRawText();
                var evBeforeArchive = EvSnap();
                InvokePrivate(main, "OpenStudyArchive"); Pump(400);
                WaitUntil(() => main.Archive.IsVisible, 15000, "真实学习档案页打开");
                Pump(300);
                WaitUntil(() => AllVisual<Button>(main.Archive).Any(b => AutomationProperties.GetAutomationId(b) == "StudyArchiveMap" && b.IsEnabled), 15000, "学习档案提供「个人成长地图」快捷入口");
                ClickId(main.Archive, "StudyArchiveMap");
                WaitUntil(() => main.CoachHome.IsVisible && (string?)GetField(main.CoachHome, "activeTab") == "graph", 20000, "档案快捷入口直达今日学习知识图谱页");
                WaitUntil(() => CEl("PersonalGraphPanel").Visibility == Visibility.Visible && CoachNodeCount() > 0, 20000, "档案入口打开的是同一张个人成长地图（默认个人视图）");
                Pump(250);
                var mapAfterArchive = GrowthMap();
                foreach (var n in Arr(mapAfterArchive, "nodes"))
                {
                    Assert(HasId(main.CoachHome, "GrowthNode_" + Str(n, "id")), "same map node visible after archive shortcut: " + Str(n, "topic"));
                }
                Assert(CoachNodeCount() == Arr(mapAfterArchive, "nodes").Length, "archive shortcut map node count equals the current student's map");
                Assert(StubLines() == stubBeforeArchive && EvSnap() == evBeforeArchive, "archive → map navigation issues no model request and writes no evidence");
                Log("archive shortcut → same personal map ok: nodes=" + CoachNodeCount());

                // ======================================================= 9B-5 密集个人地图在桌面窄屏下的实际布局与交互
                main.Width = 960; main.Height = 700; Pump(600);
                var scroll = GetField(main.CoachHome, "ContentScroll") as ScrollViewer;
                Assert(scroll != null && scroll.ViewportWidth > 300, "narrow window still gives the map content a usable viewport");
                var nodeButtons = AllVisual<Button>(main.CoachHome).Where(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthNode_", StringComparison.Ordinal)).ToList();
                Assert(nodeButtons.Count == denseNodes.Length && nodeButtons.Count >= 30, "narrow window renders every dense node button: " + nodeButtons.Count);
                Assert(nodeButtons.All(b => b.ActualWidth > 40 && b.ActualHeight > 16), "narrow window keeps all dense node buttons readable with positive layout size");
                // 密集节点不重叠：换算到 CoachHome 坐标后逐对检查包围盒
                var nodeRects = nodeButtons.Select(b =>
                {
                    var origin = b.TransformToAncestor(main.CoachHome).Transform(new Point(0, 0));
                    return new Rect(origin, new Size(b.ActualWidth, b.ActualHeight));
                }).ToList();
                var overlapping = 0;
                for (int a = 0; a < nodeRects.Count; a++)
                    for (int b = a + 1; b < nodeRects.Count; b++)
                    {
                        var both = Rect.Intersect(nodeRects[a], nodeRects[b]);
                        if (!both.IsEmpty && both.Width > 0.5 && both.Height > 0.5) overlapping++;
                    }
                Assert(overlapping == 0, "dense nodes in the narrow map do not overlap each other: " + overlapping);
                Assert(nodeRects.All(r => r.Width > 40 && r.Height > 16), "dense node bounding boxes are measurable in the narrow window");
                // 实际点击密集节点：查看详情、局部拓展、纠错面板、筛选在窄屏都可用
                var denseIneqId = Str(denseNodes.First(n => Str(n, "topic") == "一元一次不等式"), "id");
                ClickC("GrowthNode_" + denseIneqId);
                WaitUntil(() => HasId(main.CoachHome, "GrowthNodeDetail") && VisualText(main.CoachHome).Contains("学习经历（1 条）")
                    && VisualText(CEl("GrowthNodeDetail")).Contains("一元一次不等式"), 15000, "narrow dense map opens the clicked node detail");
                Pump(250);
                var detailNarrowText = VisualText(CEl("GrowthNodeDetail"));
                Assert(detailNarrowText.Contains("S9-DENSE-6") && detailNarrowText.Contains("难度：基础") && detailNarrowText.Contains("未使用提示"),
                    "narrow dense node detail shows the real practice records with hint/difficulty labels");
                Assert(scroll!.ScrollableWidth <= 2, "narrow dense node detail does not overflow horizontally: " + scroll.ScrollableWidth);
                // 局部拓展：点击相邻建议（虚线）展开简介；该相邻概念尚未在地图中，展开后也不得入图，零模型请求
                var suggestionButtons = AllVisual<Button>(main.CoachHome).Where(b => AutomationProperties.GetAutomationId(b).StartsWith("GrowthSuggest_", StringComparison.Ordinal)).ToList();
                Assert(suggestionButtons.Count >= 1, "dense node with a built-in concept still offers at least one dashed local suggestion: " + suggestionButtons.Count);
                var suggestedFreshTopic = "一元一次方程";
                Assert(!Arr(GrowthMap(), "nodes").Any(n => Str(n, "topic") == suggestedFreshTopic),
                    "the suggested prerequisite 一元一次方程 is not yet a personal-map node before expansion");
                var suggestion = suggestionButtons.FirstOrDefault(b => AutomationProperties.GetAutomationId(b).EndsWith("_" + suggestedFreshTopic, StringComparison.Ordinal));
                Assert(suggestion != null, "the narrow map suggestion for the prerequisite 一元一次方程 is present (prerequisite of 一元一次不等式)");
                ClickButton(suggestion!);
                Pump(450);
                var suggestText = VisualText(main.CoachHome);
                Assert(suggestText.Contains("建议了解：" + suggestedFreshTopic) && suggestText.Contains("不会记为学过") && suggestText.Contains("开始学习"),
                    "clicking a dashed suggestion expands its read-only preview and start-learning entry in the narrow window");
                Assert(Arr(GrowthMap(), "nodes").Length == denseNodes.Length && !Arr(GrowthMap(), "nodes").Any(n => Str(n, "topic") == suggestedFreshTopic)
                    && GrowthMap().GetRawText() == denseMapBeforeReading,
                    "expanding a dashed local suggestion never inserts a new node into the personal map");
                Assert(StubLines() == stubBeforeArchive && EvSnap() == evBeforeArchive, "dense narrow-node click + suggestion preview issued no model request and wrote no evidence");
                var denseProbabilityId = Str(denseNodes.First(n => Str(n, "topic") == "概率初步"), "id");
                // 筛选在密集窄屏下即时收窄再恢复
                var narrowQuery = AllVisual<TextBox>(main.CoachHome).First(t => AutomationProperties.GetAutomationId(t) == "GrowthQuery");
                narrowQuery.Text = "概率";
                WaitUntil(() => CoachNodeCount() == 1 && HasId(main.CoachHome, "GrowthNode_" + denseProbabilityId), 6000, "narrow dense map local filter narrows to 概率初步 only");
                Assert(StubLines() == stubBeforeArchive && EvSnap() == evBeforeArchive, "narrow dense map filtering is local only");
                ClickC("GrowthClearQuery");
                WaitUntil(() => CoachNodeCount() == denseNodes.Length, 6000, "clearing the narrow dense filter restores all nodes");
                ClickC("GrowthNode_" + denseProbabilityId);
                WaitUntil(() => VisualText(CEl("GrowthNodeDetail")).Contains("概率初步") && VisualText(CEl("GrowthNodeDetail")).Contains("学习经历（1 条）")
                    && !VisualText(CEl("GrowthNodeDetail")).Contains("一元一次不等式"), 15000, "narrow dense map switches to 概率初步 and collapses the previous node detail");
                Pump(200);
                // 选中另一个密集节点：详情切换，旧节点内容收起，窄屏无横向溢出
                var denseCircleId = Str(denseNodes.First(n => Str(n, "topic") == "圆"), "id");
                ClickC("GrowthNode_" + denseCircleId);
                WaitUntil(() => VisualText(CEl("GrowthNodeDetail")).Contains("勾股定理") && VisualText(CEl("GrowthNodeDetail")).Contains("学习经历（1 条）")
                    && !VisualText(CEl("GrowthNodeDetail")).Contains("概率初步"), 15000, "narrow dense map switches node detail to 圆 and collapses the previous node content");
                Pump(250);
                Assert(scroll.ScrollableWidth <= 2, "narrow dense map keeps zero horizontal overflow after switching nodes: " + scroll.ScrollableWidth);
                // 窄屏下打开纠错面板（改归属），确认可读且不溢出，再取消
                ClickC("GrowthMove_1");
                WaitUntil(() => HasId(main.CoachHome, "GrowthMovePreview") && VisualText(CEl("GrowthCorrectionPanel")).Contains("修正这条记录的归类"), 10000, "narrow dense map opens the move editor");
                Pump(250);
                Assert(scroll.ScrollableWidth <= 2 && CButton("GrowthMoveCancel") is { IsVisible: true }, "narrow dense correction editor is readable without horizontal overflow and offers cancel");
                ClickC("GrowthMoveCancel");
                Pump(200);
                Assert(StubLines() == stubBeforeArchive && EvSnap() == evBeforeArchive && GrowthMap().GetRawText() == denseMapBeforeReading,
                    "narrow dense interactions (node switch, suggestion preview, filter, move editor cancel) leave evidence/map/model untouched");
                Log($"narrow dense map 960x700 interaction ok: nodes={nodeButtons.Count} noOverlap viewport={scroll.ViewportWidth:0} hScroll={scroll.ScrollableWidth:0} suggestions={suggestionButtons.Count}");

                // ======================================================= 教师隔离：不能读/改学生成长反馈与地图
                var countsBeforeTeacher = GrowthFeedback();
                var evBeforeTeacher = EvSnap();
                var teacherLogin = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "isolated local teacher login");
                Assert(teacherLogin.Authenticated, "isolated teacher login succeeds");
                Assert(Throws(() => J(HttpMethod.Get, "round2/growth/feedback")), "teacher cannot read the student's growth feedback");
                Assert(Throws(() => J(HttpMethod.Get, "round2/growth/map")), "teacher cannot read the student's personal map");
                Assert(Throws(() => J(HttpMethod.Post, "round2/growth/verification/skip", new Dictionary<string, object?> { ["skip"] = true })),
                    "teacher cannot change a student's verification choice");
                Assert(Throws(() => J(HttpMethod.Post, "round2/growth/reminders/stop", new Dictionary<string, object?> { ["stop"] = true })),
                    "teacher cannot stop a student's reminders");
                var backLogin = Await(service.Login("student", RealSecure("student"), CancellationToken.None), "student login restored");
                Assert(backLogin.Authenticated, "student login restored after rejected teacher attempts");
                var finalFeedback = GrowthFeedback();
                Assert(Num(Obj(finalFeedback, "counts"), "answers") == Num(Obj(countsBeforeTeacher, "counts"), "answers")
                    && Flag(finalFeedback, "skippedVerification") == Flag(countsBeforeTeacher, "skippedVerification")
                    && Arr(finalFeedback, "reminders").Length == Arr(countsBeforeTeacher, "reminders").Length,
                    "rejected teacher attempts left the student's feedback/preferences unchanged");
                Assert(EvSnap() == evBeforeTeacher, "final evidence snapshot unchanged by teacher attempts");

                var kinds = StubKinds();
                var expectedTotal = stubStart + 31;
                Assert(StubLines() == expectedTotal, $"entire stage-9 real run issued exactly 31 loopback model requests: 3 comparison/hint rounds + 7 dense rounds (x3 each) + 1 real studio discussion (got {StubLines() - stubStart})");
                Assert(kinds.GetValueOrDefault("practice-generate") == 10 && kinds.GetValueOrDefault("practice-diagnose") == 10
                    && kinds.GetValueOrDefault("practice-coach") == 10 && kinds.GetValueOrDefault("studio-coach") == 1,
                    "model request kinds: 10 practice generate + 10 diagnose + 10 coach handoffs (each only from a real WPF practice click) + 1 real studio discussion");
                Console.WriteLine($"[9R] REAL STAGE-9 CHECKS PASSED: evidence={EvItems().Length} answers={Num(Obj(finalFeedback, "counts"), "answers")} stubRequests={StubLines() - stubStart} change=0%→100% hinted=使用了提示 nodes={Arr(GrowthMap(), "nodes").Length}");
            }
            finally
            {
                try { if (main != null) DisposeShell(main); } catch { }
                try { service.Dispose(); } catch { }
            }
        }
    }
}
