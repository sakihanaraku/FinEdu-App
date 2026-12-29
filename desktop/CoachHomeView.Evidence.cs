using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace FinEduApp;

// 第二轮第 8 阶段：今日学习页内的“学习证据与更正”区块。
// 不新建中心、不改原有页面结构：证据列表、模型追问候选、学生预览与确认都复用现有服务端接口；
// 模型只能提出候选，真正更正必须由学生点击“查看影响”→预览→“确认更正”，重复回调由 requestId 幂等。
public partial class CoachHomeView
{
    private JsonElement _evidenceEvents;
    private JsonElement _evidenceCandidates;
    private string _evidencePreviewKind = "";
    private string _evidencePreviewEventId = "";
    private string _evidencePreviewCandidateId = "";
    private string _evidencePreviewOutcome = "";
    private string _evidencePreviewVersion = "";
    private string _evidenceNotice = "";
    private bool _evidenceBusy;

    private void ResetEvidenceState()
    {
        _evidenceEvents = default;
        _evidenceCandidates = default;
        _evidencePreviewKind = "";
        _evidencePreviewEventId = "";
        _evidencePreviewCandidateId = "";
        _evidencePreviewOutcome = "";
        _evidencePreviewVersion = "";
        _evidenceNotice = "";
        _evidenceBusy = false;
        if (EvidencePanel == null) return;
        EvidenceSummary.Text = "";
        EvidenceNotice.Text = "";
        EvidenceNotice.Visibility = Visibility.Collapsed;
        EvidenceList.Children.Clear();
        EvidenceCandidates.Children.Clear();
        EvidencePreviewPanel.Visibility = Visibility.Collapsed;
        EvidencePreviewText.Text = "";
    }

    private void ClearEvidencePreview()
    {
        _evidencePreviewKind = "";
        _evidencePreviewEventId = "";
        _evidencePreviewCandidateId = "";
        _evidencePreviewOutcome = "";
        _evidencePreviewVersion = "";
        EvidencePreviewPanel.Visibility = Visibility.Collapsed;
        EvidencePreviewText.Text = "";
    }

    private async Task LoadEvidenceAsync(int version)
    {
        if (service is not { } backend || !Current || closed == null) return;
        var ct = closed.Token;
        try
        {
            var eventsTask = backend.Round2Request(HttpMethod.Get, "round2/evidence/events", null, ct);
            var candidatesTask = backend.Round2Request(HttpMethod.Get, "round2/evidence/candidates", null, ct);
            await Task.WhenAll(eventsTask, candidatesTask);
            if (version != loadVersion || !Current || ct.IsCancellationRequested) return;
            _evidenceEvents = eventsTask.Result;
            _evidenceCandidates = candidatesTask.Result;
            RenderEvidence();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { }
        catch (Exception)
        {
            if (version == loadVersion && Current)
            {
                EvidenceSummary.Text = "学习证据暂时无法读取，稍后点“刷新”重试。";
                EvidenceList.Children.Clear();
                EvidenceCandidates.Children.Clear();
            }
        }
    }

    // ---------------------------------------------------------------- small JSON helpers

    private static bool EvProp(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out value);
    }

