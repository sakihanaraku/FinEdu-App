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

// 5A/5B/5C：真实本地服务 + 真实 WPF 桌面联调（隔离临时数据目录 + 回环假模型，不接触线上/真实资料）。
// 由 tests/round2_real_desktop_check.py 启动假 OpenAI 兼容模型后以 `Round2Checks.exe --real <baseUrl>` 运行。
// 桌面内部启动真实 backend 子进程（Backend.StartAsync），用首次初始化的本地 teacher 账号登录，
// 并在真实 MainWindow / TeachingDeskView 上驱动 5A 临时快照与持续确认、5B 偏好建议/撤销/四范围、5C 进度建议确认/取消/晚到。
internal static partial class Program
{
    private static SecureString RealSecure(string text)
    {
        var s = new SecureString();
        foreach (var ch in text) s.AppendChar(ch);
        s.MakeReadOnly();
        return s;
    }

    // 读取假模型请求日志中 prompt 含 marker 的全部记录（按到达顺序）。
    private static List<string> RealStubPrompts(string marker)
    {
        var list = new List<string>();
        var path = Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") ?? "";
        if (path.Length == 0 || !File.Exists(path)) return list;
        string[] lines;
        try { lines = File.ReadAllLines(path, Encoding.UTF8); }
        catch (IOException) { return list; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.TryGetProperty("prompt", out var p))
                {
                    var text = p.GetString() ?? "";
                    if (text.Contains(marker, StringComparison.Ordinal)) list.Add(text);
                }
            }
            catch (JsonException) { }
        }
        return list;
    }

    private static void RealServiceStage5Checks(string modelBaseUrl)
    {
        Assert(modelBaseUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal), "the real check only talks to a loopback model stub");
        Assert(Environment.GetEnvironmentVariable("ROUND2_MODEL_STUB_LOG") is { Length: > 0 }, "ROUND2_MODEL_STUB_LOG is set so the stub request log can be inspected");
        var service = new Backend();
        MainWindow? main = null;
        try
        {
            T Await<T>(Task<T> task, string what)
            {
                WaitUntil(() => task.IsCompleted, 40000, what);
                return task.GetAwaiter().GetResult();
            }

            var started = Await(service.StartAsync(CancellationToken.None), "real backend process starts");
            Console.WriteLine($"[5R] real backend started (auth={started.Authenticated}, accounts={started.Accounts?.Length ?? 0})");
            var login = Await(service.Login("teacher", RealSecure("teacher"), CancellationToken.None), "local teacher login on the real backend");
            Console.WriteLine($"[5R] login ok (auth={login.Authenticated})");
            Await(service.SaveCustomProvider(RealSecure("teacher"), "本地假模型", modelBaseUrl, RealSecure("sk-local-fake"),
                new[] { new CustomModelInfo("mock-round2", "Mock Round2") }, CancellationToken.None), "custom loopback provider saved");
            Await(service.SelectProvider("custom", CancellationToken.None), "custom provider selected");
            var status = Await(service.Status(CancellationToken.None), "provider status loaded");
            var models = Await(service.Models(CancellationToken.None), "model list loaded");
            Console.WriteLine($"[5R] provider={status.Provider} usable={status.Usable} custom={status.Custom?.Configured} source={status.Custom?.Source} models={string.Join(",", models.Select(m => m.Id))}");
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
            JsonElement GetJson(string path) =>
                service.Round2Request(HttpMethod.Get, "round2/teaching" + path, null, CancellationToken.None).GetAwaiter().GetResult();
            JsonElement[] ItemsOf(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                    ? v.EnumerateArray().Select(x => x.Clone()).ToArray()
                    : Array.Empty<JsonElement>();
            string JStr(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int JInt(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : -999;
            bool JBool(JsonElement el, string name) =>
                el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            JsonElement[] Projects() => ItemsOf(GetJson("/projects"), "items");
            JsonElement[] Templates() => ItemsOf(GetJson("/templates"), "items");
            JsonElement[] Classes() => ItemsOf(GetJson("/classes"), "items");
            JsonElement[] Prefs() => ItemsOf(GetJson("/preferences"), "items");
            JsonElement ProjectById(string id) => Projects().First(x => JStr(x, "id") == id);
            JsonElement PrefById(string id) => Prefs().First(x => JStr(x, "id") == id);
            JsonElement Progress(string classId) => GetJson("/progress/" + Uri.EscapeDataString(classId));
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.ContextBusy, timeoutMs, what);
            TextBox Box(string id) => AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == id);
            ComboBox Combo(string id) => AllVisual<ComboBox>(desk).First(c => AutomationProperties.GetAutomationId(c) == id);
            bool DeskIdle() => !(bool)(GetProp(desk, "IsBusy") ?? true);
            IEnumerable<T> Desc<T>(DependencyObject root) where T : DependencyObject
            {
                foreach (var child in AllVisual<T>(root))
                    if (!ReferenceEquals(child, root)) yield return child;
            }
            T RowChild<T>(string text, string autoId) where T : DependencyObject
            {
                var block = AllVisual<TextBlock>(desk).FirstOrDefault(t => (t.Text ?? "").Contains(text, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("row text not found: " + text);
                DependencyObject? cur = block;
                while (cur != null)
                {
                    if (cur is Panel)
                    {
                        var found = Desc<T>(cur).FirstOrDefault(x => AutomationProperties.GetAutomationId(x) == autoId);
                        if (found != null) return found;
                    }
                    cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
                }
                throw new InvalidOperationException("row child not found: " + autoId + " / " + text);
            }

            // 真实后端的「打开教学背景」是异步重载：折叠起来的旧控件仍留在视觉树里，不能把旧控件当成已刷新。
            // 先记下旧的课时输入框，等重载完成、控件实例被替换后再操作（m11578 联调发现的真实时序问题）。
            TextBox? UpdateDurBox() => AllVisual<TextBox>(desk).FirstOrDefault(t => AutomationProperties.GetAutomationId(t) == "TeachingContextUpdateDuration");
            void OpenContext(string what)
            {
                Idle(() => HasId(desk, "TeachingContextOpen"), 9000, "context open action available for " + what);
                var oldBox = UpdateDurBox();
                ClickId(desk, "TeachingContextOpen");
                WaitUntil(() => desk.ContextVisible, 4000, "context overlay opens for " + what);
                WaitUntil(() =>
                {
                    var nb = UpdateDurBox();
                    return nb != null && !ReferenceEquals(nb, oldBox) && HasId(desk, "TeachingContextUpdatePersist")
                        && HasId(desk, "TeachingContextSaveTemplate") && !desk.ContextBusy;
                }, 12000, "context overlay refreshed from the real service for " + what);
            }

            const string Learner = "通用学情：基础较弱";
            const string ClassBg = "三班背景：需放慢讲解";
            const string TempBg = "临时背景：只讲例题";
            var promptMark = "【教学背景与进度";
            var progressMark = "【教学进度提取】";

            // ============================================================ 5A：创建课题、保存模板、建班并绑定
            ClickButton(desk.NewProjectButton);
            Pump(100);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = Learner;
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(250);
            OpenContext("5A setup");
            Idle(() => HasId(desk, "TeachingContextSaveTemplate"), 10000, "context overlay loads from the real service");

            ClickId(desk, "TeachingContextSaveTemplate");
            Idle(() => Templates().Length == 1 && HasId(desk, "TeachingContextApplyTemplate"), 10000, "template saved through the real service");
            var tplId = JStr(Templates()[0], "id");
            Assert(tplId.Length > 0 && JStr(Templates()[0], "background") == Learner && JInt(Templates()[0], "durationMin") == 45, "real template stores the 45-minute learner background");

            Box("TeachingContextNewClassName").Text = "三班";
            Box("TeachingContextNewClassGrade").Text = "八年级";
            Box("TeachingContextNewClassYear").Text = "2025";
            Box("TeachingContextNewClassBg").Text = ClassBg;
            ClickId(desk, "TeachingContextCreateClass");
            Idle(() => Classes().Length == 1 && HasId(desk, "TeachingContextCreateClass"), 10000, "class created through the real service");
            var classId = JStr(Classes()[0], "id");
            Assert(JStr(Classes()[0], "background") == ClassBg, "real class stores its background");
            Idle(() => Combo("TeachingContextClassCombo").Items.Count == 2, 9000, "class combo lists the new class");
            Combo("TeachingContextClassCombo").SelectedIndex = 1;
            ClickId(desk, "TeachingContextBindClass");
            Idle(() => Projects().Length == 1 && JStr(Projects()[0], "classId") == classId && HasId(desk, "TeachingContextApplyTemplate"), 12000, "class bound; real project row created");
            var pid = JStr(Projects()[0], "id");
            var p0 = ProjectById(pid);
            Assert(JInt(p0, "durationMin") == 45 && JStr(p0, "background") == Learner, "real project starts from 45 minutes and the learner background");
            Console.WriteLine($"[5R] 5A setup ok: tpl={tplId} class={classId} project={pid}");

            // ============================================================ 5A：套用模板与班级资料冲突 → 先预览，确认后仅本次课题采用班级背景
            ClickId(desk, "TeachingContextApplyTemplate");
            Idle(() => HasId(desk, "TeachingContextConfirmMerge"), 10000, "template apply with class conflict asks for confirmation");
            Assert(Projects().Length == 1, "real conflict preview creates no new project before confirmation");
            Assert(desk.ContextLastMessage.Contains("套用前请先预览确认冲突"), "real UI explains the conflict preview");
            var mergeText = VisualText(desk);
            Assert(mergeText.Contains("background：" + Learner + " → " + ClassBg + "（班级资料）"), "real conflict preview lists background in template→class direction");
            Assert(mergeText.Contains("确认冲突并套用（仅本次课题）"), "real conflict preview offers the apply-only-this-topic action");
            Assert(JStr(ProjectById(pid), "background") == Learner, "real preview leaves the current topic untouched");
            Stage10Shot(main!, "08-teacher-context-conflict.png");
            ClickId(desk, "TeachingContextConfirmMerge");
            Idle(() => Projects().Length == 2 && HasId(desk, "TeachingContextApplyTemplate") && desk.ContextRound2Id != pid, 12000, "confirmed merge creates a second topic bound to the class in the real service");
            var p2Id = desk.ContextRound2Id;
            Assert(p2Id.Length > 0 && p2Id != pid, "applied topic is a distinct real project");
            var p2 = ProjectById(p2Id);
            Assert(JStr(p2, "templateId") == tplId && JStr(p2, "classId") == classId, "applied topic records template and class links");
            Assert(JStr(p2, "background") == ClassBg && JInt(p2, "durationMin") == 45 && JStr(p2, "title") == "一次函数图像", "confirmed conflict applies the class background to this topic only, keeping 45 minutes and the template title");
            var tpl0 = Templates()[0];
            Assert(JStr(tpl0, "background") == Learner && JInt(tpl0, "durationMin") == 45, "applying a template never rewrites the real template");
            Assert(desk.ContextLastMessage.Contains("仅对本次课题套用") && desk.ContextLastMessage.Contains("模板未被改写"), "real UI reports the apply is limited to this topic");
            Idle(() => HasId(desk, "TeachingContextUpdatePersist") && HasId(desk, "TeachingContextApplyTemplate"), 9000, "context panel re-rendered for the applied topic");
            Console.WriteLine($"[5R] 5A apply-merge ok: applied={p2Id}");

            // ============================================================ 5A：持续调整 45→40：预览 → 确认 → 只写课题，不改模板
            Box("TeachingContextUpdateDuration").Text = "40";
            Box("TeachingContextUpdateBackground").Text = ClassBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate") && HasId(desk, "TeachingContextRejectUpdate"), 10000, "persistent change asks for a cross-task preview");
            var pv1 = VisualText(desk);
            Assert(pv1.Contains("跨任务影响预览") && pv1.Contains("不改模板、历史快照与其他课题") && pv1.Contains("拒绝保持原值"), "real preview explains the cross-task impact and that rejecting keeps the old values");
            Assert(pv1.Contains("课时（分钟）：当前「45」→ 拟改为「40」（模板参考「45」，确认后本课题将偏离模板）"), "real preview lists the changed duration against the template reference");
            Assert(!pv1.Contains("课题背景：当前「"), "unchanged background is not listed in the real preview");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 45, "real preview writes nothing to the topic before confirmation");
            ClickId(desk, "TeachingContextConfirmUpdate");
            Idle(() => JInt(ProjectById(p2Id), "durationMin") == 40 && !HasId(desk, "TeachingContextConfirmUpdate"), 12000, "confirmed persistent change writes 40 minutes to the real topic");
            Assert(JStr(ProjectById(p2Id), "background") == ClassBg, "background stays the class background after confirming the duration change");
            Assert(JInt(Templates()[0], "durationMin") == 45, "confirming the topic change never rewrites the real template");
            Assert(desk.ContextLastMessage.Contains("已确认更新当前课题") && desk.ContextLastMessage.Contains("已记录本次一致修改"), "real UI reports the confirmed edit and the recorded consistent observation");
            Console.WriteLine("[5R] 5A persist 45→40 confirmed");

            // ============================================================ 5A（m09182）：改回模板值 45 也必须先预览确认；拒绝保持 40，确认才写 45
            Idle(() => HasId(desk, "TeachingContextUpdatePersist"), 9000, "persist action available again");
            Box("TeachingContextUpdateDuration").Text = "45";
            Box("TeachingContextUpdateBackground").Text = ClassBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate"), 10000, "changing back to the template value still asks for confirmation");
            var pvBack = VisualText(desk);
            Assert(pvBack.Contains("课时（分钟）：当前「40」→ 拟改为「45」（模板参考「45」，与模板一致）"), "real preview lists 40→45 with the template reference even though it equals the template");
            Assert(pvBack.Contains("跨任务影响预览") && pvBack.Contains("拒绝保持原值"), "real preview explains cross-task impact for the back-to-template change");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40, "back-to-template preview writes nothing before confirmation");
            ClickId(desk, "TeachingContextRejectUpdate");
            Idle(() => !HasId(desk, "TeachingContextConfirmUpdate"), 9000, "reject clears the preview");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "rejecting the 40→45 change keeps the confirmed 40 minutes / class background");
            Assert(desk.ContextLastMessage.Contains("已拒绝持续调整") && desk.ContextLastMessage.Contains("保持原值"), "real UI reports that rejecting kept the original values");
            Idle(() => HasId(desk, "TeachingContextUpdatePersist"), 9000, "persist action available after reject");
            Box("TeachingContextUpdateDuration").Text = "45";
            Box("TeachingContextUpdateBackground").Text = ClassBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate"), 10000, "persistent 40→45 preview appears again");
            ClickId(desk, "TeachingContextConfirmUpdate");
            Idle(() => JInt(ProjectById(p2Id), "durationMin") == 45 && !HasId(desk, "TeachingContextConfirmUpdate"), 12000, "confirmed persistent change returns the real topic to 45 minutes");
            Assert(JStr(ProjectById(p2Id), "background") == ClassBg && JInt(Templates()[0], "durationMin") == 45, "topic back to 45 with the class background; real template still 45");
            Console.WriteLine("[5R] 5A 40→45 preview/reject/confirm ok");

            // ============================================================ 5A：临时调整（仅本次）→ 只生成一次性任务快照，不写课题/模板
            Idle(() => HasId(desk, "TeachingContextUpdatePersist"), 9000, "persist action available for temporary change");
            Box("TeachingContextUpdateDuration").Text = "40";
            Box("TeachingContextUpdateBackground").Text = TempBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") is JsonElement && HasId(desk, "TeachingContextClearSnapshot"), 10000, "temporary change prepares a one-time task snapshot");
            var snap = (JsonElement)GetField(desk, "contextTaskSnapshot")!;
            var overrides = snap.GetProperty("overrides");
            Assert(overrides.GetProperty("durationMin").GetInt32() == 40 && overrides.GetProperty("background").GetString() == TempBg, "real backend task snapshot carries 40 minutes and the temporary background");
            Assert(snap.GetProperty("persisted").GetBoolean() == false && snap.GetProperty("projectId").GetString() == p2Id, "task snapshot is not persisted and belongs to the current topic");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 45 && JStr(ProjectById(p2Id), "background") == ClassBg, "real topic is untouched by the temporary request");
            Assert(JInt(Templates()[0], "durationMin") == 45 && JStr(Templates()[0], "background") == Learner, "real template is untouched by the temporary request");
            Assert(desk.ContextLastMessage.Contains("一次性任务快照") && desk.ContextLastMessage.Contains("未写入课题、班级、模板或偏好"), "real UI explains that the temporary snapshot writes nothing");
            Assert(VisualText(desk).Contains("待用的一次性任务快照"), "pending one-time snapshot is shown before generation");
            Console.WriteLine($"[5R] 5A snapshot prepared: {snap.GetProperty("id").GetString()}");

            // ============================================================ 5A：生成①（真实 /jobs + 假模型）→ 实际提交 40 分钟 + 临时背景；提交后快照失效
            var designBefore = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes");
            Idle(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingStartDesign" && b.IsEnabled), 12000, "start design button enabled");
            ClickId(desk, "TeachingStartDesign");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore, 40000, "real model stub receives the first design request");
            var prompt1 = RealStubPrompts(promptMark)[designBefore];
            Assert(prompt1.Contains("课时：40 分钟") && prompt1.Contains("课题背景：" + TempBg), "first real generation request carries 40 minutes and the temporary background");
            Assert(prompt1.Contains(promptMark) && prompt1.Contains("本次为一次性任务快照") && prompt1.Contains("本次明确要求优先"), "first real generation request carries the one-time snapshot block");
            // 退回修复（m11578）：整份模型请求必须同源——原始 prompt 的【课时与课型】【学情说明】与追加的上下文块都只能用同一有效课时/背景，不能同时出现旧 45 与临时 40。
            Assert(prompt1.Contains("【课时与课型】40 分钟 · 新授课"), "first full request: the base prompt's lesson-length line uses the effective 40 minutes");
            Assert(prompt1.Contains("学情说明：" + TempBg), "first full request: the base prompt's learner note uses the effective temporary background");
            Assert(!prompt1.Contains("45 分钟") && !prompt1.Contains("【课时与课型】45"), "first full request: no stale 45-minute value appears anywhere (base prompt or appended block)");
            Assert(!prompt1.Contains("学情说明：" + Learner), "first full request: no stale original learner note appears alongside the temporary background");
            Assert(!prompt1.Contains("课题背景：" + Learner) && !prompt1.Contains("课题背景：" + ClassBg), "first full request: no stale persisted/class background is mixed into the one-time snapshot request");
            WaitUntil(() => DeskIdle() && (HasId(desk, "TeachingDesignRevise") || AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingStartDesign" && b.IsEnabled)), 90000, "first real generation completes through the real job pipeline");
            Assert(GetField(desk, "contextTaskSnapshot") == null, "one-time snapshot is consumed after the generation submit");
            Assert(desk.ContextLastMessage.Contains("已用于本次") && desk.ContextLastMessage.Contains("生成并失效"), "real UI reports the one-time snapshot was used and expired");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 45 && JStr(ProjectById(p2Id), "background") == ClassBg, "after generation #1 the real topic is still 45 minutes / class background");
            Console.WriteLine("[5R] 5A generation #1 prompt carries 40 minutes + temporary background; snapshot consumed");

            // ============================================================ 5A：生成② → 不再带临时快照；实际提交 45 分钟 + 原背景与班级资料
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 15000, "revise-design action enabled after the first draft");
            var designBefore2 = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingDesignRevise");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore2, 40000, "real model stub receives the second design request");
            var prompt2 = RealStubPrompts(promptMark)[designBefore2];
            Assert(prompt2.Contains("课时：45 分钟") && prompt2.Contains("课题背景：" + ClassBg), "second real generation request falls back to 45 minutes and the topic's class background");
            Assert(!prompt2.Contains("一次性任务快照") && !prompt2.Contains(TempBg), "second real generation request carries no leftover temporary snapshot or temporary background");
            // 退回修复（m11578）：第 2 次整份请求不得残留临时 40 / 临时背景 / 旧学情，原始 prompt 与追加块都恢复为 45 与班级背景。
            Assert(prompt2.Contains("【课时与课型】45 分钟 · 新授课") && prompt2.Contains("学情说明：" + ClassBg), "second full request: the base prompt's lesson-length line and learner note use the restored 45 minutes / class background");
            Assert(!prompt2.Contains("40 分钟") && !prompt2.Contains("临时背景") && !prompt2.Contains(TempBg), "second full request: no temporary 40-minute value or temporary background appears anywhere");
            Assert(!prompt2.Contains("学情说明：" + Learner) && !prompt2.Contains("【课时与课型】40"), "second full request: no stale original learner note or 40-minute lesson line remains");
            Assert(prompt2.Contains("班级：三班（八年级 2025）") && prompt2.Contains("班级背景：" + ClassBg), "second request carries the bound class profile from the real service");
            Assert(prompt2.Contains("已确认长期偏好：无") && prompt2.Contains("已确认实际授课进度：无"), "second request carries no unconfirmed preferences or progress");
            WaitUntil(() => DeskIdle(), 90000, "second real generation completes");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 45 && JStr(ProjectById(p2Id), "background") == ClassBg, "after generation #2 the real topic is still 45 minutes / class background");
            Console.WriteLine("[5R] 5A generation #2 prompt carries 45 minutes + class background, no snapshot");

            // ============================================================ 5A（m11578）：持续修改 45→40 后再次生成：原始 prompt 与追加块都只含确认后的 40，整份请求不出现旧 45 或临时值
            OpenContext("persistent-consistency generation");
            Box("TeachingContextUpdateDuration").Text = "40";
            Box("TeachingContextUpdateBackground").Text = ClassBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate"), 10000, "real persistent change 45→40 asks for confirmation before generation #3");
            ClickId(desk, "TeachingContextConfirmUpdate");
            Idle(() => JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg && !HasId(desk, "TeachingContextConfirmUpdate") && !desk.ContextBusy, 12000, "real persistent change 45→40 confirmed before generation #3");
            Assert(JInt(Templates()[0], "durationMin") == 45 && JStr(Templates()[0], "background") == Learner, "persistent 45→40 touches only the topic; the real template keeps 45 minutes / original background");
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes before generation #3");
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 15000, "revise-design action enabled before generation #3");
            var designBefore3 = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingDesignRevise");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore3, 40000, "real model stub receives the third design request");
            var promptP40 = RealStubPrompts(promptMark)[designBefore3];
            Assert(promptP40.Contains("【课时与课型】40 分钟 · 新授课") && promptP40.Contains("课时：40 分钟"), "generation #3: base prompt and appended block both state the confirmed effective 40 minutes");
            Assert(promptP40.Contains("学情说明：" + ClassBg) && promptP40.Contains("课题背景：" + ClassBg), "generation #3: base prompt learner note and appended background both use the confirmed effective class background");
            Assert(!promptP40.Contains("45 分钟") && !promptP40.Contains("【课时与课型】45"), "generation #3: the whole request carries no old 45-minute value anywhere");
            Assert(!promptP40.Contains(TempBg) && !promptP40.Contains("一次性任务快照") && !promptP40.Contains("本次为一次性任务快照"), "generation #3: the whole request carries no leftover temporary background or snapshot");
            WaitUntil(() => DeskIdle(), 90000, "third real generation completes");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "after generation #3 the real topic stays at the confirmed 40 minutes / class background");
            Assert(JInt(Templates()[0], "durationMin") == 45 && JStr(Templates()[0], "background") == Learner, "after generation #3 the real template is untouched");
            Console.WriteLine("[5R] 5A generation #3 (persistent 40) prompt is consistent across the whole request");

            // ============================================================ 5A（m11578）：快照失效①清除——清掉待用快照后，下一次生成不再带临时课时/背景
            const string TempBg2 = "临时背景二：只做随堂练习";
            OpenContext("snapshot invalidation checks");
            Box("TeachingContextUpdateDuration").Text = "35";
            Box("TeachingContextUpdateBackground").Text = TempBg2;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") is JsonElement && HasId(desk, "TeachingContextClearSnapshot"), 10000, "a fresh temporary snapshot is prepared for the clear check");
            var snapClear = (JsonElement)GetField(desk, "contextTaskSnapshot")!;
            Assert(snapClear.GetProperty("overrides").GetProperty("durationMin").GetInt32() == 35 && snapClear.GetProperty("overrides").GetProperty("background").GetString() == TempBg2, "the fresh snapshot carries 35 minutes / the second temporary background");
            ClickId(desk, "TeachingContextClearSnapshot");
            Idle(() => GetField(desk, "contextTaskSnapshot") == null && !HasId(desk, "TeachingContextClearSnapshot") && !desk.ContextBusy, 10000, "clear drops the pending snapshot");
            Assert(desk.ContextLastMessage.Contains("已清除待用的一次性任务快照"), "real UI explains that the pending snapshot was cleared");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "clearing the snapshot never rewrites the persisted topic");
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes before generation #4");
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 15000, "revise-design action enabled before generation #4");
            var designBefore4 = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingDesignRevise");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore4, 40000, "real model stub receives the fourth design request");
            var prompt4c = RealStubPrompts(promptMark)[designBefore4];
            Assert(prompt4c.Contains("【课时与课型】40 分钟 · 新授课") && prompt4c.Contains("课时：40 分钟") && prompt4c.Contains("学情说明：" + ClassBg) && prompt4c.Contains("课题背景：" + ClassBg), "generation #4 after clear uses the persisted 40 minutes / class background in both the base prompt and the appended block");
            Assert(!prompt4c.Contains("35 分钟") && !prompt4c.Contains(TempBg2) && !prompt4c.Contains("一次性任务快照") && !prompt4c.Contains("45 分钟"), "generation #4 carries no cleared snapshot values anywhere in the full request");
            WaitUntil(() => DeskIdle(), 90000, "fourth real generation completes");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "clearing the snapshot leaves the real topic untouched");
            Console.WriteLine("[5R] 5A snapshot invalidation #1 (clear) ok: generation #4 carries only persisted values");

            // ============================================================ 5A（m11578）：快照失效②取消（临时改回已生效值）→ 待用快照自动清除，不写入任何值
            OpenContext("cancel check");
            Box("TeachingContextUpdateDuration").Text = "35";
            Box("TeachingContextUpdateBackground").Text = TempBg2;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") is JsonElement && HasId(desk, "TeachingContextClearSnapshot"), 10000, "a temporary snapshot is prepared before cancelling the temporary change");
            Box("TeachingContextUpdateDuration").Text = "40";
            Box("TeachingContextUpdateBackground").Text = ClassBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") == null && !HasId(desk, "TeachingContextClearSnapshot") && !desk.ContextBusy, 10000, "cancelling the temporary change (back to the effective values) clears the pending snapshot");
            Assert(desk.ContextLastMessage.Contains("没有需要临时调整的内容") && desk.ContextLastMessage.Contains("已清除先前待用的一次性快照"), "real UI reports the cancelled temporary change cleared the pending snapshot");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "cancelling the temporary change never rewrites the persisted topic");
            Assert(JInt(Templates()[0], "durationMin") == 45 && JStr(Templates()[0], "background") == Learner, "cancelling the temporary change never rewrites the real template");
            Console.WriteLine("[5R] 5A snapshot invalidation #2 (cancel back to effective values) ok: pending snapshot cleared without writes");

            // ============================================================ 5A（m11578）：快照失效③切课题——已准备的待用快照不得带到其他课题或切回后复现
            Idle(() => HasId(desk, "TeachingContextUpdateTemp"), 9000, "temporary action available for the switch check");
            Box("TeachingContextUpdateDuration").Text = "35";
            Box("TeachingContextUpdateBackground").Text = TempBg2;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") is JsonElement && HasId(desk, "TeachingContextClearSnapshot"), 10000, "a temporary snapshot is prepared before switching topic");
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes before switching topic");
            var p2Local = (TeachingProject)GetField(desk, "current")!;
            // 此时本地课题列表只有 P2 一项（套用模板生成的是后端的关联课题，不新增本地列表项），
            // 先通过界面的新建课题流程建立第二个本地课题，再切过去，验证待用快照不会随切课题保留。
            ClickButton(desk.NewProjectButton);
            Pump(140);
            desk.NewTopicBox.Text = "一次函数与方程";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = Learner;
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(300);
            var otherProject = (TeachingProject)(GetField(desk, "current") ?? throw new InvalidOperationException("creating the second local topic leaves no current project"));
            Assert(!ReferenceEquals(otherProject, p2Local) && desk.ProjectList.Items.Cast<TeachingProject>().Any(x => ReferenceEquals(x, p2Local)), "creating a second local topic switches to it and keeps the original topic in the list");
            Assert(GetField(desk, "contextTaskSnapshot") == null && ((string?)GetField(desk, "contextTaskSnapshotProjectId") ?? "").Length == 0, "switching topic clears the pending one-time snapshot");
            Assert(GetField(desk, "contextEffectiveDurationMin") == null && GetField(desk, "contextEffectiveBackground") == null, "switching topic clears the effective context values of the previous topic");
            desk.ProjectList.SelectedItem = p2Local;
            Pump(300);
            Assert(ReferenceEquals(GetField(desk, "current"), p2Local), "switching back reopens the original teaching project");
            Assert(GetField(desk, "contextTaskSnapshot") == null && ((string?)GetField(desk, "contextTaskSnapshotProjectId") ?? "").Length == 0, "the snapshot stays cleared after switching back");
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 15000, "revise-design action enabled after switching back to the topic");
            var designBefore5 = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingDesignRevise");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore5, 40000, "real model stub receives the fifth design request");
            var prompt5 = RealStubPrompts(promptMark)[designBefore5];
            Assert(prompt5.Contains("【课时与课型】40 分钟 · 新授课") && prompt5.Contains("课时：40 分钟") && prompt5.Contains("学情说明：" + ClassBg) && prompt5.Contains("课题背景：" + ClassBg), "generation #5 after switching back uses the persisted 40 minutes / class background in both the base prompt and the appended block");
            Assert(!prompt5.Contains("35 分钟") && !prompt5.Contains(TempBg2) && !prompt5.Contains("一次性任务快照") && !prompt5.Contains("45 分钟"), "generation #5 carries no snapshot values dropped by the topic switch");
            WaitUntil(() => DeskIdle(), 90000, "fifth real generation completes");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "switching topic and back leaves the real topic untouched");
            Console.WriteLine("[5R] 5A snapshot invalidation #3 (topic switch) ok: generation #5 carries only persisted values");

            // ============================================================ 5A（m11578）：快照失效④重开——关闭教学页再打开同一课题，之前的待用快照不得复现
            OpenContext("reopen check");
            Box("TeachingContextUpdateDuration").Text = "35";
            Box("TeachingContextUpdateBackground").Text = TempBg2;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => GetField(desk, "contextTaskSnapshot") is JsonElement && HasId(desk, "TeachingContextClearSnapshot"), 10000, "a temporary snapshot is prepared before reopening the teaching page");
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes before reopening the teaching page");
            var p2LocalId = p2Local.Id;
            desk.Close();
            Pump(200);
            Assert(GetField(desk, "contextTaskSnapshot") == null && ((string?)GetField(desk, "contextTaskSnapshotProjectId") ?? "").Length == 0, "closing the teaching page drops the pending one-time snapshot");
            Assert(GetField(desk, "current") == null, "closing the teaching page clears the in-memory current project");
            InvokePrivate(main, "OpenTeachingStage", "design", p2LocalId, false);
            Pump(250);
            WaitUntil(() => (GetField(desk, "current") as TeachingProject)?.Id == p2LocalId && !desk.ContextBusy, 12000, "reopened teaching page loads the same project");
            WaitUntil(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 15000, "revise-design action enabled after reopening the teaching page");
            Assert(GetField(desk, "contextTaskSnapshot") == null && ((string?)GetField(desk, "contextTaskSnapshotProjectId") ?? "").Length == 0, "the pending snapshot does not come back after reopening the teaching page");
            var designBefore6 = RealStubPrompts(promptMark).Count;
            ClickId(desk, "TeachingDesignRevise");
            WaitUntil(() => RealStubPrompts(promptMark).Count > designBefore6, 40000, "real model stub receives the sixth design request");
            var prompt6 = RealStubPrompts(promptMark)[designBefore6];
            Assert(prompt6.Contains("【课时与课型】40 分钟 · 新授课") && prompt6.Contains("课时：40 分钟") && prompt6.Contains("学情说明：" + ClassBg) && prompt6.Contains("课题背景：" + ClassBg), "generation #6 after reopening uses the persisted 40 minutes / class background in both the base prompt and the appended block");
            Assert(!prompt6.Contains("35 分钟") && !prompt6.Contains(TempBg2) && !prompt6.Contains("一次性任务快照") && !prompt6.Contains("45 分钟"), "generation #6 carries no snapshot values after reopening the teaching page");
            WaitUntil(() => DeskIdle(), 90000, "sixth real generation completes");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg, "reopening and generating leaves the real topic untouched");
            Console.WriteLine("[5R] 5A snapshot invalidation #4 (reopen) ok: generation #6 carries only persisted values");

            // ============================================================ 5B：新课题 P3（无模板、无班级）：多次一致真实修改 → 自动建议 → 撤销 → 再修改 → 四范围中改范围并确认
            const string A = "每次课都安排随堂小测并当堂反馈";
            const string B = "每节课都留出五分钟课堂练习";
            ClickButton(desk.NewProjectButton);
            Pump(120);
            desk.NewTopicBox.Text = "一次函数性质";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "60 分钟";
            desk.NewLearnerBox.Text = Learner;
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(250);
            OpenContext("third topic");
            string P3Id() => JStr(Projects().First(x => JStr(x, "title") == "一次函数性质"), "id");

            void PersistReal(string dur, string bg)
            {
                Idle(() => HasId(desk, "TeachingContextUpdatePersist"), 10000, "persist action available for consistent edit " + dur);
                Box("TeachingContextUpdateDuration").Text = dur;
                Box("TeachingContextUpdateBackground").Text = bg;
                Pump(120);
                ClickId(desk, "TeachingContextUpdatePersist");
                Idle(() => HasId(desk, "TeachingContextConfirmUpdate") && HasId(desk, "TeachingContextRejectUpdate"), 10000, "consistent edit asks for confirmation (" + dur + ")");
                ClickId(desk, "TeachingContextConfirmUpdate");
                Idle(() => !HasId(desk, "TeachingContextConfirmUpdate") && JStr(ProjectById(P3Id()), "background") == bg && JInt(ProjectById(P3Id()), "durationMin") == int.Parse(dur), 12000, "consistent edit confirmed in the real service (" + dur + ")");
            }

            PersistReal("50", A);
            Assert(desk.ContextLastMessage.Contains("已确认更新当前课题") && desk.ContextLastMessage.Contains("已记录本次一致修改"), "first consistent real edit records one observation (background + duration)");
            var p3Id = P3Id();
            PersistReal("55", B);
            PersistReal("50", A);
            PersistReal("55", B);
            PersistReal("50", A);
            Idle(() => Prefs().Length == 2 && HasId(desk, "TeachingContextUndoObs") && desk.ContextLastMessage.Contains("长期偏好建议"), 12000, "three consistent edits create two pending preference suggestions");
            var prefs5 = Prefs();
            var sugDur = prefs5.First(x => JStr(x, "key") == "durationMin");
            var sugBg = prefs5.First(x => JStr(x, "key") == "background");
            Assert(JStr(sugDur, "value") == "50" && JInt(sugDur, "evidenceCount") == 3 && JStr(sugDur, "status") == "suggested", "repeated duration edits create a pending suggestion with evidence count 3");
            Assert(JStr(sugBg, "value") == A && JInt(sugBg, "evidenceCount") == 3 && JStr(sugBg, "status") == "suggested", "repeated background edits create a pending suggestion with evidence count 3");
            Assert(JStr(sugBg, "scope") == "subject" && JStr(sugBg, "scopeValue") == "数学", "real automatic observations use the topic subject as scope");
            var vt5 = VisualText(desk);
            Assert(vt5.Contains("建议：background = " + A + " · 范围 学科(数学) · 证据 3 次"), "real UI lists the pending background suggestion with evidence count");
            Assert(vt5.Contains("建议：durationMin = 50 · 范围 学科(数学) · 证据 3 次"), "real UI lists the pending duration suggestion with evidence count");
            Assert(!vt5.Contains("已生效："), "pending suggestions are not shown as effective before confirmation");
            Assert(JInt(ProjectById(p3Id), "durationMin") == 50 && JStr(ProjectById(p3Id), "background") == A, "real topic keeps the last confirmed edit while suggestions stay pending");
            Console.WriteLine($"[5R] 5B pending suggestions: {string.Join(",", prefs5.Select(p => JStr(p, "key") + "=" + JStr(p, "value")))}");

            // 撤销最近一批（第 5 次编辑）→ 两条建议与对应证据撤回；课题保持 50/A。
            ClickId(desk, "TeachingContextUndoObs");
            Idle(() => Prefs().Length == 0 && !HasId(desk, "TeachingContextUndoObs"), 12000, "undo withdraws the pending suggestions and clears the batch");
            Assert(desk.ContextLastMessage.Contains("相关待确认建议已撤回（未生效）"), "real UI reports the pending suggestions were withdrawn by undo");
            Assert(!VisualText(desk).Contains("已生效："), "after undo no effective preference exists");
            Assert(JInt(ProjectById(p3Id), "durationMin") == 50 && JStr(ProjectById(p3Id), "background") == A, "undoing the observation batch never rewrites the topic");
            Console.WriteLine("[5R] 5B undo withdrew both pending suggestions");

            // 再改回 55/B → 重新累积出两条待确认建议。
            PersistReal("55", B);
            Idle(() => Prefs().Length == 2 && desk.ContextLastMessage.Contains("长期偏好建议"), 12000, "a sixth consistent edit re-creates two pending suggestions");
            var prefs6 = Prefs();
            var bgId = JStr(prefs6.First(x => JStr(x, "key") == "background" && JStr(x, "value") == B), "id");
            var durId = JStr(prefs6.First(x => JStr(x, "key") == "durationMin" && JStr(x, "value") == "55"), "id");
            Assert(bgId.Length > 0 && durId.Length > 0, "both re-created suggestions are pending in the real service");

            // 四范围可改：background=B 改为「年级」范围后确认；durationMin=55 改为「通用」范围后确认。
            RowChild<ComboBox>("建议：background = " + B, "TeachingContextPrefScope").SelectedIndex = 2;
            Pump(100);
            ClickButton(RowChild<Button>("建议：background = " + B, "TeachingContextConfirmPrefScope"));
            Idle(() => JStr(PrefById(bgId), "status") == "confirmed", 12000, "background suggestion confirmed under the grade scope");
            Assert(JStr(PrefById(bgId), "scope") == "grade" && JStr(PrefById(bgId), "scopeValue") == "八年级", "confirming with the grade scope stores grade=八年级 on the real preference");
            Assert(VisualText(desk).Contains("已生效：background = " + B + " · 范围 年级(八年级)"), "real UI shows the confirmed background preference under the grade scope");
            Assert(desk.ContextLastMessage.Contains("已确认偏好") && desk.ContextLastMessage.Contains("仅对适用范围生效"), "real UI reports the preference confirmation");

            RowChild<ComboBox>("建议：durationMin = 55", "TeachingContextPrefScope").SelectedIndex = 0;
            Pump(100);
            ClickButton(RowChild<Button>("建议：durationMin = 55", "TeachingContextConfirmPrefScope"));
            Idle(() => JStr(PrefById(durId), "status") == "confirmed", 12000, "duration suggestion confirmed under the general scope");
            Assert(JStr(PrefById(durId), "scope") == "general" && JStr(PrefById(durId), "scopeValue") == "", "confirming with the general scope stores an empty scope value");
            Assert(VisualText(desk).Contains("已生效：durationMin = 55 · 范围 通用"), "real UI shows the confirmed duration preference under the general scope");
            Console.WriteLine("[5R] 5B confirmed background→grade, durationMin→general");

            // 显式长期线索 → 生成待确认建议 → 撤销 → 已确认偏好不受影响。
            Box("TeachingContextObserveValue").Text = "以后每节课都要做课堂小结";
            Pump(80);
            ClickId(desk, "TeachingContextObserve");
            Idle(() => Prefs().Length == 3 && desk.ContextLastMessage.Contains("已识别为长期表达") && HasId(desk, "TeachingContextUndoObs"), 12000, "explicit long-term phrasing creates a pending suggestion");
            var explicitPref = Prefs().First(x => JStr(x, "value") == "以后每节课都要做课堂小结");
            Assert(JStr(explicitPref, "status") == "suggested" && JStr(explicitPref, "key") == "background", "explicit long-term phrase only creates a pending background suggestion");
            Assert(VisualText(desk).Contains("建议：background = 以后每节课都要做课堂小结"), "real UI shows the explicit pending suggestion");
            ClickId(desk, "TeachingContextUndoObs");
            Idle(() => Prefs().Length == 2 && !HasId(desk, "TeachingContextUndoObs"), 12000, "undoing the explicit clue withdraws only the pending suggestion");
            Assert(desk.ContextLastMessage.Contains("相关待确认建议已撤回（未生效）"), "real UI reports the explicit pending suggestion was withdrawn");
            Assert(JStr(PrefById(bgId), "status") == "confirmed" && JStr(PrefById(durId), "status") == "confirmed", "undoing the explicit clue keeps the already-confirmed preferences");
            Assert(JInt(ProjectById(p3Id), "durationMin") == 55 && JStr(ProjectById(p3Id), "background") == B, "undoing the explicit clue never rewrites the topic");
            Console.WriteLine("[5R] 5B explicit clue suggestion withdrawn; confirmed prefs intact");

            // 已确认偏好进入真实生成上下文 prompt。
            var cur = (TeachingProject?)GetField(desk, "current");
            Assert(cur != null, "desk still has the current teaching project");
            var prompt3 = CtxPrompt(desk, cur!);
            Assert(prompt3.Contains("已确认长期偏好：") && prompt3.Contains("background=" + B + "（范围：年级）") && prompt3.Contains("durationMin=55（范围：通用）"), "real generation context prompt carries both confirmed preferences with their scopes");
            Assert(prompt3.Contains("已确认实际授课进度：无"), "real generation context prompt carries no unconfirmed progress");
            Console.WriteLine("[5R] 5B context prompt carries confirmed prefs: " + prompt3.Split('\n').First(l => l.StartsWith("已确认长期偏好", StringComparison.Ordinal)).Trim());

            // ============================================================ 5C：给 P3 绑定三班 → AI 提取进度建议 → 逐项改状态 → 确认写入 → 取消不写入 → 晚到过期 → 班级隔离
            Idle(() => HasId(desk, "TeachingContextBindClass"), 9000, "bind-class action available for the third topic");
            Idle(() => Combo("TeachingContextClassCombo").Items.Count == 2, 9000, "class combo lists 三班");
            Combo("TeachingContextClassCombo").SelectedIndex = 1;
            ClickId(desk, "TeachingContextBindClass");
            Idle(() => JStr(ProjectById(p3Id), "classId") == classId && HasId(desk, "TeachingContextProgressInput"), 12000, "third topic bound to 三班; progress input shown");
            Assert(JStr(ProjectById(p3Id), "background") == B && JInt(ProjectById(p3Id), "durationMin") == 55, "binding a class never rewrites the saved topic fields");

            var progressInput = "今天讲完了一次函数图像，一次函数性质只讲了一半";
            var progressBefore = RealStubPrompts(progressMark).Count;
            Box("TeachingContextProgressInput").Text = progressInput;
            Pump(80);
            ClickId(desk, "TeachingContextSuggestProgress");
            Idle(() => HasId(desk, "TeachingContextConfirmProgress") && HasId(desk, "TeachingContextCancelProgress") && desk.ContextLastMessage.Contains("AI 已从描述中提取进度建议"), 40000, "AI progress suggestion appears from the real job pipeline");
            WaitUntil(() => RealStubPrompts(progressMark).Count > progressBefore, 10000, "progress extraction request reached the model stub");
            var extractPrompt = RealStubPrompts(progressMark)[progressBefore];
            Assert(extractPrompt.Contains(progressMark) && extractPrompt.Contains("班级：三班") && extractPrompt.Contains("学科：数学；年级：八年级"), "progress extraction prompt identifies the class, subject and grade");
            Assert(extractPrompt.Contains("教师描述：" + progressInput) && extractPrompt.Contains("当前已确认进度：无"), "progress extraction prompt carries the teacher's description and confirmed progress only");
            Assert(!extractPrompt.Contains("已确认长期偏好") && !extractPrompt.Contains(ClassBg) && !extractPrompt.Contains(Learner) && !extractPrompt.Contains("background="), "progress extraction prompt carries no background, preferences or template data");
            var states0 = AllVisual<ComboBox>(desk).Where(c => AutomationProperties.GetAutomationId(c) == "TeachingContextSuggestionState").ToList();
            Assert(states0.Count == 2 && states0[0].SelectedIndex == 0 && states0[1].SelectedIndex == 1, "real AI suggestion items default to 已完成 / 部分完成 as returned by the model");
            Assert(ItemsOf(Progress(classId), "items").Length == 0, "a suggestion that has not been confirmed writes no real progress");
            Assert(VisualText(desk).Contains("待确认进度建议："), "real UI shows the pending progress suggestion");
            Console.WriteLine("[5R] 5C AI progress suggestion shown: " + string.Join(" / ", states0.Select(c => c.SelectedIndex.ToString())));

            // 逐项改状态：第二项 部分完成 → 待讲；确认后写入真实进度。
            states0[1].SelectedIndex = 2;
            Pump(80);
            ClickId(desk, "TeachingContextConfirmProgress");
            Idle(() => ItemsOf(Progress(classId), "items").Length == 2, 15000, "confirmed progress is written to the real service");
            var prog1 = ItemsOf(Progress(classId), "items");
            Assert(prog1.Any(x => JStr(x, "topic") == "一次函数图像" && JStr(x, "state") == "done"), "confirmed progress stores 一次函数图像 as done");
            Assert(prog1.Any(x => JStr(x, "topic") == "一次函数性质" && JStr(x, "state") == "pending"), "edited state 待讲 is written for 一次函数性质");
            Assert(JInt(Progress(classId), "revision") == 1, "confirming progress advances the class progress revision to 1");
            Assert(desk.ContextLastMessage.Contains("已确认实际进度并写入：") && desk.ContextLastMessage.Contains("一次函数图像 已完成") && desk.ContextLastMessage.Contains("一次函数性质 待讲"), "real UI reports the applied progress with the edited state");
            Assert(VisualText(desk).Contains("已确认：一次函数图像 — 已完成") && VisualText(desk).Contains("已确认：一次函数性质 — 待讲"), "real UI lists the confirmed progress");
            var prompt3b = CtxPrompt(desk, cur!);
            Assert(prompt3b.Contains("已确认实际授课进度：一次函数图像（已完成）；一次函数性质（待讲）"), "confirmed progress enters the real generation context prompt");
            Console.WriteLine("[5R] 5C first suggestion confirmed with edited state; progress revision=1");

            // 再建议 → 取消：不写进度。
            Box("TeachingContextProgressInput").Text = progressInput;
            Pump(80);
            ClickId(desk, "TeachingContextSuggestProgress");
            Idle(() => HasId(desk, "TeachingContextCancelProgress") && HasId(desk, "TeachingContextConfirmProgress"), 40000, "second AI progress suggestion appears");
            var cancelSugId = (string)(GetField(desk, "contextSuggestionId") ?? "");
            Assert(cancelSugId.Length > 0, "desktop tracks the pending progress suggestion id");
            ClickId(desk, "TeachingContextCancelProgress");
            Idle(() => !HasId(desk, "TeachingContextConfirmProgress") && HasId(desk, "TeachingContextProgressInput"), 12000, "cancel clears the pending suggestion and restores the input");
            Assert(desk.ContextLastMessage.Contains("已取消进度建议") && desk.ContextLastMessage.Contains("进度未改变"), "real UI reports the cancelled suggestion left progress unchanged");
            var progAfterCancel = ItemsOf(Progress(classId), "items");
            Assert(progAfterCancel.Length == 2 && progAfterCancel.Any(x => JStr(x, "topic") == "一次函数性质" && JStr(x, "state") == "pending") && JInt(Progress(classId), "revision") == 1, "cancelling a suggestion writes nothing to real progress");
            string cancelConfirmError = "";
            try
            {
                service.Round2Request(HttpMethod.Post, "round2/teaching/progress/suggestions/" + Uri.EscapeDataString(cancelSugId) + "/confirm", null, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex) { cancelConfirmError = ex.Message; }
            Assert(cancelConfirmError.Contains("已取消"), "real backend refuses to confirm the cancelled suggestion (got: " + cancelConfirmError + ")");
            Console.WriteLine("[5R] 5C second suggestion cancelled; progress unchanged; confirming the cancelled suggestion is refused");

            // 晚到：先直接向真实服务创建并确认一条新建议（进度 revision=2），再在 UI 确认基于 revision=1 的旧建议 → 409 过期提示，不覆盖。
            Box("TeachingContextProgressInput").Text = progressInput;
            Pump(80);
            ClickId(desk, "TeachingContextSuggestProgress");
            Idle(() => HasId(desk, "TeachingContextConfirmProgress") && HasId(desk, "TeachingContextConfirmProgress"), 40000, "third AI progress suggestion appears for the late-arrival check");
            var uiSugId = (string)(GetField(desk, "contextSuggestionId") ?? "");
            Assert(uiSugId.Length > 0, "desktop tracks the late-arriving suggestion id");
            var rawCreate = service.Round2Request(HttpMethod.Post, "round2/teaching/progress/suggestions", new Dictionary<string, object?>
            {
                ["classId"] = classId,
                ["projectId"] = p3Id,
                ["items"] = new List<Dictionary<string, object?>>
                {
                    new() { ["topic"] = "一次函数性质", ["state"] = "done" },
                },
                ["description"] = "直接确认的新建议（晚到联调检查）",
            }, CancellationToken.None).GetAwaiter().GetResult();
            var rawSugId = rawCreate.GetProperty("suggestion").GetProperty("id").GetString() ?? "";
            Assert(rawSugId.Length > 0 && rawSugId != uiSugId, "a newer suggestion was created directly against the real service");
            var rawConfirm = service.Round2Request(HttpMethod.Post, "round2/teaching/progress/suggestions/" + Uri.EscapeDataString(rawSugId) + "/confirm", null, CancellationToken.None).GetAwaiter().GetResult();
            Assert(rawConfirm.TryGetProperty("applied", out var appliedEl) && appliedEl.GetArrayLength() == 1, "the newer suggestion was confirmed directly against the real service");
            Assert(ItemsOf(Progress(classId), "items").Any(x => JStr(x, "topic") == "一次函数性质" && JStr(x, "state") == "done") && JInt(Progress(classId), "revision") == 2, "direct confirm advances real progress to revision 2 with 一次函数性质 done");
            ClickId(desk, "TeachingContextConfirmProgress");
            Idle(() => !desk.ContextBusy && desk.ContextLastMessage.Contains("旧建议已过期"), 15000, "the stale suggestion is rejected as expired by the real service");
            Assert(desk.ContextLastMessage.Contains("班级进度已变化") && desk.ContextLastMessage.Contains("旧建议已过期"), "real UI surfaces the 409 stale-suggestion hint");
            var progAfterLate = ItemsOf(Progress(classId), "items");
            Assert(progAfterLate.Any(x => JStr(x, "topic") == "一次函数性质" && JStr(x, "state") == "done") && progAfterLate.Any(x => JStr(x, "topic") == "一次函数图像" && JStr(x, "state") == "done"), "the stale suggestion does not overwrite the newer confirmed progress (一次函数性质 stays done)");
            Assert(JInt(Progress(classId), "revision") == 2, "a rejected stale confirm leaves the progress revision at 2");
            Assert((string)(GetField(desk, "contextSuggestionId") ?? "") == uiSugId, "the stale suggestion stays visible after the 409 so the teacher can cancel it");
            ClickId(desk, "TeachingContextCancelProgress");
            Idle(() => !HasId(desk, "TeachingContextConfirmProgress") && HasId(desk, "TeachingContextProgressInput"), 12000, "stale suggestion can be cancelled after the 409");
            Assert(Progress(classId).GetProperty("items").GetArrayLength() == 2 && JInt(Progress(classId), "revision") == 2, "cancelling the stale suggestion leaves the newer confirmed progress intact");
            Console.WriteLine("[5R] 5C late-arrival suggestion rejected with 409 hint; progress revision stays 2");

            // 班级隔离：新建四班（未确认任何进度）→ 四班进度为空，三班进度保持不变。
            Box("TeachingContextNewClassName").Text = "四班";
            Box("TeachingContextNewClassGrade").Text = "八年级";
            Box("TeachingContextNewClassYear").Text = "2025";
            Box("TeachingContextNewClassBg").Text = "四班背景：基础较好";
            Pump(80);
            ClickId(desk, "TeachingContextCreateClass");
            Idle(() => Classes().Length == 2 && desk.ContextLastMessage.Contains("已新建班级"), 12000, "second class created through the real service");
            var fourId = JStr(Classes().First(x => JStr(x, "name") == "四班"), "id");
            Assert(fourId.Length > 0 && fourId != classId, "the second class has its own id");
            Assert(ItemsOf(Progress(fourId), "items").Length == 0 && JInt(Progress(fourId), "revision") == 0, "progress is isolated per class: the new class has no confirmed progress");
            Assert(ItemsOf(Progress(classId), "items").Length == 2 && JInt(Progress(classId), "revision") == 2, "三班 progress stays unchanged after creating 四班");
            Assert(JInt(ProjectById(p2Id), "durationMin") == 40 && JStr(ProjectById(p2Id), "background") == ClassBg && JInt(ProjectById(p3Id), "durationMin") == 55 && JStr(ProjectById(p3Id), "background") == B, "both real topics keep their saved fields");

            var prompt4 = CtxPrompt(desk, cur!);
            Assert(prompt4.Contains("已确认实际授课进度：一次函数图像（已完成）；一次函数性质（已完成）") && prompt4.Contains("已确认长期偏好：") && prompt4.Contains("background=" + B + "（范围：年级）"), "final real generation context prompt carries confirmed preferences and the latest confirmed progress");
            Console.WriteLine("[5R] 5C class isolation ok; final prompt carries confirmed prefs + progress");
            Console.WriteLine("[5R] REAL STAGE-5 CHECKS PASSED");
        }
        finally
        {
            try { if (main != null) DisposeShell(main); } catch { }
            try { service.Dispose(); } catch { }
        }
    }
}
