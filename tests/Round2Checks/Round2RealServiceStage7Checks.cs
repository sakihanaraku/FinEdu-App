using FinEduApp;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Xml.Linq;

namespace Round2Checks;

// 第7阶段：真实后端子进程 + 真实 WPF + 回环假模型。全部为隔离 TestProfile 中的虚构数据。
// 只访问本机 127.0.0.1；请求由 tests/round2_real_model_stub.py 逐条记录供审计。
internal static partial class Program
{
    private static void RealServiceStage7Checks(string modelBaseUrl)
    {
        Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "stage-7 real check only talks to a loopback model stub");
        var stubLog = Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") ?? "";
        var exportDir = Environment.GetEnvironmentVariable("ROUND2_EXPORT_DIR") ?? "";
        Assert(stubLog.Length > 0 && exportDir.Length > 0, "loopback model log and explicit isolated export dir are provided");
        var auditedDir = Path.Combine(exportDir, "audited-scenarios");
        Directory.CreateDirectory(auditedDir);
        var service = new Backend();
        MainWindow? main = null;
        TeachingDeskView desk = null!;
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
            static string Norm(string s) => s.Replace("\r\n", "\n");
            string Stamp() => DateTime.Now.ToString("HH:mm:ss.fff");
            void Log(string s) => Console.WriteLine($"[7R {Stamp()}] {s}");