    private static string EvStr(JsonElement e, string name)
    {
        if (!EvProp(e, name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static string EvText(JsonElement e, string name)
    {
        if (!EvProp(e, name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "是",
            JsonValueKind.False => "否",
            _ => "",
        };
    }

    private static bool EvFlag(JsonElement e, string name) =>
        EvProp(e, name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string EvSourceLabel(string source) => source switch
    {
        "chat" => "聊天",
        "practice" => "练习诊断",
        "diagnosis" => "诊断",
        "grading" => "作业点评",
        "mistake" => "旧错题",
        "review" => "错题复习",
        "variant" => "变式训练",
        "retest" => "阶段复测",
        "offline_import" => "离线导入",
        "legacy" => "旧记录",
        _ => "学习记录",
    };

    private static string EvOutcomeLabel(string outcome) => outcome switch
    {
        "correct" => "正确",
        "partial" => "部分正确",
        "wrong" => "错误",
        "discussed" => "接触讨论",
        "read" => "浏览",
        _ => outcome.Length > 0 ? outcome : "未记录",
    };

    // ---------------------------------------------------------------- rendering

    private void RenderEvidence()
    {
        if (!Current) return;
        EvidenceList.Children.Clear();
        EvidenceCandidates.Children.Clear();
        if (_evidenceEvents.ValueKind != JsonValueKind.Object) return;
        var items = new List<JsonElement>();
        if (EvProp(_evidenceEvents, "items", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray()) items.Add(item);
        }
        int counted = 0, pending = 0, corrected = 0, verify = 0;
        foreach (var item in items)
        {
            if (EvFlag(item, "counted")) counted++;
            if (EvStr(item, "status") == "pending") pending++;
            if (EvFlag(item, "corrected")) corrected++;
            if (EvStr(item, "verification") == "needs_verification") verify++;
        }
        var summary = $"共 {items.Count} 条证据 · 已计入 {counted} 条";
        if (corrected > 0) summary += $" · 已更正 {corrected} 条";
        if (pending > 0) summary += $" · 处理中 {pending} 条";
        if (verify > 0) summary += $" · 待核实 {verify} 条";
        EvidenceSummary.Text = summary;
        if (_evidenceNotice.Length > 0)
        {
            EvidenceNotice.Text = _evidenceNotice;
            EvidenceNotice.Visibility = Visibility.Visible;
        }
        else
        {
            EvidenceNotice.Visibility = Visibility.Collapsed;
        }
        if (items.Count == 0)
        {
            EvidenceList.Children.Add(new TextBlock
            {
                Text = "还没有学习证据。完成一次练习诊断、作业点评、复习或变式训练后会出现在这里。",
                Style = (Style)FindResource("CoachHint"),
                Margin = new Thickness(0, 4, 0, 0),
            });
        }
        foreach (var item in items.Take(8))
        {
            RenderEvidenceRow(item);
        }
        RenderEvidenceCandidates();
    }

    private void RenderEvidenceRow(JsonElement item)
    {
        string id = EvStr(item, "id");
        string source = EvSourceLabel(EvStr(item, "source"));
        string topic = EvStr(item, "topic");
        string subject = EvStr(item, "subject");
        string kind = EvStr(item, "evidenceKind");
        string outcome = EvStr(item, "outcome");
        string status = EvStr(item, "status");
        bool corrected = EvFlag(item, "corrected");
        bool attributed = EvFlag(item, "attributed");
        bool needsVerify = EvStr(item, "verification") == "needs_verification";
        string state;
        if (status == "pending") state = "处理中（旧记录写入未确认，不计入）";
        else if (corrected) state = $"已更正（原判{EvOutcomeLabel(EvStr(item, "originalOutcome"))}）";
        else if (needsVerify) state = "待核实（来源不完整，不计入）";
        else if (!attributed) state = "未归因（不计入）";
        else if (kind == "answer") state = "已计入";
        else if (kind == "discussion") state = "接触（不计分）";
        else state = "不计分";
        var line = $"{source} · {(subject.Length > 0 ? subject + " · " : "")}{(topic.Length > 0 ? topic : "主题缺失")} · {EvOutcomeLabel(outcome)} · {state}";
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Foreground = InkBrush,
            LineHeight = 19,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Inlines.Add(new Run(line));
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        if (kind == "answer" && status == "active" && !corrected && attributed && !needsVerify)
        {
            string target = outcome == "wrong" || outcome == "partial" ? "correct" : "wrong";
            string label = target == "correct" ? "查看改为正确的更正影响" : "查看改为错误的更正影响";
            var button = Btn(label, "SecondaryCompact", () => _ = PreviewEvidenceEventAsync(id, target), "EvidencePreview_" + id);
            button.Margin = new Thickness(8, 0, 0, 0);
            button.FontSize = 12;
            button.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(button, 1);
            grid.Children.Add(button);
        }
        EvidenceList.Children.Add(new Border
        {
            Background = RowBrush,
            BorderBrush = LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 5),
            Child = grid,
        });
    }

    private void RenderEvidenceCandidates()
    {
        if (_evidenceCandidates.ValueKind != JsonValueKind.Object) return;
        if (!EvProp(_evidenceCandidates, "items", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        int shown = 0;
        foreach (var candidate in arr.EnumerateArray())
        {
            if (EvStr(candidate, "status") != "pending") continue;
            shown++;
            string id = EvStr(candidate, "id");
            bool unique = EvFlag(candidate, "unique");
            bool valid = EvFlag(candidate, "eventStillValid");
            string from = EvOutcomeLabel(EvStr(candidate, "originalOutcome"));
            string to = EvOutcomeLabel(EvStr(candidate, "to"));
            string basis = EvStr(candidate, "basis");
            string qno = EvText(candidate, "questionNo");
            string topic = EvStr(candidate, "topic");
            var head = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
                Foreground = InkBrush,
                LineHeight = 19,
            };
            head.Inlines.Add(new Run($"老师复核建议：第 {qno} 题{(topic.Length > 0 ? "「" + topic + "」" : "")} 原判 {from}，建议改为 {to}。") { FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new Run($" 依据：{(basis.Length > 0 ? basis : "（未提供说明）")}"));
            if (!unique) head.Inlines.Add(new Run(" 无法唯一定位到原可信作答，只能查看，不能自动更正。") { Foreground = AmberInk });
            if (!valid) head.Inlines.Add(new Run(" 原作答记录已经变化，这条建议不能直接确认。") { Foreground = AmberInk });
            var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            if (unique && valid)
            {
                var preview = Btn("查看影响", "SecondaryCompact", () => _ = PreviewEvidenceCandidateAsync(id), "EvidenceCandidatePreview_" + id);
                preview.Margin = new Thickness(0, 0, 8, 0);
                preview.FontSize = 12;
                actions.Children.Add(preview);
            }
            var keep = Btn("暂时保留", "SecondaryCompact", () => _ = DismissEvidenceCandidateAsync(id), "EvidenceCandidateKeep_" + id);
            keep.FontSize = 12;
            actions.Children.Add(keep);
            var stack = new StackPanel();
            stack.Children.Add(head);
            stack.Children.Add(actions);
            EvidenceCandidates.Children.Add(new Border
            {
                Background = AmberBrush,
                BorderBrush = LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Child = stack,
            });
        }
        if (shown == 0 && _evidenceNotice.Length == 0)
        {
            // 没有待确认候选时不占空间；不显示空区块。
        }
    }

    private static string BuildEvidencePreviewText(JsonElement preview)
    {
        var sb = new StringBuilder();
        if (EvProp(preview, "evidence", out var evInfo))
        {
            string srcLabel = EvSourceLabel(EvStr(evInfo, "source"));
            string qno = EvText(evInfo, "questionNo");
            sb.AppendLine($"{srcLabel} · 第 {(qno.Length > 0 ? qno : "?")} 题 · {EvStr(evInfo, "topic")}");
            sb.AppendLine($"原判断：{EvOutcomeLabel(EvStr(evInfo, "from"))} → 拟更正为：{EvOutcomeLabel(EvStr(evInfo, "to"))}");
        }
        if (EvProp(preview, "topic", out var topicInfo) && EvProp(topicInfo, "before", out var topicBefore) && EvProp(topicInfo, "after", out var topicAfter))
        {
            sb.AppendLine($"该知识点作答统计：错误 {EvText(topicBefore, "wrong")} → {EvText(topicAfter, "wrong")}，正确 {EvText(topicBefore, "correct")} → {EvText(topicAfter, "correct")}");
        }
        if (EvProp(preview, "mastery", out var masteryInfo))
        {
            string masteryBefore = EvText(masteryInfo, "before");
            string masteryAfter = EvText(masteryInfo, "after");
            sb.AppendLine($"掌握度：{(masteryBefore.Length > 0 ? masteryBefore : "—")} → {(masteryAfter.Length > 0 ? masteryAfter : "待核实")}");
        }
        if (EvProp(preview, "history", out var historyInfo))
        {
            sb.AppendLine(EvFlag(historyInfo, "safe")
                ? "掌握度历史：按剩余可验证观测重算，不是按现值倒推。"
                : "掌握度历史：不足或已压缩，只标记待核实，不改旧分数。");
        }
        if (EvProp(preview, "realReviewQueue", out var queueInfo) && EvProp(queueInfo, "removed", out var removedRows) && removedRows.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var row in removedRows.EnumerateArray())
            {
                string title = EvStr(row, "title");
                if (title.Length > 0) names.Add(title);
            }
            if (names.Count > 0) sb.AppendLine("移出今日复习队列：" + string.Join("、", names));
        }
        if (EvProp(preview, "weaknesses", out var weaknessInfo) && EvProp(weaknessInfo, "linked", out var linkedRows) && linkedRows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in linkedRows.EnumerateArray())
            {
                string content = EvStr(row, "content");
                string afterText = EvStr(row, "after");
                if (content.Length > 0) sb.AppendLine($"薄弱点记忆「{content}」：{afterText}");
            }
            if (EvProp(weaknessInfo, "legacyUnknown", out var legacyRows) && legacyRows.ValueKind == JsonValueKind.Array && legacyRows.GetArrayLength() > 0)
            {
                sb.AppendLine("部分旧薄弱点记忆无法定位来源，已保留并待核实。");
            }
        }
        if (EvProp(preview, "risk", out var riskInfo))
        {
            string riskBefore = EvText(riskInfo, "scoreBefore");
            string riskAfter = EvText(riskInfo, "scoreAfter");
            if (riskBefore.Length > 0 || riskAfter.Length > 0) sb.AppendLine($"该知识点遗忘风险：{(riskBefore.Length > 0 ? riskBefore : "—")} → {(riskAfter.Length > 0 ? riskAfter : "—")}");
        }
        if (EvProp(preview, "verification", out var verificationRows) && verificationRows.ValueKind == JsonValueKind.Array)
        {
            foreach (var note in verificationRows.EnumerateArray())
            {
                if (note.ValueKind == JsonValueKind.String) sb.AppendLine("提示：" + (note.GetString() ?? ""));
            }
        }
        sb.AppendLine("只改这一道题的证据；其他题目、自评、学习笔记、原报告与导出保持不变。预览与确认都不会调用模型。");
        return sb.ToString().Trim();
    }

    private void ShowEvidencePreview(JsonElement preview, string kind, string eventId, string candidateId, string correctOutcome, string version)
    {
        _evidencePreviewKind = kind;
        _evidencePreviewEventId = eventId;
        _evidencePreviewCandidateId = candidateId;
        _evidencePreviewOutcome = correctOutcome;
        _evidencePreviewVersion = version;
        EvidencePreviewText.Text = BuildEvidencePreviewText(preview);
        EvidenceConfirmButton.IsEnabled = version.Length > 0;
        EvidenceKeepButton.IsEnabled = true;
        EvidencePreviewPanel.Visibility = Visibility.Visible;
        _evidenceNotice = "";
        EvidenceNotice.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- preview / confirm / keep

    private async Task PreviewEvidenceEventAsync(string eventId, string correctOutcome)
    {
        if (_evidenceBusy || !Current || service is not { } backend) return;
        _evidenceBusy = true;
        try
        {
            var body = new Dictionary<string, object?>
            {
                ["eventId"] = eventId,
                ["correctOutcome"] = correctOutcome,
                ["reason"] = "misjudged",
            };
            var result = await backend.Round2Request(HttpMethod.Post, "round2/evidence/corrections/preview", body, Token);
            if (!Current) return;
            if (EvProp(result, "preview", out var preview))
            {
                ShowEvidencePreview(preview, "event", eventId, "", correctOutcome, EvStr(result, "version"));
            }
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            ClearEvidencePreview();
            EvidencePreviewText.Text = ex is ServiceError ? ex.Message : "无法读取更正预览，请稍后重试。";
            EvidencePreviewPanel.Visibility = Visibility.Visible;
            EvidenceConfirmButton.IsEnabled = false;
            EvidenceKeepButton.IsEnabled = false;
        }
        finally { _evidenceBusy = false; }
    }

    private async Task PreviewEvidenceCandidateAsync(string candidateId)
    {
        if (_evidenceBusy || !Current || service is not { } backend) return;
        _evidenceBusy = true;
        try
        {
            var body = new Dictionary<string, object?> { ["previewOnly"] = true };
            var result = await backend.Round2Request(HttpMethod.Post,
                "round2/evidence/candidates/" + Uri.EscapeDataString(candidateId) + "/preview", body, Token);
            if (!Current) return;
            if (EvProp(result, "preview", out var preview) && EvProp(preview, "evidence", out var evidence))
            {
                ShowEvidencePreview(preview, "candidate", EvStr(evidence, "id"), candidateId, EvStr(evidence, "to"), EvStr(result, "version"));
            }
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            ClearEvidencePreview();
            EvidencePreviewText.Text = ex is ServiceError ? ex.Message : "无法读取这条建议的影响，请稍后重试。";
            EvidencePreviewPanel.Visibility = Visibility.Visible;
            EvidenceConfirmButton.IsEnabled = false;
            EvidenceKeepButton.IsEnabled = false;
        }
        finally { _evidenceBusy = false; }
    }

    private void EvidenceConfirmClick(object sender, RoutedEventArgs e) => _ = ConfirmEvidenceAsync();

    private void EvidenceKeepClick(object sender, RoutedEventArgs e) => _ = KeepEvidenceAsync();

    private async Task ConfirmEvidenceAsync()
    {
        if (_evidenceBusy || !Current || service is not { } backend) return;
        if (_evidencePreviewKind.Length == 0 || _evidencePreviewVersion.Length == 0)
        {
            EvidencePreviewText.Text = "请先点击“查看影响”完成预览，再确认更正。";
            return;
        }
        _evidenceBusy = true;
        CoachStatus.Text = "正在确认更正…";
        try
        {
            string requestId = Guid.NewGuid().ToString("N");
            JsonElement result;
            if (_evidencePreviewKind == "candidate")
            {
                var body = new Dictionary<string, object?>
                {
                    ["version"] = _evidencePreviewVersion,
                    ["requestId"] = requestId,
                };
                result = await backend.Round2Request(HttpMethod.Post,
                    "round2/evidence/candidates/" + Uri.EscapeDataString(_evidencePreviewCandidateId) + "/confirm", body, Token);
            }
            else
            {
                var body = new Dictionary<string, object?>
                {
                    ["eventId"] = _evidencePreviewEventId,
                    ["correctOutcome"] = _evidencePreviewOutcome,
                    ["reason"] = "misjudged",
                    ["version"] = _evidencePreviewVersion,
                    ["requestId"] = requestId,
                };
                result = await backend.Round2Request(HttpMethod.Post, "round2/evidence/corrections/confirm", body, Token);
            }
            if (!Current) return;
            string notice = EvFlag(result, "processing")
                ? "更正处理中：部分步骤尚未完成，已保存你的确认；稍后刷新或重试，系统会继续完成剩余步骤，不会重复计分。"
                : "已确认更正：只改了这道题；复习队列、掌握度历史、风险与建议已按剩余证据重算。";
            ClearEvidencePreview();
            _evidenceNotice = notice;
            Reload();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (ServiceError ex)
        {
            // 409 陈旧版本等：必须重新预览，不能沿用旧预览确认；本次没有写入。
            _evidencePreviewVersion = "";
            EvidenceConfirmButton.IsEnabled = false;
            EvidencePreviewText.Text = ex.Message + "\n本次没有写入任何更正。请重新点击“查看影响”后再确认。";
        }
        catch (Exception)
        {
            _evidencePreviewVersion = "";
            EvidenceConfirmButton.IsEnabled = false;
            EvidencePreviewText.Text = "更正确认未完成，本次没有写入。请稍后重新预览。";
        }
        finally { _evidenceBusy = false; }
    }

    private async Task KeepEvidenceAsync()
    {
        if (_evidenceBusy || !Current || service is not { } backend || _evidencePreviewKind.Length == 0) return;
        _evidenceBusy = true;
        try
        {
            if (_evidencePreviewKind == "candidate")
            {
                await backend.Round2Request(HttpMethod.Post,
                    "round2/evidence/candidates/" + Uri.EscapeDataString(_evidencePreviewCandidateId) + "/dismiss",
                    new Dictionary<string, object?> { ["status"] = "kept" }, Token);
            }
            else
            {
                await backend.Round2Request(HttpMethod.Post, "round2/evidence/corrections/reject",
                    new Dictionary<string, object?> { ["eventId"] = _evidencePreviewEventId }, Token);
            }
            if (!Current) return;
            ClearEvidencePreview();
            _evidenceNotice = "已暂时保留原判断：没有改动任何证据、错题、掌握度、记忆或建议。";
            Reload();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (Current) EvidencePreviewText.Text = ex is ServiceError ? ex.Message : "暂未完成，请稍后重试。";
        }
        finally { _evidenceBusy = false; }
    }

    private async Task DismissEvidenceCandidateAsync(string candidateId)
    {
        if (_evidenceBusy || !Current || service is not { } backend) return;
        _evidenceBusy = true;
        try
        {
            await backend.Round2Request(HttpMethod.Post,
                "round2/evidence/candidates/" + Uri.EscapeDataString(candidateId) + "/dismiss",
                new Dictionary<string, object?> { ["status"] = "kept" }, Token);
            if (!Current) return;
            ClearEvidencePreview();
            _evidenceNotice = "已暂时保留这条建议：没有改动任何证据或学习记录。";
            Reload();
        }
        catch (OperationCanceledException) { }
        catch (AuthRequired) { if (Current) CoachStatus.Text = "登录已失效，请重新登录。"; }
        catch (Exception ex)
        {
            if (!Current) return;
            _evidenceNotice = ex is ServiceError ? ex.Message : "暂时保留未完成，请稍后重试。";
            EvidenceNotice.Text = _evidenceNotice;
            EvidenceNotice.Visibility = Visibility.Visible;
        }
        finally { _evidenceBusy = false; }
    }
}
