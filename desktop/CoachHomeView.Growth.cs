using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace FinEduApp;

// 第二轮第 9 阶段：今日学习页内的“个人成长反馈”与知识图谱双视图。
// 9A：只引用真实第 8 阶段证据（不重算能力、不写整理本/自评）；跳过验证与忽略提醒只写成长偏好。
// 9B：个人成长地图默认、只显示有真实学习记录的知识点；局部拓展只读本地建议；纠错走预览→确认。
// 一切 GET/预览/确认都不调用模型；只有学生主动点“去验证/开始学习”经 AskRequested 预填问题后才走原教练入口。
public partial class CoachHomeView
{
    private JsonElement _growthFeedback;
    private JsonElement _growthMap;
    private JsonElement _growthNode;
    private string _growthNodeId = "";
    private string _growthView = "personal";
    private string _growthSubject = "";
    private string _growthQuery = "";
    private string _growthNotice = "";
    private string _growthMapNotice = "";
    private bool _growthBusy;
    private bool _growthRemindersCollapsed;
    private string _growthExpanded = "";
    private bool _growthNodeLoading;
    private string _growthNodeLoadError = "";

    // 纠错（归类修正 / 移除这条误收记录）预览与确认状态
    private JsonElement _growthPreview;
    private string _growthPreviewKind = "";
    private string _growthPreviewEventId = "";
    private string _growthPreviewSubject = "";
    private string _growthPreviewTopic = "";
    private string _growthPreviewVersion = "";
    private string _growthPreviewError = "";
    private string _growthMoveEventId = "";
    private string _growthMoveSubject = "";
    private string _growthMoveTopic = "";

    /// <summary>回到原对话：参数为 studio 会话标识与该轮次标识（来自真实证据的稳定来源）。</summary>
    public event Action<string, string>? OpenConversationRequested;

    private void ResetGrowthState()
    {
        _growthFeedback = default;
        _growthMap = default;
        _growthNode = default;
        _growthNodeId = "";
        _growthView = "personal";
        _growthSubject = "";
        _growthQuery = "";
        _growthNotice = "";
        _growthMapNotice = "";
        _growthBusy = false;
        _growthRemindersCollapsed = false;
        _growthExpanded = "";
        _growthNodeLoading = false;
        _growthNodeLoadError = "";
        _growthPreview = default;
        _growthPreviewKind = "";
        _growthPreviewEventId = "";
        _growthPreviewSubject = "";
        _growthPreviewTopic = "";
        _growthPreviewVersion = "";
        _growthPreviewError = "";
        _growthMoveEventId = "";
        _growthMoveSubject = "";
        _growthMoveTopic = "";
        if (GrowthSummary == null) return;
        GrowthSummary.Text = "";
        GrowthNotice.Text = "";
        GrowthNotice.Visibility = Visibility.Collapsed;
        GrowthBody.Children.Clear();
        GrowthMapSummary.Text = "";
        GrowthMapNotice.Text = "";
        GrowthMapNotice.Visibility = Visibility.Collapsed;
        GrowthMapSubjects.Children.Clear();
        GrowthNodeList.Children.Clear();
        GrowthNodeDetail.Children.Clear();
        GrowthCorrectionPanel.Children.Clear();
        if (GrowthQueryBox.Text.Length > 0) GrowthQueryBox.Text = "";
        RenderGrowthViews();
    }

    // ---------------------------------------------------------------- loading

    private async Task LoadGrowthAsync(int version, bool quiet = false)
    {
        if (service is not { } backend || !Current || closed == null) return;
        var ct = closed.Token;
        try
        {
            var feedbackTask = backend.Round2Request(HttpMethod.Get, "round2/growth/feedback", null, ct);
            var mapTask = backend.Round2Request(HttpMethod.Get, "round2/growth/map", null, ct);
            await Task.WhenAll(feedbackTask, mapTask);
            if (version != loadVersion || !Current || ct.IsCancellationRequested) return;
            _growthFeedback = feedbackTask.Result;
            _growthMap = mapTask.Result;
            if (_growthNodeId.Length > 0)
            {
                bool stillThere = false;
                foreach (var n in GrArray(_growthMap, "nodes"))
                    if (EvStr(n, "id") == _growthNodeId) { stillThere = true; break; }
                if (stillThere)
                {
                    await LoadGrowthNodeAsync(_growthNodeId, version);
                    if (version != loadVersion || !Current || ct.IsCancellationRequested) return;
                }
                else
                {
                    _growthNodeId = "";
                    _growthNode = default;
                    _growthNodeLoading = false;
                    _growthNodeLoadError = "";
                    _growthExpanded = "";
                    _growthPreviewKind = "";
                }
            }
            RenderGrowth();
            RenderGrowthViews();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { }
        catch (Exception ex)
        {
            if (version != loadVersion || !Current) return;
            if (quiet)
            {
                _growthMapNotice = ex is ServiceError ? ex.Message : "刷新失败，请稍后点“刷新”重试。";
                RenderGrowthViews();
            }
            else
            {
                GrowthSummary.Text = "个人成长反馈暂时无法读取，稍后点“刷新”重试。";
                GrowthBody.Children.Clear();
                GrowthMapSummary.Text = "个人成长地图暂时无法读取，稍后点“刷新”重试。";
                GrowthNodeList.Children.Clear();
            }
        }
    }

    private async Task LoadGrowthNodeAsync(string id, int version)
    {
        if (service is not { } backend || !Current) return;
        var ct = closed?.Token ?? CancellationToken.None;
        _growthNodeLoading = true;
        _growthNodeLoadError = "";
        RenderGrowthNodeDetail();
        try
        {
            var detail = await backend.Round2Request(HttpMethod.Get,
                "round2/growth/map/nodes/" + Uri.EscapeDataString(id), null, ct);
            if (!Current || version != loadVersion || ct.IsCancellationRequested || _growthNodeId != id) return;
            _growthNode = detail;
            _growthNodeLoading = false;
            RenderGrowthNodeDetail();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!Current || version != loadVersion || _growthNodeId != id) return;
            _growthNode = default;
            _growthNodeLoading = false;
            _growthNodeLoadError = ex is ServiceError ? ex.Message : "无法读取这个知识点的记录，请稍后重试。";
            RenderGrowthNodeDetail();
        }
    }

    private Task ReloadGrowthAsync()
    {
        if (!Current || service == null) return Task.CompletedTask;
        return LoadGrowthAsync(loadVersion, quiet: true);
    }

    // ---------------------------------------------------------------- JSON helpers