            var started = Await(service.StartAsync(CancellationToken.None), "real backend starts");
            Log($"backend started auth={started.Authenticated}");
            var login = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "isolated local teacher login");
            Await0(service.SaveCustomProvider(RealSecure("teacher"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "loopback provider saved");
            Await0(service.SelectProvider("custom", CancellationToken.None), "loopback provider selected");
            var status = Await(service.Status(CancellationToken.None), "provider status");
            Assert(status.Provider == "custom" && status.Usable && status.Custom is { Configured: true }, "real backend reports isolated loopback provider usable");

            JsonElement Outcome(string method, string path, IDictionary<string, object?>? body = null) =>
                service.Round2Request(new HttpMethod(method), "round2/outcomes" + path, body, CancellationToken.None).GetAwaiter().GetResult();
            JsonElement Lib(string method, string path, IDictionary<string, object?>? body = null) =>
                service.Round2Request(new HttpMethod(method), "round2/library" + path, body, CancellationToken.None).GetAwaiter().GetResult();
            JsonElement[] Arr(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? v.EnumerateArray().Select(x => x.Clone()).ToArray() : Array.Empty<JsonElement>();
            string Str(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int Num(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -999;
            bool Flag(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            JsonElement Obj(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v.Clone() : default;
            var currentPid = "";
            JsonElement[] Versions(string projectId) => Arr(Outcome("GET", $"/projects/{projectId}/versions"), "items");
            string VersionId(string kind, int number, string classId = "") =>
                Str(Versions(currentPid).First(v => Str(v, "kind") == kind && Num(v, "number") == number && Str(v, "classId") == classId), "id");
            JsonElement Work(string draftId) => Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(currentPid)), "items").First(w => Str(w, "id") == draftId);
            JsonElement LibraryItem(string itemId) => Arr(Lib("GET", "/items"), "items").First(i => Str(i, "id") == itemId);
            string ClassId(JsonElement response) => Str(Obj(response, "class"), "id");

            // ---------------- 真实班级档案：同名不同年级，稳定ID不同。
            var c3 = ClassId(service.Round2Request(HttpMethod.Post, "round2/teaching/classes", new Dictionary<string, object?>
            { ["name"] = "三班", ["grade"] = "七年级", ["schoolYear"] = "2027", ["background"] = "S7七年级三班独立背景：只调整基础例题" }, CancellationToken.None).GetAwaiter().GetResult());
            var c4 = ClassId(service.Round2Request(HttpMethod.Post, "round2/teaching/classes", new Dictionary<string, object?>
            { ["name"] = "三班", ["grade"] = "八年级", ["schoolYear"] = "2027", ["background"] = "S7八年级三班独立背景：只做小组实验" }, CancellationToken.None).GetAwaiter().GetResult());
            var c5 = ClassId(service.Round2Request(HttpMethod.Post, "round2/teaching/classes", new Dictionary<string, object?>
            { ["name"] = "五班", ["grade"] = "九年级", ["schoolYear"] = "2027", ["background"] = "S7九年级五班独立背景：只精简课堂小结" }, CancellationToken.None).GetAwaiter().GetResult());
            Assert(c3.Length > 0 && c4.Length > 0 && c5.Length > 0 && new[] { c3, c4, c5 }.Distinct().Count() == 3, "real stage-5 archives created with distinct stable ids for same-named different-grade classes");
            Log($"archives c7={c3} c8SameName={c4} c9={c5}");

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
                SetField(w, "activeAccount", "teacher");
                w.AccountName.Text = "teacher"; w.KeyState.Text = "本地服务已就绪";
                InvokePrivate(w, "ApplyAccountModes"); Pump(150);
                if (GetField(w, "selectedModel") == null)
                {
                    InvokePrivate(w, "ShowStatusAsync");
                    WaitUntil(() => GetField(w, "selectedModel") != null, 12000, "real model list loads in composer");
                    Pump(150);
                }
                w.LessonMode.IsChecked = true; Pump(150);
                WaitUntil(() => w.TeachingDesk.IsVisible, 8000, "teaching workbench visible");
                Pump(250);
                return w;
            }
            int StubLines()
            {
                try { return File.ReadAllLines(stubLog, Encoding.UTF8).Count(l => !string.IsNullOrWhiteSpace(l)); }
                catch (IOException) { return 0; }
            }
            List<JsonElement> StubRecords()
            {
                var rows = new List<JsonElement>();
                try
                {
                    foreach (var line in File.ReadAllLines(stubLog, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try { using var d = JsonDocument.Parse(line); rows.Add(d.RootElement.Clone()); } catch (JsonException) { }
                    }
                }
                catch (IOException) { }
                return rows;
            }
            string StubKind(JsonElement row) => Str(row, "s7Kind");
            string StubPrompt(JsonElement row) => Norm(Str(row, "prompt"));
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => !desk.OutcomeBusy && cond(), timeoutMs, what);
            T Need<T>(string id) where T : DependencyObject =>
                AllVisual<T>(desk).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == id)
                ?? throw new Exception($"missing {typeof(T).Name} {id}; outcome=[{desk.OutcomeMessage}] export=[{GetField(desk, "outcomeExportMessage")}] adapt=[{GetField(desk, "adaptMessage")}] lib=[{GetField(desk, "reuseMessage")}] busy={desk.OutcomeBusy}");
            TextBox Draft() => Need<TextBox>("TeachingOutcomeDraftBox");
            string StoredDraft(string projectId) => Str(Obj(Outcome("GET", $"/projects/{projectId}/draft"), "draft"), "content");
            void SaveDraft(string text)
            {
                var box = Draft(); box.Text = text; Pump(100);
                WaitUntil(() => !desk.OutcomeBusy && Norm(StoredDraft(currentPid)) == text, 15000, "real backend draft auto-saved");
            }
            void ConfirmNew(int expectedNumber)
            {
                ClickId(desk, "TeachingOutcomeConfirmDraft");
                WaitUntil(() => !desk.OutcomeBusy && Versions(currentPid).Any(v => Str(v, "kind") == "lesson" && Num(v, "number") == expectedNumber && Str(v, "classId") == ""), 15000, "manual confirm creates general candidate");
            }
            void Adopt(string vid)
            {
                ClickId(desk, "TeachingOutcomeAdopt_" + vid);
                WaitUntil(() => !desk.OutcomeBusy && Versions(currentPid).Any(v => Str(v, "id") == vid && Flag(v, "adopted")), 15000, "manual adoption through real WPF");
            }
            void CloseOpenOverlay()
            {
                ClickId(desk, "TeachingOutcomeClose"); Pump(250);
                ClickId(desk, "TeachingOutcomeOpen");
                Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass"), 20000, "outcome overlay reopened from persisted real backend");
            }
            main = MakeWindow();
            desk = main.TeachingDesk;
            Assert((bool)(GetProp(desk, "HasModel") ?? false), "real desk has loopback model selected");
            ReuseCreateProject(desk, "S7 一次函数成果联验（虚构）");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass") && HasId(desk, "TeachingOutcomeAdaptClass"), 20000, "real outcome overlay with stage-7 sections opens");
            currentPid = desk.OutcomeRound2Id; var pid = currentPid;
            Assert(pid.Length > 0, "real outcome project id bound without manual id entry");
            Log($"project={pid}");

            // ============================================================ 7A 真实适配、真实档案与本地逐段同步
            const string V1 = "共同例题：一次函数的描点与连线。\n通用讲解：k 决定直线倾斜方向，b 决定与 y 轴交点。\n课堂小结：同桌互查描点结果。";
            const string V2 = "共同例题：用两点确定一次函数图像。\n通用讲解：k 与 b 对图像位置的影响。\n课堂小结：分层巩固与订正。";
            const string V3 = "第3版教案正文：一次函数图像与分层任务。\nS7仅收藏独有词：只应保存在归档，不进入仅收藏或通用导出。";
            const string V4 = "第4版教案正文：一次函数图像与错例诊断。\n课堂检测改为错例辨析与理由表达。";
            const string E1 = "第一套配套练习正文：依据第2版教案的巩固题与变式。";
            SaveDraft(V1); ConfirmNew(1);
            SaveDraft(V2); ConfirmNew(2);
            var v1id = VersionId("lesson", 1); var v2id = VersionId("lesson", 2);
            Log($"general v1={v1id} v2={v2id}");
            ClickId(desk, "TeachingOutcomeAdaptSource_" + v1id);
            Idle(() => HasId(desk, "TeachingOutcomeAdaptGenerate") && HasId(desk, "TeachingOutcomeAdaptClass"), 12000, "general v1 selected as adaptation source");

            (string Version, string Draft) GenerateAdaptation(string cid, string label, string grade, string ownBg, string request)
            {
                var combo = Need<ComboBox>("TeachingOutcomeAdaptClass");
                var item = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == cid)
                    ?? throw new Exception("real class archive option missing for " + cid + "; options=" + string.Join("|", combo.Items.OfType<ComboBoxItem>().Select(i => i.Content)));
                Assert(((string?)item.Content) == label, "real adaptation dropdown shows distinguishable grade+name+year: " + label);
                combo.SelectedItem = item; Pump(100);
                Assert((string?)(combo.SelectedItem as ComboBoxItem)?.Tag == cid, "real adaptation selection is stable archive id");
                Need<TextBox>("TeachingOutcomeAdaptRequest").Text = request; Pump(100);
                var before = StubLines();
                ClickId(desk, "TeachingOutcomeAdaptGenerate");
                WaitUntil(() => !desk.OutcomeAdaptPending && !desk.OutcomeBusy && Versions(pid).Any(v => Str(v, "classId") == cid && Str(v, "kind") == "lesson" && Str(v, "adaptedFrom") == v1id), 40000, "real loopback AI adaptation creates only target class candidate");
                Assert(StubLines() == before + 1, "one adaptation click = exactly one loopback model request");
                var record = StubRecords().Last(r => StubKind(r) == "adaptation");
                var prompt = StubPrompt(record);
                Assert(prompt.Contains("【班级适配稿生成｜" + label + "】") && prompt.Contains(Norm(V1)) && prompt.Contains(request) && prompt.Contains(ownBg) && prompt.Contains("年级：" + grade), "real adaptation prompt uses original lesson, selected archive background/grade, teacher request");
                if (cid != c3) Assert(!prompt.Contains("S7七年级三班独立背景") && !prompt.Contains("七年级三班"), "eighth-grade same-named class prompt excludes seventh-grade archive data");
                if (cid != c4) Assert(!prompt.Contains("S7八年级三班独立背景") && !prompt.Contains("八年级三班"), "other class prompts exclude eighth-grade same-named archive data");
                if (cid != c5) Assert(!prompt.Contains("S7九年级五班独立背景") && !prompt.Contains("九年级五班"), "other class prompts exclude ninth-grade archive data");
                Assert(!prompt.Contains("七阶段隔离虚构学情"), "adaptation prompt excludes the broad project learner note");
                var av = Versions(pid).First(v => Str(v, "classId") == cid && Str(v, "kind") == "lesson" && Str(v, "adaptedFrom") == v1id);
                var draft = Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid)), "items").First(w => Str(w, "adaptationVersionId") == Str(av, "id"));
                Assert(((string?)Str(av, "content") ?? "").Contains("S7模拟班级适配稿") && !Flag(av, "adopted"), "candidate body came from loopback model and is not auto adopted");
                return (Str(av, "id"), Str(draft, "id"));
            }
            var (a3, d3) = GenerateAdaptation(c3, "七年级 · 三班 · 2027", "七年级", "S7七年级三班独立背景：只调整基础例题", "七年级三班只调整基础例题");
            Adopt(a3);
            Assert(Flag(Versions(pid).First(v => Str(v, "id") == a3), "adopted"), "三班 candidate adopted independently");
            var adaptBox = Need<TextBox>("TeachingOutcomeAdaptDraft_" + d3);
            adaptBox.Text = V1; Pump(100);
            ClickId(desk, "TeachingOutcomeAdaptSave_" + d3);
            Idle(() => Norm(Str(Work(d3), "content")) == V1, 15000, "三班 working draft saved independently through real UI");
            var (a4, d4) = GenerateAdaptation(c4, "八年级 · 三班 · 2027", "八年级", "S7八年级三班独立背景：只做小组实验", "八年级三班增加小组实验");
            var (a5, d5) = GenerateAdaptation(c5, "九年级 · 五班 · 2027", "九年级", "S7九年级五班独立背景：只精简课堂小结", "九年级五班精简课堂小结");
            void PutWorkApi(string did, string text)
            {
                var w = Work(did);
                Lib("PUT", "/adaptations/drafts/" + did, new Dictionary<string, object?> { ["content"] = text, ["baseRevision"] = Num(w, "revision") });
            }
            PutWorkApi(d4, "共同例题：一次函数的描点与连线。\n四班本地改写：增加小组实验与说明。\n课堂小结：同桌互查描点结果。\n四班独立拓展：分层挑战题。");
            PutWorkApi(d5, "共同例题：一次函数的描点与连线。\n通用讲解：k 决定直线倾斜方向，b 决定与 y 轴交点。");
            var jobsAfterAdapt = StubLines();
            Assert(jobsAfterAdapt == 3, "exactly three adaptation model requests for three selected classes, none for others");
            ClickId(desk, "TeachingOutcomeAdaptSource_" + v2id);
            Idle(() => HasId(desk, "TeachingOutcomeAdaptTarget_" + d3) && HasId(desk, "TeachingOutcomeAdaptTarget_" + d4) && HasId(desk, "TeachingOutcomeAdaptTarget_" + d5), 20000, "real local impact locates three classes");
            var impact = Lib("GET", "/adaptations/impact?sourceVersionId=" + v2id);
            var targets = Arr(impact, "targets");
            JsonElement Target(string cid) => targets.First(t => Str(t, "classId") == cid);
            Assert(targets.Length == 3 && Num(Target(c3), "conflicts") == 0 && Num(Target(c4), "conflicts") == 1 && Num(Target(c5), "conflicts") == 1, "real impact detects safe class and two local-change/delete conflicts");
            Assert(StubLines() == jobsAfterAdapt, "impact comparison is local and calls no model");
            Need<CheckBox>("TeachingOutcomeAdaptItem_" + d3 + "_1").IsChecked = false; Pump(100);
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + d3);
            var partial3 = "共同例题：用两点确定一次函数图像。\n通用讲解：k 决定直线倾斜方向，b 决定与 y 轴交点。\n课堂小结：分层巩固与订正。";
            Idle(() => Norm(Str(Work(d3), "content")) == partial3, 15000, "三班 selected safe paragraphs synced in real backend");
            Assert(Norm(Str(Versions(pid).First(v => Str(v, "id") == a3), "content")) == Norm("S7模拟班级适配稿：按本班背景调整的例题与活动。\nS7第二段：保留通用结构，例题坡度仅依据本班档案。\nS7第三段：课堂小结采用本班适用偏好。"), "real sync never mutates adopted adaptation candidate body");
            Assert(Flag(Versions(pid).First(v => Str(v, "id") == a3), "adopted") && StubLines() == jobsAfterAdapt, "sync keeps adopted status and makes no model request");
            ClickId(desk, "TeachingOutcomeAdaptUndo_" + d3);
            Idle(() => Norm(Str(Work(d3), "content")) == V1, 15000, "real sync undo restores working draft");
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + d3);
            Idle(() => Norm(Str(Work(d3), "content")) == V2, 15000, "real full safe sync after undo");
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + d4);
            Idle(() => Norm(Str(Work(d4), "content")) == "共同例题：用两点确定一次函数图像。\n四班本地改写：增加小组实验与说明。\n课堂小结：分层巩固与订正。\n四班独立拓展：分层挑战题。", 15000, "四班 safe batch keeps local rewrite conflict");
            ClickId(desk, "TeachingOutcomeAdaptSyncSelected_" + d5);
            Idle(() => Norm(Str(Work(d5), "content")) == "共同例题：用两点确定一次函数图像。\n通用讲解：k 与 b 对图像位置的影响。", 15000, "五班 safe batch leaves deletion conflict pending");
            var impactAfter = Lib("GET", "/adaptations/impact?sourceVersionId=" + v2id);
            var targetsAfter = Arr(impactAfter, "targets");
            Assert(targetsAfter.Any(t => Str(t, "classId") == c4 && Num(t, "conflicts") == 1)
                && targetsAfter.Any(t => Str(t, "classId") == c5 && Num(t, "conflicts") == 1)
                && StubLines() == jobsAfterAdapt, "real conflicts remain protected after sync; zero additional model calls");
            Assert(Str(Versions(pid).First(v => Str(v, "id") == v1id), "content") == Norm(V1) && Flag(Versions(pid).First(v => Str(v, "id") == a3), "adopted"), "real sync leaves general v1 and adopted class candidate intact");
            Log($"7A ok: adaptJobs=3 syncJobs=0 archives={c3},{c4},{c5} conflictsProtected=true undo=true");

            // ============================================================ 7B 真实归档/收藏隔离、AI标签、本地检索、跨年复用
            SaveDraft(V3); ConfirmNew(3);
            var v3id = VersionId("lesson", 3);
            ClickId(desk, "TeachingOutcomeFavorite_" + v2id);
            Idle(() => Arr(Lib("GET", "/items"), "items").Any(i => Str(i, "sourceVersionId") == v2id && Flag(i, "favorite")), 15000, "real manual favorite v2");
            var aid = Str(Arr(Lib("GET", "/items"), "items").First(i => Str(i, "sourceVersionId") == v2id), "id");
            Assert(Str(LibraryItem(aid), "content") == "" && Str(LibraryItem(aid), "excerpt") == "", "real favorite-only view returns no body or excerpt");
            ClickId(desk, "TeachingOutcomeArchive_" + v2id);
            Idle(() => Flag(LibraryItem(aid), "archived") && Flag(LibraryItem(aid), "favorite"), 15000, "real archive upgrades same favorite record");
            Assert(Norm(Str(LibraryItem(aid), "content")) == V2 && Arr(Lib("GET", "/items"), "items").Count(i => Str(i, "sourceVersionId") == v2id) == 1, "real archive independently stores full body without duplicate record");
            ClickId(desk, "TeachingOutcomeFavorite_" + v3id);
            Idle(() => Arr(Lib("GET", "/items"), "items").Any(i => Str(i, "sourceVersionId") == v3id && Flag(i, "favorite")), 15000, "real favorite-only v3");
            var fid = Str(Arr(Lib("GET", "/items"), "items").First(i => Str(i, "sourceVersionId") == v3id), "id");
            Assert(Str(LibraryItem(fid), "content") == "" && !Flag(LibraryItem(fid), "archived") && !HasId(desk, "TeachingOutcomeAiTags_" + fid) && !HasId(desk, "TeachingOutcomePreviewReuse_" + fid), "real favorite-only has no stored body, classification or reuse entry");
            var jobsBeforeClassify = StubLines();
            ClickId(desk, "TeachingOutcomeAiTags_" + aid);
            WaitUntil(() => !desk.OutcomeClassifyPending && !desk.OutcomeBusy && Need<TextBox>("TeachingOutcomeTags_" + aid).Text.Contains("S7归档检索"), 40000, "explicit real AI classification fills editable tags only");
            Assert(StubLines() == jobsBeforeClassify + 1 && StubKind(StubRecords().Last(r => StubKind(r) == "classification")) == "classification", "classification uses exactly one explicit loopback request");
            var classifyPrompt = StubPrompt(StubRecords().Last(r => StubKind(r) == "classification"));
            Assert(classifyPrompt.Contains("【教学资源分类】") && classifyPrompt.Contains(Norm(V2)) && classifyPrompt.Contains("归档正文") && !classifyPrompt.Contains("S7仅收藏独有词") && !classifyPrompt.Contains(Norm(V1)), "classification prompt includes selected archive body, not favorite-only or other version");
            Assert(!Arr(LibraryItem(aid), "tags").Any(t => t.GetString() == "S7归档检索") && Norm(Str(LibraryItem(aid), "content")) == V2, "AI suggestion is not automatically written and leaves body intact");
            var tagBox = Need<TextBox>("TeachingOutcomeTags_" + aid); tagBox.Text = "一次函数，待定系数法，S7人工检索词"; Pump(100);
            ClickId(desk, "TeachingOutcomeSaveTags_" + aid);
            Idle(() => Arr(LibraryItem(aid), "tags").Any(t => t.GetString() == "S7人工检索词"), 15000, "teacher corrected tags saved");
            Assert(StubLines() == jobsBeforeClassify + 1, "saving tags makes no model call");
            Need<TextBox>("TeachingOutcomeLibraryQuery").Text = "S7人工检索词"; Pump(100);
            ClickId(desk, "TeachingOutcomeLibrarySearch");
            Idle(() => Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("本地检索") && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("完成"), 15000, "real local tag search completes");
            Assert(HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && !HasId(desk, "TeachingOutcomeLibraryItem_" + fid) && StubLines() == jobsBeforeClassify + 1, "local tag search hits archive only and sends no model request");
            Need<TextBox>("TeachingOutcomeLibraryQuery").Text = "S7仅收藏独有词"; Pump(100);
            ClickId(desk, "TeachingOutcomeLibrarySearch");
            Idle(() => Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("S7仅收藏独有词") && Need<TextBlock>("TeachingOutcomeLibraryMessage").Text.Contains("完成"), 15000, "real local body search completes");
            Assert(Arr(Lib("GET", "/items?query=" + Uri.EscapeDataString("S7仅收藏独有词")), "items").Length == 0 && !HasId(desk, "TeachingOutcomeLibraryItem_" + fid) && StubLines() == jobsBeforeClassify + 1, "favorite-only body is never indexed/searched and search sends zero model requests");
            ClickId(desk, "TeachingOutcomeLibraryClearSearch");
            Idle(() => HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && HasId(desk, "TeachingOutcomeLibraryItem_" + fid), 15000, "clearing local search restores items");
            ClickId(desk, "TeachingOutcomePreviewReuse_" + aid);
            WaitUntil(() => HasId(desk, "TeachingOutcomeReusePreview") && !desk.OutcomeBusy, 15000, "real reuse preview opens");
            Assert(Norm(Need<TextBox>("TeachingOutcomeReusePreview").Text) == V2 && VisualText(desk).Contains("不继承旧班背景") && VisualText(desk).Contains("请先核对正文中的姓名"), "real reuse preview shows archived body and warning");
            const string REUSE_TITLE = "S7跨年复用独立课题（虚构）";
            Need<TextBox>("TeachingOutcomeReuseTitle").Text = REUSE_TITLE; Pump(100);
            ClickId(desk, "TeachingOutcomeConfirmReuse_" + aid);
            WaitUntil(() => !desk.OutcomeBusy && Arr(Lib("GET", "/items"), "items").Any(i => Str(i, "reusedFrom") == aid), 20000, "real reuse creates independent project and library copy");
            var copyId = Str(Arr(Lib("GET", "/items"), "items").First(i => Str(i, "reusedFrom") == aid), "id");
            var newPid = Str(Arr(service.Round2Request(HttpMethod.Get, "round2/teaching/projects", null, CancellationToken.None).GetAwaiter().GetResult(), "items").First(p => Str(p, "title") == REUSE_TITLE), "id");
            Assert(newPid.Length > 0 && newPid != pid, "reuse creates a new independent teaching project");
            var reusedVersion = Versions(newPid).Single();
            Assert(Str(reusedVersion, "source") == "reuse" && !Flag(reusedVersion, "adopted") && Str(reusedVersion, "classId") == "" && Norm(Str(reusedVersion, "content")) == V2, "reused version is new/unadopted/no class and body from archive");
            var newProject = Arr(service.Round2Request(HttpMethod.Get, "round2/teaching/projects", null, CancellationToken.None).GetAwaiter().GetResult(), "items").First(p => Str(p, "id") == newPid);
            Assert(Str(newProject, "classId") == "" && Str(newProject, "background") == "", "reused project does not inherit old class or background");
            Need<TextBox>("TeachingOutcomeLibraryCopy_" + copyId).Text = "S7跨年复用副本已改正文：只改副本，不回写归档原文。"; Pump(100);
            ClickId(desk, "TeachingOutcomeLibrarySaveCopy_" + copyId);
            Idle(() => Str(LibraryItem(copyId), "content") == "S7跨年复用副本已改正文：只改副本，不回写归档原文。", 15000, "real copy edit saved");
            Assert(Norm(Str(LibraryItem(aid), "content")) == V2 && Norm(Str(Versions(newPid).Single(), "content")) == V2 && StubLines() == jobsBeforeClassify + 1, "copy edit leaves archive and reused version intact with zero model requests");
            Log($"7B ok: archive={aid} favoriteOnly={fid} copy={copyId} reuseProject={newPid} classificationCalls=1 localSearchCalls=0");

            // ============================================================ 重启真实后端并重建 WPF（同一隔离数据目录）
            Log("restarting real backend and WPF");
            DisposeShell(main); main = null; Pump(250);
            // 关闭真实主窗口会释放旧 Backend；重启用新客户端连接同一隔离数据目录的真实后端子进程。
            service = new Backend(); Pump(300);
            var restarted = Await(service.StartAsync(CancellationToken.None), "real backend restarts on same isolated profile");
            var loginAgain = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "teacher logs in again after restart");
            status = Await(service.Status(CancellationToken.None), "provider status after restart");
            if (!(status.Provider == "custom" && status.Usable))
            {
                Await0(service.SaveCustomProvider(RealSecure("teacher"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                    new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "loopback provider re-saved after restart");
                Await0(service.SelectProvider("custom", CancellationToken.None), "loopback provider re-selected after restart");
                status = Await(service.Status(CancellationToken.None), "provider status after restart reselect");
            }
            main = MakeWindow(); desk = main.TeachingDesk;
            Assert(Arr(Lib("GET", "/items"), "items").Any(i => Str(i, "id") == aid && Flag(i, "archived") && Norm(Str(i, "content")) == V2)
                && Str(LibraryItem(copyId), "content") == "S7跨年复用副本已改正文：只改副本，不回写归档原文。"
                && Versions(pid).Count(v => Str(v, "kind") == "lesson" && Str(v, "classId") == "") == 3
                && Flag(Versions(pid).First(v => Str(v, "id") == a3), "adopted")
                && Norm(Str(Versions(newPid).Single(), "content")) == V2, "after real process restart: versions, class adoption, archived original/copy and reused project persist");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass"), 20000, "WPF overlay reopens after restart");
            Assert(desk.OutcomeRound2Id == pid && HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && HasId(desk, "TeachingOutcomeLibraryItem_" + copyId), "restarted WPF reloads the same project and persisted archive resources");
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice"), "no pairing notice before the adopted lesson/exercise diverge");
            Log("restart persistence ok");
            // 为真实 7C 提供已采用、明确基于 v2 的第一套练习（走真实后端正式版本 API；随后由 WPF 轻提示联动）。
            Adopt(v2id);
            var e1 = Obj(Outcome("POST", $"/projects/{pid}/versions", new Dictionary<string, object?>
            {
                ["kind"] = "exercise", ["title"] = "第一套配套练习", ["content"] = E1, ["source"] = "generated",
                ["adopt"] = true, ["basedOnVersionId"] = v2id,
            }), "version");
            var e1id = Str(e1, "id");
            Assert(Str(e1, "basedOnLessonVersionId") == v2id && Num(e1, "basedOnLessonNumber") == 2 && Flag(e1, "adopted"), "real stage-6 version chain records first exercise based on adopted lesson v2");
            CloseOpenOverlay();
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice"), "lesson v2 + exercise based on v2 has no false notice after reload");
            Adopt(v3id);
            Idle(() => HasId(desk, "TeachingOutcomeAdoptionNotice") && HasId(desk, "TeachingOutcomeUpdateCompanion_" + v3id), 15000, "real adoption v3 raises local pairing notice");
            var notice = Need<TextBlock>("TeachingOutcomeAdoptionNotice").Text;
            Assert(notice.Contains("轻提示") && notice.Contains("第3版") && notice.Contains("第2版") && notice.Contains("第一套配套练习") && notice.Contains("不阻断导出"), "real notice names adopted v3 and exercise still based on v2");
            Assert(StubLines() == jobsBeforeClassify + 1 && Flag(Versions(pid).First(v => Str(v, "id") == e1id), "adopted"), "notice and adoption are local and preserve exercise adoption without model calls");

            // ============================================================ 7C 逐项选择、真实 Word/Markdown、失效不改选、回落、主动更新
            Assert(Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked == false && Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked == false, "real export candidates default unchecked");
            var jobsBeforeExports = StubLines();
            var draftBoxNow = Draft(); draftBoxNow.Text = "S7未采用草稿正文：绝不能导出。"; Pump(100);
            WaitUntil(() => !desk.OutcomeBusy && Norm(StoredDraft(pid)) == "S7未采用草稿正文：绝不能导出。", 15000, "unsaved-candidate draft persists separately");
            Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked = true;
            Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportMarkdown") && Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("预览已更新"), 15000, "real selected export preview");
            var md1 = Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text);
            Assert(md1.Contains(Norm(V3)) && md1.Contains(E1), "real Markdown preview contains selected adopted lesson v3 and exercise e1");
            Assert(!md1.Contains("S7未采用草稿正文") && !md1.Contains("轻提示") && !md1.Contains("仍基于更早") && !md1.Contains("通用回落"), "real preview body excludes draft, notices and fallback metadata");
            Assert(!HasId(desk, "TeachingOutcomeExportFallback_0") && Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("通用已采用"), "general scope preview marks general-adopted items with no fallback");
            Stage10ShotBring(main!, "10-export-preview-7c.png", "TeachingOutcomeExportMarkdown");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => HasId(desk, "TeachingOutcomeExportSaveDocx") && HasId(desk, "TeachingOutcomeExportSaveMd") && Arr(Lib("GET", "/exports"), "items").Length == 1, 15000, "real export record created with download actions");
            var ex1 = Arr(Lib("GET", "/exports"), "items").First();
            var ex1id = Str(ex1, "id");
            Assert(Arr(ex1, "items").Select(i => Str(i, "versionId")).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { v3id, e1id }.OrderBy(x => x, StringComparer.Ordinal)) && Num(ex1, "fallbackCount") == 0, "real export includes only two deliberately ticked adopted versions");
            ClickId(desk, "TeachingOutcomeExportSaveDocx");
            var docxPath = Path.Combine(exportDir, $"round2-export-{ex1id}.docx");
            WaitUntil(() => File.Exists(docxPath) && !desk.OutcomeBusy, 20000, "real Word file downloaded/saved to isolated evidence directory");
            ClickId(desk, "TeachingOutcomeExportSaveMd");
            var mdPath = Path.Combine(exportDir, $"round2-export-{ex1id}.md");
            WaitUntil(() => File.Exists(mdPath) && !desk.OutcomeBusy, 20000, "real Markdown file downloaded/saved to isolated evidence directory");
            var diskMd = Norm(File.ReadAllText(mdPath, Encoding.UTF8));
            Assert(diskMd == md1, "saved Markdown body matches preview exactly");
            Assert(!diskMd.Contains("S7未采用草稿正文") && !diskMd.Contains("仍基于更早") && !diskMd.Contains("通用回落"), "saved Markdown excludes draft and notice/fallback metadata");
            string wordText; int wordTextRuns;
            using (var zip = ZipFile.OpenRead(docxPath))
            {
                Assert(zip.GetEntry("[Content_Types].xml") != null && zip.GetEntry("word/document.xml") != null, "saved Word is a valid OOXML zip with document entry");
                using var stream = zip.GetEntry("word/document.xml")!.Open();
                var xdoc = XDocument.Load(stream);
                var runs = xdoc.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value).ToArray();
                wordTextRuns = runs.Length; wordText = Norm(string.Join("\n", runs));
            }
            Assert(wordText.Contains("第3版教案正文：一次函数图像与分层任务。") && wordText.Contains("S7仅收藏独有词：只应保存在归档，不进入仅收藏或通用导出。") && wordText.Contains(E1), "saved Word document.xml正文 contains selected lesson v3 paragraphs and exercise e1 body");
            Assert(!wordText.Contains(Norm(V2)) && !wordText.Contains("S7未采用草稿正文") && !wordText.Contains("轻提示") && !wordText.Contains("仍基于更早") && !wordText.Contains("通用回落"), "saved Word document.xml excludes old lesson, draft, notice and fallback metadata");
            Assert(new FileInfo(docxPath).Length > 500 && new FileInfo(mdPath).Length > 100, "saved Word and Markdown files are non-empty actual artifacts");
            Assert(StubLines() == jobsBeforeExports, "preview/create/save Word/save Markdown issue no model requests");
            var retainedDocx = Path.Combine(auditedDir, $"adopted-v3-with-exercise-based-on-v2-{ex1id}.docx");
            var retainedMd = Path.Combine(auditedDir, $"adopted-v3-with-exercise-based-on-v2-{ex1id}.md");
            File.Copy(docxPath, retainedDocx, true); File.Copy(mdPath, retainedMd, true);
            Log($"7C real files docx={retainedDocx} ({new FileInfo(docxPath).Length} bytes, textRuns={wordTextRuns}) md={retainedMd} ({new FileInfo(mdPath).Length} bytes)");

            // 预览后教师再采用 v4：旧勾选保留并标失效，不自动改选；手动重新勾选才导出新版。
            SaveDraft(V4); ConfirmNew(4);
            var v4id = VersionId("lesson", 4);
            Assert(Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked == true && !HasId(desk, "TeachingOutcomeExportPick_" + v4id), "unadopted v4 not offered and old selections unchanged");
            Adopt(v4id);
            Assert(Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked == false, "real post-preview adoption leaves old ticks and new v4 unticked");
            Assert(VisualText(desk).Contains("已失效"), "stale retained real pick is visibly labelled invalid");
            var stalePreview = Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text);
            ClickId(desk, "TeachingOutcomeExportPreview");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("操作未完成"), 15000, "real stale preview rejected");
            Assert(Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked == false && Arr(Lib("GET", "/exports"), "items").Length == 1 && Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text) == stalePreview, "real rejection keeps exact picks, previous preview and export count");
            ClickId(desk, "TeachingOutcomeExportCreate");
            WaitUntil(() => !desk.OutcomeBusy && desk.OutcomeMessage.Contains("操作未完成"), 15000, "real stale create rejected");
            Assert(Arr(Lib("GET", "/exports"), "items").Length == 1 && Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked == true && Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked == false, "real stale create does not auto swap selection or create record");
            Need<CheckBox>("TeachingOutcomeExportPick_" + v3id).IsChecked = false; Pump(60);
            Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("预览已更新") && Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text).Contains(Norm(V4)), 15000, "manual reselect previews v4");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => Arr(Lib("GET", "/exports"), "items").Length == 2, 15000, "real manually reselected export created");
            var ex2 = Arr(Lib("GET", "/exports"), "items").First(e => Str(e, "id") != ex1id);
            Assert(Arr(ex2, "items").Select(i => Str(i, "versionId")).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { v4id, e1id }.OrderBy(x => x, StringComparer.Ordinal)), "real second export uses manually ticked v4 and retained e1 only");

            // 班级范围：使用真实档案ID（同名不同年级可区分），无本班采用版时明确通用回落；其他班采用稿不出现。
            var classLesson = Obj(Outcome("POST", $"/projects/{pid}/versions", new Dictionary<string, object?>
            {
                ["kind"] = "lesson", ["title"] = "八年级三班专属适配教案", ["content"] = "S7其他班专属正文：八年级三班采用稿，不进入七年级/九年级导出。",
                ["source"] = "adapt", ["adopt"] = true, ["classId"] = c4, ["basedOnVersionId"] = v4id, ["explicitBasedOn"] = true,
            }), "version");
            var otherClassLessonId = Str(classLesson, "id");
            CloseOpenOverlay();
            var exportCombo = Need<ComboBox>("TeachingOutcomeExportClass");
            var c3Item = exportCombo.Items.OfType<ComboBoxItem>().First(i => (string?)i.Tag == c3);
            var c4Item = exportCombo.Items.OfType<ComboBoxItem>().First(i => (string?)i.Tag == c4);
            var c5Item = exportCombo.Items.OfType<ComboBoxItem>().First(i => (string?)i.Tag == c5);
            Assert(((string?)c3Item.Content) == "七年级 · 三班 · 2027" && ((string?)c4Item.Content) == "八年级 · 三班 · 2027" && ((string?)c5Item.Content) == "九年级 · 五班 · 2027", "real export scope displays distinguishable grade+name+year archive labels");
            exportCombo.SelectedItem = c5Item; Pump(180);
            Assert(HasId(desk, "TeachingOutcomeExportPick_" + v4id) && HasId(desk, "TeachingOutcomeExportPick_" + e1id) && !HasId(desk, "TeachingOutcomeExportPick_" + otherClassLessonId) && Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked == false && Need<CheckBox>("TeachingOutcomeExportPick_" + e1id).IsChecked == false, "real class scope candidates only fallback for that class, never other class adopted lesson");
            Assert(VisualText(desk).Contains("通用回落（本班无此类型已采用版）") && Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("重新逐项勾选"), "real scope switch explicitly requires re-tick and labels fallback candidates");
            Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked = true; Pump(100);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportFallback_0") && Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("通用回落"), 15000, "real fallback preview flags general fallback");
            var md3 = Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text);
            Assert(md3.Contains(Norm(V4)) && !md3.Contains(E1) && !md3.Contains("S7其他班专属正文") && !md3.Contains("通用回落") && !md3.Contains("明确回落"), "real fallback preview includes only ticked general lesson, excludes unticked exercise/other class and keeps label out of body");
            Assert(Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("通用已采用") && Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("明确回落") && Need<TextBlock>("TeachingOutcomeExportFallback_0").Text.Contains("明确回落"), "real fallback preview item/explanation explicitly mark adopted fallback");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => Arr(Lib("GET", "/exports"), "items").Length == 3, 15000, "real explicit fallback export created");
            var ex3 = Arr(Lib("GET", "/exports"), "items").First(e => Str(e, "id") != ex1id && Str(e, "id") != Str(ex2, "id"));
            var ex3Items = Arr(ex3, "items");
            Assert(Str(ex3, "classId") == c5 && ex3Items.Length == 1 && Str(ex3Items[0], "versionId") == v4id && Str(ex3Items[0], "adoptionScope") == "generalFallback" && Num(ex3, "fallbackCount") == 1, "real fallback export stores explicit scope metadata and only ticked lesson");
            Assert(StubLines() == jobsBeforeExports, "all real export/preview/fallback operations issue zero model requests");

            // 主动更新：仅产生未采用候选；取消/失败路径由隔离 WPF fake 专项覆盖，这里真实联验成功候选与手动采用解决。
            var versionsBeforeComp = Versions(pid).Length;
            var stubBeforeComp = StubLines();
            ClickId(desk, "TeachingOutcomeUpdateCompanion_" + v4id);
            WaitUntil(() => !desk.OutcomeCompanionPending && !desk.OutcomeBusy && Versions(pid).Length == versionsBeforeComp + 1, 40000, "real active update completes with one new candidate");
            Assert(StubLines() == stubBeforeComp + 1 && StubKind(StubRecords().Last()) == "companion-update", "active update uses exactly one loopback model request");
            var compPrompt = StubPrompt(StubRecords().Last());
            Assert(compPrompt.Contains("【配套练习主动更新】") && compPrompt.Contains(Norm(V4)) && compPrompt.Contains(E1) && !compPrompt.Contains(Norm(V2)) && !compPrompt.Contains("S7其他班专属正文"), "real active update prompt uses current adopted v4 and old e1 reference only");
            var cand = Versions(pid).First(v => Str(v, "id") != e1id && Str(v, "kind") == "exercise" && Str(v, "classId") == "");
            var candId = Str(cand, "id");
            Assert(Norm(Str(cand, "content")).Contains("S7模拟配套更新练习候选") && !Flag(cand, "adopted") && Str(cand, "basedOnLessonVersionId") == v4id && Num(cand, "basedOnLessonNumber") == 4 && Str(cand, "classId") == "", "real candidate is unadopted exercise explicitly based on v4");
            Assert(Flag(Versions(pid).First(v => Str(v, "id") == e1id), "adopted") && Flag(Versions(pid).First(v => Str(v, "id") == v4id), "adopted") && Arr(Lib("GET", "/exports"), "items").Length == 3 && HasId(desk, "TeachingOutcomeAdoptionNotice") && Need<CheckBox>("TeachingOutcomeExportPick_" + v4id).IsChecked == true, "candidate generation preserves adopted e1/v4, export records, notice and selection");
            Assert(!Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text).Contains("S7模拟配套更新练习候选"), "real preview after candidate generation does not silently include unadopted candidate");
            Adopt(candId);
            Idle(() => !HasId(desk, "TeachingOutcomeAdoptionNotice") && Flag(Versions(pid).First(v => Str(v, "id") == candId), "adopted"), 20000, "manual adoption of update candidate resolves real notice");
            Assert(!Flag(Versions(pid).First(v => Str(v, "id") == e1id), "adopted") && Flag(Versions(pid).First(v => Str(v, "id") == v4id), "adopted") && StubLines() == stubBeforeComp + 1, "manual adoption replaces only exercise; lesson v4 remains; adoption causes no model call");
            Log($"7C ok: exports=3 docxRuns={wordTextRuns} fallback=true candidate={candId} noticeResolved=true jobs={StubLines()}");

            // ============================================================ 7C 选班导出：本班已采用适配稿的正式正文进入真实 Word/Markdown
            // 三班采用稿 a3 此前的安全同步只改适配工作草稿，不修改已采用正文；通用后来改采 v4 也不能顶替本班已采用稿。
            var adoptedClassBody = Norm(Str(Versions(pid).First(v => Str(v, "id") == a3), "content"));
            Assert(adoptedClassBody.Contains("S7模拟班级适配稿") && Flag(Versions(pid).First(v => Str(v, "id") == a3), "adopted")
                && Flag(Versions(pid).First(v => Str(v, "id") == v4id), "adopted") && Flag(Versions(pid).First(v => Str(v, "id") == candId), "adopted"),
                "class c3 adopted adaptation, general adopted lesson v4 and adopted updated exercise all persist before class export");
            var exportsBeforeClass = Arr(Lib("GET", "/exports"), "items").Length;
            var classExportCombo = Need<ComboBox>("TeachingOutcomeExportClass");
            classExportCombo.SelectedItem = classExportCombo.Items.OfType<ComboBoxItem>().First(i => (string?)i.Tag == c3); Pump(180);
            Assert(HasId(desk, "TeachingOutcomeExportPick_" + a3) && HasId(desk, "TeachingOutcomeExportPick_" + candId)
                && !HasId(desk, "TeachingOutcomeExportPick_" + v4id) && !HasId(desk, "TeachingOutcomeExportPick_" + otherClassLessonId)
                && !HasId(desk, "TeachingOutcomeExportPick_" + e1id) && !Need<CheckBox>("TeachingOutcomeExportPick_" + a3).IsChecked.GetValueOrDefault(),
                "selecting class c3 offers its own adopted adaptation and only the applicable fallback exercise, not general v4/other class/replaced exercise");
            Need<CheckBox>("TeachingOutcomeExportPick_" + a3).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportMarkdown") && Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("预览已更新"), 15000, "selected-class adapted body previews");
            var classMd = Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text);
            Assert(classMd.Contains(adoptedClassBody) && !HasId(desk, "TeachingOutcomeExportFallback_0")
                && Need<TextBlock>("TeachingOutcomeExportPreviewItem_0").Text.Contains("本班已采用"),
                "selected-class preview uses the adopted adaptation body and labels it as the class's own adopted version without fallback");
            Assert(!classMd.Contains(Norm(V4)) && !classMd.Contains("S7其他班专属正文") && !classMd.Contains("S7模拟配套更新练习候选")
                && !classMd.Contains("轻提示") && !classMd.Contains("仍基于更早") && !classMd.Contains("通用回落") && !classMd.Contains("明确回落"),
                "selected-class adapted export excludes current general lesson, other class, unselected updated exercise, notices and fallback labels");
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => Arr(Lib("GET", "/exports"), "items").Length == exportsBeforeClass + 1
                && HasId(desk, "TeachingOutcomeExportSaveDocx") && HasId(desk, "TeachingOutcomeExportSaveMd"), 15000, "selected-class adapted export record created");
            var classEx = Arr(Lib("GET", "/exports"), "items").First(e => Str(e, "id") != ex1id && Str(e, "id") != Str(ex2, "id") && Str(e, "id") != Str(ex3, "id"));
            var classExId = Str(classEx, "id");
            var classExItems = Arr(classEx, "items");
            Assert(Str(classEx, "classId") == c3 && Num(classEx, "fallbackCount") == 0 && classExItems.Length == 1
                && Str(classExItems[0], "versionId") == a3 && Str(classExItems[0], "classId") == c3 && Str(classExItems[0], "adoptionScope") == "class"
                && Norm(Str(classExItems[0], "content")) == adoptedClassBody,
                "selected-class export record pins exactly the class-adopted adaptation body, with class scope and no fallback");
            ClickId(desk, "TeachingOutcomeExportSaveDocx");
            var classDocxPath = Path.Combine(exportDir, $"round2-export-{classExId}.docx");
            WaitUntil(() => File.Exists(classDocxPath) && !desk.OutcomeBusy, 20000, "selected-class adapted Word saved to isolated evidence");
            ClickId(desk, "TeachingOutcomeExportSaveMd");
            var classMdPath = Path.Combine(exportDir, $"round2-export-{classExId}.md");
            WaitUntil(() => File.Exists(classMdPath) && !desk.OutcomeBusy, 20000, "selected-class adapted Markdown saved to isolated evidence");
            var classDiskMd = Norm(File.ReadAllText(classMdPath, Encoding.UTF8));
            Assert(classDiskMd == classMd && classDiskMd.Contains(adoptedClassBody) && !classDiskMd.Contains(Norm(V4))
                && !classDiskMd.Contains("S7其他班专属正文") && !classDiskMd.Contains("通用回落") && !classDiskMd.Contains("轻提示"),
                "saved selected-class Markdown contains the adopted adaptation body only, without general v4, other class or metadata");
            string classWordText; int classWordRuns;
            using (var zip = ZipFile.OpenRead(classDocxPath))
            {
                Assert(zip.GetEntry("[Content_Types].xml") != null && zip.GetEntry("word/document.xml") != null, "selected-class Word is a valid OOXML package");
                using var stream = zip.GetEntry("word/document.xml")!.Open();
                var xdoc = XDocument.Load(stream);
                var runs = xdoc.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value).ToArray();
                classWordRuns = runs.Length; classWordText = Norm(string.Join("\n", runs));
            }
            Assert(classWordText.Contains(adoptedClassBody) && !classWordText.Contains(Norm(V4)) && !classWordText.Contains("S7其他班专属正文")
                && !classWordText.Contains("S7模拟配套更新练习候选") && !classWordText.Contains("轻提示") && !classWordText.Contains("通用回落"),
                "selected-class Word document.xml正文 contains the full adopted adaptation and excludes general v4, other class, unselected candidate and notices");
            var classDocxCopy = Path.Combine(auditedDir, $"selected-class-c3-adopted-adaptation-{classExId}.docx");
            var classMdCopy = Path.Combine(auditedDir, $"selected-class-c3-adopted-adaptation-{classExId}.md");
            File.Copy(classDocxPath, classDocxCopy, true); File.Copy(classMdPath, classMdCopy, true);
            Assert(new FileInfo(classDocxPath).Length > 500 && new FileInfo(classMdPath).Length > 100 && StubLines() == stubBeforeComp + 1,
                "selected-class adapted Word/Markdown are non-empty and export causes zero extra model calls");
            Log($"7C class real files docx={classDocxCopy} ({new FileInfo(classDocxPath).Length} bytes, textRuns={classWordRuns}) md={classMdCopy} ({new FileInfo(classMdPath).Length} bytes)");

            // ============================================================ 原工作台删除：先入真实加密回收站，原入口恢复/再入站/彻底删除
            var stubBeforeDelete = StubLines();
            var desktopBeforeDelete = (TeachingProject)GetField(desk, "current")!;
            Assert(desk.OutcomeRound2Id == pid, "original project is active before recycle-bin delete");
            var desktopId = desktopBeforeDelete.Id;
            var versionsBeforeDelete = Versions(pid).Select(v => Str(v, "id")).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var draftBeforeDelete = StoredDraft(pid);
            var adaptBeforeDelete = Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid)), "items").Length;
            var archiveBefore = LibraryItem(aid);
            Assert(Flag(archiveBefore, "archived") && Flag(archiveBefore, "favorite") && Str(archiveBefore, "sourceVersionId") == v2id && Norm(Str(archiveBefore, "content")) == V2,
                "archived v2 is independent and favorited before project delete");
            ClickId(desk, "TeachingOutcomeClose"); Pump(250);
            var dialog = AnswerDeleteDialog("移到回收站");
            var deleteButton = AllVisual<Button>(desk).FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == "TeachingDelete")
                ?? throw new Exception("original workbench TeachingDelete missing");
            ClickButton(deleteButton); dialog.Join(8000);
            WaitUntil(() =>
            {
                try
                {
                    var lib = Arr(Lib("GET", "/items"), "items");
                    return !Versions(pid).Any()
                        && new TeachingStore(service.AccountRoot).Load().All(p => p.Id != desktopId)
                        && lib.All(i => Str(i, "id") != fid)
                        && lib.Any(i => Str(i, "id") == aid && Flag(i, "archived") && Flag(i, "favorite") && Str(i, "sourceVersionId") == v2id && Norm(Str(i, "content")) == V2)
                        && Str(LibraryItem(copyId), "content") == "S7跨年复用副本已改正文：只改副本，不回写归档原文。"
                        && Norm(Str(Versions(newPid).Single(), "content")) == V2
                        && Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items")
                            .Any(i => Str(i, "sourceKind") == "outcome_project" && Str(i, "sourceId") == pid);
                }
                catch { return false; }
            }, 30000, "real original-workbench deletion moves project into encrypted recycle bin and keeps archive/reused project");
            Assert(Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid)), "items").Length == 0 && StubLines() == stubBeforeDelete,
                "recycle-bin move hides adaptation drafts from live queries and sends no model request");
            Assert(Arr(Lib("GET", "/items?query=" + Uri.EscapeDataString("S7仅收藏独有词")), "items").Length == 0,
                "favorite-only v3 body is not retrievable locally while project is in recycle bin");
            var trashBeforeRestore = Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items");
            var projectTrash = trashBeforeRestore.First(i => Str(i, "sourceKind") == "outcome_project" && Str(i, "sourceId") == pid);
            var projectTrashId = Str(projectTrash, "id");
            Assert(Flag(projectTrash, "hasClientPayload") && Str(projectTrash, "desktopProjectId") == desktopId && Str(projectTrash, "desktopFile") == "teaching-projects.json",
                "real recycle-bin list exposes desktop snapshot locator without body");
            var trashGot = service.Round2Request(HttpMethod.Get, "round2/trash/" + Uri.EscapeDataString(projectTrashId), null, CancellationToken.None).GetAwaiter().GetResult();
            var snapshotElement = Obj(Obj(trashGot, "clientPayload"), "project");
            var expectedLocal = JsonSerializer.Deserialize<TeachingProject>(snapshotElement.GetRawText())!;
            Assert(expectedLocal.Id == desktopId && expectedLocal.Title == desktopBeforeDelete.Title && Str(Obj(trashGot, "item"), "sourceKind") == "outcome_project",
                "real encrypted trash item returns the original desktop project snapshot to its owner only");

            // 从原回收站页恢复整包：成果/草稿/适配稿、原始收藏、桌面项目按原标识重建；归档全程不变。
            ClickButton(main.TrashButton); Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount >= 1, 15000, "real recycle bin page lists deleted project");
            var trashNow = Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items");
            var projectTrashIndex = Array.FindIndex(trashNow, i => Str(i, "id") == projectTrashId);
            Assert(projectTrashIndex >= 0 && VisualText(main.Trash).Contains("教学项目") && VisualText(main.Trash).Contains("独立归档"),
                "real recycle bin renders project label, scope wording and matching entry index");
            ClickId(main.Trash, "TrashRestore_" + projectTrashIndex);
            WaitUntil(() =>
            {
                try
                {
                    return main.Trash.CurrentMessage.Contains("已恢复教学项目")
                        && !Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items").Any(i => Str(i, "id") == projectTrashId)
                        && Versions(pid).Select(v => Str(v, "id")).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(versionsBeforeDelete)
                        && new TeachingStore(service.AccountRoot).Load().Any(p => p.Id == desktopId);
                }
                catch { return false; }
            }, 30000, "real recycle bin restore rebuilds desktop project and all outcomes atomically");
            var restoredLocal = new TeachingStore(service.AccountRoot).Load().First(p => p.Id == desktopId);
            Assert(JsonSerializer.Serialize(restoredLocal) == JsonSerializer.Serialize(expectedLocal),
                "real restore writes back the exact desktop project form snapshot");
            Assert(Norm(StoredDraft(pid)) == draftBeforeDelete && Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid)), "items").Length == adaptBeforeDelete,
                "real restore rebuilds saved draft and adaptation work drafts with original project id");
            var archiveAfterRestore = LibraryItem(aid);
            Assert(Flag(archiveAfterRestore, "archived") && Flag(archiveAfterRestore, "favorite") && Str(archiveAfterRestore, "sourceVersionId") == v2id
                && Str(archiveAfterRestore, "sourceProjectId") == pid && Norm(Str(archiveAfterRestore, "content")) == V2
                && Arr(archiveAfterRestore, "tags").Any(t => t.GetString() == "S7人工检索词"),
                "real project trash/restore leaves independent archive body, tags, links and favorite flag untouched");
            var restoredFavorite = LibraryItem(fid);
            Assert(Flag(restoredFavorite, "favorite") && !Flag(restoredFavorite, "archived") && Str(restoredFavorite, "content") == "",
                "real restore re-associates favorite-only shortcut without copying body");
            Assert(StubLines() == stubBeforeDelete, "real project move/restore causes zero model requests");
            Log($"restore ok: trash={projectTrashId} desktop={desktopId} versions={versionsBeforeDelete.Length} archiveUntouched={aid} favoriteOnlyRestored={fid}");

            ClickId(main.Trash, "TrashBack"); Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible && !main.Trash.IsVisible, 8000, "real back from recycle bin to task page");
            InvokePrivate(main, "OpenTeachingStage", "design", null, false); Pump(300);
            WaitUntil(() => main.TeachingDesk.IsVisible && desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Id == desktopId), 12000, "real workbench lists restored desktop project again");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeLibrarySearch"), 20000, "restored real project overlay reopens");
            WaitUntil(() => HasId(desk, "TeachingOutcomeLibraryItem_" + aid) && HasId(desk, "TeachingOutcomeLibraryItem_" + fid), 15000,
                "restored archive and favorite-only entry are both visible again in original resource UI");
            ClickId(desk, "TeachingOutcomeClose"); Pump(250);
            var restoredRow = desk.ProjectList.Items.Cast<TeachingProject>().First(p => p.Id == desktopId);
            desk.ProjectList.SelectedItem = restoredRow; Pump(250);
            var deleteAgainDialog = AnswerDeleteDialog("移到回收站");
            ClickButton(AllVisual<Button>(desk).First(b => AutomationProperties.GetAutomationId(b) == "TeachingDelete"));
            deleteAgainDialog.Join(8000);
            WaitUntil(() =>
            {
                try
                {
                    return !Versions(pid).Any()
                        && new TeachingStore(service.AccountRoot).Load().All(p => p.Id != desktopId)
                        && Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items")
                            .Any(i => Str(i, "sourceKind") == "outcome_project" && Str(i, "sourceId") == pid);
                }
                catch { return false; }
            }, 30000, "real restored project can be moved to recycle bin again for permanent delete");
            Pump(250);
            var purgeItem = Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items")
                .First(i => Str(i, "sourceKind") == "outcome_project" && Str(i, "sourceId") == pid);
            var purgeTrashId = Str(purgeItem, "id");
            ClickButton(main.TrashButton); Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount >= 1, 15000, "project listed for real purge");
            var trashForPurge = Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items");
            var purgeIndex = Array.FindIndex(trashForPurge, i => Str(i, "id") == purgeTrashId);
            Assert(purgeIndex >= 0, "new project recycle-bin entry resolved by stable id");
            ClickId(main.Trash, "TrashPurge_" + purgeIndex);
            WaitUntil(() => main.Trash.CurrentMessage.Contains("再次点击") && main.Trash.CurrentMessage.Contains("永久删除教学项目")
                && main.Trash.CurrentMessage.Contains("独立归档不受影响") && main.Trash.CurrentMessage.Contains("已导出到应用外的副本不受影响")
                && Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items").Any(i => Str(i, "id") == purgeTrashId),
                15000, "real purge first click only arms accurate warning");
            ClickId(main.Trash, "TrashPurge_" + purgeIndex);
            WaitUntil(() =>
            {
                try
                {
                    return main.Trash.CurrentMessage.Contains("已彻底删除教学项目") && main.Trash.CurrentMessage.Contains("独立归档、学习记忆与摘录不受影响")
                        && !Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items").Any(i => Str(i, "id") == purgeTrashId)
                        && !Versions(pid).Any();
                }
                catch { return false; }
            }, 30000, "real project purge removes project bundle after confirmation");
            Assert(new TeachingStore(service.AccountRoot).Load().All(p => p.Id != desktopId), "real project purge removes the desktop project from local store");
            var archiveAfterPurge = LibraryItem(aid);
            Assert(Flag(archiveAfterPurge, "archived") && Flag(archiveAfterPurge, "favorite") && Str(archiveAfterPurge, "sourceVersionId") == v2id && Norm(Str(archiveAfterPurge, "content")) == V2
                && Arr(archiveAfterPurge, "tags").Any(t => t.GetString() == "S7人工检索词"),
                "real project purge never deletes or unlinks independent archive snapshot/index/tags");
            Assert(Arr(Lib("GET", "/items"), "items").All(i => Str(i, "id") != fid && Str(i, "sourceVersionId") != v3id)
                && Arr(Lib("GET", "/items?query=" + Uri.EscapeDataString("S7仅收藏独有词")), "items").Length == 0,
                "real project purge permanently removes invalid favorite-only shortcut and its searchability");
            Assert(Str(LibraryItem(copyId), "content") == "S7跨年复用副本已改正文：只改副本，不回写归档原文。" && Norm(Str(Versions(newPid).Single(), "content")) == V2,
                "real project purge keeps independent reused project, its version and edited archive copy");
            Assert(Arr(Lib("GET", "/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid)), "items").Length == 0 && StubLines() == stubBeforeDelete,
                "real project purge leaves no adaptation drafts for source project and causes zero model calls");
            Log($"purge ok: trash={purgeTrashId} independentArchive={aid} keptReuseProject={newPid}");

            // 独立归档自身走同一回收站：移入后原复用成果仍在；恢复回资源库保持正文/标签/关联原样。
            ClickId(main.Trash, "TrashBack"); Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible, 8000, "real back after permanent project delete");
            InvokePrivate(main, "OpenTeachingStage", "design", null, false); Pump(300);
            WaitUntil(() => main.TeachingDesk.IsVisible, 12000, "real workbench reopens for independent archive delete");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeLibrarySearch"), 20000, "real library overlay opens for independent archive delete");
            WaitUntil(() => HasId(desk, "TeachingOutcomeLibraryItem_" + aid), 15000, "independent archive remains visible after source project purge");
            ClickId(desk, "TeachingOutcomeDeleteLibrary_" + aid);
            Idle(() =>
            {
                try { return Arr(Lib("GET", "/items"), "items").All(i => Str(i, "id") != aid); }
                catch { return false; }
            }, 20000, "real independent archive moved to recycle bin");
            Assert(((string?)GetField(desk, "reuseMessage") ?? "").Contains("独立归档移到回收站"), "real archive delete message points to recycle bin");
            Assert(Norm(Str(Versions(newPid).Single(), "content")) == V2 && StubLines() == stubBeforeDelete,
                "real archive move keeps unrelated/reused versions and sends no model request");
            ClickButton(main.TrashButton); Pump(250);
            WaitUntil(() => main.Trash.IsVisible && main.Trash.LoadedCount >= 1, 15000, "real archive listed in original recycle bin");
            var archiveTrash = Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items")
                .FirstOrDefault(i => Str(i, "sourceKind") == "library_archive" && Str(i, "sourceId") == aid);
            Assert(archiveTrash.ValueKind == JsonValueKind.Object, "real archive appears with dedicated archive source kind");
            var archiveTrashId = Str(archiveTrash, "id");
            var archiveTrashIndex = Array.FindIndex(Arr(service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult(), "items"), i => Str(i, "id") == archiveTrashId);
            ClickId(main.Trash, "TrashRestore_" + archiveTrashIndex);
            WaitUntil(() =>
            {
                try
                {
                    return main.Trash.CurrentMessage.Contains("已恢复独立归档")
                        && Arr(Lib("GET", "/items"), "items").Any(i => Str(i, "id") == aid);
                }
                catch { return false; }
            }, 25000, "real independent archive restored from original recycle bin");
            var archiveRestored = LibraryItem(aid);
            Assert(Flag(archiveRestored, "archived") && Flag(archiveRestored, "favorite") && Str(archiveRestored, "sourceVersionId") == v2id
                && Str(archiveRestored, "sourceProjectId") == pid && Norm(Str(archiveRestored, "content")) == V2
                && Arr(archiveRestored, "tags").Any(t => t.GetString() == "S7人工检索词")
                && Norm(Str(Versions(newPid).Single(), "content")) == V2 && StubLines() == stubBeforeDelete,
                "real archive restore keeps original body/tags/links, unrelated reused version, and zero model calls");
            Log($"archiveTrash ok: trash={archiveTrashId} restoredBody=true independentOfSource=true");

            // ============================================================ 7C Plan 94 独立顺序审计：采用二版+第一套练习 → 生成未采用三版 → 重启 → 导出
            // 与上文“改采三版、保留基于二版练习”的 ex1 场景并存，使用另一真实 WPF 课题，不改写前一场景的文件。
            ClickId(main.Trash, "TrashBack"); Pump(250);
            WaitUntil(() => main.TaskArea.IsVisible && !main.Trash.IsVisible, 8000, "real back from recycle bin before Plan-94 audit project");
            InvokePrivate(main, "OpenTeachingStage", "design", null, false); Pump(300);
            WaitUntil(() => main.TeachingDesk.IsVisible, 12000, "real workbench reopens before Plan-94 audit project");
            if (HasId(desk, "TeachingOutcomeClose")) { ClickId(desk, "TeachingOutcomeClose"); Pump(250); }
            const string AUDIT_TITLE = "S7 顺序审计·采用二版与第一套练习（虚构）";
            const string AUDIT_V1 = "S7顺序审计第一版旧稿：只作第二版的前身，不能进入重启后的正式导出。";
            const string AUDIT_V2 = "S7顺序审计第二版教案正文：采用两点法描图，并进行分层巩固。\nS7顺序审计第二版独有段落：重启后仍只导出这一版教案。";
            const string AUDIT_E1 = "S7顺序审计第一套练习正文：明确依据第二版教案的课内巩固与变式。";
            const string AUDIT_V3 = "S7顺序审计第三版未采用正文：虽然已确认成候选，但绝不能进入重启后的旧选择导出。";
            const string AUDIT_DRAFT = "S7顺序审计未确认草稿：暗号ZL94，不是任何正式版本，重启导出绝不能带出。";
            var stubBeforePlan94 = StubLines();
            ReuseCreateProject(desk, AUDIT_TITLE); Pump(250);
            WaitUntil(() => desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Title == AUDIT_TITLE), 8000, "Plan-94 audit project created through original WPF flow");
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass") && desk.OutcomeRound2Id.Length > 0, 20000, "Plan-94 audit project outcome overlay opens");
            currentPid = desk.OutcomeRound2Id;
            var auditPid = currentPid;
            Assert(auditPid != pid && auditPid.Length > 0 && Versions(auditPid).Length == 0, "Plan-94 audit project is independent with no inherited outcomes");
            SaveDraft(AUDIT_V1); ConfirmNew(1);
            var auditV1id = VersionId("lesson", 1);
            SaveDraft(AUDIT_V2); ConfirmNew(2);
            var auditV2id = VersionId("lesson", 2);
            Adopt(auditV2id);
            Assert(Flag(Versions(auditPid).First(v => Str(v, "id") == auditV2id), "adopted") && !Flag(Versions(auditPid).First(v => Str(v, "id") == auditV1id), "adopted"),
                "Plan-94 order step 1: second lesson version is manually adopted and first is no longer adopted");
            var auditE1 = Obj(Outcome("POST", $"/projects/{auditPid}/versions", new Dictionary<string, object?>
            {
                ["kind"] = "exercise", ["title"] = "第一套配套练习", ["content"] = AUDIT_E1, ["source"] = "generated",
                ["adopt"] = true, ["basedOnVersionId"] = auditV2id,
            }), "version");
            var auditE1id = Str(auditE1, "id");
            Assert(auditE1id.Length > 0 && Str(auditE1, "basedOnLessonVersionId") == auditV2id && Num(auditE1, "basedOnLessonNumber") == 2 && Flag(auditE1, "adopted"),
                "Plan-94 order step 2: first exercise is formally adopted and explicitly based on adopted lesson v2");
            CloseOpenOverlay();
            Assert(!HasId(desk, "TeachingOutcomeAdoptionNotice"), "adopted v2 with exercise based on v2 has no false pairing notice after reload");
            SaveDraft(AUDIT_V3); ConfirmNew(3);
            var auditV3id = VersionId("lesson", 3);
            Assert(!Flag(Versions(auditPid).First(v => Str(v, "id") == auditV3id), "adopted")
                && Flag(Versions(auditPid).First(v => Str(v, "id") == auditV2id), "adopted")
                && Flag(Versions(auditPid).First(v => Str(v, "id") == auditE1id), "adopted"),
                "Plan-94 order step 3: confirming third lesson creates only an unadopted candidate and keeps adopted v2/e1");
            Draft().Text = AUDIT_DRAFT; Pump(100);
            WaitUntil(() => !desk.OutcomeBusy && Norm(StoredDraft(auditPid)) == AUDIT_DRAFT, 15000, "Plan-94 unconfirmed draft autosaves without becoming a version");
            Assert(Versions(auditPid).Length == 4 && StubLines() == stubBeforePlan94,
                "Plan-94 order uses only local manual version/adoption operations, leaves four formal versions (v1/v2/v3/e1), and sends zero model requests");
            Log($"7C Plan94 order ready: pid={auditPid} adoptedLesson={auditV2id} adoptedExercise={auditE1id} unadoptedLesson={auditV3id} draftOnly=true jobs={StubLines()}");

            // 真实重启同一隔离数据目录：后端新进程 + 新 WPF 客户，再导出原选择。
            Log("restarting real backend and WPF for Plan-94 adopted-v2/first-exercise, unadopted-v3 export");
            DisposeShell(main); main = null; Pump(250);
            service = new Backend(); Pump(300);
            var auditRestarted = Await(service.StartAsync(CancellationToken.None), "real backend restarts for Plan-94 audit");
            var auditLoginAgain = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "teacher logs in again for Plan-94 audit");
            status = Await(service.Status(CancellationToken.None), "provider status after Plan-94 restart");
            if (!(status.Provider == "custom" && status.Usable))
            {
                Await0(service.SaveCustomProvider(RealSecure("teacher"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                    new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "loopback provider re-saved after Plan-94 restart");
                Await0(service.SelectProvider("custom", CancellationToken.None), "loopback provider re-selected after Plan-94 restart");
                status = Await(service.Status(CancellationToken.None), "provider status after Plan-94 restart reselect");
            }
            main = MakeWindow(); desk = main.TeachingDesk;
            WaitUntil(() => desk.ProjectList.Items.Cast<TeachingProject>().Any(p => p.Title == AUDIT_TITLE), 12000, "Plan-94 audit project reloads from local store after restart");
            desk.ProjectList.SelectedItem = desk.ProjectList.Items.Cast<TeachingProject>().First(p => p.Title == AUDIT_TITLE); Pump(250);
            ClickId(desk, "TeachingOutcomeOpen");
            Idle(() => HasId(desk, "TeachingOutcomeDraftBox") && HasId(desk, "TeachingOutcomeExportClass"), 20000, "Plan-94 outcome overlay reopens after restart");
            currentPid = auditPid;
            var auditVersionsAfterRestart = Versions(auditPid);
            var auditV2After = auditVersionsAfterRestart.First(v => Str(v, "id") == auditV2id);
            var auditE1After = auditVersionsAfterRestart.First(v => Str(v, "id") == auditE1id);
            var auditV3After = auditVersionsAfterRestart.First(v => Str(v, "id") == auditV3id);
            Assert(desk.OutcomeRound2Id == auditPid && auditVersionsAfterRestart.Length == 4 && Flag(auditV2After, "adopted") && Flag(auditE1After, "adopted")
                && !Flag(auditV3After, "adopted") && Str(auditE1After, "basedOnLessonVersionId") == auditV2id && Num(auditE1After, "basedOnLessonNumber") == 2
                && Norm(Str(auditE1After, "content")) == AUDIT_E1,
                "Plan-94 order step 4: restart persists adopted lesson v2/first exercise chain and still-unadopted v3");
            Assert(Norm(StoredDraft(auditPid)) == AUDIT_DRAFT && !HasId(desk, "TeachingOutcomeAdoptionNotice"),
                "Plan-94 restart preserves the separate unconfirmed draft and shows no false notice for the aligned v2/e1 pair");
            Assert(HasId(desk, "TeachingOutcomeExportPick_" + auditV2id) && HasId(desk, "TeachingOutcomeExportPick_" + auditE1id)
                && !HasId(desk, "TeachingOutcomeExportPick_" + auditV1id) && !HasId(desk, "TeachingOutcomeExportPick_" + auditV3id)
                && !Need<CheckBox>("TeachingOutcomeExportPick_" + auditV2id).IsChecked.GetValueOrDefault()
                && !Need<CheckBox>("TeachingOutcomeExportPick_" + auditE1id).IsChecked.GetValueOrDefault(),
                "Plan-94 after restart export offers only adopted v2 and first exercise, not v1/unadopted v3, and defaults unchecked");
            Need<CheckBox>("TeachingOutcomeExportPick_" + auditV2id).IsChecked = true;
            Need<CheckBox>("TeachingOutcomeExportPick_" + auditE1id).IsChecked = true; Pump(120);
            ClickId(desk, "TeachingOutcomeExportPreview");
            Idle(() => HasId(desk, "TeachingOutcomeExportMarkdown") && Need<TextBlock>("TeachingOutcomeExportMessage").Text.Contains("预览已更新"), 15000, "Plan-94 export previews original v2/e1 picks after restart");
            var auditMd = Norm(Need<TextBox>("TeachingOutcomeExportMarkdown").Text);
            string[] auditForbidden =
            {
                AUDIT_V1, AUDIT_V3, AUDIT_DRAFT, Norm(V1), Norm(V2), V3, V4, "S7模拟班级适配稿", "S7其他班专属正文", "S7模拟配套更新练习候选",
                "S7人工检索词", "轻提示", "仍基于更早", "通用回落", "明确回落",
            };
            Assert(auditMd.Contains(Norm(AUDIT_V2)) && auditMd.Contains(AUDIT_E1) && auditMd.Split('\n').Count(l => l.StartsWith("## ", StringComparison.Ordinal)) == 2,
                "Plan-94 restarted Markdown preview contains exactly the selected second-version lesson and first-exercise bodies");
            Assert(auditForbidden.All(s => !auditMd.Contains(Norm(s))),
                "Plan-94 Markdown preview excludes unadopted v3, old v1, unconfirmed draft, main-project/other-class topics, archive tags and notices");
            var exportsBeforePlan94 = Arr(Lib("GET", "/exports"), "items").Length;
            ClickId(desk, "TeachingOutcomeExportCreate");
            Idle(() => Arr(Lib("GET", "/exports"), "items").Length == exportsBeforePlan94 + 1
                && HasId(desk, "TeachingOutcomeExportSaveDocx") && HasId(desk, "TeachingOutcomeExportSaveMd"), 15000, "Plan-94 export record created from restart-persisted picks");
            var auditEx = Arr(Lib("GET", "/exports"), "items").First(e =>
            {
                var id = Str(e, "id");
                return id != ex1id && id != Str(ex2, "id") && id != Str(ex3, "id") && Str(e, "classId") == "";
            });
            var auditExId = Str(auditEx, "id");
            var auditExItems = Arr(auditEx, "items");
            Assert(auditExItems.Length == 2 && auditExItems.Select(i => Str(i, "versionId")).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { auditV2id, auditE1id }.OrderBy(x => x, StringComparer.Ordinal))
                && Num(auditEx, "fallbackCount") == 0 && auditExItems.All(i => Str(i, "adoptionScope") == "general" && Str(i, "classId") == ""),
                "Plan-94 export record pins only the adopted second-version lesson and first exercise in general scope");
            ClickId(desk, "TeachingOutcomeExportSaveDocx");
            var auditDocxPath = Path.Combine(exportDir, $"round2-export-{auditExId}.docx");
            WaitUntil(() => File.Exists(auditDocxPath) && !desk.OutcomeBusy, 20000, "Plan-94 real Word saved to isolated evidence");
            ClickId(desk, "TeachingOutcomeExportSaveMd");
            var auditMdPath = Path.Combine(exportDir, $"round2-export-{auditExId}.md");
            WaitUntil(() => File.Exists(auditMdPath) && !desk.OutcomeBusy, 20000, "Plan-94 real Markdown saved to isolated evidence");
            var auditDiskMd = Norm(File.ReadAllText(auditMdPath, Encoding.UTF8));
            Assert(auditDiskMd == auditMd && auditDiskMd.Contains(Norm(AUDIT_V2)) && auditDiskMd.Contains(AUDIT_E1)
                && auditDiskMd.Split('\n').Count(l => l.StartsWith("## ", StringComparison.Ordinal)) == 2 && auditForbidden.All(s => !auditDiskMd.Contains(Norm(s))),
                "Plan-94 saved Markdown equals audited preview and contains only adopted v2/first exercise, without unadopted v3/draft/other topics");
            string auditWordText; int auditWordRuns;
            using (var zip = ZipFile.OpenRead(auditDocxPath))
            {
                Assert(zip.GetEntry("[Content_Types].xml") != null && zip.GetEntry("word/document.xml") != null, "Plan-94 Word is a valid OOXML package");
                using var stream = zip.GetEntry("word/document.xml")!.Open();
                var xdoc = XDocument.Load(stream);
                var runs = xdoc.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value).ToArray();
                var allWord = Norm(string.Join("\n", runs));
                auditWordRuns = runs.Length; auditWordText = allWord;
            }
            Assert(auditWordText.Contains(Norm(AUDIT_V2)) && auditWordText.Contains(AUDIT_E1),
                "Plan-94 opened docx word/document.xml正文 contains adopted second-version lesson and first-exercise bodies");
            Assert(auditForbidden.All(s => !auditWordText.Contains(Norm(s))),
                "Plan-94 opened Word正文 excludes unadopted v3, old v1, unconfirmed draft, main-project/other-class topics, archive tags and notices");
            Assert(new FileInfo(auditDocxPath).Length > 500 && new FileInfo(auditMdPath).Length > 100 && StubLines() == stubBeforePlan94,
                "Plan-94 actual Word/Markdown are non-empty; manual confirm/adopt/restart/export issue zero additional model requests");
            var retainedAuditDocx = Path.Combine(auditedDir, $"adopted-v2-first-exercise-unadopted-v3-restarted-{auditExId}.docx");
            var retainedAuditMd = Path.Combine(auditedDir, $"adopted-v2-first-exercise-unadopted-v3-restarted-{auditExId}.md");
            File.Copy(auditDocxPath, retainedAuditDocx, true); File.Copy(auditMdPath, retainedAuditMd, true);
            Log($"7C Plan94 real files docx={retainedAuditDocx} ({new FileInfo(auditDocxPath).Length} bytes, textRuns={auditWordRuns}) md={retainedAuditMd} ({new FileInfo(auditMdPath).Length} bytes) exportsNow={Arr(Lib("GET", "/exports"), "items").Length}");

            // ============================================================ 账号/角色隔离 + 另一隔离数据根
            // 本机只有内置 teacher 是教师身份；新注册账户按产品身份为学员。先如实验证学员不能越权读教师资料，
            // 再用独立 TestProfile 启动另一真实本地服务（同一内置教师名、不同隔离数据根）验证零继承。
            Await0(service.Logout(CancellationToken.None), "teacher logs out");
            Await0(service.Register("teacher2", "teacher2@example.invalid", RealSecure("teacher2"), null, CancellationToken.None), "second isolated local account registered");
            try { Await0(service.Logout(CancellationToken.None), "registration session cleared before second login"); } catch { }
            var login2 = Await(service.Login("teacher2", RealSecure("teacher2"), CancellationToken.None), "second local account logs in");
            Assert(login2.Authenticated && service.IsStudent && service.Username == "teacher2", $"new registered local account is a student role: {service.Username}");
            var teacherLibBlocked = false;
            try { service.Round2Request(HttpMethod.Get, "round2/library/items", null, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (ServiceError ex) { teacherLibBlocked = ex.Message.Contains("仅教师"); }
            var teacherExportBlocked = false;
            try { Lib("GET", "/exports/" + Uri.EscapeDataString(ex1id)); }
            catch (ServiceError ex) { teacherExportBlocked = ex.Message.Contains("仅教师"); }
            var teacherOutcomeBlocked = false;
            try { Outcome("GET", $"/projects/{newPid}/versions"); }
            catch (ServiceError ex) { teacherOutcomeBlocked = ex.Message.Contains("仅教师"); }
            Assert(teacherLibBlocked && teacherExportBlocked && teacherOutcomeBlocked, "second account is refused teacher library/export/outcome APIs by role");
            var trash2 = service.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult();
            Assert(Arr(trash2, "items").Length == 0 && !trash2.GetRawText().Contains(aid) && !trash2.GetRawText().Contains(copyId) && !trash2.GetRawText().Contains("S7人工检索词"),
                "second account has its own empty recycle bin and sees no first-account archive or trash identifiers");
            Assert(StubLines() == stubBeforeDelete, "account switch/isolation inspection sends no model request");
            Log("role isolation ok: teacher2=student; teacher library/export/outcome denied; own trash empty");

            using (var otherProfile = new FinEduTests.TestProfile())
            {
                var fresh = new Backend();
                try
                {
                    var freshStarted = Await(fresh.StartAsync(CancellationToken.None), "fresh isolated backend starts for data-root isolation");
                    var freshLogin = Await(fresh.Login("teacher", RealSecure("teacher"), CancellationToken.None), "fresh isolated teacher login");
                    Assert(fresh.AccountRoot != service.AccountRoot, "fresh backend uses a different temporary account root");
                    var freshLib = fresh.Round2Request(HttpMethod.Get, "round2/library/items", null, CancellationToken.None).GetAwaiter().GetResult();
                    var freshExports = fresh.Round2Request(HttpMethod.Get, "round2/library/exports", null, CancellationToken.None).GetAwaiter().GetResult();
                    var freshTrash = fresh.Round2Request(HttpMethod.Get, "round2/trash", null, CancellationToken.None).GetAwaiter().GetResult();
                    var freshVersions = fresh.Round2Request(HttpMethod.Get, "round2/outcomes/projects/" + Uri.EscapeDataString(newPid) + "/versions", null, CancellationToken.None).GetAwaiter().GetResult();
                    var freshAdapt = fresh.Round2Request(HttpMethod.Get, "round2/library/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid), null, CancellationToken.None).GetAwaiter().GetResult();
                    var freshJson = freshLib.GetRawText() + freshExports.GetRawText() + freshTrash.GetRawText() + freshVersions.GetRawText() + freshAdapt.GetRawText();
                    Assert(Arr(freshLib, "items").Length == 0 && Arr(freshExports, "items").Length == 0 && Arr(freshTrash, "items").Length == 0
                        && Arr(freshVersions, "items").Length == 0 && Arr(freshAdapt, "items").Length == 0,
                        "fresh isolated teacher data root has zero libraries, exports, trash or outcomes inherited");
                    // 空列表响应会回显本次查询的 projectId 参数，这是空作用域的回执而不是继承数据；
                    // 以列表为空、无归档/副本标识或正文为准。
                    Assert(!freshJson.Contains(aid) && !freshJson.Contains(copyId) && !freshJson.Contains("S7人工检索词")
                        && !freshJson.Contains("S7跨年复用副本已改正文"),
                        "fresh teacher root never returns first-profile identifiers, archive text or edited copy");
                    Assert(new TeachingStore(fresh.AccountRoot).Load().Count == 0, "fresh teacher root has no inherited local desktop projects");
                    Log($"fresh-root isolation ok: freshRootDiffers={fresh.AccountRoot != service.AccountRoot} teacherLogin={freshLogin.Authenticated}/{fresh.Username} items=0 exports=0 trash=0 versions=0");
                }
                finally { try { fresh.Dispose(); } catch { } }
            }
            Assert(StubLines() == stubBeforeDelete, "all isolation checks send no model request");
            Console.WriteLine("[7R] REAL STAGE-7 CHECKS PASSED");
        }
        finally
        {
            try { if (main != null) DisposeShell(main); } catch { }
            try { service.Dispose(); } catch { }
        }
    }
}
