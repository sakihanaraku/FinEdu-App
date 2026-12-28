using FinEduApp;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 第五阶段关卡（2026-12-27 重做）：临时覆盖只进一次性任务快照、绝不落库；持续调整一律先预览确认（含改回模板值）、拒绝保持原值；
// 明确验证同一课题连续两次生成：第 1 次提交 25 分钟+临时背景，第 2 次恢复 30 分钟+课题背景。
// 5B：真实持续修改 3 次自动建议、撤销撤回建议、四范围（学科/年级/班级/通用）可改后确认、忽略不影响已生效偏好。
internal static partial class Program
{
    private static string CtxPrompt(TeachingDeskView desk, TeachingProject prj)
    {
        var mi = typeof(TeachingDeskView).GetMethod("BuildContextPromptAsync", AnyInstance)!;
        var task = (Task<string>)mi.Invoke(desk, new object[] { prj, CancellationToken.None })!;
        WaitUntil(() => task.IsCompleted, 10000, "context prompt built");
        return task.GetAwaiter().GetResult();
    }

    private static void TeachingEditPrefChecks()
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
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.ContextBusy, timeoutMs, what);
            TextBox Box(string id) => AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == id);
            ComboBox Combo(string id) => AllVisual<ComboBox>(desk).First(c => AutomationProperties.GetAutomationId(c) == id);
            IEnumerable<T> Desc<T>(DependencyObject root) where T : DependencyObject
            {
                var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
                for (var i = 0; i < n; i++)
                {
                    var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                    if (child is T hit) yield return hit;
                    foreach (var d in Desc<T>(child)) yield return d;
                }
            }
            T RowChild<T>(string text, string autoId) where T : DependencyObject
            {
                var tb = AllVisual<TextBlock>(desk).First(t => (t.Text ?? "").Contains(text));
                DependencyObject? cur = tb;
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
            Dictionary<string, object?> Active(string key, string value) => server.TeachPrefs.First(x =>
                (string?)x["key"] == key && (string?)x["value"] == value && ((string?)x["status"] == "suggested" || (string?)x["status"] == "confirmed"));

            ClickButton(desk.NewProjectButton);
            Pump(80);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：基础较弱";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            ClickId(desk, "TeachingContextOpen");
            Idle(() => desk.ContextVisible, 4000, "context overlay opens");
            Idle(() => HasId(desk, "TeachingContextCreateClass"), 8000, "context overlay loads");

            // 无模板、无班级绑定：真实持续修改（先不建班）——观察必须落到默认范围；建班后再落到班级范围。
            const string A = "每周三都安排一次课堂小结联系生活实际";
            const string B = "每次课都安排一次随堂小测并当堂反馈";
            const string D = "每节课都留出五分钟课堂练习";

            string pid = "";
            var patchesSeen = 0;
            var obsSeen = 0;
            void PersistEdit(string dur, string bg, int expectObs, bool expectSuggest, params string[] previewMust)
            {
                patchesSeen += 2;
                obsSeen = expectObs;
                Box("TeachingContextUpdateDuration").Text = dur;
                Box("TeachingContextUpdateBackground").Text = bg;
                Pump(120);
                ClickId(desk, "TeachingContextUpdatePersist");
                Idle(() => server.TeachPatches.Count >= patchesSeen - 1 && HasId(desk, "TeachingContextConfirmUpdate") && HasId(desk, "TeachingContextRejectUpdate"), 9000, "persistent change preview " + dur + "/" + bg);
                var pv = VisualText(desk);
                Assert(pv.Contains("跨任务影响预览") && pv.Contains("不改模板、历史快照与其他课题") && pv.Contains("拒绝保持原值"), "persistent preview explains cross-task impact: " + dur + "/" + bg);
                foreach (var must in previewMust) Assert(pv.Contains(must), "persistent preview lists changed field: " + must);
                var before = server.TeachPatches[^1];
                Assert((string?)before["mode"] == "persistent" && before["confirm"] is false, "preview PATCH is persistent without confirm");
                ClickId(desk, "TeachingContextConfirmUpdate");
                Idle(() => server.TeachPatches.Count >= patchesSeen && server.TeachObs.Count == expectObs && !HasId(desk, "TeachingContextConfirmUpdate") && !desk.ContextBusy, 12000, "persistent confirm " + dur + "/" + bg + " obs=" + expectObs);
                var after = server.TeachPatches[^1];
                Assert((string?)after["mode"] == "persistent" && after["confirm"] is true, "confirmed PATCH carries confirm=true");
                var projNow = server.TeachProjects.First(x => (string?)x["id"] == pid);
                Assert(Convert.ToInt32(projNow["durationMin"]) == int.Parse(dur) && (string?)projNow["background"] == bg, "confirmed values are written to the current topic");
                var msg = desk.ContextLastMessage;
                Assert(msg.Contains("已确认更新当前课题") && msg.Contains("不影响模板与其他课题"), "UI reports the confirmed persistent update");
                if (expectSuggest)
                    Assert(msg.Contains("多次一致修改已形成长期偏好建议") && msg.Contains("尚未生效"), "UI tells the teacher the suggestion awaits confirmation");
                else
                    Assert(msg.Contains("已记录本次一致修改") && msg.Contains("确认前不生效"), "UI explains evidence is recorded but the preference is not active yet");
            }

            // 先建班并绑定，让真实修改观测默认落到班级范围；之后再验证四范围可改。
            Box("TeachingContextNewClassName").Text = "三班";
            Box("TeachingContextNewClassGrade").Text = "八年级";
            Box("TeachingContextNewClassYear").Text = "2025";
            Box("TeachingContextNewClassBg").Text = "三班背景：基础较弱，需放慢讲解";
            ClickId(desk, "TeachingContextCreateClass");
            Idle(() => server.TeachClasses.Count == 1 && HasId(desk, "TeachingContextCreateClass"), 8000, "class created");
            var classId = (string)server.TeachClasses[0]["id"]!;
            Idle(() => Combo("TeachingContextClassCombo").Items.Count == 2, 8000, "class combo lists the new class");
            Combo("TeachingContextClassCombo").SelectedIndex = 1;
            ClickId(desk, "TeachingContextBindClass");
            Idle(() => server.TeachProjects.Count == 1 && (string?)server.TeachProjects[0]["classId"] == classId && HasId(desk, "TeachingContextApplyTemplate"), 10000, "class bound, project created");
            pid = (string)server.TeachProjects[0]["id"]!;

            // E1..E5：真实持续修改 30/A、40/B 交替，第 5 次达到 3 次一致证据 → 自动形成两条待确认建议。
            PersistEdit("30", A, 2, false,
                "课时（分钟）：当前「45」→ 拟改为「30」",
                "课题背景：当前「通用学情：基础较弱」→ 拟改为「" + A + "」");
            Assert((string?)server.TeachObs[0]["key"] == "background" && (bool?)server.TeachObs[0]["explicit"] == false, "real edit records an implicit background observation");
            Assert((string?)server.TeachObs[0]["scope"] == "class" && (string?)server.TeachObs[0]["scopeValue"] == classId, "real-edit observation defaults to the bound class scope");
            PersistEdit("40", B, 4, false,
                "课时（分钟）：当前「30」→ 拟改为「40」",
                "课题背景：当前「" + A + "」→ 拟改为「" + B + "」");
            PersistEdit("30", A, 6, false,
                "课时（分钟）：当前「40」→ 拟改为「30」",
                "课题背景：当前「" + B + "」→ 拟改为「" + A + "」");
            Assert(server.TeachPrefs.Count == 0, "two consistent edits are still below the auto-suggestion threshold");
            PersistEdit("40", B, 8, false,
                "课时（分钟）：当前「30」→ 拟改为「40」",
                "课题背景：当前「" + A + "」→ 拟改为「" + B + "」");
            Assert(server.TeachPrefs.Count == 0, "three evidence is not reached by alternating 30/A→40/B→30/A→40/B");
            PersistEdit("30", A, 10, true,
                "课时（分钟）：当前「40」→ 拟改为「30」",
                "课题背景：当前「" + B + "」→ 拟改为「" + A + "」");
            Idle(() => HasId(desk, "TeachingContextUndoObs"), 8000, "undo offered after a confirmed edit batch");
            Assert(server.TeachPrefs.Count == 2, "three consistent edits auto-create two pending suggestions");
            var dur30 = Active("durationMin", "30");
            var bgA = Active("background", A);
            Assert((string?)dur30["status"] == "suggested" && (int?)dur30["evidenceCount"] == 3 && (bool?)dur30["explicit"] == false, "durationMin=30 suggestion awaits confirmation with evidence 3");
            Assert((string?)dur30["scope"] == "class" && (string?)dur30["scopeValue"] == classId, "duration suggestion defaults to the bound class scope");
            Assert((string?)bgA["status"] == "suggested" && (int?)bgA["evidenceCount"] == 3 && (bool?)bgA["explicit"] == false, "background suggestion awaits confirmation with evidence 3");
            Assert(VisualText(desk).Contains("建议：durationMin = 30 · 范围 班级(三班) · 证据 3 次"), "pending suggestion row shows key, value, class scope and evidence count");
            Assert(!VisualText(desk).Contains("已生效："), "pending suggestions are not active before confirmation");

            // 撤销最近一批真实修改：证据降到 2 → 待确认建议撤回；课题值与已确认偏好不变。
            ClickId(desk, "TeachingContextUndoObs");
            Idle(() => (string?)dur30["status"] == "withdrawn" && (string?)bgA["status"] == "withdrawn" && server.TeachObs.Count == 8 && !HasId(desk, "TeachingContextUndoObs") && !desk.ContextBusy, 10000, "undo withdraws the two pending suggestions");
            Assert(server.TeachPrefs.All(x => (string?)x["status"] != "confirmed" && (string?)x["status"] != "suggested"), "no active preference after undo");
            Assert(!VisualText(desk).Contains("已生效："), "no preference is active after undo");
            Assert(desk.ContextLastMessage.Contains("相关待确认建议已撤回"), "UI reports the withdrawn suggestions");
            Assert(Convert.ToInt32(server.TeachProjects[0]["durationMin"]) == 30 && (string?)server.TeachProjects[0]["background"] == A, "undoing observations never rewinds the confirmed topic values");

            // E6：40/B 第 3 次 → 新建议；E7：30/A 证据重新到 3 → 新建议（撤销后的旧行不复活）。
            PersistEdit("40", B, 10, true,
                "课时（分钟）：当前「30」→ 拟改为「40」",
                "课题背景：当前「" + A + "」→ 拟改为「" + B + "」");
            var dur40 = Active("durationMin", "40");
            var bgB = Active("background", B);
            Assert(server.TeachPrefs.Count == 4 && dur40 != null && bgB != null, "40/B gets its own pending suggestions at evidence 3");
            PersistEdit("30", A, 12, true,
                "课时（分钟）：当前「40」→ 拟改为「30」",
                "课题背景：当前「" + B + "」→ 拟改为「" + A + "」");
            dur30 = Active("durationMin", "30");
            bgA = Active("background", A);
            Assert(server.TeachPrefs.Count == 6, "withdrawn rows are not reused; new pending rows appear");
            Assert((string?)dur30["status"] == "suggested" && (int?)dur30["evidenceCount"] == 3, "durationMin=30 is pending again");
            Assert((string?)bgA["status"] == "suggested" && (int?)bgA["evidenceCount"] == 3, "background A is pending again");
            Assert((string?)dur40["status"] == "suggested" && (int?)dur40["evidenceCount"] == 3 && (string?)bgB["status"] == "suggested", "40/B suggestions are still pending");
            Assert(server.TeachPrefs.Count(x => (string?)x["status"] == "withdrawn") == 2, "two withdrawn rows remain as history");

            // 四范围之「学科」：background = A 的范围改为 学科(数学) 后确认。
            var scope1 = RowChild<ComboBox>("建议：background = " + A, "TeachingContextPrefScope");
            Assert(scope1.Items.Count == 4, "scope selector offers four ranges");
            scope1.SelectedIndex = 1; // subject
            Pump(100);
            ClickButton(RowChild<Button>("建议：background = " + A, "TeachingContextConfirmPrefScope"));
            Idle(() => (string?)bgA["status"] == "confirmed" && (string?)bgA["scope"] == "subject" && !desk.ContextBusy, 9000, "background A confirmed under subject scope");
            Assert((string?)bgA["scopeValue"] == "数学" && (bool?)bgA["explicit"] == false, "scope changed to subject=数学, implicit evidence kept");
            Assert(desk.ContextLastMessage.Contains("已确认偏好") && desk.ContextLastMessage.Contains("仅对适用范围生效"), "UI reports the preference confirmation");
            var after1 = VisualText(desk);
            Assert(after1.Contains("已生效：background = " + A + " · 范围 学科(数学)"), "confirmed row shows the subject scope");
            Assert(server.R2Log.Contains("POST /round2/teaching/preferences/" + (string?)bgA["id"] + "/confirm"), "confirm request reaches the service");
            Assert(server.TeachObs.Count == 12, "confirming a preference adds no observation");

            // E8：40/B 第 4 次 → 更新已有建议的证据；durationMin=40 改为 年级(八年级) 后确认。
            PersistEdit("40", B, 14, true,
                "课时（分钟）：当前「30」→ 拟改为「40」",
                "课题背景：当前「" + A + "」→ 拟改为「" + B + "」");
            Assert((int?)dur40["evidenceCount"] == 4 && (int?)bgB["evidenceCount"] == 4, "existing suggestions accumulate evidence on later consistent edits");
            Idle(() => HasId(desk, "TeachingContextPrefScope"), 8000, "pending suggestions still listed");
            RowChild<ComboBox>("建议：durationMin = 40", "TeachingContextPrefScope").SelectedIndex = 2; // grade
            Pump(100);
            ClickButton(RowChild<Button>("建议：durationMin = 40", "TeachingContextConfirmPrefScope"));
            Idle(() => (string?)dur40["status"] == "confirmed" && (string?)dur40["scope"] == "grade" && !desk.ContextBusy, 9000, "durationMin=40 confirmed under grade scope");
            Assert((string?)dur40["scopeValue"] == "八年级", "scope changed to grade=八年级");
            Assert(VisualText(desk).Contains("已生效：durationMin = 40 · 范围 年级(八年级)"), "confirmed row shows the grade scope");

            // 四范围之「班级」：background = B 保持原范围（已绑定班级）直接确认。
            ClickButton(RowChild<Button>("建议：background = " + B, "TeachingContextConfirmPref"));
            Idle(() => (string?)bgB["status"] == "confirmed" && (string?)bgB["scope"] == "class" && !desk.ContextBusy, 9000, "background B confirmed under its original class scope");
            Assert((string?)bgB["scopeValue"] == classId, "class-scoped preference keeps the bound class id");
            Assert(VisualText(desk).Contains("已生效：background = " + B + " · 范围 班级(三班)"), "confirmed row shows the class scope");

            // E9：30/D → durationMin=30 证据 4（更新已有建议）；background D 仅 1 次证据不产生建议。范围改为 通用 后确认。
            PersistEdit("30", D, 16, true,
                "课时（分钟）：当前「40」→ 拟改为「30」",
                "课题背景：当前「" + B + "」→ 拟改为「" + D + "」");
            Assert(server.TeachPrefs.Count == 6, "new background D has only one evidence and creates no suggestion row");
            Assert(server.TeachPrefs.All(x => (string?)x["value"] != D), "background D is not suggested");
            RowChild<ComboBox>("建议：durationMin = 30", "TeachingContextPrefScope").SelectedIndex = 0; // general
            Pump(100);
            ClickButton(RowChild<Button>("建议：durationMin = 30", "TeachingContextConfirmPrefScope"));
            Idle(() => (string?)dur30["status"] == "confirmed" && (string?)dur30["scope"] == "general" && (string?)dur30["scopeValue"] == "" && !desk.ContextBusy, 9000, "durationMin=30 confirmed under general scope");
            Assert(VisualText(desk).Contains("已生效：durationMin = 30 · 范围 通用"), "confirmed row shows the general scope");

            // 收尾核对：4 条已生效、0 条待确认、2 条已撤回；16 条观测全部来自真实修改；PATCH 审计次数成对。
            var confirmed = server.TeachPrefs.Where(x => (string?)x["status"] == "confirmed").ToList();
            Assert(confirmed.Count == 4, "exactly four preferences are active");
            Assert(confirmed.Any(x => (string?)x["key"] == "background" && (string?)x["value"] == A && (string?)x["scope"] == "subject" && (string?)x["scopeValue"] == "数学"), "background A is active for subject=数学 only");
            Assert(confirmed.Any(x => (string?)x["key"] == "durationMin" && (string?)x["value"] == "40" && (string?)x["scope"] == "grade" && (string?)x["scopeValue"] == "八年级"), "durationMin 40 is active for grade=八年级 only");
            Assert(confirmed.Any(x => (string?)x["key"] == "background" && (string?)x["value"] == B && (string?)x["scope"] == "class" && (string?)x["scopeValue"] == classId), "background B is active for the bound class only");
            Assert(confirmed.Any(x => (string?)x["key"] == "durationMin" && (string?)x["value"] == "30" && (string?)x["scope"] == "general" && (string?)x["scopeValue"] == ""), "durationMin 30 is active for general");
            Assert(server.TeachPrefs.All(x => (string?)x["status"] != "suggested"), "no pending suggestion remains");
            Assert(server.TeachPrefs.Count(x => (string?)x["status"] == "withdrawn") == 2, "two withdrawn rows are history only");
            Assert(server.TeachObs.Count == 16 && server.TeachObs.All(x => (bool?)x["explicit"] == false), "all 16 observations come from real confirmed edits (implicit)");
            var persistPreviews = server.TeachPatches.Count(x => (string?)x["mode"] == "persistent" && x["confirm"] is false);
            var persistConfirms = server.TeachPatches.Count(x => (string?)x["mode"] == "persistent" && x["confirm"] is true);
            Assert(persistPreviews == 9 && persistConfirms == 9, "every persistent edit (9) asked for confirmation first: previews=" + persistPreviews + " confirms=" + persistConfirms);
            Assert(server.TeachPatches.All(x => (string?)x["projectId"] == pid), "all persistent edits were applied to the bound project only");
            var cur = (TeachingProject)GetField(desk, "current")!;
            Assert(Convert.ToInt32(server.TeachProjects[0]["durationMin"]) == 30 && (string?)server.TeachProjects[0]["background"] == D, "topic ends at 30 minutes with background D");
            Assert(server.TeachTemplates.Count == 0 && server.TeachClasses.Count == 1 && server.TeachClasses[0]["background"] as string == "三班背景：基础较弱，需放慢讲解", "template and class data were never touched by persistent edits");
            Assert(server.TeachProjects.Count == 1, "no extra project was created by edits");

            // 四范围主动用于后续生成：状态提示里已写明四条生效范围；再核对上下文块按当前范围携带这些偏好。
            var prompt = CtxPrompt(desk, cur);
            Assert(prompt.Contains("已确认长期偏好：") && prompt.Contains("background=" + A + "（范围：学科）"), "context prompt carries the subject-scoped background");
            Assert(prompt.Contains("durationMin=40（范围：年级）"), "context prompt carries the grade-scoped duration");
            Assert(prompt.Contains("background=" + B + "（范围：班级）"), "context prompt carries the class-scoped background");
            Assert(prompt.Contains("durationMin=30（范围：通用）"), "context prompt carries the general-scoped duration");
            Assert(prompt.Contains("班级：三班（八年级 2025）") && prompt.Contains("班级背景：三班背景：基础较弱，需放慢讲解"), "context prompt carries the bound class profile");
            Assert(prompt.Contains("已确认实际授课进度：无"), "unconfirmed progress stays absent from the prompt");
            Console.WriteLine($"      [5B-EDIT] prefs={server.TeachPrefs.Count} confirmed={confirmed.Count} withdrawn={server.TeachPrefs.Count(x => (string?)x["status"] == "withdrawn")} obs={server.TeachObs.Count} previews={persistPreviews} confirms={persistConfirms}");
        }
        finally
        {
            DisposeShell(main);
        }
    }

    private static void TeachingGapChecks()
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
            void Idle(Func<bool> cond, int timeoutMs, string what) => WaitUntil(() => cond() && !desk.ContextBusy, timeoutMs, what);
            TextBox Box(string id) => AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == id);
            ComboBox Combo(string id) => AllVisual<ComboBox>(desk).First(c => AutomationProperties.GetAutomationId(c) == id);
            IEnumerable<T> Desc<T>(DependencyObject root) where T : DependencyObject
            {
                var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
                for (var i = 0; i < n; i++)
                {
                    var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                    if (child is T hit) yield return hit;
                    foreach (var d in Desc<T>(child)) yield return d;
                }
            }
            T RowChild<T>(string text, string autoId) where T : DependencyObject
            {
                var tb = AllVisual<TextBlock>(desk).First(t => (t.Text ?? "").Contains(text));
                DependencyObject? cur = tb;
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
            Dictionary<string, object?> Project(string id) => server.TeachProjects.First(x => (string?)x["id"] == id);
            bool SnapshotPresent() => GetField(desk, "contextTaskSnapshot") is JsonElement;

            const string BaseBg = "三班背景：基础较弱，需放慢讲解";
            const string Learner = "通用学情：基础较弱";

            ClickButton(desk.NewProjectButton);
            Pump(80);
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = Learner;
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            ClickId(desk, "TeachingContextOpen");
            Idle(() => desk.ContextVisible, 4000, "context overlay opens");
            Idle(() => HasId(desk, "TeachingContextSaveTemplate"), 8000, "context overlay loads");

            // 保存模板（45 分钟 / 通用学情）→ 建班（三班 / 不同背景）并绑定。
            ClickId(desk, "TeachingContextSaveTemplate");
            Idle(() => server.TeachTemplates.Count == 1 && HasId(desk, "TeachingContextApplyTemplate"), 8000, "template saved");
            var tplId = (string)server.TeachTemplates[0]["id"]!;
            Box("TeachingContextNewClassName").Text = "三班";
            Box("TeachingContextNewClassGrade").Text = "八年级";
            Box("TeachingContextNewClassYear").Text = "2025";
            Box("TeachingContextNewClassBg").Text = BaseBg;
            ClickId(desk, "TeachingContextCreateClass");
            Idle(() => server.TeachClasses.Count == 1 && HasId(desk, "TeachingContextCreateClass"), 8000, "class created");
            var classId = (string)server.TeachClasses[0]["id"]!;
            Idle(() => Combo("TeachingContextClassCombo").Items.Count == 2, 8000, "class combo lists the new class");
            Combo("TeachingContextClassCombo").SelectedIndex = 1;
            ClickId(desk, "TeachingContextBindClass");
            Idle(() => server.TeachProjects.Count == 1 && (string?)server.TeachProjects[0]["classId"] == classId && HasId(desk, "TeachingContextApplyTemplate"), 10000, "class bound, project created");
            var pid = (string)server.TeachProjects[0]["id"]!;
            Assert(Convert.ToInt32(server.TeachProjects[0]["durationMin"]) == 45 && (string?)server.TeachProjects[0]["background"] == Learner, "bound project starts from 45 minutes and the learner background");

            // 5A 套用模板与班级资料冲突：先预览方向（模板→班级），确认后仅本次课题采用班级背景，模板不变。
            ClickId(desk, "TeachingContextApplyTemplate");
            Idle(() => HasId(desk, "TeachingContextConfirmMerge"), 9000, "template apply with class conflict asks for confirmation");
            Assert(server.TeachProjects.Count == 1, "conflict preview creates no project before confirmation");
            Assert(desk.ContextLastMessage.Contains("套用前请先预览确认冲突"), "UI explains the conflict preview before applying");
            var mergeText = VisualText(desk);
            Assert(mergeText.Contains("background：通用学情：基础较弱 → 三班背景：基础较弱，需放慢讲解（班级资料）"), "conflict preview lists background in template→class direction");
            Assert(mergeText.Contains("确认冲突并套用（仅本次课题）"), "conflict preview offers the apply-only-this-topic action");
            Assert((string?)server.TeachProjects[0]["background"] == Learner, "preview leaves the current topic untouched");
            ClickId(desk, "TeachingContextConfirmMerge");
            Idle(() => server.TeachProjects.Count == 2 && !desk.ContextBusy && HasId(desk, "TeachingContextApplyTemplate") && desk.ContextRound2Id != pid, 10000, "confirmed merge creates a second topic bound to the class");
            var p2Id = (string)server.TeachProjects[1]["id"]!;
            Assert(p2Id != pid, "applied topic is a new project");
            Assert((string?)Project(p2Id)["templateId"] == tplId && (string?)Project(p2Id)["classId"] == classId, "applied topic records template and class links");
            Assert((string?)Project(p2Id)["background"] == BaseBg, "confirmed conflict applies the class background to this topic only");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 45 && (string?)Project(p2Id)["title"] == "一次函数图像", "applied topic keeps the template duration and title");
            Assert((string?)server.TeachTemplates[0]["background"] == Learner && Convert.ToInt32(server.TeachTemplates[0]["durationMin"]) == 45, "applying a template never rewrites the template");
            Assert(desk.ContextLastMessage.Contains("仅对本次课题套用") && desk.ContextLastMessage.Contains("模板未被改写"), "UI reports the apply is limited to this topic");
            Idle(() => HasId(desk, "TeachingContextUpdatePersist") && HasId(desk, "TeachingContextApplyTemplate"), 8000, "context panel re-rendered for the applied topic");
            Assert(desk.ContextRound2Id == p2Id, "desktop bound to the applied topic");

            // 5A 持续调整：预览 → 拒绝 → 保持原值，不写课题、不记观测。
            Box("TeachingContextUpdateDuration").Text = "25";
            Box("TeachingContextUpdateBackground").Text = "本次只讲例题";
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate") && HasId(desk, "TeachingContextRejectUpdate"), 9000, "persistent change asks for a cross-task preview");
            var pv1 = VisualText(desk);
            Assert(pv1.Contains("跨任务影响预览") && pv1.Contains("不改模板、历史快照与其他课题") && pv1.Contains("拒绝保持原值"), "preview explains the cross-task impact and that rejecting keeps the old values");
            Assert(pv1.Contains("课时（分钟）：当前「45」→ 拟改为「25」（模板参考「45」，确认后本课题将偏离模板）"), "preview lists the changed duration with its template reference");
            Assert(pv1.Contains("课题背景：当前「" + BaseBg + "」→ 拟改为「本次只讲例题」（模板参考「" + Learner + "」，确认后本课题将偏离模板）"), "preview lists the changed background with its template reference");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 45 && (string?)Project(p2Id)["background"] == BaseBg, "preview writes nothing to the topic");
            Assert((string?)server.TeachTemplates[0]["background"] == Learner && Convert.ToInt32(server.TeachTemplates[0]["durationMin"]) == 45, "preview writes nothing to the template");
            Assert((string?)server.TeachPatches[^1]["mode"] == "persistent" && server.TeachPatches[^1]["confirm"] is false, "preview PATCH is persistent without confirm");
            ClickId(desk, "TeachingContextRejectUpdate");
            Idle(() => !HasId(desk, "TeachingContextConfirmUpdate") && !desk.ContextBusy, 8000, "reject clears the preview");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 45 && (string?)Project(p2Id)["background"] == BaseBg, "rejecting keeps the original 45 minutes / class background");
            Assert(desk.ContextLastMessage.Contains("已拒绝持续调整") && desk.ContextLastMessage.Contains("保持原值"), "UI confirms the reject kept the original values");
            Assert(server.TeachObs.Count == 0 && server.TeachPrefs.Count == 0, "rejecting records no preference observation or suggestion");
            Assert(server.TeachPatches[^1]["confirm"] is false, "reject sends no confirming write");

            // 5A 持续确认：只改课时 30（背景不变）——预览只列变化的课时字段；确认后只写课题，不改模板；只记变化字段一条观测。
            Idle(() => HasId(desk, "TeachingContextUpdatePersist"), 8000, "persist action available after reject");
            Box("TeachingContextUpdateDuration").Text = "30";
            Box("TeachingContextUpdateBackground").Text = BaseBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdatePersist");
            Idle(() => HasId(desk, "TeachingContextConfirmUpdate") && HasId(desk, "TeachingContextRejectUpdate"), 9000, "persistent duration-only change asks for confirmation");
            var pv2 = VisualText(desk);
            Assert(pv2.Contains("课时（分钟）：当前「45」→ 拟改为「30」（模板参考「45」，确认后本课题将偏离模板）"), "changed duration is previewed against the current topic value");
            Assert(!pv2.Contains("课题背景：当前「"), "unchanged background is not listed as a changed field");
            var beforeConfirm30 = server.TeachPatches.Count;
            ClickId(desk, "TeachingContextConfirmUpdate");
            Idle(() => Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && !HasId(desk, "TeachingContextConfirmUpdate") && !desk.ContextBusy && server.TeachObs.Count == 1, 10000, "confirmed duration-only persistent update writes the topic");
            Assert(server.TeachPatches.Count == beforeConfirm30 + 1 && server.TeachPatches[^1]["confirm"] is true, "confirm sends a second PATCH with confirm=true");
            Assert((string?)Project(p2Id)["background"] == BaseBg, "unchanged background is kept on the topic");
            Assert(Convert.ToInt32(server.TeachTemplates[0]["durationMin"]) == 45, "confirmed persistent update leaves the template duration at 45");
            var obsOnly = server.TeachObs[0];
            Assert((string?)obsOnly["key"] == "durationMin" && (string?)obsOnly["value"] == "30" && (string?)obsOnly["scope"] == "class" && (string?)obsOnly["scopeValue"] == classId && (bool?)obsOnly["explicit"] == false, "only the changed field records an implicit, class-scoped observation");
            Assert(desk.ContextLastMessage.Contains("已记录本次一致修改"), "UI reports the recorded consistent edit");

            // 5A 临时覆盖①：只准备一次性任务快照，绝不改课题/模板/偏好/进度。
            Idle(() => HasId(desk, "TeachingContextUpdateTemp"), 8000, "temporary action available");
            Box("TeachingContextUpdateDuration").Text = "25";
            Box("TeachingContextUpdateBackground").Text = "本次只讲例题";
            Pump(120);
            var patchesBeforeTemp = server.TeachPatches.Count;
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => SnapshotPresent() && HasId(desk, "TeachingContextClearSnapshot") && !desk.ContextBusy, 9000, "temporary change prepares a one-time task snapshot");
            Assert(server.TeachPatches.Count == patchesBeforeTemp + 1 && (string?)server.TeachPatches[^1]["mode"] == "temporary" && server.TeachPatches[^1]["confirm"] is false, "temporary change is sent as mode=temporary without confirm");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg, "temporary change leaves the persisted topic at 30 minutes / class background");
            Assert(server.TeachObs.Count == 1 && server.TeachPrefs.Count == 0, "temporary change records no preference observation or suggestion");
            Assert(Convert.ToInt32(server.TeachTemplates[0]["durationMin"]) == 45 && (string?)server.TeachTemplates[0]["background"] == Learner, "temporary change leaves the template untouched");
            Assert(desk.ContextLastMessage.Contains("一次性任务快照") && desk.ContextLastMessage.Contains("未写入课题、班级、模板或偏好"), "UI explains the snapshot is not persisted");
            var snap1 = ((JsonElement)GetField(desk, "contextTaskSnapshot")!).Clone();
            Assert(snap1.GetProperty("persisted").GetBoolean() == false && snap1.GetProperty("mode").GetString() == "temporary", "snapshot is marked non-persisted temporary");
            Assert(snap1.GetProperty("projectId").GetString() == p2Id, "snapshot is tied to the current topic");
            Assert(snap1.GetProperty("overrides").GetProperty("durationMin").GetInt32() == 25 && snap1.GetProperty("overrides").GetProperty("background").GetString() == "本次只讲例题", "snapshot carries the one-time overrides");
            Assert(snap1.GetProperty("effective").GetProperty("durationMin").GetInt32() == 25 && snap1.GetProperty("effective").GetProperty("background").GetString() == "本次只讲例题", "snapshot effective values use the overrides");
            var snapText = VisualText(desk);
            Assert(snapText.Contains("待用的一次性任务快照（仅下一次生成任务生效；尚未写入课题、班级、模板、偏好与进度）：课时 25 分钟 · 课题背景「本次只讲例题」"), "UI shows the pending one-time snapshot values");
            Assert(server.TeachProjects.Count == 2 && (string?)Project(p2Id)["background"] == BaseBg, "no persisted data changed by the snapshot");

            // 5A 临时覆盖②：再填与已生效值一致 → 不产生快照，清除先前待用快照。
            Box("TeachingContextUpdateDuration").Text = "30";
            Box("TeachingContextUpdateBackground").Text = BaseBg;
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => !SnapshotPresent() && !HasId(desk, "TeachingContextClearSnapshot") && !desk.ContextBusy, 9000, "temporary values equal to the topic clear the pending snapshot");
            Assert(desk.ContextLastMessage.Contains("没有需要临时调整的内容") && desk.ContextLastMessage.Contains("未写入"), "UI explains that no snapshot is needed");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg && server.TeachObs.Count == 1, "no-op temporary request leaves topic and observations untouched");

            // 5A 临时覆盖③：重新准备 25 分钟 + 临时背景的快照，供随后第一次生成使用。
            Idle(() => HasId(desk, "TeachingContextUpdateTemp"), 8000, "temporary action available again");
            Box("TeachingContextUpdateDuration").Text = "25";
            Box("TeachingContextUpdateBackground").Text = "本次只讲例题";
            Pump(120);
            ClickId(desk, "TeachingContextUpdateTemp");
            Idle(() => SnapshotPresent() && HasId(desk, "TeachingContextClearSnapshot") && !desk.ContextBusy, 9000, "temporary snapshot is prepared again");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg, "second snapshot still does not persist anything");
            Assert(server.TeachObs.Count == 1 && server.TeachPrefs.Count == 0 && Convert.ToInt32(Project(p2Id)["durationMin"]) == 30, "snapshot writes no preference and no topic field");

            // 5B 显式线索：口头临时要求不记长期偏好。
            Box("TeachingContextObserveValue").Text = "这次先讲快一点，不用记下来";
            Pump(80);
            ClickId(desk, "TeachingContextObserve");
            Idle(() => desk.ContextLastMessage.Contains("本次临时要求") && !desk.ContextBusy, 8000, "short-term wording is not recorded");
            Assert(server.TeachObs.Count == 1 && server.TeachPrefs.Count == 0, "short-term wording adds no observation or suggestion");
            Assert(server.R2Log.Contains("POST /round2/teaching/preferences/interpret"), "short-term wording is interpreted by the service");
            Assert(SnapshotPresent(), "short-term wording does not clear the prepared snapshot");

            // 5B 显式长期表达（范围选学科）→ 待确认建议 → 撤销撤回建议、只移除显式观测，不动已确认偏好。
            var obsBox = Box("TeachingContextObserveValue");
            obsBox.Text = "以后数学课都要多联系生活实际";
            Combo("TeachingContextObserveScope").SelectedIndex = 2; // subject
            Pump(100);
            ClickId(desk, "TeachingContextObserve");
            Idle(() => server.TeachPrefs.Count == 1 && HasId(desk, "TeachingContextUndoObs") && !desk.ContextBusy, 9000, "explicit long-term wording creates a pending suggestion");
            var pShort = server.TeachPrefs[0];
            Assert((string?)pShort["status"] == "suggested" && (string?)pShort["key"] == "background" && (string?)pShort["value"] == "以后数学课都要多联系生活实际", "explicit suggestion keeps the full wording as background");
            Assert((string?)pShort["scope"] == "subject" && (string?)pShort["scopeValue"] == "数学" && (bool?)pShort["explicit"] == true, "explicit suggestion uses the chosen subject scope and is marked explicit");
            Assert(server.TeachObs.Count == 2 && (bool?)server.TeachObs[^1]["explicit"] == true && (string?)server.TeachObs[^1]["scope"] == "subject" && (string?)server.TeachObs[^1]["scopeValue"] == "数学", "explicit observation is recorded once with its subject scope");
            Assert(desk.ContextLastMessage.Contains("已识别为长期表达") && desk.ContextLastMessage.Contains("尚未生效"), "UI tells the teacher the suggestion is pending");
            Assert(VisualText(desk).Contains("建议：background = 以后数学课都要多联系生活实际 · 范围 学科(数学)"), "pending suggestion row shows key, value and subject scope");
            ClickId(desk, "TeachingContextUndoObs");
            Idle(() => (string?)pShort["status"] == "withdrawn" && server.TeachObs.Count == 1 && !HasId(desk, "TeachingContextUndoObs") && !desk.ContextBusy, 10000, "undo withdraws the pending explicit suggestion and removes the explicit observation");
            Assert(server.TeachPrefs.All(x => (string?)x["status"] != "confirmed" && (string?)x["status"] != "suggested"), "no active preference after undo");
            Assert(!VisualText(desk).Contains("已生效："), "no preference becomes active from a withdrawn suggestion");
            Assert(desk.ContextLastMessage.Contains("相关待确认建议已撤回"), "UI reports the withdrawn suggestion");
            Assert(SnapshotPresent() && server.TeachObs.Count == 1, "undoing the explicit observation does not touch the prepared snapshot");

            // 5B 再观察 → 忽略建议 → 撤销观测（已忽略建议保持 rejected，不变成已生效）。
            Idle(() => HasId(desk, "TeachingContextObserve"), 8000, "observe action available after undo");
            var obsBox2 = Box("TeachingContextObserveValue");
            obsBox2.Text = "以后数学课都要多联系生活实际";
            Combo("TeachingContextObserveScope").SelectedIndex = 2; // subject
            Pump(100);
            ClickId(desk, "TeachingContextObserve");
            Idle(() => server.TeachPrefs.Count == 2 && HasId(desk, "TeachingContextUndoObs") && HasId(desk, "TeachingContextRejectPref") && !desk.ContextBusy, 9000, "explicit wording re-creates a suggestion after undo");
            var pRejected = server.TeachPrefs[0];
            Assert((string?)pRejected["status"] == "suggested" && (string?)pRejected["value"] == "以后数学课都要多联系生活实际" && (string?)pRejected["scope"] == "subject", "new suggestion is pending again under subject scope");
            Assert(server.TeachObs.Count == 2, "explicit observation is recorded again");
            ClickButton(RowChild<Button>("建议：background = 以后数学课都要多联系生活实际", "TeachingContextRejectPref"));
            Idle(() => (string?)pRejected["status"] == "rejected" && !desk.ContextBusy && HasId(desk, "TeachingContextObserve"), 9000, "ignoring a suggestion marks it rejected");
            Assert(desk.ContextLastMessage.Contains("已忽略该建议") && server.TeachObs.Count == 2, "rejecting adds no observation and explains the ignore");
            Assert(server.TeachPrefs.All(x => (string?)x["status"] != "confirmed"), "rejected preference never becomes active");
            ClickId(desk, "TeachingContextUndoObs");
            Idle(() => server.TeachObs.Count == 1 && !HasId(desk, "TeachingContextUndoObs") && !desk.ContextBusy, 10000, "undo removes the explicit observation but keeps the rejected suggestion");
            Assert((string?)pRejected["status"] == "rejected" && server.TeachPrefs.All(x => (string?)x["status"] != "confirmed"), "undo does not turn a rejected suggestion into a confirmed preference");
            Assert(desk.ContextLastMessage.Contains("已确认生效的偏好不受影响"), "UI explains that undo does not touch confirmed preferences");

            // 5C 自然语言 AI 进度：真实 /jobs 链路 → 待确认建议 → 取消不写入、重新可输入（在删班级之前做）。
            Idle(() => HasId(desk, "TeachingContextProgressInput"), 9000, "progress input available");
            var progBox = Box("TeachingContextProgressInput");
            progBox.Text = "今天讲完了一次函数图像，一次函数性质还没讲";
            Pump(100);
            ClickId(desk, "TeachingContextSuggestProgress");
            Idle(() => server.TeachSuggestions.Count == 1 && HasId(desk, "TeachingContextConfirmProgress") && HasId(desk, "TeachingContextCancelProgress") && !desk.ContextBusy, 20000, "AI extraction produces a progress suggestion for confirmation");
            Assert(!server.TeachProgress.TryGetValue(classId, out var beforeCancel) || beforeCancel.Count == 0, "no progress written before confirmation");
            var extractPosts = server.JobPosts.Where(j => j.Prompt != null && j.Prompt.Contains("【教学进度提取】")).Select(j => j.Prompt).ToList();
            Assert(extractPosts.Count == 1, "progress suggestion goes through the app AI job pipeline exactly once");
            var xp = extractPosts[0];
            Assert(xp.Contains("教师描述：今天讲完了一次函数图像，一次函数性质还没讲"), "AI receives the teacher's natural description");
            Assert(xp.Contains("done|partial|pending") && xp.Contains("只输出 JSON") && !xp.Contains("="), "AI extraction asks for structured JSON states, not the local equals format");
            Assert(xp.Contains("班级：三班") && xp.Contains("学科：数学；年级：八年级"), "AI prompt carries only the necessary class/subject/grade context");
            Assert(xp.Contains("当前已确认进度：无"), "AI prompt carries the confirmed progress state");
            Assert(!xp.Contains("三班背景") && !xp.Contains("通用学情") && !xp.Contains("本次只讲例题") && !xp.Contains("已确认长期偏好"), "AI prompt sends no background, template or preference data");
            Assert(server.R2Log.All(l => l != "POST /round2/teaching/progress/interpret"), "AI extraction is used instead of the local rules when the model answers");
            Assert(desk.ContextLastMessage.Contains("AI 已从描述中提取进度建议") && desk.ContextLastMessage.Contains("尚未写入进度"), "UI marks the AI suggestion as pending");
            Assert(VisualText(desk).Contains("待确认进度建议"), "UI shows the pending progress suggestion");
            var sug0 = server.TeachSuggestions[0];
            ClickId(desk, "TeachingContextCancelProgress");
            Idle(() => (string?)sug0["status"] == "cancelled" && !HasId(desk, "TeachingContextConfirmProgress") && !desk.ContextBusy, 9000, "cancel closes the progress suggestion");
            Assert(!server.TeachProgress.TryGetValue(classId, out var afterCancel) || afterCancel.Count == 0, "cancelled suggestion never writes progress");
            Assert(server.R2Log.Contains("POST /round2/teaching/progress/suggestions/" + (string?)sug0["id"] + "/cancel"), "cancel request reaches the service");
            Assert(desk.ContextLastMessage.Contains("已取消进度建议") && desk.ContextLastMessage.Contains("进度未改变"), "UI reports the cancellation without changing progress");
            Idle(() => HasId(desk, "TeachingContextProgressInput"), 9000, "progress input is shown again after cancel");

            // 5A 模板编辑/删除不回写已建立的课题快照。
            Idle(() => HasId(desk, "TeachingContextEditTemplate"), 9000, "template edit controls available");
            Box("TeachingContextEditTemplateTitle").Text = "新模板标题";
            Box("TeachingContextEditTemplateDuration").Text = "50";
            Box("TeachingContextEditTemplateBackground").Text = "模板新背景";
            Pump(100);
            ClickId(desk, "TeachingContextEditTemplate");
            Idle(() => (string?)server.TeachTemplates[0]["title"] == "新模板标题" && !desk.ContextBusy, 9000, "template edited");
            Assert((int)server.TeachTemplates[0]["version"]! == 2 && Convert.ToInt32(server.TeachTemplates[0]["durationMin"]) == 50 && (string?)server.TeachTemplates[0]["background"] == "模板新背景", "template edit bumps version and stores new values");
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg && (string?)Project(p2Id)["title"] == "一次函数图像" && (string?)Project(p2Id)["templateId"] == tplId, "template edit does not rewrite the existing topic snapshot");
            Assert(desk.ContextLastMessage.Contains("已保存模板修改") && desk.ContextLastMessage.Contains("不回写"), "UI reports the template edit without rewriting topics");
            Idle(() => HasId(desk, "TeachingContextDeleteTemplate"), 9000, "template delete available");
            ClickId(desk, "TeachingContextDeleteTemplate");
            Idle(() => server.TeachTemplates.Count == 0 && !desk.ContextBusy, 9000, "template deleted");
            Assert(server.TeachProjects.Count == 2 && (string?)Project(p2Id)["templateId"] == tplId && Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg, "deleting a template keeps the existing topic snapshot");
            Assert(desk.ContextLastMessage.Contains("已删除模板"), "UI reports the template deletion");

            // 5A 班级编辑/删除不回写已建立的课题快照。
            Idle(() => HasId(desk, "TeachingContextEditClass"), 9000, "class edit controls available");
            Box("TeachingContextNewClassName").Text = "三班（改）";
            Box("TeachingContextNewClassGrade").Text = "八年级";
            Box("TeachingContextNewClassYear").Text = "2025";
            Box("TeachingContextNewClassBg").Text = "三班背景：已更新";
            Pump(100);
            ClickId(desk, "TeachingContextEditClass");
            Idle(() => (string?)server.TeachClasses[0]["name"] == "三班（改）" && !desk.ContextBusy, 9000, "class edited");
            Assert((string?)server.TeachClasses[0]["background"] == "三班背景：已更新" && (string?)server.TeachClasses[0]["grade"] == "八年级" && (string?)server.TeachClasses[0]["schoolYear"] == "2025", "class profile edited");
            Assert((string?)Project(p2Id)["background"] == BaseBg && Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["classId"] == classId, "class edit does not rewrite the topic snapshot");
            Assert(desk.ContextLastMessage.Contains("已保存所选班级修改") && desk.ContextLastMessage.Contains("不被回写"), "UI reports the class edit without rewriting saved topics");
            Idle(() => HasId(desk, "TeachingContextDeleteClass"), 9000, "class delete available");
            ClickId(desk, "TeachingContextDeleteClass");
            Idle(() => server.TeachClasses.Count == 0 && !desk.ContextBusy, 9000, "class deleted");
            Assert(server.TeachProjects.Count == 2 && (string?)Project(p2Id)["classId"] == classId && Convert.ToInt32(Project(p2Id)["durationMin"]) == 30 && (string?)Project(p2Id)["background"] == BaseBg, "deleting a class keeps the existing topic snapshot");
            Assert(desk.ContextLastMessage.Contains("已删除所选班级"), "UI reports the class deletion");

            // 5A 生成提交：第一次任务实际提交 25 分钟 + 临时背景（快照），提交后快照失效；课题仍是 30 分钟 + 原课题背景。
            var cur = (TeachingProject)GetField(desk, "current")!;
            var promptBefore = CtxPrompt(desk, cur);
            Assert(promptBefore.Contains("本次为一次性任务快照") && promptBefore.Contains("课时：25 分钟") && promptBefore.Contains("课题背景：本次只讲例题"), "context prompt uses the one-time snapshot before submit");
            Assert(!promptBefore.Contains("课时：30 分钟"), "context prompt does not mix persisted values into the one-time snapshot");
            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes");
            Idle(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingStartDesign" && b.IsEnabled), 12000, "start design button is ready");
            ClickId(desk, "TeachingStartDesign");
            Idle(() => server.JobPosts.Any(j => j.Prompt != null && j.Prompt.Contains("【教学背景与进度")), 12000, "first design job is submitted with the teaching context block");
            var design = server.JobPosts.First(j => j.Prompt != null && j.Prompt.Contains("【教学背景与进度"));
            Assert(design.Mode == "lesson", "design generation uses the original lesson job pipeline");
            var dp = design.Prompt;
            Assert(dp.Contains("【教学背景与进度（来自本地教学档案，仅供本次生成；本次明确要求优先于以下背景）】"), "design prompt carries the teaching context block");
            Assert(dp.Contains("本次为一次性任务快照") && dp.Contains("仅本次生成生效"), "first generation is marked as using the one-time snapshot");
            Assert(dp.Contains("课时：25 分钟") && dp.Contains("课题背景：本次只讲例题"), "first generation submits the temporary 25-minute duration and background");
            Assert(!dp.Contains("课时：30 分钟") && !dp.Contains(BaseBg), "first generation does not submit the persisted topic values");
            Assert(dp.Contains("【课时与课型】25 分钟 · 新授课") && dp.Contains("学情说明：本次只讲例题"), "first generation: the base prompt's lesson-length line and learner note use the same effective 25 minutes / temporary background as the appended block");
            Assert(!dp.Contains("45 分钟") && !dp.Contains("30 分钟") && !dp.Contains("学情说明：" + Learner), "first generation: the whole prompt carries no stale lesson length or original learner note");
            Assert(dp.Contains("本次明确要求优先于已确认的长期偏好与实际授课进度"), "prompt states that the one-time requirement takes precedence");
            Idle(() => !SnapshotPresent() && ((string?)GetField(desk, "contextTaskSnapshotProjectId") ?? "").Length == 0, 9000, "snapshot is consumed after the generation submit");
            var afterMsg = desk.ContextLastMessage;
            Assert(afterMsg.Contains("已用于本次") && afterMsg.Contains("生成并失效"), "UI reports the snapshot was consumed and expired: " + afterMsg);
            Assert(Convert.ToInt32(Project(p2Id)["durationMin"]) == 30, "after the one-time generation the topic keeps its persisted 30-minute duration");
            Assert((string?)Project(p2Id)["background"] == BaseBg, "after the one-time generation the topic keeps its persisted background");
            Assert(server.TeachObs.Count == 1 && server.TeachPrefs.All(x => (string?)x["status"] != "confirmed"), "generation with a snapshot records no extra preference observation and activates no preference");

            // 第二次生成：快照已失效，实际提交恢复为课题的 30 分钟 + 三班背景，且不再带一次性快照说明。
            var jobId = GetField(desk, "runningJobId") as string;
            Assert(!string.IsNullOrEmpty(jobId) && jobId != "starting", "first design job id is tracked: " + jobId);
            server.Complete(jobId!);
            Idle(() => GetField(desk, "runningStage") == null, 15000, "first design job completes");
            Idle(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingDesignRevise" && b.IsEnabled), 10000, "design revise action is available after the first draft completes");
            var firstCount = server.JobPosts.Count(j => j.Prompt != null && j.Prompt.Contains("【教学背景与进度"));
            ClickId(desk, "TeachingDesignRevise");
            Idle(() => server.JobPosts.Count(j => j.Prompt != null && j.Prompt.Contains("【教学背景与进度")) >= firstCount + 1, 12000, "second design job is submitted with the teaching context block");
            var design2 = server.JobPosts.Last(j => j.Prompt != null && j.Prompt.Contains("【教学背景与进度"));
            var dp2 = design2.Prompt;
            Assert(design2.Mode == "lesson", "second generation also uses the lesson job pipeline");
            Assert(dp2.Contains("课时：30 分钟") && dp2.Contains("课题背景：" + BaseBg), "second generation submits the restored persisted 30-minute duration and topic background");
            Assert(!dp2.Contains("一次性任务快照") && !dp2.Contains("本次只讲例题") && !dp2.Contains("课时：25 分钟"), "second generation carries no leftover one-time snapshot");
            Assert(dp2.Contains("【课时与课型】30 分钟 · 新授课") && dp2.Contains("学情说明：" + BaseBg), "second generation: the base prompt's lesson-length line and learner note use the restored 30 minutes / topic background");
            Assert(!dp2.Contains("25 分钟") && !dp2.Contains("本次只讲例题"), "second generation: the whole prompt carries no temporary 25-minute value or temporary background anywhere");
            Assert(dp2.Contains("已确认长期偏好：无") && dp2.Contains("已确认实际授课进度：无"), "second generation states that no preference or progress is confirmed");
            Assert(!dp2.Contains("班级背景："), "deleted class is no longer attached to the generation context");
            Assert(server.TeachObs.Count == 1 && server.TeachPrefs.Count == 2 && server.TeachPrefs.All(x => (string?)x["status"] != "confirmed") && server.TeachTemplates.Count == 0 && server.TeachClasses.Count == 0, "second generation leaves observations, unconfirmed preferences, templates and classes unchanged");
            var finalProject = Project(p2Id);
            Assert(Convert.ToInt32(finalProject["durationMin"]) == 30 && (string?)finalProject["background"] == BaseBg, "persisted topic remained 30 minutes / class background through both generations");
            Console.WriteLine($"      [5A-TEACH] jobs={server.JobPosts.Count} designJobs={firstCount + 1} templates={server.TeachTemplates.Count} classes={server.TeachClasses.Count} projects={server.TeachProjects.Count} obs={server.TeachObs.Count} prefs={server.TeachPrefs.Count} suggestions={server.TeachSuggestions.Count} projectDur={finalProject["durationMin"]}");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