    private static List<JsonElement> GrArray(JsonElement e, string name)
    {
        var list = new List<JsonElement>();
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var item in arr.EnumerateArray()) list.Add(item);
        return list;
    }

    private static int EvInt(JsonElement e, string name)
    {
        if (!EvProp(e, name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        return 0;
    }

    private StackPanel GrowthBlock(string title, string hint)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 2) };
        panel.Children.Add(Txt(title, 13.5, InkBrush, semibold: true));
        panel.Children.Add(Txt(hint, 12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 4)));
        return panel;
    }

    // ---------------------------------------------------------------- 9A: feedback rendering

    private void RenderGrowth()
    {
        if (GrowthBody == null || GrowthSummary == null) return;
        GrowthBody.Children.Clear();
        if (_growthFeedback.ValueKind != JsonValueKind.Object) return;
        GrowthNotice.Text = _growthNotice;
        GrowthNotice.Visibility = _growthNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        JsonElement counts = default;
        if (EvProp(_growthFeedback, "counts", out var c)) counts = c;
        var parts = new List<string>
        {
            $"真实作答 {EvText(counts, "answers")} 次",
            $"有效讨论 {EvText(counts, "discussions")} 次",
            $"自评 {EvText(counts, "selfReports")} 条",
        };
        string corrected = EvText(counts, "corrected");
        if (corrected.Length > 0 && corrected != "0") parts.Add($"已更正 {corrected} 条");
        parts.Add($"浏览/简介 {EvText(counts, "views")} 条（不计入能力）");
        if (EvProp(_growthFeedback, "withdrawn", out var wd) && EvInt(wd, "count") > 0)
            parts.Add($"来源已撤下 {EvInt(wd, "count")} 条（无法回看）");
        GrowthSummary.Text = string.Join(" · ", parts);
        string note = EvStr(_growthFeedback, "note");
        if (note.Length > 0) GrowthSummary.Text += "\n" + note;

        // 1) 这次有哪些变化
        var secChanges = GrowthBlock("这次有哪些变化",
            "只比较同一来源/题型、同难度、提示条件一致的未更正作答；没有足够可比样本就不判断变化。");
        var changes = GrArray(_growthFeedback, "changes");
        if (changes.Count == 0)
        {
            secChanges.Children.Add(Txt("暂时没有足够可比较的记录来判断变化。", 13, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 2)));
            var insuff = GrArray(_growthFeedback, "insufficient");
            int shownInsuff = 0;
            foreach (var item in insuff)
            {
                if (shownInsuff >= 4) break;
                shownInsuff++;
                secChanges.Children.Add(Txt($"· {EvStr(item, "subject")} · {EvStr(item, "topic")}：{EvStr(item, "reason")}",
                    12.5, MutedBrush, wrap: true, margin: new Thickness(4, 0, 0, 2)));
            }
            if (shownInsuff == 0)
                secChanges.Children.Add(Txt("先积累几次真实作答，或继续向学习教练提问；有依据后再看变化。",
                    12.5, MutedBrush, wrap: true, margin: new Thickness(4, 0, 0, 2)));
        }
        else
        {
            int ci = 0;
            foreach (var ch in changes)
            {
                if (ci >= 4) break;
                var card = RowCard();
                var stack = new StackPanel();
                stack.Children.Add(Txt($"{EvStr(ch, "subject")} · {EvStr(ch, "topic")} — {EvStr(ch, "label")}",
                    13, InkBrush, semibold: true, wrap: true));
                stack.Children.Add(Txt(EvStr(ch, "note"), 13, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 2)));
                if (EvProp(ch, "basis", out var basis))
                {
                    stack.Children.Add(Txt(
                        $"比较依据：来源 {EvStr(basis, "source")} · 题型 {EvStr(basis, "questionType")} · 难度 {EvStr(basis, "difficulty")} · " +
                        $"前 {EvText(basis, "sampleBefore")} 次（提示：{EvStr(basis, "hintBefore")}） → 后 {EvText(basis, "sampleAfter")} 次（提示：{EvStr(basis, "hintAfter")}）",
                        12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
                }
                string scope = EvStr(ch, "scope");
                if (scope.Length > 0)
                    stack.Children.Add(Txt(scope, 12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
                card.Child = stack;
                secChanges.Children.Add(card);
                ci++;
            }
        }
        GrowthBody.Children.Add(secChanges);

        // 2) 还卡在哪里
        var secStuck = GrowthBlock("还卡在哪里",
            "只陈述具体作答或讨论事实；一次做错不等于能力退步，缺记录也不推断你不会。");
        var stuck = GrArray(_growthFeedback, "stuck");
        if (stuck.Count == 0)
        {
            secStuck.Children.Add(Txt("目前没有需要特别关注的困难记录。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        else
        {
            int si = 0;
            foreach (var item in stuck)
            {
                if (si >= 5) break;
                si++;
                var box = new StackPanel { Margin = new Thickness(4, 3, 0, 3) };
                box.Children.Add(Txt("· " + EvStr(item, "text"), 12.5, InkBrush, wrap: true));
                string sNote = EvStr(item, "note");
                if (sNote.Length > 0)
                    box.Children.Add(Txt(sNote, 12, MutedBrush, wrap: true, margin: new Thickness(10, 0, 0, 0)));
                secStuck.Children.Add(box);
            }
        }
        // 仅有讨论/自评的已接触知识点：明确说明还不能判断掌握
        var touched = new List<string>();
        foreach (var t in GrArray(_growthFeedback, "topics"))
        {
            if (touched.Count >= 4) break;
            int ans = EvInt(t, "answers");
            int disc = EvInt(t, "discussions");
            int self = EvInt(t, "selfReports");
            if (ans == 0 && (disc > 0 || self > 0))
                touched.Add($"{EvStr(t, "topic")}（{disc} 次讨论、{self} 条自评，暂无作答证据）");
        }
        if (touched.Count > 0)
            secStuck.Children.Add(Txt("已接触但还不能判断掌握：" + string.Join("、", touched) + "。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 4, 0, 2)));
        // 自评与实际作答有差异时只温和说明事实与依据，绝不改写自评/整理本/档案。
        foreach (var gap in GrArray(_growthFeedback, "selfReportGaps"))
        {
            var gapBox = new Border
            {
                Background = AmberBrush,
                BorderBrush = LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 4, 0, 2),
                Child = Txt(EvStr(gap, "text"), 12.5, AmberInk, wrap: true),
            };
            secStuck.Children.Add(gapBox);
        }
        GrowthBody.Children.Add(secStuck);

        // 3) 可以试什么（验证自愿、可跳过）
        var secNext = GrowthBlock("可以试什么",
            "建议只是下一步可选做法；验证是自愿的，可以跳过，不会记为负面能力证据。");
        var steps = GrArray(_growthFeedback, "nextSteps");
        bool skipped = EvFlag(_growthFeedback, "skippedVerification");
        if (steps.Count == 0)
        {
            secNext.Children.Add(Txt("现在没有额外的验证建议；按自己的节奏继续今日任务或向教练提问即可。",
                12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        int ni = 0;
        foreach (var step in steps)
        {
            if (ni >= 4) break;
            ni++;
            string topic = EvStr(step, "topic");
            string kind = EvStr(step, "kind");
            string prompt = EvStr(step, "startPrompt");
            var box = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            box.Children.Add(Txt("· " + EvStr(step, "text"), 12.5, InkBrush, wrap: true));
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 4, 0, 0) };
            string label = kind == "verify" ? "去验证（可自愿）" : kind == "continue" ? "再试一题" : "开始学习";
            var go = Btn(label, "SecondaryCompact", () => AskRequested?.Invoke(prompt), "GrowthStep_" + ni);
            go.FontSize = 12;
            go.Margin = new Thickness(0, 0, 8, 4);
            go.IsEnabled = prompt.Length > 0;
            AutomationProperties.SetName(go, $"{label}：{topic}");
            actions.Children.Add(go);
            if (kind == "verify" && EvFlag(step, "skippable"))
            {
                var skip = Btn("跳过这次验证", "SecondaryCompact", () => _ = SkipGrowthVerificationAsync(true), "GrowthSkipVerify_" + ni);
                skip.FontSize = 12;
                skip.Margin = new Thickness(0, 0, 8, 4);
                skip.IsEnabled = !skipped;
                actions.Children.Add(skip);
            }
            box.Children.Add(actions);
            secNext.Children.Add(box);
        }
        if (skipped)
        {
            secNext.Children.Add(Txt("已跳过验证：只记住你的选择，不写负面能力证据，不改自评或整理本，可以继续原任务。",
                12.5, TealBrush, wrap: true, margin: new Thickness(2, 4, 0, 0)));
            var unskip = Btn("恢复验证邀请", "SecondaryCompact", () => _ = SkipGrowthVerificationAsync(false), "GrowthUnskipVerify");
            unskip.FontSize = 12;
            unskip.Margin = new Thickness(0, 4, 0, 0);
            secNext.Children.Add(unskip);
        }
        GrowthBody.Children.Add(secNext);

        // 4) 学习提醒（忽略单条 / 停止全部 / 恢复）
        var secRemind = GrowthBlock("学习提醒",
            "显示提醒时复用已有事实；同一证据不重复打扰。开始新任务或出现新记录后旧提醒收起。");
        bool stopped = EvFlag(_growthFeedback, "remindersStopped");
        var reminders = GrArray(_growthFeedback, "reminders");
        if (_growthRemindersCollapsed)
        {
            secRemind.Children.Add(Txt("已开始新的学习任务，之前的提醒已收起。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        else if (stopped)
        {
            secRemind.Children.Add(Txt("已停止全部提醒。你的学习记录和任务不受影响，可随时恢复。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        else if (reminders.Count == 0)
        {
            secRemind.Children.Add(Txt("现在没有需要提醒的事项。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        else
        {
            int ri = 0;
            foreach (var r in reminders)
            {
                if (ri >= 5) break;
                ri++;
                var row = new Grid { Margin = new Thickness(4, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text = Txt(EvStr(r, "text"), 12.5, InkBrush, wrap: true, margin: new Thickness(0, 0, 8, 0));
                row.Children.Add(text);
                string key = EvStr(r, "key");
                var dismiss = Btn("忽略这条", "SecondaryCompact", () => _ = DismissGrowthReminderAsync(key), "GrowthDismissReminder_" + ri);
                dismiss.FontSize = 11.5;
                dismiss.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(dismiss, 1);
                row.Children.Add(dismiss);
                secRemind.Children.Add(row);
            }
        }
        var remindActions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        if (stopped)
        {
            var resume = Btn("恢复提醒", "SecondaryCompact", () => _ = StopGrowthRemindersAsync(false), "GrowthResumeReminders");
            resume.FontSize = 12;
            remindActions.Children.Add(resume);
        }
        else
        {
            var stop = Btn("不再提醒", "SecondaryCompact", () => _ = StopGrowthRemindersAsync(true), "GrowthStopReminders");
            stop.FontSize = 12;
            remindActions.Children.Add(stop);
        }
        secRemind.Children.Add(remindActions);
        GrowthBody.Children.Add(secRemind);

        // 5) 自评、任务完成度与既有档案（分开陈述，不互相替代）
        var secCards = GrowthBlock("自评、任务完成度与既有档案",
            "这些记录分开呈现；不会用连续天数、任务完成或自评替代逐题作答证据，也不会改写它们。");
        foreach (var card in GrArray(_growthFeedback, "cards"))
        {
            string key = EvStr(card, "key");
            if (key is "verification" or "reminders") continue;
            var box = new Border
            {
                Background = RowBrush,
                BorderBrush = LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 7),
                Margin = new Thickness(0, 0, 0, 5),
            };
            var stack = new StackPanel();
            stack.Children.Add(Txt($"{EvStr(card, "title")}：{EvStr(card, "value")}", 12.5, InkBrush, semibold: true, wrap: true));
            string cardNote = EvStr(card, "note");
            if (cardNote.Length > 0)
                stack.Children.Add(Txt(cardNote, 12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
            box.Child = stack;
            secCards.Children.Add(box);
        }
        GrowthBody.Children.Add(secCards);

        // 6) 展开查看具体作答记录与依据
        var secBasis = GrowthBlock("展开查看作答记录与依据",
            "逐条列出题目、日期、来源、结果、是否使用提示、难度与更正值；只读，不写记录。");
        var topics = new List<JsonElement>();
        foreach (var t in GrArray(_growthFeedback, "topics"))
            if (GrArray(t, "observations").Count > 0 || GrArray(t, "discussionsDetail").Count > 0) topics.Add(t);
        if (topics.Count == 0)
        {
            secBasis.Children.Add(Txt("还没有可展开的作答或讨论记录。", 12.5, MutedBrush, wrap: true, margin: new Thickness(4, 2, 0, 2)));
        }
        else
        {
            int ti = 0;
            foreach (var t in topics)
            {
                if (ti >= 6) break;
                ti++;
                var obs = GrArray(t, "observations");
                var discs = GrArray(t, "discussionsDetail");
                int total = obs.Count + discs.Count;
                var exp = new Expander
                {
                    Header = $"{EvStr(t, "subject")} · {EvStr(t, "topic")}（{total} 条记录）",
                    IsExpanded = false,
                    Margin = new Thickness(0, 4, 0, 4),
                    FontSize = 12.5,
                    Foreground = InkBrush,
                };
                AutomationProperties.SetAutomationId(exp, "GrowthBasis_" + ti);
                var content = new StackPanel { Margin = new Thickness(0, 6, 0, 2) };
                string reason = EvStr(t, "reason");
                if (reason.Length > 0)
                    content.Children.Add(Txt("说明：" + reason, 12, MutedBrush, wrap: true, margin: new Thickness(0, 0, 0, 4)));
                foreach (var o in obs)
                    RenderGrowthObservation(content, o);
                foreach (var o in discs)
                    RenderGrowthObservation(content, o);
                exp.Content = content;
                secBasis.Children.Add(exp);
            }
        }
        GrowthBody.Children.Add(secBasis);
    }

    /// <summary>Display a failed exact-conversation jump while staying on the growth page.</summary>
    internal void ShowGrowthNotice(string message)
    {
        if (GrowthNotice == null) return;
        _growthNotice = message ?? "";
        GrowthNotice.Text = _growthNotice;
        GrowthNotice.Visibility = _growthNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_growthNotice.Length > 0) GrowthNotice.BringIntoView();
    }

    private void RenderGrowthObservation(StackPanel content, JsonElement o)
    {
        bool isDiscussion = EvStr(o, "evidenceKind") == "discussion";
        string head = $"{EvStr(o, "date")} · {EvStr(o, "sourceLabel")} · {EvStr(o, "outcomeLabel")}";
        if (!isDiscussion)
            head += $" · 难度：{EvStr(o, "difficultyLabel")} · {EvStr(o, "hintLabel")}";
        else
            head += " · 只记接触，不计分";
        var box = new StackPanel { Margin = new Thickness(0, 3, 0, 5) };
        box.Children.Add(Txt(head, 12.5, InkBrush, semibold: true, wrap: true));
        string question = EvStr(o, "question");
        if (question.Length > 0)
            box.Children.Add(Txt("题目 / 讨论：" + question, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        string answer = EvStr(o, "answer");
        if (answer.Length > 0)
            box.Children.Add(Txt("作答：" + answer, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        if (!isDiscussion)
            box.Children.Add(Txt($"提示使用：{EvStr(o, "hintLabel")}（{EvStr(o, "sourceLabel")}，题型：{(EvStr(o, "questionType").Length > 0 ? EvStr(o, "questionType") : "未记录")}）",
                12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        if (EvFlag(o, "corrected"))
        {
            string cnote = EvStr(o, "correctedNote");
            box.Children.Add(Txt($"已更正：原判 {EvOutcomeLabel(EvStr(o, "originalOutcome"))} → {EvStr(o, "outcomeLabel")}" +
                (cnote.Length > 0 ? "；" + cnote : ""), 12, TealBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        }
        content.Children.Add(new Border
        {
            Background = Brushes.White,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 6, 9, 7),
            Margin = new Thickness(0, 0, 0, 4),
            Child = box,
        });
    }

    // ---------------------------------------------------------------- 9A: preference actions

    private async Task SkipGrowthVerificationAsync(bool skip)
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        _growthBusy = true;
        try
        {
            var result = await backend.Round2Request(HttpMethod.Post, "round2/growth/verification/skip",
                new Dictionary<string, object?> { ["skip"] = skip }, Token);
            if (!Current) return;
            _growthNotice = skip
                ? "已跳过这次验证：只记住你的选择，不写负面能力证据，不改自评或整理本，可以继续原任务。"
                : "已恢复验证邀请：你可以随时自愿验证，也可以再次跳过。";
            await ReloadGrowthAsync();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _growthNotice = ex is ServiceError ? ex.Message : "暂时无法保存跳过验证的选择，请稍后重试。";
            RenderGrowth();
        }
        finally { _growthBusy = false; }
    }

    private async Task DismissGrowthReminderAsync(string key)
    {
        if (_growthBusy || !Current || service is not { } backend || key.Length == 0) return;
        _growthBusy = true;
        try
        {
            await backend.Round2Request(HttpMethod.Post, "round2/growth/reminders/stop",
                new Dictionary<string, object?> { ["reminderKey"] = key }, Token);
            if (!Current) return;
            _growthNotice = "已忽略这条提醒：同一证据不会反复出现，没有改动任何证据、任务或自评。";
            await ReloadGrowthAsync();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _growthNotice = ex is ServiceError ? ex.Message : "暂时无法忽略这条提醒，请稍后重试。";
            RenderGrowth();
        }
        finally { _growthBusy = false; }
    }

    private async Task StopGrowthRemindersAsync(bool stop)
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        _growthBusy = true;
        try
        {
            await backend.Round2Request(HttpMethod.Post, "round2/growth/reminders/stop",
                new Dictionary<string, object?> { ["stop"] = stop }, Token);
            if (!Current) return;
            _growthNotice = stop
                ? "已停止全部提醒：没有改动证据、任务或自评，可随时恢复。"
                : "已恢复提醒：会继续按已有事实提醒，同一证据不会反复打扰。";
            await ReloadGrowthAsync();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _growthNotice = ex is ServiceError ? ex.Message : "暂时无法保存提醒设置，请稍后重试。";
            RenderGrowth();
        }
        finally { _growthBusy = false; }
    }

    /// <summary>开始新的学习任务后，把旧的验证/复习提醒收起；不删除数据，不写偏好。</summary>
    private void CollapseGrowthRemindersForNewTask()
    {
        if (_growthFeedback.ValueKind != JsonValueKind.Object) return;
        _growthRemindersCollapsed = true;
        if (GrowthBody != null && IsVisible) RenderGrowth();
    }

    // ---------------------------------------------------------------- 9B: graph view switching

    private void GraphViewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string view } || !Current) return;
        if (view is not ("personal" or "subject")) return;
        _growthView = view;
        RenderGrowthViews();
        if (view == "subject") RenderGraph();
    }

    private void RenderGrowthViews()
    {
        if (GrowthViewPersonalButton == null || PersonalGraphPanel == null || SubjectGraphPanel == null) return;
        bool personal = _growthView != "subject";
        PersonalGraphPanel.Visibility = personal ? Visibility.Visible : Visibility.Collapsed;
        SubjectGraphPanel.Visibility = personal ? Visibility.Collapsed : Visibility.Visible;
        StyleGrowthToggle(GrowthViewPersonalButton, personal);
        StyleGrowthToggle(GrowthViewSubjectButton, !personal);
        if (personal)
        {
            RenderPersonalMap();
            RenderGrowthNodeDetail();
            RenderGrowthCorrectionPanel();
        }
    }

    private void StyleGrowthToggle(Button button, bool active)
    {
        button.Background = active ? ChipBrush : Brushes.White;
        button.Foreground = active ? TealBrush : InkBrush;
        button.BorderBrush = active ? TealBrush : LineBrush;
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        AutomationProperties.SetHelpText(button, active ? "当前视图" : "切换视图");
    }

    // ---------------------------------------------------------------- 9B: personal map

    private void GrowthQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (GrowthQueryBox == null) return;
        _growthQuery = GrowthQueryBox.Text.Trim();
        if (!Current) return;
        if (_growthMap.ValueKind != JsonValueKind.Object) return;
        RenderPersonalMap();
    }

    private void GrowthClearQueryClick(object sender, RoutedEventArgs e)
    {
        if (!Current) return;
        if (GrowthQueryBox.Text.Length > 0) GrowthQueryBox.Text = "";
        else { _growthQuery = ""; RenderPersonalMap(); }
    }

    private string GrowthFilterSummary()
    {
        if (_growthMap.ValueKind != JsonValueKind.Object) return "";
        int allTotal = EvInt(_growthMap, "allTotal");
        int total = EvInt(_growthMap, "total");
        var text = new StringBuilder();
        text.Append($"共 {allTotal} 个有效接触点（只显示有真实学习记录的知识点；浏览简介、查看建议不会入图）。");
        if (_growthSubject.Length > 0 || _growthQuery.Length > 0)
        {
            int shown = CountFilteredGrowthNodes();
            text.Append($" 当前筛选显示 {shown} 个。");
        }
        if (EvProp(_growthMap, "withdrawn", out var wd) && EvProp(wd, "note", out var wn) && wn.ValueKind == JsonValueKind.String)
        {
            string wnote = wn.GetString() ?? "";
            if (wnote.Length > 0) text.Append(" " + wnote);
        }
        int removedCount = EvInt(_growthMap, "removedCount");
        if (removedCount <= 0) removedCount = EvInt(_growthMap, "allRemoved");
        if (removedCount > 0)
            text.Append($" 已手动移除/纠错排除 {removedCount} 条，重建地图不会让同一证据复活。");
        if (EvProp(_growthMap, "catalog", out var cat))
        {
            int cc = EvInt(cat, "conceptCount"), ec = EvInt(cat, "edgeCount");
            if (cc > 0)
                text.Append($" 完整学科知识图谱含 {cc} 个概念、{ec} 条关系，可在「学科知识图谱」查看（只读）。");
        }
        if (total != allTotal) text.Append($" 当前视图 {total} 个。");
        return text.ToString();
    }

    private List<JsonElement> FilteredGrowthNodes()
    {
        var list = new List<JsonElement>();
        foreach (var n in GrArray(_growthMap, "nodes"))
        {
            if (_growthSubject.Length > 0 && EvStr(n, "subject") != _growthSubject) continue;
            if (_growthQuery.Length > 0)
            {
                bool hit = EvStr(n, "topic").Contains(_growthQuery, StringComparison.OrdinalIgnoreCase)
                    || EvStr(n, "subject").Contains(_growthQuery, StringComparison.OrdinalIgnoreCase)
                    || EvStr(n, "stateLabel").Contains(_growthQuery, StringComparison.OrdinalIgnoreCase);
                if (!hit) continue;
            }
            list.Add(n);
        }
        return list;
    }

    private int CountFilteredGrowthNodes() => FilteredGrowthNodes().Count;

    private void RenderPersonalMap()
    {
        if (GrowthMapSummary == null) return;
        if (_growthMap.ValueKind != JsonValueKind.Object)
        {
            GrowthMapSummary.Text = "正在读取你的个人成长地图…";
            GrowthMapSubjects.Children.Clear();
            GrowthNodeList.Children.Clear();
            return;
        }
        GrowthMapSummary.Text = GrowthFilterSummary();
        GrowthMapNotice.Text = _growthMapNotice;
        GrowthMapNotice.Visibility = _growthMapNotice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        GrowthMapSubjects.Children.Clear();
        int allTotal = EvInt(_growthMap, "allTotal");
        GrowthMapSubjects.Children.Add(GrowthFilterChip("全部", "", allTotal));
        int shownSubjects = 0;
        foreach (var s in GrArray(_growthMap, "subjects"))
        {
            string subj = EvStr(s, "subject");
            if (subj.Length == 0) continue;
            shownSubjects++;
            GrowthMapSubjects.Children.Add(GrowthFilterChip(subj, subj, EvInt(s, "count")));
        }
        if (shownSubjects == 0)
        {
            // 没有任何学科统计时也给出可用的空态说明（不生成空泛能力评价）
        }

        GrowthNodeList.Children.Clear();
        if (allTotal == 0)
        {
            GrowthNodeList.Children.Add(Txt("你的个人成长地图还是空的：只有真实作答或围绕知识点的有效讨论才会入图。",
                13, InkBrush, wrap: true, margin: new Thickness(0, 0, 0, 4)));
            GrowthNodeList.Children.Add(Txt("可以先向学习教练问一个具体问题，或者完成一次练习；点开简介或拓展建议不会记为学会。",
                12.5, MutedBrush, wrap: true, margin: new Thickness(0, 0, 0, 4)));
            var ask = Btn("向学习教练提一个问题", "SecondaryCompact",
                () => AskRequested?.Invoke("我想开始学习一个知识点。请先问问我最近在学的章节，再给我讲一个例子并出一道小题。"), "GrowthEmptyAsk");
            ask.Margin = new Thickness(0, 6, 0, 4);
            ask.HorizontalAlignment = HorizontalAlignment.Left;
            GrowthNodeList.Children.Add(ask);
            return;
        }
        var filtered = FilteredGrowthNodes();
        if (filtered.Count == 0)
        {
            GrowthNodeList.Children.Add(Txt("当前筛选下没有已接触的知识点。可以换一个学科或清空筛选；筛选只过滤你已有的记录，不会把未接触的知识点加入地图。",
                12.5, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 4)));
            return;
        }
        foreach (var node in filtered)
            GrowthNodeList.Children.Add(GrowthNodeButton(node));
    }

    private Button GrowthFilterChip(string label, string subject, int count)
    {
        bool active = _growthSubject == subject;
        var button = new Button
        {
            Style = (Style)FindResource("NavRow"),
            Tag = subject,
            Margin = new Thickness(0, 0, 6, 6),
            Padding = new Thickness(12, 5, 12, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = active ? ChipBrush : Brushes.Transparent,
            BorderBrush = active ? TealBrush : LineBrush,
            BorderThickness = new Thickness(1),
        };
        AutomationProperties.SetAutomationId(button, subject.Length == 0 ? "GrowthSubject_all" : "GrowthSubject_" + subject);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Txt(label, 13, active ? TealBrush : InkBrush, semibold: true));
        row.Children.Add(Txt(count.ToString(), 11.5, active ? TealBrush : MutedBrush, semibold: true, margin: new Thickness(6, 0, 0, 0)));
        button.Content = row;
        button.Click += (_, _) =>
        {
            if (!Current) return;
            _growthSubject = subject;
            RenderPersonalMap();
        };
        return button;
    }

    private Button GrowthNodeButton(JsonElement node)
    {
        string id = EvStr(node, "id");
        bool selected = id == _growthNodeId;
        string subj = EvStr(node, "subject");
        string topic = EvStr(node, "topic");
        string state = EvStr(node, "state");
        string stateLabel = EvStr(node, "stateLabel");
        var button = new Button
        {
            Style = (Style)FindResource("NavRow"),
            Tag = id,
            Margin = new Thickness(0, 0, 8, 8),
            Padding = new Thickness(12, 7, 12, 8),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = selected ? ChipBrush : Brushes.White,
            // 实线边框 = 有学习记录；虚线卡片只出现在“建议了解”的局部拓展里
            BorderBrush = selected ? TealBrush : state == "needs_review" ? AmberInk : LineBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
            MinHeight = 40,
        };
        AutomationProperties.SetAutomationId(button, "GrowthNode_" + id);
        AutomationProperties.SetName(button, $"{subj} {topic}，{stateLabel}（实线：有学习记录）");
        var stack = new StackPanel();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (_growthSubject.Length == 0)
            row.Children.Add(Txt(subj, 10.5, MutedBrush, margin: new Thickness(0, 0, 5, 0)));
        row.Children.Add(Txt(topic, 13, selected ? TealBrush : InkBrush, semibold: true));
        stack.Children.Add(row);
        stack.Children.Add(Txt(stateLabel, 11, state == "needs_review" ? AmberInk : MutedBrush,
            margin: new Thickness(0, 2, 0, 0)));
        button.Content = stack;
        button.Click += (_, _) => _ = SelectGrowthNodeAsync(id);
        return button;
    }

    private async Task SelectGrowthNodeAsync(string id)
    {
        if (!Current || service is not { } backend || id.Length == 0) return;
        if (_growthNodeId == id && _growthNodeLoading) return;
        _growthNodeId = id;
        _growthNode = default;
        _growthExpanded = "";
        _growthMoveEventId = "";
        _growthPreviewKind = "";
        _growthPreview = default;
        _growthPreviewError = "";
        RenderPersonalMap();
        await LoadGrowthNodeAsync(id, loadVersion);
    }

    private void CollapseGrowthNode()
    {
        _growthNodeId = "";
        _growthNode = default;
        _growthExpanded = "";
        _growthNodeLoading = false;
        _growthNodeLoadError = "";
        _growthMoveEventId = "";
        _growthPreviewKind = "";
        _growthPreview = default;
        _growthPreviewError = "";
        RenderPersonalMap();
        RenderGrowthNodeDetail();
        RenderGrowthCorrectionPanel();
    }

    // ---------------------------------------------------------------- 9B: node detail (timeline + local expansion)

    private void RenderGrowthNodeDetail()
    {
        if (GrowthNodeDetail == null) return;
        GrowthNodeDetail.Children.Clear();
        if (_growthNodeId.Length == 0) return;
        if (_growthNodeLoading)
        {
            GrowthNodeDetail.Children.Add(Txt("正在读取这个知识点的学习经历…", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 6)));
            return;
        }
        if (_growthNodeLoadError.Length > 0)
        {
            GrowthNodeDetail.Children.Add(Txt(_growthNodeLoadError, 12.5, WarnBrush, wrap: true, margin: new Thickness(0, 2, 0, 6)));
            return;
        }
        if (_growthNode.ValueKind != JsonValueKind.Object || !EvProp(_growthNode, "node", out var node)) return;

        // header
        var head = new WrapPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(Txt($"{EvStr(node, "subject")} · {EvStr(node, "topic")}", 17, InkBrush, semibold: true, wrap: true));
        string state = EvStr(node, "state");
        string chipBg = state == "needs_review" ? "#FBEDE8" : state == "discussed" ? "#EEF1F2" : "#E4F2EF";
        string chipFg = state == "needs_review" ? "#B4432F" : state == "discussed" ? "#5B727B" : "#006C63";
        var chip = Chip(EvStr(node, "stateLabel"), chipBg, chipFg, new Thickness(8, 0, 0, 0));
        chip.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(chip);
        var collapse = Btn("收起详情", "SecondaryCompact", CollapseGrowthNode, "GrowthNodeCollapse");
        collapse.FontSize = 12;
        collapse.Margin = new Thickness(8, 0, 0, 0);
        head.Children.Add(collapse);
        GrowthNodeDetail.Children.Add(head);
        string nodeNote = EvStr(node, "note");
        if (nodeNote.Length > 0)
            GrowthNodeDetail.Children.Add(Txt(nodeNote, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 6, 0, 0)));
        GrowthNodeDetail.Children.Add(Txt("掌握情况：" + EvStr(node, "masteryNote") + "。收录只表示接触过；掌握变化另看证据，不由相邻知识点推断。",
            12.5, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));

        // timeline
        var timeline = GrArray(_growthNode, "timeline");
        GrowthNodeDetail.Children.Add(Txt($"学习经历（{timeline.Count} 条）", 13.5, InkBrush, semibold: true, margin: new Thickness(0, 12, 0, 2)));
        GrowthNodeDetail.Children.Add(Txt("只读展示真实证据；聊天讨论只记接触，不计分也不推断掌握。", 12, MutedBrush, wrap: true, margin: new Thickness(0, 0, 0, 4)));
        if (timeline.Count == 0)
        {
            GrowthNodeDetail.Children.Add(Txt("暂无学习记录。", 12.5, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 4)));
        }
        int idx = 0;
        foreach (var item in timeline)
        {
            idx++;
            GrowthNodeDetail.Children.Add(GrowthTimelineCard(item, idx));
        }

        // local expansion
        if (EvProp(_growthNode, "expansion", out var expansion))
        {
            GrowthNodeDetail.Children.Add(Txt($"附近的知识（局部拓展 {EvText(_growthNode, "expansionCount")} 条建议）", 13.5, InkBrush, semibold: true,
                wrap: true, margin: new Thickness(0, 12, 0, 2)));
            string exNote = EvStr(expansion, "note");
            GrowthNodeDetail.Children.Add(Txt((EvStr(expansion, "label").Length > 0 ? "虚线卡片标着「" + EvStr(expansion, "label") + "」，" : "") +
                "只是学习建议，不是你的薄弱点，也不会自动成为地图节点；点开只读简介，开始学习由你确认发送。" +
                (exNote.Length > 0 ? " " + exNote : ""), 12, MutedBrush, wrap: true, margin: new Thickness(0, 0, 0, 6)));
            var groups = new (string Key, string Label)[]
            {
                ("prerequisites", "前置知识"),
                ("related", "相关知识"),
                ("next", "后续知识"),
            };
            foreach (var (key, label) in groups)
            {
                var items = GrArray(expansion, key);
                if (items.Count == 0) continue;
                GrowthNodeDetail.Children.Add(Txt(label, 12.5, TealBrush, semibold: true, margin: new Thickness(0, 4, 0, 4)));
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var item in items) wrap.Children.Add(GrowthSuggestionButton(item, key));
                GrowthNodeDetail.Children.Add(wrap);
                // 展开某个建议的简介（只在当前节点内显示一组）
                string prefix = key + "|";
                if (_growthExpanded.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string name = _growthExpanded.Substring(prefix.Length);
                    foreach (var item in items)
                    {
                        if (EvStr(item, "name") == name)
                        {
                            GrowthNodeDetail.Children.Add(GrowthSuggestionPreview(item, key));
                            break;
                        }
                    }
                }
            }
        }
    }

    private Border GrowthTimelineCard(JsonElement item, int idx)
    {
        string id = EvStr(item, "id");
        bool isDiscussion = EvStr(item, "evidenceKind") == "discussion";
        var card = new Border
        {
            Background = Brushes.White,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        var stack = new StackPanel();
        string head = $"{EvStr(item, "date")} · {EvStr(item, "sourceLabel")} · {EvStr(item, "outcomeLabel")}";
        if (!isDiscussion) head += $" · 难度：{EvStr(item, "difficultyLabel")} · {EvStr(item, "hintLabel")}";
        else head += " · 只记接触，不计分";
        stack.Children.Add(Txt(head, 12.5, InkBrush, semibold: true, wrap: true));
        if (EvFlag(item, "corrected"))
        {
            string cnote = EvStr(item, "correctedNote");
            stack.Children.Add(Txt($"已更正：原判 {EvOutcomeLabel(EvStr(item, "originalOutcome"))} → {EvStr(item, "outcomeLabel")}" +
                (cnote.Length > 0 ? "；" + cnote : ""), 12, TealBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        }
        string question = EvStr(item, "question");
        if (question.Length > 0)
            stack.Children.Add(Txt((isDiscussion ? "讨论：" : "题目：") + question, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 3, 0, 0)));
        string answer = EvStr(item, "answer");
        if (answer.Length > 0)
            stack.Children.Add(Txt("作答：" + answer, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 3, 0, 0)));
        if (!isDiscussion)
            stack.Children.Add(Txt($"题型：{(EvStr(item, "questionType").Length > 0 ? EvStr(item, "questionType") : "未记录")} · 是否使用提示：{EvStr(item, "hintLabel")}",
                12, MutedBrush, wrap: true, margin: new Thickness(0, 2, 0, 0)));
        if (EvProp(item, "review", out var review))
        {
            string rkind = EvStr(review, "kind");
            string sessionId = EvStr(review, "sessionId");
            string turnId = EvStr(review, "turnId");
            if (rkind == "turn" && sessionId.Length > 0)
            {
                var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
                var back = Btn("回到原对话", "SecondaryCompact", () => OpenConversationRequested?.Invoke(sessionId, turnId), "GrowthReviewTurn_" + idx);
                back.FontSize = 12;
                back.Margin = new Thickness(0, 0, 8, 2);
                row.Children.Add(back);
                row.Children.Add(Txt("原会话已移入回收站或来源已撤下时，这里不会出现这条记录，也不会跳到同名对话。", 11.5, MutedBrush, wrap: true));
                stack.Children.Add(row);
            }
            else
            {
                string rlabel = EvStr(review, "label");
                if (rlabel.Length > 0)
                    stack.Children.Add(Txt(rlabel, 12, MutedBrush, wrap: true, margin: new Thickness(0, 3, 0, 0)));
            }
        }
        // 纠错入口：改归属 / 移除这条（走预览→确认；只影响个人地图视图）
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        var move = Btn("改归属", "SecondaryCompact", () => OpenGrowthMoveEditor(id), "GrowthMove_" + idx);
        move.FontSize = 11.5;
        move.Margin = new Thickness(0, 0, 8, 2);
        move.IsEnabled = !_growthBusy;
        actions.Children.Add(move);
        var exclude = Btn("移除这条", "SecondaryCompact", () => _ = PreviewGrowthExclusionAsync(id), "GrowthExclude_" + idx);
        exclude.FontSize = 11.5;
        exclude.Margin = new Thickness(0, 0, 8, 2);
        exclude.IsEnabled = !_growthBusy;
        actions.Children.Add(exclude);
        stack.Children.Add(actions);
        card.Child = stack;
        return card;
    }

    private Grid GrowthSuggestionButton(JsonElement item, string groupKey)
    {
        string name = EvStr(item, "name");
        string key = groupKey + "|" + name;
        bool expanded = _growthExpanded == key;
        bool inMap = EvFlag(item, "inMap");

        var grid = new Grid { Margin = new Thickness(0, 0, 8, 8), MinHeight = 44 };
        var dashed = new Rectangle
        {
            Stroke = expanded ? TealBrush : LineBrush,
            StrokeThickness = 1.2,
            StrokeDashArray = new DoubleCollection(new double[] { 4, 3 }),
            RadiusX = 8,
            RadiusY = 8,
            Fill = expanded ? ChipBrush : Brushes.White,
            IsHitTestVisible = false,
        };
        grid.Children.Add(dashed);
        var button = new Button
        {
            Style = (Style)FindResource("NavRow"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(11, 6, 11, 7),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = null,
        };
        AutomationProperties.SetAutomationId(button, "GrowthSuggest_" + groupKey + "_" + name);
        AutomationProperties.SetName(button, $"建议了解：{name}（虚线，未入图；{EvStr(item, "relationLabel")}）");
        var stack = new StackPanel();
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Txt(name, 13, expanded ? TealBrush : InkBrush, semibold: true));
        row.Children.Add(Txt(inMap ? "已在你的地图" : "建议了解", 10.5, MutedBrush, margin: new Thickness(6, 0, 0, 0)));
        stack.Children.Add(row);
        stack.Children.Add(Txt(EvStr(item, "relationLabel"), 10.5, MutedBrush, margin: new Thickness(0, 2, 0, 0)));
        button.Content = stack;
        button.Click += (_, _) =>
        {
            if (!Current) return;
            _growthExpanded = _growthExpanded == key ? "" : key;
            RenderGrowthNodeDetail();
        };
        grid.Children.Add(button);
        return grid;
    }

    private Border GrowthSuggestionPreview(JsonElement item, string groupKey)
    {
        var box = new Border
        {
            Background = Hex("#F4F9F8"),
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 10),
            Margin = new Thickness(0, 2, 0, 8),
        };
        var stack = new StackPanel();
        stack.Children.Add(Txt($"建议了解：{EvStr(item, "name")}（{EvStr(item, "relationLabel")}，不表示薄弱点）", 13, InkBrush, semibold: true, wrap: true));
        string why = EvStr(item, "reason");
        if (why.Length == 0) why = EvStr(item, "why");
        if (why.Length > 0)
            stack.Children.Add(Txt(why, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
        string summary = EvStr(item, "summary");
        if (summary.Length > 0)
            stack.Children.Add(Txt(summary, 12.5, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
        var kp = GrArray(item, "keyPoints");
        if (kp.Count > 0)
        {
            var points = new List<string>();
            foreach (var p in kp) if (p.ValueKind == JsonValueKind.String) points.Add(p.GetString() ?? "");
            if (points.Count > 0)
                stack.Children.Add(Txt("要点：" + string.Join("；", points), 12, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
        }
        var meta = new List<string>();
        string stage = EvStr(item, "stage"), strand = EvStr(item, "strand");
        if (stage.Length > 0) meta.Add(stage);
        if (strand.Length > 0) meta.Add(strand);
        if (meta.Count > 0)
            stack.Children.Add(Txt(string.Join(" · ", meta), 12, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
        stack.Children.Add(Txt("查看简介只读本地建议，不会记为学过，也不会写入学习记录或请求模型。只有你主动提问并获得有效讨论，或提交作答后，才会出现在个人成长地图。",
            12, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };
        string prompt = EvStr(item, "startPrompt");
        var start = Btn("开始学习（去问教练）", "SecondaryCompact", () => AskRequested?.Invoke(prompt), "GrowthStart_" + groupKey + "_" + EvStr(item, "name"));
        start.FontSize = 12;
        start.Margin = new Thickness(0, 0, 8, 2);
        start.IsEnabled = prompt.Length > 0;
        actions.Children.Add(start);
        var close = Btn("收起简介", "SecondaryCompact", () =>
        {
            _growthExpanded = "";
            RenderGrowthNodeDetail();
        }, "GrowthSuggestClose");
        close.FontSize = 12;
        close.Margin = new Thickness(0, 0, 8, 2);
        actions.Children.Add(close);
        stack.Children.Add(actions);
        box.Child = stack;
        return box;
    }

    // ---------------------------------------------------------------- 9B: corrections (preview -> confirm)

    private void OpenGrowthMoveEditor(string eventId)
    {
        if (_growthBusy || _growthNode.ValueKind != JsonValueKind.Object || !EvProp(_growthNode, "node", out var node)) return;
        _growthMoveEventId = eventId;
        _growthMoveSubject = EvStr(node, "subject");
        _growthMoveTopic = EvStr(node, "topic");
        _growthPreviewKind = "";
        _growthPreview = default;
        _growthPreviewError = "";
        RenderGrowthCorrectionPanel();
        GrowthCorrectionPanel.BringIntoView();
    }

    private async Task PreviewGrowthExclusionAsync(string eventId)
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        _growthMoveEventId = "";
        await PreviewGrowthCorrectionCoreAsync(eventId, "exclude", "", "");
    }

    private async Task PreviewGrowthMoveAsync()
    {
        if (_growthMoveEventId.Length == 0) return;
        string subject = (_growthMoveSubject ?? "").Trim();
        string topic = (_growthMoveTopic ?? "").Trim();
        if (subject.Length == 0 || topic.Length == 0)
        {
            _growthPreviewError = "请填写要改成哪个学科和哪个知识点。";
            RenderGrowthCorrectionPanel();
            return;
        }
        await PreviewGrowthCorrectionCoreAsync(_growthMoveEventId, "move", subject, topic);
    }

    private async Task PreviewGrowthCorrectionCoreAsync(string eventId, string action, string subject, string topic)
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        _growthBusy = true;
        _growthPreviewError = "";
        try
        {
            Dictionary<string, object?> body;
            if (action == "move")
            {
                body = new Dictionary<string, object?>
                {
                    ["eventId"] = eventId,
                    ["subject"] = subject,
                    ["topic"] = topic,
                    ["reason"] = "学生手动修正归类",
                };
            }
            else
            {
                body = new Dictionary<string, object?>
                {
                    ["eventId"] = eventId,
                    ["exclude"] = true,
                    ["reason"] = "学生手动移除误收记录",
                };
            }
            var result = await backend.Round2Request(HttpMethod.Post, "round2/growth/map/corrections/preview", body, Token);
            if (!Current) return;
            _growthPreview = result;
            _growthPreviewKind = action;
            _growthPreviewEventId = eventId;
            _growthPreviewSubject = subject;
            _growthPreviewTopic = topic;
            _growthPreviewVersion = EvStr(result, "version");
            _growthPreviewError = "";
            RenderGrowthCorrectionPanel();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _growthPreviewKind = "";
            _growthPreviewVersion = "";
            _growthPreviewError = ex is ServiceError ? ex.Message : "无法读取这次修改的影响，请稍后重试。";
            RenderGrowthCorrectionPanel();
        }
        finally
        {
            _growthBusy = false;
            RenderPersonalMap();
            RenderGrowthNodeDetail();
            RenderGrowthCorrectionPanel();
        }
    }

    private void ClearGrowthPreview()
    {
        _growthPreviewKind = "";
        _growthPreview = default;
        _growthPreviewEventId = "";
        _growthPreviewSubject = "";
        _growthPreviewTopic = "";
        _growthPreviewVersion = "";
        _growthPreviewError = "";
    }

    private async Task ConfirmGrowthCorrectionAsync()
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        if (_growthPreviewKind.Length == 0 || _growthPreviewVersion.Length == 0)
        {
            _growthPreviewError = "请先点击“查看影响”完成预览，再确认修改。";
            RenderGrowthCorrectionPanel();
            return;
        }
        _growthBusy = true;
        try
        {
            string requestId = Guid.NewGuid().ToString("N");
            Dictionary<string, object?> body;
            if (_growthPreviewKind == "move")
            {
                body = new Dictionary<string, object?>
                {
                    ["eventId"] = _growthPreviewEventId,
                    ["subject"] = _growthPreviewSubject,
                    ["topic"] = _growthPreviewTopic,
                    ["reason"] = "学生手动修正归类",
                    ["version"] = _growthPreviewVersion,
                    ["requestId"] = requestId,
                };
            }
            else
            {
                body = new Dictionary<string, object?>
                {
                    ["eventId"] = _growthPreviewEventId,
                    ["exclude"] = true,
                    ["reason"] = "学生手动移除误收记录",
                    ["version"] = _growthPreviewVersion,
                    ["requestId"] = requestId,
                };
            }
            var result = await backend.Round2Request(HttpMethod.Post, "round2/growth/map/corrections/confirm", body, Token);
            if (!Current) return;
            bool wasMove = _growthPreviewKind == "move";
            ClearGrowthPreview();
            _growthMoveEventId = "";
            _growthExpanded = "";
            _growthMapNotice = wasMove
                ? "已确认修正归类：只影响这个知识点的个人地图归属；原证据、原对话、摘录、自评与整理本都保留。"
                : "已移除这条误收记录：原证据、原对话、摘录、自评与整理本都保留；重建地图不会让同一证据复活。";
            await ReloadGrowthAsync();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (ServiceError ex)
        {
            if (!Current) return;
            // 409 陈旧版本等：必须重新预览，不能沿用旧预览确认；本次没有写入。
            _growthPreviewVersion = "";
            _growthPreviewError = ex.Message + "\n本次没有写入任何修改；请重新点击“查看影响”后再确认。";
            RenderGrowthCorrectionPanel();
        }
        catch (Exception)
        {
            if (!Current) return;
            _growthPreviewVersion = "";
            _growthPreviewError = "确认未完成，本次没有写入；请重新查看影响后再确认。";
            RenderGrowthCorrectionPanel();
        }
        finally
        {
            _growthBusy = false;
            RenderPersonalMap();
            RenderGrowthNodeDetail();
        }
    }

    private void CancelGrowthCorrection()
    {
        _growthMoveEventId = "";
        _growthMoveSubject = "";
        _growthMoveTopic = "";
        ClearGrowthPreview();
        RenderGrowthCorrectionPanel();
    }

    private void RenderGrowthCorrectionPanel()
    {
        if (GrowthCorrectionPanel == null) return;
        GrowthCorrectionPanel.Children.Clear();
        bool showMoveEditor = _growthMoveEventId.Length > 0 && _growthPreviewKind.Length == 0;
        bool showPreview = _growthPreviewKind.Length > 0;
        bool showError = _growthPreviewError.Length > 0;
        if (!showMoveEditor && !showPreview && !showError)
        {
            GrowthCorrectionPanel.Visibility = Visibility.Collapsed;
            return;
        }
        GrowthCorrectionPanel.Visibility = Visibility.Visible;
        var box = new Border
        {
            Background = Hex("#FFF9EC"),
            BorderBrush = Hex("#F0DFB4"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = null,
        };
        var stack = new StackPanel();

        if (showMoveEditor)
        {
            stack.Children.Add(Txt("修正这条记录的归类", 12.5, InkBrush, semibold: true, wrap: true));
            stack.Children.Add(Txt("只改这条记录在个人成长地图里的学科/知识点归属，不删除原证据、原对话或整理本；可以改成任意的包外知识点。",
                12, MutedBrush, wrap: true, margin: new Thickness(0, 3, 0, 5)));
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var subjectLabel = Txt("学科", 12.5, InkBrush, margin: new Thickness(0, 0, 6, 0));
            grid.Children.Add(subjectLabel);
            var subjectBox = new TextBox
            {
                Style = (Style)FindResource("FieldTextBox"),
                Text = _growthMoveSubject,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 12, 0),
                MinWidth = 80,
            };
            AutomationProperties.SetAutomationId(subjectBox, "GrowthMoveSubject");
            AutomationProperties.SetName(subjectBox, "修改后的学科");
            subjectBox.TextChanged += (_, _) => { _growthMoveSubject = subjectBox.Text; };
            Grid.SetColumn(subjectBox, 1);
            grid.Children.Add(subjectBox);
            var topicLabel = Txt("知识点", 12.5, InkBrush, margin: new Thickness(0, 0, 6, 0));
            Grid.SetColumn(topicLabel, 2);
            grid.Children.Add(topicLabel);
            var topicBox = new TextBox
            {
                Style = (Style)FindResource("FieldTextBox"),
                Text = _growthMoveTopic,
                Padding = new Thickness(6, 4, 6, 4),
                MinWidth = 100,
            };
            AutomationProperties.SetAutomationId(topicBox, "GrowthMoveTopic");
            AutomationProperties.SetName(topicBox, "修改后的知识点");
            topicBox.TextChanged += (_, _) => { _growthMoveTopic = topicBox.Text; };
            Grid.SetColumn(topicBox, 3);
            grid.Children.Add(topicBox);
            stack.Children.Add(grid);
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var preview = Btn("查看影响", "SecondaryCompact", () => _ = PreviewGrowthMoveAsync(), "GrowthMovePreview");
            preview.FontSize = 12;
            preview.Margin = new Thickness(0, 0, 8, 2);
            actions.Children.Add(preview);
            var cancel = Btn("取消", "SecondaryCompact", CancelGrowthCorrection, "GrowthMoveCancel");
            cancel.FontSize = 12;
            cancel.Margin = new Thickness(0, 0, 8, 2);
            actions.Children.Add(cancel);
            stack.Children.Add(actions);
        }

        if (showPreview)
        {
            var preview = EvProp(_growthPreview, "preview", out var p) ? p : default;
            JsonElement before = default, after = default;
            bool hasBefore = EvProp(preview, "before", out before);
            bool hasAfter = EvProp(preview, "after", out after) && after.ValueKind == JsonValueKind.Object;
            string title = _growthPreviewKind == "move" ? "修改归类的影响（待你确认）" : "移除这条记录的影响（待你确认）";
            stack.Children.Add(Txt(title, 12.5, InkBrush, semibold: true, wrap: true));
            if (_growthPreviewKind == "move" && hasBefore && hasAfter)
            {
                stack.Children.Add(Txt($"「{EvStr(before, "subject")} · {EvStr(before, "topic")}」→「{EvStr(after, "subject")} · {EvStr(after, "topic")}」；" +
                    $"原知识点剩余 {EvText(before, "remainingAfter")} 条记录；目标知识点{(EvFlag(after, "nodeExists") ? "已在你的地图中" : "会新出现在你的地图中")}，共 {EvText(after, "recordCount")} 条记录。",
                    12.5, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            }
            else if (hasBefore)
            {
                bool still = true;
                if (EvProp(preview, "affectedNodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array && nodes.GetArrayLength() > 0)
                {
                    var first = nodes[0];
                    if (EvProp(first, "stillExists", out var se) && se.ValueKind == JsonValueKind.False) still = false;
                }
                stack.Children.Add(Txt($"从个人成长地图移除这条「{EvStr(before, "subject")} · {EvStr(before, "topic")}」记录；原知识点剩余 {EvText(before, "remainingAfter")} 条记录，" +
                    (still ? "知识点仍会保留。" : "该知识点将不再显示在个人地图中。"), 12.5, InkBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            }
            stack.Children.Add(Txt("原证据、原会话与摘录、自评、整理本与掌握历史都会保留；只是不再用这条记录生成个人地图节点。平时浏览/确认不会调用模型。",
                12, MutedBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            string confirmLabel = _growthPreviewKind == "move" ? "确认修改归类" : "确认移除这条";
            var confirm = Btn(confirmLabel, "PrimaryCompact", () => _ = ConfirmGrowthCorrectionAsync(), "GrowthCorrectionConfirm");
            confirm.FontSize = 12;
            confirm.Margin = new Thickness(0, 0, 8, 2);
            confirm.IsEnabled = _growthPreviewVersion.Length > 0 && !_growthBusy;
            actions.Children.Add(confirm);
            var cancel = Btn("取消", "SecondaryCompact", CancelGrowthCorrection, "GrowthCorrectionCancel");
            cancel.FontSize = 12;
            cancel.Margin = new Thickness(0, 0, 8, 2);
            actions.Children.Add(cancel);
            stack.Children.Add(actions);
        }

        if (showError)
        {
            stack.Children.Add(Txt(_growthPreviewError, 12.5, WarnBrush, wrap: true, margin: new Thickness(0, 4, 0, 0)));
            if (!showPreview && !showMoveEditor)
            {
                var cancel = Btn("关闭", "SecondaryCompact", CancelGrowthCorrection, "GrowthCorrectionClose");
                cancel.FontSize = 12;
                cancel.Margin = new Thickness(0, 6, 0, 0);
                stack.Children.Add(cancel);
            }
        }
        box.Child = stack;
        GrowthCorrectionPanel.Children.Add(box);
    }

    // ---------------------------------------------------------------- 9B: rebuild

    private async Task GrowthRebuildAsync()
    {
        if (_growthBusy || !Current || service is not { } backend) return;
        _growthBusy = true;
        try
        {
            var result = await backend.Round2Request(HttpMethod.Post, "round2/growth/map/rebuild",
                new Dictionary<string, object?>(),
                Token);
            if (!Current) return;
            _growthExpanded = "";
            ClearGrowthPreview();
            _growthMoveEventId = "";
            _growthMapNotice = "已按现有证据重建地图：人工排除和归类修正保持不变，同一被排除的证据不会复活，也不会调用模型。";
            await ReloadGrowthAsync();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _growthMapNotice = ex is ServiceError ? ex.Message : "重建地图未完成，请稍后重试。";
            RenderPersonalMap();
        }
        finally { _growthBusy = false; }
    }

    private void GrowthRebuildClick(object sender, RoutedEventArgs e) => _ = GrowthRebuildAsync();
}
