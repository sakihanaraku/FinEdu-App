using FinEduApp;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Round2Checks;

// 5A/5B/5C：在真实 WPF 备课设计页内驱动「教学背景与进度」浮层。
// 断言：模板与班级冲突预览、偏好建议确认与范围改为班级、实际进度建议确认前不写入、
// 确认后的背景/偏好/进度进入真实生成请求的 prompt；全部请求打到隔离假服务，不联网。
internal static partial class Program
{
    private static void TeachingContextChecks()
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
            ClickButton(desk.NewProjectButton);
            Pump(80);
            Assert(desk.CreatePanel.Visibility == Visibility.Visible, "create form opens");
            desk.NewTopicBox.Text = "一次函数图像";
            desk.NewSubjectBox.Text = "数学";
            desk.NewGradeBox.Text = "八年级";
            desk.NewDurationBox.Text = "45 分钟";
            desk.NewLearnerBox.Text = "通用学情：已学平面直角坐标系，基础较弱";
            InvokePrivate(desk, "CreateConfirmClick", desk, new RoutedEventArgs());
            Pump(200);
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "project created on the design stage");
            Assert(HasId(desk, "TeachingContextOpen"), "教学背景与进度 entry sits in the original workbench header");

            ClickId(desk, "TeachingContextOpen");
            Idle(() => desk.ContextVisible, 4000, "context overlay opens");
            Idle(() => HasId(desk, "TeachingContextApplyTemplate"), 8000, "context overlay loads templates/classes/preferences");
            Assert(server.TeachProjects.Count == 0, "opening the overlay does not write a teaching project before the teacher chooses");

            // ---------- 5A: current topic saved as template
            ClickId(desk, "TeachingContextSaveTemplate");
            Idle(() => server.TeachTemplates.Count == 1 && HasId(desk, "TeachingContextApplyTemplate"), 8000, "template saved and list reloaded");
            var tpl = server.TeachTemplates[0];
            Assert((string?)tpl["background"] == "通用学情：已学平面直角坐标系，基础较弱", "template carries the current topic background");
            Assert((int)tpl["durationMin"]! == 45, "template carries the parsed duration");
            var tplId = (string)tpl["id"]!;

            // ---------- 5B: new class with its own background → binding → template apply must preview conflict first
            Idle(() => HasId(desk, "TeachingContextCreateClass"), 6000, "class editor ready");
            var nameBox = AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextNewClassName");
            nameBox.Text = "三班";
            AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextNewClassGrade").Text = "八年级";
            AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextNewClassYear").Text = "2025";
            AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextNewClassBg").Text = "三班背景：基础较弱，需放慢讲解";
            ClickId(desk, "TeachingContextCreateClass");
            Idle(() => server.TeachClasses.Count == 1 && HasId(desk, "TeachingContextCreateClass"), 8000, "class created and list reloaded");
            var classId = (string)server.TeachClasses[0]["id"]!;

            var clsCombo = AllVisual<ComboBox>(desk).First(c => AutomationProperties.GetAutomationId(c) == "TeachingContextClassCombo");
            Idle(() => clsCombo.Items.Count == 2, 8000, "class combo lists the new class");
            clsCombo.SelectedIndex = 1;
            ClickId(desk, "TeachingContextBindClass");
            Idle(() => server.TeachProjects.Count == 1 && (string?)server.TeachProjects[0]["classId"] == classId && HasId(desk, "TeachingContextApplyTemplate"), 10000, "class bound to a new teaching project for this topic");
            Assert(server.R2Log.Contains("PATCH /round2/teaching/projects/" + server.TeachProjects[0]["id"]), "binding a class PATCHes the bound teaching project");

            // template apply with the differing class background → preview, nothing written yet
            ClickId(desk, "TeachingContextApplyTemplate");
            Idle(() => HasId(desk, "TeachingContextConfirmMerge"), 8000, "class-merge preview shown before applying");
            Assert(server.TeachProjects.Count == 1, "conflict preview happens before writing a new project");
            var previewText = VisualText(desk);
            Assert(previewText.Contains("确认冲突") && previewText.Contains("三班背景"), "preview explains the background conflict and offers confirm");
            Assert(previewText.Contains("background：通用学情：已学平面直角坐标系，基础较… → 三班背景：基础较弱，需放慢讲解（班级资料）"), "preview lists the conflicting field from classMergePreview.conflicts in the same direction as the real backend");
            ClickId(desk, "TeachingContextConfirmMerge");
            Idle(() => server.TeachProjects.Count == 2 && desk.ContextRound2Id.Length > 0 && desk.ContextRound2Id != (string?)server.TeachProjects[0]["id"], 10000, "confirmed template applied to this topic only");
            var proj = server.TeachProjects.Last();
            Assert((string?)proj["templateId"] == tplId && (string?)proj["classId"] == classId, "applied project references the template and the bound class");
            Assert((string?)proj["background"] == "三班背景：基础较弱，需放慢讲解", "confirmed conflict uses the class background for this topic");
            Assert((string?)server.TeachTemplates[0]["background"] == "通用学情：已学平面直角坐标系，基础较弱", "applying never rewrites the template");

            // ---------- 5B: explicit long-term expression → suggestion only; confirm to class scope
            Idle(() => HasId(desk, "TeachingContextObserve"), 8000, "preferences section ready");
            var valBox = AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextObserveValue");
            valBox.Text = "以后每节课小结都联系生活实际";
            ClickId(desk, "TeachingContextObserve");
            Idle(() => server.TeachPrefs.Count == 1, 8000, "observation recorded and suggestion created");
            Assert((string?)server.TeachPrefs[0]["status"] == "suggested", "unconfirmed suggestion is not active");
            Assert(server.R2Log.Any(l => l == "POST /round2/teaching/preferences/observations"), "observation is sent to the service");
            Assert(server.R2Log.Any(l => l == "POST /round2/teaching/preferences/interpret"), "natural-language long-term expression goes through the service interpretation");
            Idle(() => HasId(desk, "TeachingContextConfirmPrefClass"), 8000, "suggestion row with confirm buttons rendered");

            var cur = (TeachingProject)GetField(desk, "current")!;
            var t1 = (Task<string>)InvokePrivate(desk, "BuildContextPromptAsync", cur, CancellationToken.None)!;
            Idle(() => t1.IsCompleted, 8000, "context prompt built before confirmation");
            var before = t1.Result;
            Assert(before.Contains("三班背景：基础较弱") && before.Contains("已确认实际授课进度：无"), "prompt before confirmation carries the confirmed class background and no progress");
            Assert(!before.Contains("以后每节课小结都联系生活实际"), "unconfirmed preference is excluded from the generation prompt");

            ClickId(desk, "TeachingContextConfirmPrefClass");
            Idle(() => (string?)server.TeachPrefs[0]["status"] == "confirmed" && (string?)server.TeachPrefs[0]["scope"] == "class" && HasId(desk, "TeachingContextSuggestProgress"), 10000, "preference confirmed to the class scope and reloaded");
            Assert((string?)server.TeachPrefs[0]["scopeValue"] == classId, "confirmed scope is the bound class");

            // ---------- 5C: progress suggestion → edit → confirm; nothing written before confirm
            Idle(() => HasId(desk, "TeachingContextProgressInput"), 8000, "progress editor ready");
            var progBox = AllVisual<TextBox>(desk).First(t => AutomationProperties.GetAutomationId(t) == "TeachingContextProgressInput");
            progBox.Text = "今天讲完了一次函数图像，一次函数性质还没讲，下次再讲";
            ClickId(desk, "TeachingContextSuggestProgress");
            Idle(() => server.TeachSuggestions.Count == 1 && HasId(desk, "TeachingContextConfirmProgress"), 10000, "progress suggestion shown for confirmation");
            Assert(!server.TeachProgress.ContainsKey(classId) || server.TeachProgress[classId].Count == 0, "suggestion never writes progress before confirmation");
            // 5C：进度建议来自应用原 AI 任务链路（/jobs），并且只发送本次必要的授权内容。
            var progJob = server.JobPosts.Count > 0 ? server.JobPosts[^1] : default;
            Assert(progJob.Prompt != null && progJob.Mode == "lesson" && progJob.Prompt.Contains("教学进度提取") && progJob.Prompt.Contains("今天讲完了一次函数图像") && progJob.Prompt.Contains("一次函数性质还没讲"), "progress is extracted by the AI job pipeline from the natural description");
            Assert(progJob.Prompt!.Contains("done|partial|pending"), "extraction prompt uses a structured JSON contract instead of a manual equals format");
            Assert(progJob.Prompt!.Contains("班级：") && progJob.Prompt.Contains("学科：数学") && progJob.Prompt.Contains("当前已确认进度：无"), "extraction prompt carries only the necessary class/subject/confirmed-progress fields");
            Assert(!progJob.Prompt!.Contains("以后每节课小结都联系生活实际") && !progJob.Prompt.Contains("三班背景：基础较弱") && !progJob.Prompt.Contains("通用学情"), "extraction does not send background, preferences or unrelated fields");
            Assert(server.R2Log.All(l => l != "POST /round2/teaching/progress/interpret"), "AI extraction does not fall back to local rules when the model answers");
            Assert(!progBox.Text.Contains('='), "teacher does not have to type an equals format");
            Assert(server.R2Log.Any(l => l == "POST /round2/teaching/progress/suggestions"), "suggestion request sent to the service");
            var states = AllVisual<ComboBox>(desk).Where(c => AutomationProperties.GetAutomationId(c) == "TeachingContextSuggestionState").ToList();
            Assert(states.Count == 2, $"suggestion editor lists two editable items: {states.Count}");
            states[0].SelectedIndex = 1; // 部分完成
            Pump(60);
            ClickId(desk, "TeachingContextConfirmProgress");
            Idle(() => server.TeachProgress.TryGetValue(classId, out var done) && done.Count == 2, 10000, "confirmed progress saved for the class");
            var saved = server.TeachProgress[classId];
            Assert(saved.Any(x => (string?)x["topic"] == "一次函数图像" && (string?)x["state"] == "partial")
                && saved.Any(x => (string?)x["topic"] == "一次函数性质" && (string?)x["state"] == "pending"), "edited state is saved on confirm");
            Assert((string?)server.TeachSuggestions[0]["status"] == "confirmed", "suggestion marked confirmed");
            Assert(server.R2Log.Any(l => l.StartsWith("PATCH /round2/teaching/progress/suggestions/", StringComparison.Ordinal)), "edited suggestion is PATCHed before confirm");
            Assert(server.R2Log.Contains("POST /round2/teaching/progress/suggestions/" + server.TeachSuggestions[0]["id"] + "/confirm"), "confirm request sent to the service");
            Idle(() => HasId(desk, "TeachingContextSuggestProgress") && !HasId(desk, "TeachingContextConfirmProgress"), 10000, "context reloaded after progress confirm");

            // ---------- confirmed context reaches the generation prompt
            var t2 = (Task<string>)InvokePrivate(desk, "BuildContextPromptAsync", cur, CancellationToken.None)!;
            Idle(() => t2.IsCompleted, 8000, "context prompt built after confirmation");
            var prompt = t2.Result;
            Assert(prompt.Contains("以后每节课小结都联系生活实际"), $"confirmed preference reaches the prompt: {prompt}");
            Assert(prompt.Contains("一次函数图像（部分完成）") && prompt.Contains("一次函数性质（待讲）"), $"confirmed progress reaches the prompt: {prompt}");
            Assert(prompt.Contains("三班背景：基础较弱"), "class background reaches the prompt");
            Assert(prompt.Contains("本次明确要求优先"), "prompt states priority: current request first");
            Assert(!prompt.Contains("一次函数性质（已完成）"), "unconfirmed states are not invented");

            ClickId(desk, "TeachingContextClose");
            Idle(() => !desk.ContextVisible, 4000, "context overlay closes back to the topic");
            Assert(desk.ProjectPanel.Visibility == Visibility.Visible, "closing the overlay returns to the original workbench");

            // Real generation request: the design job prompt must carry the confirmed context.
            Idle(() => AllVisual<Button>(desk).Any(b => AutomationProperties.GetAutomationId(b) == "TeachingStartDesign" && b.IsEnabled), 12000, "design start enabled once model discovery finishes");
            ClickId(desk, "TeachingStartDesign");
            Idle(() => server.JobPosts.Count == 2, 10000, "design job posted");
            var jobPrompt = server.JobPosts[1].Prompt;
            Assert(jobPrompt.Contains("一次函数图像") && jobPrompt.Contains("以后每节课小结都联系生活实际") && jobPrompt.Contains("一次函数图像（部分完成）"),
                $"design job prompt carries confirmed context: {jobPrompt}");
            Assert(jobPrompt.Contains("本次明确要求优先") && jobPrompt.Contains("三班背景：基础较弱"), "design job prompt carries the priority rule and class background");

            Console.WriteLine($"      [5A-C] templates={server.TeachTemplates.Count} classes={server.TeachClasses.Count} prefs={server.TeachPrefs.Count} projects={server.TeachProjects.Count} suggestions={server.TeachSuggestions.Count} progress={(server.TeachProgress.TryGetValue(classId, out var pv) ? pv.Count : 0)}");
        }
        finally
        {
            DisposeShell(main);
        }
    }
}
