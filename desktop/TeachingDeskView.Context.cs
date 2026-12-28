using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

// 5A/5B/5C：在原版「备课设计」页内以浮层提供教学背景（课题背景模板、班级档案、长期偏好）
// 与「实际授课进度」的确认入口；确认后的内容通过 BuildContextPromptAsync 进入生成请求。
// 所有数据都读写第二轮本地服务的 /round2/teaching 接口，桌面端不在本地推算偏好或进度。
public partial class TeachingDeskView
{
    internal bool ContextVisible => contextUiOverlay?.Visibility == Visibility.Visible;
    internal bool ContextBusy => contextBusy;
    internal string ContextRound2Id => contextRound2Id;
    internal string ContextLastMessage => contextMessage;
    internal string LastContextPrompt { get; private set; } = "";

    private Grid? contextHost;
    private StackPanel? contextBody;
    private string contextRound2Id = "";
    private string contextMessage = "";
    private bool contextBusy;
    private string contextSuggestionId = "";
    private string contextSuggestionStatus = "";
    private readonly List<(string Topic, string State)> contextSuggestionItems = new();
    private int contextLoadToken;
    // Project/session epoch: every close, project switch or reset invalidates old async results.
    private int contextEpoch;
    // Owner token for contextBusy so a late operation never clears a newer operation's busy flag.
    private int contextBusyOwner;
    private int contextBusySeq;
    private string contextObsText = "";
    private string contextObsLastChangeId = "";
    private string contextObsLastKey = "";
    private string contextObsLastValue = "";
    private string contextObsLastScope = "";
    private string contextObsLastScopeValue = "";
    private readonly List<(string ChangeId, string Key, string Value, string Scope, string ScopeValue)> contextObsBatch = new();
    private string contextProgressText = "";
    private string contextUpdateDuration = "";
    private string contextUpdateBackground = "";
    // 当前课题目录里已生效的值（用于记录「真正发生改变」的字段，避免把未变化的字段当作一致修改证据）。
    private string contextArchivedDuration = "";
    private string contextArchivedBackground = "";
    private bool contextPersistPending;
    private string contextPersistDuration = "";
    private string contextPersistBackground = "";
    private string contextPersistPreview = "";
    // 5A 仅本次生效：一次性任务快照（只在内存中；下一次生成任务提交时使用一次后失效；不写课题/班级/模板/偏好/进度）。
    private JsonElement? contextTaskSnapshot;
    private string contextTaskSnapshotProjectId = "";
    // 本次生成的有效值（已确认课题/快照有效值，用于让原始 prompt 与追加块同源；只影响本次生成，不改写持久字段）。
    private int? contextEffectiveDurationMin;
    private string? contextEffectiveBackground;

    private static readonly (string Key, string Label)[] ProgressStates = new[]
    {
        ("done", "已完成"), ("partial", "部分完成"), ("pending", "待讲"),
    };

    private static string StateLabel(string state) => state switch
    {
        "done" => "已完成",
        "partial" => "部分完成",
        "pending" => "待讲",
        _ => state,
    };

    private static string ScopeLabel(string scope) => scope switch
    {
        "subject" => "学科",
        "grade" => "年级",
        "class" => "班级",
        _ => "通用",
    };

    private void InitializeContextUi()
    {
        if (Content is not DockPanel dock) return;
        var host = dock.Children.OfType<Grid>().LastOrDefault();
        if (host == null) return;
        contextHost = host;
        var panel = new DockPanel { Margin = new Thickness(4) };
        panel.SetValue(Panel.ZIndexProperty, 60);

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(4, 2, 4, 10) };
        var close = ContextButton("返回课题", "TeachingContextClose", () => CloseContext(), primary: true, whileBusy: true);
        close.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = "教学背景与进度", FontSize = 22, FontWeight = FontWeights.Bold, Foreground = Ink });
        titles.Children.Add(new TextBlock
        {
            Text = "教学背景与进度（模板 · 班级 · 长期偏好 · 实际进度）",
            FontSize = 12, Foreground = Muted, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(titles);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(2, 0, 2, 2) };
        contextBody = new StackPanel();
        scroll.Content = contextBody;
        panel.Children.Add(scroll);

        var overlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0xFB, 0xFD, 0xFD)),
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 14, 18, 12),
            Child = panel,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(overlay, "TeachingContextOverlay");
        AutomationProperties.SetName(overlay, "教学背景与进度");
        // 套用模板冲突预览只对「套用/确认冲突并套用」有效；点了其他任何按钮就撤销待确认状态，避免旧预览残留。
        overlay.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is Button clicked)
            {
                var aid = AutomationProperties.GetAutomationId(clicked);
                if (aid != "TeachingContextApplyTemplate" && aid != "TeachingContextConfirmMerge") pendingTemplateId = "";
            }
        }));
        contextHost.Children.Add(overlay);
        contextUiOverlay = overlay;
    }

    private Border? contextUiOverlay;

    private void ContextButtonClick(object sender, RoutedEventArgs e)
    {
        if (current == null || IsStandalone) return;
        if (contextUiOverlay == null) InitializeContextUi();
        if (contextUiOverlay == null) return;
        // Opening is idempotent: repeated clicks keep the live editor/loader instead of resetting it.
        if (contextUiOverlay.Visibility == Visibility.Visible) return;
        // Only one overlay may be visible; closing the outcome overlay is refused while it has
        // unsaved draft edits (the outcome overlay stays on top with its retry buttons).
        if (!TryCloseOutcomeForContext()) return;
        CloseContextNow(clearBody: true);
        contextEpoch++;
        contextUiOverlay.Visibility = Visibility.Visible;
        contextRound2Id = "";
        contextBoundClass = "";
        pendingTemplateId = "";
        contextSuggestionId = "";
        contextSuggestionStatus = "";
        contextSuggestionItems.Clear();
        contextMessage = "";
        contextObsText = "";
        contextObsLastChangeId = "";
        contextObsLastKey = "";
        contextObsLastValue = "";
        contextObsLastScope = "";
        contextObsLastScopeValue = "";
        contextProgressText = "";
        contextUpdateDuration = "";
        contextUpdateBackground = "";
        contextPersistPending = false;
        contextPersistDuration = "";
        contextPersistBackground = "";
        contextPersistPreview = "";
        _ = LoadContextAsync();
    }

    private void CloseContext()
    {
        CloseContextNow(clearBody: false);
    }

    private void CloseContextNow(bool clearBody)
    {
        contextEpoch++;
        contextLoadToken++;
        contextBusyOwner = 0;
        contextBusy = false;
        contextBusySeq++;
        if (contextUiOverlay != null) contextUiOverlay.Visibility = Visibility.Collapsed;
        if (clearBody) contextBody?.Children.Clear();
    }

    private void CloseContextClick(object sender, RoutedEventArgs e) => CloseContext();

    // ---------------------------------------------------------------- HTTP helpers

    private async Task<JsonElement> Teach2(HttpMethod method, string path, IDictionary<string, object?>? body, CancellationToken ct)
    {
        var service = backend ?? throw new ServiceError("本地服务尚未连接。");
        return await service.Round2Request(method, "round2/teaching" + path, body, ct);
    }

    private static string Str(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return "";
        if (!el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };
    }

    private static JsonElement? Obj(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Object) return null;
        return v;
    }

    private static JsonElement[] Arr(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object) return Array.Empty<JsonElement>();
        if (!el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return Array.Empty<JsonElement>();
        return v.EnumerateArray().ToArray();
    }

    private static JsonElement[] Items(JsonElement el) => Arr(el, "items");

    private static string CurrentRound2ProjectId(JsonElement projects, string desktopId)
    {
        string best = "", bestAt = "";
        foreach (var p in Items(projects))
        {
            if (Str(p, "desktopId") != desktopId) continue;
            var at = Str(p, "updatedAt");
            if (best.Length == 0 || string.CompareOrdinal(at, bestAt) > 0) { best = Str(p, "id"); bestAt = at; }
        }
        return best;
    }

    private int ContextDuration(TeachingProject p)
    {
        var digits = new string((p.Duration ?? "").Where(char.IsDigit).ToArray());
        if (int.TryParse(digits, out var value) && value >= 5 && value <= 600) return value;
        var design = new string((p.DesignDuration ?? "").Where(char.IsDigit).ToArray());
        if (int.TryParse(design, out var dv) && dv >= 5 && dv <= 600) return dv;
        return 45;
    }

    private Dictionary<string, object?> NewProjectBody(TeachingProject p, string? templateId = null, string? classId = null, bool confirmClassMerge = false)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = p.DisplayTitle,
            ["subject"] = p.Subject ?? "",
            ["grade"] = p.Grade ?? "",
            ["desktopId"] = p.Id,
        };
        if (!string.IsNullOrWhiteSpace(templateId)) body["templateId"] = templateId;
        else
        {
            body["durationMin"] = ContextDuration(p);
            if (!string.IsNullOrWhiteSpace(p.LearnerNote)) body["background"] = p.LearnerNote;
            if (!string.IsNullOrWhiteSpace(p.DesignGoal)) body["goals"] = new[] { p.DesignGoal };
        }
        if (!string.IsNullOrWhiteSpace(classId)) body["classId"] = classId;
        if (confirmClassMerge) body["confirmClassMerge"] = true;
        return body;
    }

    private async Task<string> EnsureBoundProjectAsync(TeachingProject p, CancellationToken ct)
    {
        if (contextRound2Id.Length > 0) return contextRound2Id;
        var epoch = contextEpoch;
        var projects = await Teach2(HttpMethod.Get, "/projects", null, ct);
        if (epoch != contextEpoch || !ReferenceEquals(current, p)) return "";
        var id = CurrentRound2ProjectId(projects, p.Id);
        if (id.Length == 0)
        {
            var created = await Teach2(HttpMethod.Post, "/projects", NewProjectBody(p), ct);
            if (epoch != contextEpoch || !ReferenceEquals(current, p)) return "";
            id = Obj(created, "project") is { } proj ? Str(proj, "id") : "";
        }
        contextRound2Id = id;
        return id;
    }

    // ---------------------------------------------------------------- load & render

    private async Task LoadContextAsync()
    {
        var p = current;
        var service = backend;
        if (p == null || service == null) return;
        var my = ++contextLoadToken;
        var epoch = contextEpoch;
        var ct = token;
        bool Current() => my == contextLoadToken && epoch == contextEpoch && ReferenceEquals(p, current);
        try
        {
            var templates = await Teach2(HttpMethod.Get, "/templates", null, ct);
            var classes = await Teach2(HttpMethod.Get, "/classes", null, ct);
            var prefs = await Teach2(HttpMethod.Get, "/preferences", null, ct);
            var projects = await Teach2(HttpMethod.Get, "/projects", null, ct);
            if (!Current()) return;
            var id = CurrentRound2ProjectId(projects, p.Id);
            if (id.Length == 0)
            {
                // 先展示已存在的模板/班级，绑定在教师点选或套用时建立，避免打开即写课题。
                contextRound2Id = "";
                RenderContext(p, templates, classes, prefs, null, null, "");
                return;
            }
            contextRound2Id = id;
            var ctx = await Teach2(HttpMethod.Get, "/projects/" + Uri.EscapeDataString(id) + "/context", null, ct);
            var classId = Str(ctx, "classId");
            JsonElement? progress = null;
            if (classId.Length > 0)
            {
                try { progress = await Teach2(HttpMethod.Get, "/progress/" + Uri.EscapeDataString(classId), null, ct); }
                catch (ServiceError) { progress = null; }
            }
            if (!Current()) return;
            RenderContext(p, templates, classes, prefs, ctx, progress, id);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!Current()) return;
            contextMessage = ex is ServiceError or HttpRequestException ? ex.Message : "读取教学背景失败：" + ex.Message;
            if (contextBody != null)
            {
                contextBody.Children.Clear();
                contextBody.Children.Add(NoteText(contextMessage, Danger));
            }
        }
    }

    private void RenderContext(TeachingProject p, JsonElement templates, JsonElement classes, JsonElement prefs, JsonElement? ctx, JsonElement? progress, string boundId)
    {
        if (contextBody == null) return;
        contextBody.Children.Clear();
        if (contextMessage.Length > 0) contextBody.Children.Add(NoteText(contextMessage, Teal));
        // 5A 套用模板与班级资料冲突时的预览确认：随消息一起重绘，确保冲突字段与确认按钮在界面上可见。
        if (pendingTemplateId.Length > 0) contextBody.Children.Add(BuildMergePreviewRow(p));
        contextBody.Children.Add(NoteText($"当前桌面课题：{p.DisplayTitle} · 学科 {p.Subject} · 年级 {p.Grade} · 学情 {(p.LearnerNote.Length > 0 ? Shorten(p.LearnerNote, 40) : "（未填）")}" +
                                         (boundId.Length > 0 ? $" · 已绑定教学课题 {boundId}" : " · 尚未建立教学课题（套用模板或选定班级时建立）"), Muted, 11.5));

        var classes_ = Items(classes);
        var templates_ = Items(templates);
        var prefs_ = Items(prefs);
        string ScopeDisplay(JsonElement pr)
        {
            var sc = Str(pr, "scope");
            var sv = Str(pr, "scopeValue");
            if (sc == "class" && sv.Length > 0)
            {
                foreach (var c in classes_)
                    if (Str(c, "id") == sv) { sv = Str(c, "name"); break; }
            }
            return ScopeLabel(sc) + (sv.Length > 0 ? "(" + sv + ")" : "");
        }
        string selectedClass = ctx is { } c0 ? Str(c0, "classId") : "";
        contextBoundClass = selectedClass;
        string appliedTemplate = ctx is { } c1 ? Str(c1, "templateId") : "";
        contextArchivedDuration = ctx is { } cA ? Str(cA, "durationMin") : "";
        contextArchivedBackground = ctx is { } cB ? Str(cB, "background") : "";

        // ---------------- 课题背景与模板
        contextBody.Children.Add(SectionTitle("课题背景与模板"));
        var tplRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var tplCombo = new ComboBox { Width = ContextControlWidth(360), FontSize = 12.5, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(tplCombo, "TeachingContextTemplateCombo");
        int selectedTplIndex = -1;
        for (int i = 0; i < templates_.Length; i++)
        {
            var t = templates_[i];
            var label = $"{Str(t, "title")} · {Str(t, "subject")} {Str(t, "grade")} · {Str(t, "durationMin")} 分钟";
            tplCombo.Items.Add(new ComboBoxItem { Content = label, Tag = Str(t, "id") });
            if (Str(t, "id") == appliedTemplate) selectedTplIndex = i;
        }
        if (selectedTplIndex >= 0) tplCombo.SelectedIndex = selectedTplIndex;
        else if (tplCombo.Items.Count > 0) tplCombo.SelectedIndex = 0;
        tplRow.Children.Add(tplCombo);
        tplRow.Children.Add(ContextButton("套用为本次课题", "TeachingContextApplyTemplate", () => _ = ApplyTemplateClickAsync(p, tplCombo)));
        contextBody.Children.Add(tplRow);
        var saveRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        saveRow.Children.Add(ContextButton("把当前课题存为模板", "TeachingContextSaveTemplate", () => _ = SaveTemplateClickAsync(p)));
        saveRow.Children.Add(NoteText("  模板是起点；本次对课题的修改（临时覆盖）不回写模板。", Muted, 11.5));
        contextBody.Children.Add(saveRow);

        // 模板管理：选中的模板可直接编辑或删除（删除不影响已建立的课题快照）
        var tplEditRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var tplTitleBox = ContextBox("模板标题", 120); AutomationProperties.SetAutomationId(tplTitleBox, "TeachingContextEditTemplateTitle");
        var tplDurBox = ContextBox("模板课时（分钟）", 100); AutomationProperties.SetAutomationId(tplDurBox, "TeachingContextEditTemplateDuration");
        var tplBgBox = ContextBox("模板背景", 200); AutomationProperties.SetAutomationId(tplBgBox, "TeachingContextEditTemplateBackground");
        var selTplTag = (tplCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        foreach (var t in templates_)
        {
            if (Str(t, "id") != selTplTag) continue;
            tplTitleBox.Text = Str(t, "title"); tplDurBox.Text = Str(t, "durationMin"); tplBgBox.Text = Str(t, "background");
            break;
        }
        tplEditRow.Children.Add(tplTitleBox); tplEditRow.Children.Add(tplDurBox); tplEditRow.Children.Add(tplBgBox);
        tplEditRow.Children.Add(ContextButton("保存模板修改", "TeachingContextEditTemplate", () => _ = EditTemplateClickAsync(tplCombo, tplTitleBox, tplDurBox, tplBgBox), enabled: templates_.Length > 0));
        tplEditRow.Children.Add(ContextButton("删除模板", "TeachingContextDeleteTemplate", () => _ = DeleteTemplateClickAsync(tplCombo), enabled: templates_.Length > 0));
        contextBody.Children.Add(tplEditRow);
        if (ctx is { } cx)
        {
            var bg = Str(cx, "background");
            contextBody.Children.Add(NoteText($"已套用：{(appliedTemplate.Length > 0 ? appliedTemplate : "（未套用模板）")} · 课时 {Str(cx, "durationMin")} 分钟 · 背景：{(bg.Length > 0 ? Shorten(bg, 60) : "（未填，可直接生成）")}", Ink, 12));
        }
        else contextBody.Children.Add(NoteText("尚未绑定：点「套用为本次课题」后按所选模板生成本次课题（不改模板；与班级资料冲突会先预览确认）。", Muted, 12));

        // 5A 本次调整：仅本次生效 或 持续调整当前课题（需确认；拒绝保持原值）
        var updRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 2) };
        var updDur = ContextBox("本次课时（分钟）", 110);
        AutomationProperties.SetAutomationId(updDur, "TeachingContextUpdateDuration");
        updDur.Text = contextUpdateDuration.Length > 0 ? contextUpdateDuration : (ctx is { } cD ? Str(cD, "durationMin") : ContextDuration(p).ToString());
        updDur.TextChanged += (_, _) => contextUpdateDuration = updDur.Text;
        var updBg = ContextBox("本次课题背景", 300);
        AutomationProperties.SetAutomationId(updBg, "TeachingContextUpdateBackground");
        updBg.Text = contextUpdateBackground.Length > 0 ? contextUpdateBackground : (ctx is { } cUpdBg && Str(cUpdBg, "background").Length > 0 ? Str(cUpdBg, "background") : (p.LearnerNote ?? ""));
        updBg.TextChanged += (_, _) => contextUpdateBackground = updBg.Text;
        updRow.Children.Add(updDur); updRow.Children.Add(updBg);
        updRow.Children.Add(ContextButton("仅本次生效", "TeachingContextUpdateTemp", () => _ = UpdateProjectClickAsync(p, updDur, updBg, "temporary")));
        updRow.Children.Add(ContextButton("持续调整本课题", "TeachingContextUpdatePersist", () => _ = UpdateProjectClickAsync(p, updDur, updBg, "persistent")));
        contextBody.Children.Add(updRow);
        contextBody.Children.Add(NoteText("「仅本次生效」只准备一次性任务快照：只用于下一次生成任务，不改写课题、班级、模板、偏好或已确认进度，生成提交后自动失效；「持续调整本课题」会改变本课题后续生成，一律先预览跨任务影响并确认（也可拒绝，保持原值），不影响模板、历史快照与其他课题。", Muted, 11.5));
        if (contextPersistPending)
        {
            var pendingBox = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            var previewText = contextPersistPreview.Length > 0
                ? contextPersistPreview
                : $"课时 {contextPersistDuration} 分钟 · 背景：{Shorten(contextPersistBackground, 40)}";
            pendingBox.Children.Add(NoteText($"跨任务影响预览（确认后本课题后续生成都将使用新值；仅影响当前课题，不改模板、历史快照与其他课题；拒绝保持原值）：{previewText}", Amber, 12));
            pendingBox.Children.Add(ContextButton("确认更新本课题", "TeachingContextConfirmUpdate", () => _ = ConfirmUpdateClickAsync(p), primary: true));
            pendingBox.Children.Add(ContextButton("拒绝更新", "TeachingContextRejectUpdate", () => _ = RejectUpdateClickAsync()));
            contextBody.Children.Add(pendingBox);
        }
        if (contextTaskSnapshot is { } pendingSnap && contextTaskSnapshotProjectId == p.Id)
        {
            var snapBox = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            snapBox.Children.Add(NoteText("待用的一次性任务快照（仅下一次生成任务生效；尚未写入课题、班级、模板、偏好与进度）：" + DescribeTaskSnapshot(pendingSnap), Amber, 12));
            snapBox.Children.Add(ContextButton("清除一次性快照", "TeachingContextClearSnapshot", () => _ = ClearSnapshotClickAsync()));
            contextBody.Children.Add(snapBox);
        }

        // ---------------- 班级档案
        contextBody.Children.Add(SectionTitle("班级档案（可选）"));
        var clsRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var clsCombo = new ComboBox { Width = ContextControlWidth(300), FontSize = 12.5, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(clsCombo, "TeachingContextClassCombo");
        clsCombo.Items.Add(new ComboBoxItem { Content = "（不指定班级）", Tag = "" });
        int selectedClsIndex = 0;
        for (int i = 0; i < classes_.Length; i++)
        {
            var k = classes_[i];
            clsCombo.Items.Add(new ComboBoxItem { Content = $"{Str(k, "name")} · {Str(k, "grade")} · {Str(k, "schoolYear")}", Tag = Str(k, "id") });
            if (Str(k, "id") == selectedClass) selectedClsIndex = i + 1;
        }
        clsCombo.SelectedIndex = selectedClsIndex;
        clsRow.Children.Add(clsCombo);
        clsRow.Children.Add(ContextButton("选定班级", "TeachingContextBindClass", () => _ = BindClassClickAsync(p, clsCombo)));
        contextBody.Children.Add(clsRow);
        if (ctx is { } cc && Obj(cc, "class") is { } klass)
        {
            var kbg = Str(klass, "background");
            contextBody.Children.Add(NoteText($"当前班级：{Str(klass, "name")} · {Str(klass, "grade")} · {Str(klass, "schoolYear")} · 班级背景：{(kbg.Length > 0 ? Shorten(kbg, 50) : "（未填）")}", Ink, 12));
        }
        else contextBody.Children.Add(NoteText("同一课题换到另一个班级时，进度与适用偏好随班级切换、互不混用。", Muted, 12));

        var newClsRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 2) };
        var nameBox = ContextBox("班级名，如 三班", 110);
        var gradeBox = ContextBox("年级", 90);
        var yearBox = ContextBox("学年，如 2025", 100);
        var cbgBox = ContextBox("班级背景（可选）", 200);
        AutomationProperties.SetAutomationId(nameBox, "TeachingContextNewClassName");
        AutomationProperties.SetAutomationId(gradeBox, "TeachingContextNewClassGrade");
        AutomationProperties.SetAutomationId(yearBox, "TeachingContextNewClassYear");
        AutomationProperties.SetAutomationId(cbgBox, "TeachingContextNewClassBg");
        newClsRow.Children.Add(nameBox); newClsRow.Children.Add(gradeBox); newClsRow.Children.Add(yearBox); newClsRow.Children.Add(cbgBox);
        newClsRow.Children.Add(ContextButton("新建班级", "TeachingContextCreateClass", () => _ = CreateClassClickAsync(p, nameBox, gradeBox, yearBox, cbgBox)));
        contextBody.Children.Add(newClsRow);
        var clsEditRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
        clsEditRow.Children.Add(ContextButton("保存所选班级修改", "TeachingContextEditClass", () => _ = EditClassClickAsync(p, clsCombo, nameBox, gradeBox, yearBox, cbgBox), enabled: classes_.Length > 0));
        clsEditRow.Children.Add(ContextButton("删除所选班级", "TeachingContextDeleteClass", () => _ = DeleteClassClickAsync(clsCombo), enabled: classes_.Length > 0));
        clsEditRow.Children.Add(NoteText("  修改/删除只作用于班级档案；已保存的课题与进度快照不会被回写。", Muted, 11.5));
        contextBody.Children.Add(clsEditRow);

        // ---------------- 长期偏好
        contextBody.Children.Add(SectionTitle("长期偏好（只有教师明确确认后才生效）"));
        var suggested = prefs_.Where(x => Str(x, "status") == "suggested").ToArray();
        var confirmed = prefs_.Where(x => Str(x, "status") == "confirmed").ToArray();
        contextBody.Children.Add(NoteText($"待确认建议 {suggested.Length} 条 · 已确认生效 {confirmed.Length} 条", Muted, 11.5, new Thickness(0, 0, 0, 4)));
        foreach (var pr in suggested)
        {
            var pid = Str(pr, "id");
            var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(NoteText($"建议：{Str(pr, "key")} = {Shorten(Str(pr, "value"), 30)} · 范围 {ScopeDisplay(pr)} · 证据 {Str(pr, "evidenceCount")} 次{(Str(pr, "explicit") == "true" ? " · 明确长期表达" : "")}", Ink, 12));
            var prefScope = new ComboBox { Width = 128, FontSize = 12, Margin = new Thickness(4, 0, 4, 0) };
            AutomationProperties.SetAutomationId(prefScope, "TeachingContextPrefScope");
            var scopeOptions = new (string Value, string Label)[]
            {
                ("general", "通用"), ("subject", "学科：" + (p.Subject ?? "")), ("grade", "年级：" + (p.Grade ?? "")),
                ("class", "班级：" + (selectedClass.Length > 0 ? selectedClass : "未选")),
            };
            var currentScope = Str(pr, "scope");
            for (var si = 0; si < scopeOptions.Length; si++)
            {
                prefScope.Items.Add(new ComboBoxItem { Content = scopeOptions[si].Label, Tag = scopeOptions[si].Value });
                if (scopeOptions[si].Value == currentScope) prefScope.SelectedIndex = si;
            }
            if (prefScope.SelectedIndex < 0) prefScope.SelectedIndex = 0;
            row.Children.Add(prefScope);
            row.Children.Add(ContextButton("按所选范围确认", "TeachingContextConfirmPrefScope", () =>
            {
                var picked = (prefScope.SelectedItem as ComboBoxItem)?.Tag as string ?? "general";
                var pickedValue = picked switch { "subject" => p.Subject ?? "", "grade" => p.Grade ?? "", "class" => selectedClass, _ => "" };
                if (picked == "class" && pickedValue.Length == 0) { contextMessage = "范围选了班级：请先在上方选定班级。"; _ = LoadContextAsync(); return; }
                _ = ConfirmPrefClickAsync(p, pid, picked, pickedValue, false);
            }));
            row.Children.Add(ContextButton("确认", "TeachingContextConfirmPref", () => _ = ConfirmPrefClickAsync(p, pid, Str(pr, "scope"), Str(pr, "scopeValue"), false)));
            row.Children.Add(ContextButton("改到当前班级后确认", "TeachingContextConfirmPrefClass", () => _ = ConfirmPrefClickAsync(p, pid, "class", selectedClass, true), enabled: selectedClass.Length > 0));
            row.Children.Add(ContextButton("忽略", "TeachingContextRejectPref", () => _ = RejectPrefClickAsync(p, pid)));
            contextBody.Children.Add(row);
        }
        foreach (var pr in confirmed)
        {
            contextBody.Children.Add(NoteText($"已生效：{Str(pr, "key")} = {Shorten(Str(pr, "value"), 36)} · 范围 {ScopeDisplay(pr)}", Teal, 12));
        }
        var obsRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 2) };
        var obsVal = ContextBox("用一句话说长期做法，如：以后每节课都留 5 分钟小结", 330);
        AutomationProperties.SetAutomationId(obsVal, "TeachingContextObserveValue");
        obsVal.Text = contextObsText;
        obsVal.TextChanged += (_, _) => contextObsText = obsVal.Text;
        var obsScope = new ComboBox { Width = 120, FontSize = 12.5, Margin = new Thickness(6, 0, 6, 0) };
        AutomationProperties.SetAutomationId(obsScope, "TeachingContextObserveScope");
        foreach (var (val, label) in new[] { ("", "自动判断范围"), ("general", "通用"), ("subject", "学科"), ("grade", "年级"), ("class", "班级") })
            obsScope.Items.Add(new ComboBoxItem { Content = label, Tag = val });
        obsScope.SelectedIndex = 0;
        obsRow.Children.Add(obsVal); obsRow.Children.Add(obsScope);
        obsRow.Children.Add(ContextButton("记录长期线索", "TeachingContextObserve", () => _ = ObservePrefClickAsync(p, obsVal, obsScope, selectedClass)));
        contextBody.Children.Add(obsRow);
        contextBody.Children.Add(NoteText("说「这次 / 先…」只影响本次任务，不会记为长期偏好；明确说「以后 / 每次 / 长期…」才会生成待确认建议；多次一致修改也会自动建议。拒绝或忽略不生效；确认后才参与生成。", Muted, 11.5));
        if (contextObsLastChangeId.Length > 0 || contextObsBatch.Count > 0)
            contextBody.Children.Add(ContextButton("撤销刚才的长期线索", "TeachingContextUndoObs", () => _ = UndoObsClickAsync(p)));

        // ---------------- 实际授课进度
        contextBody.Children.Add(SectionTitle("实际授课进度（确认后才写入并进入生成）"));
        var progItems = progress is { } pg ? Items(pg) : Array.Empty<JsonElement>();
        if (selectedClass.Length == 0)
        {
            contextBody.Children.Add(NoteText("先在上方选定班级，再记录或建议该班的实际授课进度。", Muted, 12));
        }
        else
        {
            if (progItems.Length == 0) contextBody.Children.Add(NoteText("该班尚无已确认进度（确认前不写入，也不进入生成）。", Muted, 12));
            foreach (var it in progItems)
                contextBody.Children.Add(NoteText($"已确认：{Str(it, "topic")} — {StateLabel(Str(it, "state"))}", Teal, 12));

            if (contextSuggestionId.Length > 0 && contextSuggestionStatus == "suggested")
            {
                contextBody.Children.Add(NoteText($"待确认进度建议：{contextSuggestionId}（可逐项改状态后确认生效，或取消）", Amber, 12, new Thickness(0, 6, 0, 2)));
                var sugList = new StackPanel();
                for (int i = 0; i < contextSuggestionItems.Count; i++)
                {
                    int idx = i;
                    var r = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
                    r.Children.Add(NoteText(contextSuggestionItems[i].Topic, Ink, 12));
                    var stateCombo = new ComboBox { Width = 110, FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
                    AutomationProperties.SetAutomationId(stateCombo, "TeachingContextSuggestionState");
                    for (int s = 0; s < ProgressStates.Length; s++)
                    {
                        stateCombo.Items.Add(new ComboBoxItem { Content = ProgressStates[s].Label, Tag = ProgressStates[s].Key });
                        if (ProgressStates[s].Key == contextSuggestionItems[idx].State) stateCombo.SelectedIndex = s;
                    }
                    stateCombo.SelectionChanged += (_, _) =>
                    {
                        if (stateCombo.SelectedItem is ComboBoxItem { Tag: string key } && idx < contextSuggestionItems.Count)
                            contextSuggestionItems[idx] = (contextSuggestionItems[idx].Topic, key);
                    };
                    r.Children.Add(stateCombo);
                    sugList.Children.Add(r);
                }
                contextBody.Children.Add(sugList);
                var sugBtns = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
                sugBtns.Children.Add(ContextButton("确认进度（让建议生效）", "TeachingContextConfirmProgress", () => _ = ConfirmProgressClickAsync(p), primary: true));
                sugBtns.Children.Add(ContextButton("取消建议", "TeachingContextCancelProgress", () => _ = CancelProgressClickAsync(p)));
                contextBody.Children.Add(sugBtns);
            }
            else
            {
                var progBox = new TextBox
                {
                    TextWrapping = TextWrapping.Wrap, Height = 56, FontSize = 12.5, Padding = new Thickness(8, 6, 8, 6),
                    BorderBrush = Line, BorderThickness = new Thickness(1), Background = Brushes.White, Foreground = Ink,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                };
                AutomationProperties.SetAutomationId(progBox, "TeachingContextProgressInput");
                AutomationProperties.SetName(progBox, "用一句话描述今天的实际授课情况");
                progBox.Text = contextProgressText;
                progBox.TextChanged += (_, _) => contextProgressText = progBox.Text;
                contextBody.Children.Add(progBox);
                contextBody.Children.Add(NoteText("用一句话描述今天的实际授课情况，例如：今天讲完了一次函数图像，性质只讲了一半，下次讲性质。点下面按钮从描述中提取「已完成 / 部分完成 / 待讲」建议；只生成建议、不会写进度，确认后才生效。", Muted, 11.5, new Thickness(0, 4, 0, 4)));
                contextBody.Children.Add(ContextButton("从描述提取进度建议", "TeachingContextSuggestProgress", () => _ = SuggestProgressClickAsync(p, progBox)));
            }
        }

        // ---------------- 本次生成将使用
        contextBody.Children.Add(SectionTitle("本次生成将使用（已确认）"));
        contextBody.Children.Add(NoteText(DescribeContext(ctx, progress), Ink, 12, new Thickness(0, 0, 0, 10)));

        var footer = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
        footer.Children.Add(ContextButton("刷新", "TeachingContextRefresh", () => _ = LoadContextAsync()));
        footer.Children.Add(ContextButton("关闭并返回课题", "TeachingContextCloseBottom", () => CloseContext(), primary: true));
        contextBody.Children.Add(footer);
    }

    private static string DescribeContext(JsonElement? ctx, JsonElement? progress)
    {
        if (ctx is not { } c) return "尚未绑定教学课题：当前课题将按原版流程生成（不含模板/班级/偏好/进度）。";
        var sb = new StringBuilder();
        var bg = Str(c, "background");
        sb.Append($"课时 {Str(c, "durationMin")} 分钟 · 背景：{(bg.Length > 0 ? bg : "（未填）")}");
        if (Obj(c, "class") is { } k) sb.Append($" · 班级：{Str(k, "name")}（{Str(k, "grade")}）");
        var parts = new List<string>();
        if (c.TryGetProperty("preferences", out var pv) && pv.ValueKind == JsonValueKind.Array)
        {
            foreach (var pr in pv.EnumerateArray())
                parts.Add($"{Str(pr, "key")}={Shorten(Str(pr, "value"), 24)}");
        }
        sb.Append(" · 已确认长期偏好：" + (parts.Count > 0 ? string.Join("；", parts) : "无"));
        var prog = new List<string>();
        if (c.TryGetProperty("progress", out var gv) && gv.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in gv.EnumerateArray()) prog.Add($"{Str(it, "topic")} {StateLabel(Str(it, "state"))}");
        }
        sb.Append(" · 已确认实际进度：" + (prog.Count > 0 ? string.Join("；", prog) : "无"));
        sb.Append(" · 冲突时优先级：本次明确要求 > 课题背景 > 已确认长期偏好。");
        _ = progress;
        return sb.ToString();
    }

    // ---------------------------------------------------------------- UI builders

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Ink, Margin = new Thickness(0, 12, 0, 6),
    };

    private static TextBlock NoteText(string text, Brush brush, double size = 12, Thickness? margin = null) => new()
    {
        Text = text, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
        Margin = margin ?? new Thickness(0, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center,
    };

    private double ContextControlWidth(double width) =>
        ActualWidth > 0 && ActualWidth < CompactWidthBreakpoint ? Math.Min(width, Math.Max(120, ActualWidth - 96)) : width;

    private TextBox ContextBox(string hint, double width) => new()
    {
        Width = ContextControlWidth(width), FontSize = 12.5, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 6, 0),
        BorderBrush = Line, BorderThickness = new Thickness(1), Background = Brushes.White, Foreground = Ink,
        ToolTip = hint, VerticalContentAlignment = VerticalAlignment.Center,
    };

    private Button ContextButton(string text, string id, Action click, bool primary = false, bool enabled = true, bool whileBusy = false)
    {
        var b = new Button
        {
            Content = text, FontSize = 12, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0),
            Cursor = System.Windows.Input.Cursors.Hand, IsEnabled = enabled,
            Foreground = primary ? Brushes.White : Teal,
            Background = primary ? Teal : PaleTeal,
            BorderBrush = primary ? Teal : Line,
            BorderThickness = new Thickness(1),
        };
        b.Click += (_, _) => { if (whileBusy || !contextBusy) click(); };
        AutomationProperties.SetAutomationId(b, id);
        AutomationProperties.SetName(b, text);
        return b;
    }

    // ---------------------------------------------------------------- actions

    private async Task SaveTemplateClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            var body = new Dictionary<string, object?>
            {
                ["title"] = $"{p.DisplayTitle} 模板",
                ["subject"] = p.Subject ?? "",
                ["grade"] = p.Grade ?? "",
                ["durationMin"] = ContextDuration(p),
            };
            if (!string.IsNullOrWhiteSpace(p.LearnerNote)) body["background"] = p.LearnerNote;
            if (!string.IsNullOrWhiteSpace(p.DesignGoal)) body["goals"] = new[] { p.DesignGoal };
            var r = await Teach2(HttpMethod.Post, "/templates", body, ct);
            contextMessage = "已把当前课题存为模板：" + Str(Obj(r, "template") ?? default, "id");
            await LoadContextAsync();
        });
    }

    private async Task ApplyTemplateClickAsync(TeachingProject p, ComboBox combo)
    {
        await ContextActionAsync(async ct =>
        {
            if (combo.SelectedItem is not ComboBoxItem { Tag: string templateId } || templateId.Length == 0)
            {
                contextMessage = "请先选择要套用的模板（还没有模板时可先「把当前课题存为模板」）。";
                await LoadContextAsync();
                return;
            }
            var body = NewProjectBody(p, templateId, contextBoundClass);
            var r = await Teach2(HttpMethod.Post, "/projects", body, ct);
            if (Obj(r, "project") is { } proj && Str(proj, "id").Length > 0)
            {
                contextRound2Id = Str(proj, "id");
                pendingTemplateId = "";
                contextMessage = "已按所选模板生成本次课题（模板未被改写）。";
                await LoadContextAsync();
                return;
            }
            if (Obj(r, "classMergePreview") is { } prev)
            {
                var hint = Str(prev, "hint");
                var fields = Arr(prev, "conflicts").Select(c => $"{Str(c, "field")}：{Shorten(Str(c, "current"), 18)} → {Shorten(Str(c, "incoming"), 18)}（{Str(c, "source")}）");
                contextMessage = "套用前请先预览确认冲突：" + string.Join("；", fields) + "。确认后仅本次课题采用，模板不变。";
                // 保存预览并重绘：顶部显示冲突字段（当前值 → 班级资料值）与「确认冲突并套用（仅本次课题）」按钮。
                pendingTemplateId = templateId;
                await LoadContextAsync();
                return;
            }
            pendingTemplateId = "";
            contextMessage = "套用模板未返回课题，请重试。";
            await LoadContextAsync();
        });
    }

    private string pendingTemplateId = "";
    private string contextBoundClass = "";

    private WrapPanel BuildMergePreviewRow(TeachingProject p)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        row.Children.Add(ContextButton("确认冲突并套用（仅本次课题）", "TeachingContextConfirmMerge", () => _ = ConfirmMergeClickAsync(p), primary: true));
        return row;
    }

    private async Task ConfirmMergeClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            if (pendingTemplateId.Length == 0) { contextMessage = "没有待确认的模板冲突。"; await LoadContextAsync(); return; }
            var body = NewProjectBody(p, pendingTemplateId, contextBoundClass, confirmClassMerge: true);
            var r = await Teach2(HttpMethod.Post, "/projects", body, ct);
            if (Obj(r, "project") is { } proj && Str(proj, "id").Length > 0)
            {
                contextRound2Id = Str(proj, "id");
                pendingTemplateId = "";
                contextMessage = "已确认冲突并仅对本次课题套用；模板未被改写。";
            }
            await LoadContextAsync();
        });
    }

    private async Task BindClassClickAsync(TeachingProject p, ComboBox combo)
    {
        await ContextActionAsync(async ct =>
        {
            var classId = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var id = await EnsureBoundProjectAsync(p, ct);
            if (id.Length == 0) { contextMessage = "请先套用模板或保存课题后再选班级。"; await LoadContextAsync(); return; }
            await Teach2(HttpMethod.Patch, "/projects/" + Uri.EscapeDataString(id), new Dictionary<string, object?> { ["classId"] = classId }, ct);
            contextMessage = classId.Length > 0 ? "已把本次备课绑定到所选班级。" : "已清空班级绑定。";
            await LoadContextAsync();
        });
    }

    private async Task CreateClassClickAsync(TeachingProject p, TextBox nameBox, TextBox gradeBox, TextBox yearBox, TextBox bgBox)
    {
        await ContextActionAsync(async ct =>
        {
            var name = (nameBox.Text ?? "").Trim();
            if (name.Length == 0) { contextMessage = "请填写班级名称。"; await LoadContextAsync(); return; }
            var body = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["grade"] = (gradeBox.Text ?? "").Trim(),
                ["schoolYear"] = (yearBox.Text ?? "").Trim(),
                ["background"] = (bgBox.Text ?? "").Trim(),
            };
            var r = await Teach2(HttpMethod.Post, "/classes", body, ct);
            contextMessage = "已新建班级：" + Str(Obj(r, "class") ?? default, "name");
            await LoadContextAsync();
        });
    }

    private async Task ConfirmPrefClickAsync(TeachingProject p, string prefId, string scope, string scopeValue, bool moveToClass)
    {
        await ContextActionAsync(async ct =>
        {
            var body = new Dictionary<string, object?>();
            if (!moveToClass && scope != "general" && scopeValue.Length == 0) { contextMessage = "所选范围缺少范围值（学科/年级/班级）：请先设置当前课题的学科、年级或绑定班级。"; await LoadContextAsync(); return; }
            if (moveToClass)
            {
                if (contextRound2Id.Length == 0) { _ = await EnsureBoundProjectAsync(p, ct); }
                body["scope"] = "class";
                body["classId"] = scopeValue;
            }
            else
            {
                body["scope"] = scope;
                if (scopeValue.Length > 0) body["scopeValue"] = scopeValue;
            }
            var r = await Teach2(HttpMethod.Post, "/preferences/" + Uri.EscapeDataString(prefId) + "/confirm", body, ct);
            contextMessage = Str(r, "superseded") == "true" ? "已确认：同范围已有生效偏好，本次确认替换了它的值。" : "已确认偏好，仅对适用范围生效。";
            await LoadContextAsync();
        });
    }

    private async Task RejectPrefClickAsync(TeachingProject p, string prefId)
    {
        await ContextActionAsync(async ct =>
        {
            await Teach2(HttpMethod.Post, "/preferences/" + Uri.EscapeDataString(prefId) + "/reject", null, ct);
            contextMessage = "已忽略该建议；不影响后续生成。";
            await LoadContextAsync();
        });
    }

    private async Task ObservePrefClickAsync(TeachingProject p, TextBox valBox, ComboBox scopeCombo, string selectedClass)
    {
        await ContextActionAsync(async ct =>
        {
            var text = (valBox.Text ?? "").Trim();
            if (text.Length == 0) { contextMessage = "请先用一句话写下你的长期要求。"; await LoadContextAsync(); return; }
            var scope = (scopeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (scope == "class" && selectedClass.Length == 0) { contextMessage = "范围选了班级：请先在上方选定班级。"; await LoadContextAsync(); return; }
            var interpretBody = new Dictionary<string, object?> { ["text"] = text, ["subject"] = p.Subject ?? "", ["grade"] = p.Grade ?? "" };
            if (selectedClass.Length > 0) interpretBody["classId"] = selectedClass;
            if (scope.Length > 0)
            {
                interpretBody["scope"] = scope;
                if (scope == "class") interpretBody["classId"] = selectedClass;
            }
            var parsed = await Teach2(HttpMethod.Post, "/preferences/interpret", interpretBody, ct);
            if (Str(parsed, "longTerm") != "true")
            {
                contextMessage = "这句话描述的是本次临时要求：只影响当前任务，不会记为长期偏好（未写入）。";
                await LoadContextAsync();
                return;
            }
            var proposals = Arr(parsed, "proposals");
            if (proposals.Length == 0) { contextMessage = "没有从这句话中识别出可长期沿用的偏好内容（未写入）。"; await LoadContextAsync(); return; }
            var proposal = proposals[0];
            var key = Str(proposal, "key");
            var value = Str(proposal, "value");
            var finalScope = Str(parsed, "scope");
            if (finalScope.Length == 0) finalScope = scope.Length > 0 ? scope : "general";
            var finalScopeValue = Str(parsed, "scopeValue");
            var changeId = Guid.NewGuid().ToString("N");
            var body = new Dictionary<string, object?> { ["key"] = key, ["value"] = value, ["scope"] = finalScope, ["changeId"] = changeId, ["explicit"] = true };
            var obsClassId = "";
            var obsScopeValue = "";
            if (finalScope == "class") { obsClassId = finalScopeValue.Length > 0 ? finalScopeValue : selectedClass; body["classId"] = obsClassId; }
            else if (finalScope == "subject") { obsScopeValue = finalScopeValue.Length > 0 ? finalScopeValue : (p.Subject ?? ""); body["scopeValue"] = obsScopeValue; }
            else if (finalScope == "grade") { obsScopeValue = finalScopeValue.Length > 0 ? finalScopeValue : (p.Grade ?? ""); body["scopeValue"] = obsScopeValue; }
            var r = await Teach2(HttpMethod.Post, "/preferences/observations", body, ct);
            contextObsBatch.Clear();
            contextObsLastChangeId = changeId;
            contextObsLastKey = key;
            contextObsLastValue = value;
            contextObsLastScope = finalScope;
            contextObsLastScopeValue = finalScope == "class" ? obsClassId : obsScopeValue;
            contextMessage = Str(r, "suggestionCreated") == "true"
                ? $"已识别为长期表达（范围：{ScopeLabel(finalScope)}）：{key} = {Shorten(value, 30)}；已生成待确认建议（尚未生效）。"
                : $"已记录长期线索（一致证据 {Str(r, "evidenceCount")} 次，达到阈值后自动生成建议；确认前不生效）。";
            contextObsText = "";
            await LoadContextAsync();
        });
    }

    private async Task UndoObsClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            if (contextObsLastChangeId.Length == 0 && contextObsBatch.Count == 0) { await LoadContextAsync(); return; }
            var withdrawnCount = 0;
            if (contextObsLastChangeId.Length > 0)
            {
                var body = new Dictionary<string, object?>
                {
                    ["key"] = contextObsLastKey, ["value"] = contextObsLastValue, ["scope"] = contextObsLastScope,
                    ["changeId"] = Guid.NewGuid().ToString("N"), ["undoOf"] = contextObsLastChangeId,
                };
                if (contextObsLastScope == "class") body["classId"] = contextObsLastScopeValue;
                else if (contextObsLastScope == "subject" || contextObsLastScope == "grade") body["scopeValue"] = contextObsLastScopeValue;
                var r = await Teach2(HttpMethod.Post, "/preferences/observations", body, ct);
                withdrawnCount += Arr(r, "suggestionsWithdrawn").Length;
            }
            for (var bi = 0; bi < contextObsBatch.Count; bi++)
            {
                var item = contextObsBatch[bi];
                var undoBody = new Dictionary<string, object?>
                {
                    ["key"] = item.Key, ["value"] = item.Value, ["scope"] = item.Scope,
                    ["changeId"] = Guid.NewGuid().ToString("N"), ["undoOf"] = item.ChangeId,
                };
                if (item.Scope == "class") undoBody["classId"] = item.ScopeValue;
                else if (item.Scope == "subject" || item.Scope == "grade") undoBody["scopeValue"] = item.ScopeValue;
                var rr = await Teach2(HttpMethod.Post, "/preferences/observations", undoBody, ct);
                withdrawnCount += Arr(rr, "suggestionsWithdrawn").Length;
            }
            contextObsBatch.Clear();
            contextMessage = withdrawnCount > 0 ? "已撤销刚才的线索/修改，相关待确认建议已撤回（未生效）。" : "已撤销刚才的线索/修改；已确认生效的偏好不受影响。";
            contextObsLastChangeId = ""; contextObsLastKey = ""; contextObsLastValue = ""; contextObsLastScope = ""; contextObsLastScopeValue = "";
            await LoadContextAsync();
        });
    }

    private async Task UpdateProjectClickAsync(TeachingProject p, TextBox durBox, TextBox bgBox, string mode)
    {
        await ContextActionAsync(async ct =>
        {
            if (!int.TryParse((durBox.Text ?? "").Trim(), out var dur) || dur < 5 || dur > 600) { contextMessage = "课时请填写 5 到 600 之间的整数分钟。"; await LoadContextAsync(); return; }
            var bg = (bgBox.Text ?? "").Trim();
            var id = await EnsureBoundProjectAsync(p, ct);
            if (id.Length == 0) { contextMessage = "请先绑定或套用教学课题后再调整。"; await LoadContextAsync(); return; }
            var body = new Dictionary<string, object?> { ["durationMin"] = dur, ["background"] = bg, ["mode"] = mode };
            var r = await Teach2(HttpMethod.Patch, "/projects/" + Uri.EscapeDataString(id), body, ct);
            if (mode == "temporary")
            {
                // 仅本次生效：不写课题/模板/偏好/进度；只保存后端生成的一次性任务快照，由下一次生成任务使用一次后失效。
                contextPersistPending = false;
                contextPersistPreview = "";
                if (Obj(r, "taskSnapshot") is { } snap && Str(snap, "id").Length > 0)
                {
                    contextTaskSnapshot = snap.Clone();
                    contextTaskSnapshotProjectId = p.Id;
                    contextUpdateDuration = dur.ToString();
                    contextUpdateBackground = bg;
                    contextMessage = "已准备仅本次生效的一次性任务快照（未写入课题、班级、模板或偏好）：" + DescribeTaskSnapshot(snap) + "。下一次生成提交时自动使用并随后失效；可在本页清除。";
                }
                else if (Str(r, "changed") != "true")
                {
                    // 教师明确要求「仅本次」用回课题当前已生效的值：不再需要任何临时覆盖，
                    // 之前准备但尚未使用的一次性快照必须清除，避免旧快照覆盖教师的最新意图。
                    contextTaskSnapshot = null;
                    contextTaskSnapshotProjectId = "";
                    contextUpdateDuration = "";
                    contextUpdateBackground = "";
                    contextMessage = "与当前课题已生效的值一致，没有需要临时调整的内容（未写入，也未准备快照；已清除先前待用的一次性快照）。";
                }
                else
                {
                    contextMessage = "未能准备一次性任务快照，请稍后重试；课题、班级、模板与偏好保持原值。";
                }
                await LoadContextAsync();
                return;
            }
            if (Str(r, "needsConfirm") == "true")
            {
                contextPersistPending = true;
                contextPersistPreview = DescribePersistPreview(r);
                contextPersistDuration = dur.ToString();
                contextPersistBackground = bg;
                contextUpdateDuration = dur.ToString();
                contextUpdateBackground = bg;
                contextMessage = "持续调整会改变该课题后续生成：请先确认跨任务影响预览并确认更新本课题，或拒绝保持原值（尚未写入）。";
                await LoadContextAsync();
                return;
            }
            contextPersistPending = false;
            contextPersistPreview = "";
            contextUpdateDuration = dur.ToString();
            contextUpdateBackground = bg;
            if (Str(r, "changed") != "true")
            {
                contextMessage = "与当前课题已生效的值一致，无需调整（未写入任何内容）。";
                await LoadContextAsync();
                return;
            }
            var (recorded, suggested) = await RecordEditObsAsync(id, dur.ToString(), bg, ct);
            contextMessage = "已确认更新当前课题（不影响模板与其他课题）。" + (suggested
                ? "多次一致修改已形成长期偏好建议（待确认，尚未生效）。"
                : (recorded > 0 ? "已记录本次一致修改，达到 3 次后自动建议长期偏好（确认前不生效）。" : ""));
            await LoadContextAsync();
        });
    }

    private static string DescribeTaskSnapshot(JsonElement snap)
    {
        var eff = Obj(snap, "effective") ?? default;
        var parts = new List<string>();
        var dur = Str(eff, "durationMin");
        if (dur.Length > 0) parts.Add("课时 " + dur + " 分钟");
        var bg = Str(eff, "background");
        parts.Add("课题背景「" + (bg.Length > 0 ? Shorten(bg, 36) : "（未填）") + "」");
        return string.Join(" · ", parts);
    }

    private static string DescribePersistPreview(JsonElement r)
    {
        if (Obj(r, "preview") is not { } pv) return "";
        var parts = new List<string>();
        if (pv.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fields.EnumerateArray())
            {
                var field = Str(f, "field");
                var name = field switch
                {
                    "durationMin" => "课时（分钟）", "background" => "课题背景", "goals" => "教学目标",
                    "title" => "课题名称", "subject" => "学科", "grade" => "年级", "classId" => "班级", _ => field,
                };
                var text = $"{name}：当前「{Shorten(Str(f, "current"), 22)}」→ 拟改为「{Shorten(Str(f, "proposed"), 22)}」";
                if (f.TryGetProperty("template", out var tplEl) && tplEl.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    var tplText = tplEl.ValueKind == JsonValueKind.String ? (tplEl.GetString() ?? "") : tplEl.GetRawText();
                    var differs = Str(f, "differsFromTemplate") == "true";
                    text += $"（模板参考「{Shorten(tplText, 22)}」，{(differs ? "确认后本课题将偏离模板" : "与模板一致")}）";
                }
                parts.Add(text);
            }
        }
        if (Obj(pv, "classChange") is { } cc)
            parts.Add($"班级：{Str(cc, "from")} → {Str(cc, "to")}");
        return string.Join("；", parts);
    }

    private void ResetContextForProject()
    {
        // Close both overlays and invalidate every in-flight context/outcome request; fields and
        // rendered body are cleared so nothing from the previous project can linger.
        CloseContextNow(clearBody: true);
        ResetOutcomeForProjectChange();
        contextRound2Id = "";
        contextBoundClass = "";
        pendingTemplateId = "";
        contextTaskSnapshot = null;
        contextTaskSnapshotProjectId = "";
        contextEffectiveDurationMin = null;
        contextEffectiveBackground = null;
        contextPersistPending = false;
        contextPersistPreview = "";
        contextPersistDuration = "";
        contextPersistBackground = "";
        contextArchivedDuration = "";
        contextArchivedBackground = "";
        contextUpdateDuration = "";
        contextUpdateBackground = "";
        contextMessage = "";
        contextSuggestionId = "";
        contextSuggestionStatus = "";
        contextSuggestionItems.Clear();
        contextObsText = "";
        contextObsLastChangeId = "";
        contextObsLastKey = "";
        contextObsLastValue = "";
        contextObsLastScope = "";
        contextObsLastScopeValue = "";
        contextObsBatch.Clear();
        contextProgressText = "";
        contextBoundClass = "";
        LastContextPrompt = "";
    }

    private async Task ClearSnapshotClickAsync()
    {
        await ContextActionAsync(async ct =>
        {
            contextTaskSnapshot = null;
            contextTaskSnapshotProjectId = "";
            contextEffectiveDurationMin = null;
            contextEffectiveBackground = null;
            contextUpdateDuration = "";
            contextUpdateBackground = "";
            LastContextPrompt = "";
            contextMessage = "已清除待用的一次性任务快照；下一次生成按已确认的课题、班级、模板、偏好与进度进行。";
            await LoadContextAsync();
        });
    }

    private void ConsumeContextTaskSnapshot(TeachingProject p, string stageKey)
    {
        if (contextTaskSnapshot == null || contextTaskSnapshotProjectId != p.Id) return;
        var snapId = contextTaskSnapshot is { } s ? Str(s, "id") : "";
        contextTaskSnapshot = null;
        contextTaskSnapshotProjectId = "";
        contextEffectiveDurationMin = null;
        contextEffectiveBackground = null;
        contextUpdateDuration = "";
        contextUpdateBackground = "";
        contextMessage = $"一次性任务快照（{snapId}）已用于本次「{StageTitle(stageKey)}」生成并失效；课题、班级、模板与偏好未被改写。";
    }

    private async Task<(int Recorded, bool Suggested)> RecordEditObsAsync(string projectId, string newDuration, string newBackground, CancellationToken ct)
    {
        var doc = await Teach2(HttpMethod.Get, "/projects", null, ct);
        var proj = Arr(doc, "items").FirstOrDefault(x => Str(x, "id") == projectId);
        var scope = "general"; var scopeValue = "";
        if (proj.ValueKind == JsonValueKind.Object)
        {
            var classId = Str(proj, "classId");
            var subj = Str(proj, "subject"); var grade = Str(proj, "grade");
            if (classId.Length > 0) { scope = "class"; scopeValue = classId; }
            else if (subj.Length > 0) { scope = "subject"; scopeValue = subj; }
            else if (grade.Length > 0) { scope = "grade"; scopeValue = grade; }
        }
        contextObsBatch.Clear();
        contextObsLastChangeId = ""; contextObsLastKey = ""; contextObsLastValue = ""; contextObsLastScope = ""; contextObsLastScopeValue = "";
        var suggested = false;
        // 只有「真正改变」的字段才作为一致修改证据：与当前课题已生效的值相同的字段不记观察（后端也不会把它算作修改）。
        if (contextArchivedBackground != newBackground) suggested |= await ObserveEditAsync("background", newBackground, scope, scopeValue, ct);
        if (contextArchivedDuration != newDuration) suggested |= await ObserveEditAsync("durationMin", newDuration, scope, scopeValue, ct);
        return (contextObsBatch.Count, suggested);
    }

    private async Task<bool> ObserveEditAsync(string key, string value, string scope, string scopeValue, CancellationToken ct)
    {
        var changeId = Guid.NewGuid().ToString("N");
        var body = new Dictionary<string, object?> { ["key"] = key, ["value"] = value, ["scope"] = scope, ["changeId"] = changeId, ["explicit"] = false };
        if (scope == "class") body["classId"] = scopeValue;
        else if (scope == "subject" || scope == "grade") body["scopeValue"] = scopeValue;
        var r = await Teach2(HttpMethod.Post, "/preferences/observations", body, ct);
        contextObsBatch.Add((changeId, key, value, scope, scopeValue));
        return Str(r, "suggestionCreated") == "true";
    }

    private async Task ConfirmUpdateClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            var id = contextRound2Id;
            if (id.Length == 0) { contextPersistPending = false; await LoadContextAsync(); return; }
            if (!int.TryParse(contextPersistDuration, out var dur)) dur = ContextDuration(p);
            var body = new Dictionary<string, object?> { ["durationMin"] = dur, ["background"] = contextPersistBackground, ["mode"] = "persistent", ["confirm"] = true };
            await Teach2(HttpMethod.Patch, "/projects/" + Uri.EscapeDataString(id), body, ct);
            contextPersistPending = false;
            contextPersistPreview = "";
            contextPersistDuration = "";
            var (recorded, suggested) = await RecordEditObsAsync(id, dur.ToString(), contextPersistBackground, ct);
            contextMessage = "已确认更新当前课题（不影响模板与其他课题）。" + (suggested
                ? "多次一致修改已形成长期偏好建议（待确认，尚未生效）。"
                : (recorded > 0 ? "已记录本次一致修改，达到 3 次后自动建议长期偏好（确认前不生效）。" : ""));
            await LoadContextAsync();
        });
    }

    private async Task RejectUpdateClickAsync()
    {
        contextPersistPending = false;
        contextPersistPreview = "";
        contextPersistDuration = "";
        contextUpdateDuration = "";
        contextUpdateBackground = "";
        contextMessage = "已拒绝持续调整：本课题保持原值，未写入。";
        await LoadContextAsync();
    }

    private async Task EditTemplateClickAsync(ComboBox combo, TextBox titleBox, TextBox durBox, TextBox bgBox)
    {
        await ContextActionAsync(async ct =>
        {
            var id = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (id.Length == 0) { contextMessage = "请先选中要修改的模板。"; await LoadContextAsync(); return; }
            var title = (titleBox.Text ?? "").Trim();
            if (title.Length == 0) { contextMessage = "模板标题不能为空。"; await LoadContextAsync(); return; }
            if (!int.TryParse((durBox.Text ?? "").Trim(), out var dur) || dur < 5 || dur > 600) { contextMessage = "模板课时请填写 5 到 600 之间的整数分钟。"; await LoadContextAsync(); return; }
            var body = new Dictionary<string, object?> { ["title"] = title, ["durationMin"] = dur, ["background"] = (bgBox.Text ?? "").Trim() };
            await Teach2(HttpMethod.Patch, "/templates/" + Uri.EscapeDataString(id), body, ct);
            contextMessage = "已保存模板修改（已建立的课题保留原快照，不回写）。";
            await LoadContextAsync();
        });
    }

    private async Task DeleteTemplateClickAsync(ComboBox combo)
    {
        await ContextActionAsync(async ct =>
        {
            var id = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (id.Length == 0) { contextMessage = "请先选中要删除的模板。"; await LoadContextAsync(); return; }
            await Teach2(HttpMethod.Delete, "/templates/" + Uri.EscapeDataString(id), null, ct);
            contextPersistPending = false;
            contextMessage = "已删除模板（已建立的课题快照不受影响）。";
            await LoadContextAsync();
        });
    }

    private async Task EditClassClickAsync(TeachingProject p, ComboBox combo, TextBox nameBox, TextBox gradeBox, TextBox yearBox, TextBox bgBox)
    {
        await ContextActionAsync(async ct =>
        {
            var id = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (id.Length == 0) { contextMessage = "请先在上方选中要修改的班级。"; await LoadContextAsync(); return; }
            var body = new Dictionary<string, object?>();
            var name = (nameBox.Text ?? "").Trim();
            if (name.Length > 0) body["name"] = name;
            var grade = (gradeBox.Text ?? "").Trim();
            if (grade.Length > 0) body["grade"] = grade;
            var year = (yearBox.Text ?? "").Trim();
            if (year.Length > 0) body["schoolYear"] = year;
            if (body.Count == 0) { contextMessage = "请先填写要修改的班级内容（班级名/年级/学年）。"; await LoadContextAsync(); return; }
            body["background"] = (bgBox.Text ?? "").Trim();
            await Teach2(HttpMethod.Patch, "/classes/" + Uri.EscapeDataString(id), body, ct);
            contextMessage = "已保存所选班级修改（已保存的课题与进度不被回写）。";
            await LoadContextAsync();
        });
    }

    private async Task DeleteClassClickAsync(ComboBox combo)
    {
        await ContextActionAsync(async ct =>
        {
            var id = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            if (id.Length == 0) { contextMessage = "请先在上方选中要删除的班级。"; await LoadContextAsync(); return; }
            await Teach2(HttpMethod.Delete, "/classes/" + Uri.EscapeDataString(id), null, ct);
            contextMessage = "已删除所选班级；已保存的课题快照保留，按该班读取的进度与偏好不再生效。";
            await LoadContextAsync();
        });
    }

    private async Task SuggestProgressClickAsync(TeachingProject p, TextBox box)
    {
        var epoch = contextEpoch;
        bool StillCurrent() => epoch == contextEpoch && ReferenceEquals(p, current);
        await ContextActionAsync(async ct =>
        {
            var text = (box.Text ?? "").Trim();
            if (text.Length == 0) { contextMessage = "请先用一句话描述今天的实际授课情况，再提取进度建议。"; await LoadContextAsync(); return; }
            var id = await EnsureBoundProjectAsync(p, ct);
            var ctx = id.Length > 0 ? await Teach2(HttpMethod.Get, "/projects/" + Uri.EscapeDataString(id) + "/context", null, ct) : default;
            var classId = id.Length > 0 ? Str(ctx, "classId") : "";
            if (classId.Length == 0) { contextMessage = "请先选定班级，再生成该班的进度建议。"; await LoadContextAsync(); return; }
                        // 5C：进度建议由 AI 根据教师的自然描述提出。这里接入应用原有任务链路
            // （与原版备课相同的 POST /jobs -> 轮询 /jobs/{id}），不新增模型服务；
            // 只发送本次必要的班级、学科、年级、已确认进度与教师描述，不携带背景、偏好、模板或学生数据。
            var items = await ExtractProgressWithAiAsync(p, id, classId, text, ct);
            if (!StillCurrent()) return;
            var usedAi = items.Count > 0;
            if (!usedAi)
            {
                // AI 未配置或未返回可解析结果时的兜底：本地规则只做同样的保守提取，不猜测未提到的课题。
                var parsed = await Teach2(HttpMethod.Post, "/progress/interpret", new Dictionary<string, object?> { ["text"] = text }, ct);
                foreach (var it in Arr(parsed, "items"))
                    items.Add(new Dictionary<string, object?> { ["topic"] = Str(it, "topic"), ["state"] = Str(it, "state") });
            }
            if (items.Count == 0) { contextMessage = "未能从描述中提取出可确认的授课进度（不会猜测），请补充说明。"; await LoadContextAsync(); return; }
            var body = new Dictionary<string, object?> { ["classId"] = classId, ["projectId"] = id, ["items"] = items, ["description"] = text };
            var r = await Teach2(HttpMethod.Post, "/progress/suggestions", body, ct);
            if (!StillCurrent()) return;
            if (Obj(r, "suggestion") is { } sug)
            {
                contextSuggestionId = Str(sug, "id");
                contextSuggestionStatus = "suggested";
                contextSuggestionItems.Clear();
                foreach (var it in Arr(sug, "items")) contextSuggestionItems.Add((Str(it, "topic"), Str(it, "state")));
                contextProgressText = "";
                contextMessage = usedAi ? "AI 已从描述中提取进度建议（尚未写入进度）：可逐项改状态后确认，或取消。" : "AI 暂不可用，已用本地规则提取进度建议（尚未写入进度）：可逐项改状态后确认，或取消。";
            }
            await LoadContextAsync();
        });
    }

    // 5C：AI 进度提取。走原版任务链路：提交 /jobs（mode=lesson），轮询 /jobs/{id} 直至完成。
    private async Task<List<Dictionary<string, object?>>> ExtractProgressWithAiAsync(TeachingProject p, string projectId, string classId, string text, CancellationToken ct)
    {
        var result = new List<Dictionary<string, object?>>();
        var service = backend;
        if (service == null || !HasModel) return result;
        var className = "";
        var confirmed = "";
        try
        {
            var ctx = await Teach2(HttpMethod.Get, "/projects/" + Uri.EscapeDataString(projectId) + "/context", null, ct);
            if (Obj(ctx, "class") is { } k0) className = Str(k0, "name");
            if (className.Length == 0)
            {
                var classes = await Teach2(HttpMethod.Get, "/classes", null, ct);
                foreach (var c in Items(classes))
                    if (Str(c, "id") == classId) { className = Str(c, "name"); break; }
            }
            var progress = await Teach2(HttpMethod.Get, "/progress/" + Uri.EscapeDataString(classId), null, ct);
            var parts = new List<string>();
            foreach (var it in Items(progress)) parts.Add(Str(it, "topic") + "（" + StateLabel(Str(it, "state")) + "）");
            if (parts.Count > 0) confirmed = string.Join("；", parts);
        }
        catch (ServiceError) { /* 读取补充上下文失败不阻断：只带已有的必要字段 */ }
        var prompt = BuildProgressExtractPrompt(className, p.Subject ?? "", p.Grade ?? "", confirmed, text);
        try
        {
            var job = await service.Submit("lesson", prompt, ModelId, Effort, ct);
            var answer = "";
            for (var i = 0; i < 300; i++)
            {
                await Task.Delay(300, ct);
                var snap = await service.Poll(job.Id, ct);
                if (snap.State == "completed") { answer = snap.Answer ?? ""; break; }
                if (snap.State is "failed" or "cancelled") break;
            }
            foreach (var (topic, state) in ParseProgressItems(answer))
                result.Add(new Dictionary<string, object?> { ["topic"] = topic, ["state"] = state });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { result.Clear(); }
        return result;
    }

    private static string BuildProgressExtractPrompt(string className, string subject, string grade, string confirmed, string text) =>
        "【教学进度提取】请从教师的课堂描述中提取本次实际授课进度。\n" +
        "规则：\n" +
        "1. 只依据教师这一次的描述，不猜测、不补全未提到的课题。\n" +
        "2. state 只能是 done（已讲完）、partial（部分完成）、pending（下次待讲/尚未讲）。\n" +
        "3. 只输出 JSON，不要 Markdown、不要解释。格式：{\"items\":[{\"topic\":\"课题名称\",\"state\":\"done|partial|pending\"}]}\n" +
        "班级：" + (className.Length > 0 ? className : "未指定") + "\n" +
        "学科：" + (subject.Length > 0 ? subject : "未指定") + "；年级：" + (grade.Length > 0 ? grade : "未指定") + "\n" +
        "当前已确认进度：" + (confirmed.Length > 0 ? confirmed : "无") + "\n" +
        "教师描述：" + text;

    private static List<(string Topic, string State)> ParseProgressItems(string raw)
    {
        var list = new List<(string Topic, string State)>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var text = raw.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return list;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            void Add(JsonElement el, string fallback)
            {
                var topic = "";
                var state = fallback;
                if (el.ValueKind == JsonValueKind.String) topic = (el.GetString() ?? "").Trim();
                else if (el.ValueKind == JsonValueKind.Object)
                {
                    topic = el.TryGetProperty("topic", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "").Trim() : "";
                    if (el.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String) state = (st.GetString() ?? fallback).Trim();
                }
                if (topic.Length == 0) return;
                if (state is not ("done" or "partial" or "pending")) state = "pending";
                if (list.Any(x => x.Topic == topic)) return;
                list.Add((topic, state));
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var it in items.EnumerateArray()) Add(it, "pending");
                foreach (var (key, fb) in new[] { ("done", "done"), ("partial", "partial"), ("pending", "pending") })
                    if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var it in arr.EnumerateArray()) Add(it, fb);
            }
            else if (root.ValueKind == JsonValueKind.Array)
                foreach (var it in root.EnumerateArray()) Add(it, "pending");
        }
        catch (JsonException) { }
        return list;
    }

    private async Task ConfirmProgressClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            if (contextSuggestionId.Length == 0) { await LoadContextAsync(); return; }
            // 逐项状态以当前草稿为准：先 PATCH 再确认（后端只允许对未确认建议编辑）。
            var items = contextSuggestionItems.Select(i => new Dictionary<string, object?> { ["topic"] = i.Topic, ["state"] = i.State }).ToList();
            await Teach2(HttpMethod.Patch, "/progress/suggestions/" + Uri.EscapeDataString(contextSuggestionId), new Dictionary<string, object?> { ["items"] = items }, ct);
            var r = await Teach2(HttpMethod.Post, "/progress/suggestions/" + Uri.EscapeDataString(contextSuggestionId) + "/confirm", null, ct);
            var applied = Arr(r, "applied");
            contextMessage = applied.Length > 0
                ? "已确认实际进度并写入：" + string.Join("；", applied.Select(a => $"{Str(a, "topic")} {StateLabel(Str(a, "state"))}"))
                : "该建议已确认过（无重复写入）。";
            contextSuggestionId = "";
            contextSuggestionStatus = "";
            contextSuggestionItems.Clear();
            await LoadContextAsync();
        });
    }

    private async Task CancelProgressClickAsync(TeachingProject p)
    {
        await ContextActionAsync(async ct =>
        {
            if (contextSuggestionId.Length == 0) { await LoadContextAsync(); return; }
            await Teach2(HttpMethod.Post, "/progress/suggestions/" + Uri.EscapeDataString(contextSuggestionId) + "/cancel", null, ct);
            contextMessage = "已取消进度建议，进度未改变。";
            contextSuggestionId = "";
            contextSuggestionStatus = "";
            contextSuggestionItems.Clear();
            await LoadContextAsync();
        });
    }

    private async Task ContextActionAsync(Func<CancellationToken, Task> action)
    {
        if (contextBusy) return;
        contextBusy = true;
        var owner = ++contextBusySeq;
        contextBusyOwner = owner;
        var epoch = contextEpoch;
        var proj = current;
        var ct = token;
        try { await action(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == contextEpoch && ReferenceEquals(proj, current))
            {
                contextMessage = ex is ServiceError or HttpRequestException ? ex.Message : "操作失败：" + ex.Message;
                try { await LoadContextAsync(); } catch { /* keep message */ }
            }
        }
        finally
        {
            if (contextBusyOwner == owner)
            {
                contextBusyOwner = 0;
                contextBusy = false;
            }
        }
    }

    // ---------------------------------------------------------------- generation linkage

    private async Task<string> BuildContextPromptAsync(TeachingProject p, CancellationToken ct)
    {
        // 每次重建都从「本次有效值」重新计算；抓取失败/没有绑定课题时退回本地保存的原始输入。
        contextEffectiveDurationMin = null;
        contextEffectiveBackground = null;
        try
        {
            var projects = await Teach2(HttpMethod.Get, "/projects", null, ct);
            var id = CurrentRound2ProjectId(projects, p.Id);
            if (id.Length == 0) { LastContextPrompt = ""; return ""; }
            var ctx = await Teach2(HttpMethod.Get, "/projects/" + Uri.EscapeDataString(id) + "/context", null, ct);
            JsonElement? snapshot = contextTaskSnapshot is { } ts && contextTaskSnapshotProjectId == p.Id ? ts : (JsonElement?)null;
            var eff = snapshot is { } s0 && Obj(s0, "effective") is { } e0 ? e0 : ctx;
            // 原始 prompt 的【课时与课型】【学情说明】与追加块使用同一组有效值（m11578）。
            if (int.TryParse(Str(eff, "durationMin"), out var effMinutes)) contextEffectiveDurationMin = effMinutes;
            contextEffectiveBackground = Str(eff, "background");
            var sb = new StringBuilder();
            sb.AppendLine("【教学背景与进度（来自本地教学档案，仅供本次生成；本次明确要求优先于以下背景）】");
            if (snapshot is { } snapNow)
            {
                sb.AppendLine($"本次为一次性任务快照（{Str(snapNow, "id")}，仅本次生成生效）：不改写课题、班级、模板、偏好或已确认进度，生成提交后即失效并留痕可追溯。");
                sb.AppendLine("本次明确要求优先于已确认的长期偏好与实际授课进度；如与之冲突，以本次明确要求为准（本次任务快照可追溯）。");
            }
            sb.AppendLine($"课题：{Str(eff, "title")} · 学科：{Str(eff, "subject")} · 年级：{Str(eff, "grade")} · 课时：{Str(eff, "durationMin")} 分钟");
            var bg = Str(eff, "background");
            sb.AppendLine("课题背景：" + (bg.Length > 0 ? bg : "（未填；仍可直接生成）"));
            if (Obj(ctx, "class") is { } klass)
            {
                sb.AppendLine($"班级：{Str(klass, "name")}（{Str(klass, "grade")} {Str(klass, "schoolYear")}）");
                var kbg = Str(klass, "background");
                if (kbg.Length > 0) sb.AppendLine("班级背景：" + kbg);
            }
            var prefParts = new List<string>();
            if (ctx.TryGetProperty("preferences", out var pv) && pv.ValueKind == JsonValueKind.Array)
            {
                foreach (var pr in pv.EnumerateArray())
                    prefParts.Add($"{Str(pr, "key")}={Str(pr, "value")}（范围：{ScopeLabel(Str(pr, "scope"))}）");
            }
            sb.AppendLine("已确认长期偏好：" + (prefParts.Count > 0 ? string.Join("；", prefParts) : "无"));
            var progParts = new List<string>();
            if (ctx.TryGetProperty("progress", out var gv) && gv.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in gv.EnumerateArray())
                    progParts.Add($"{Str(it, "topic")}（{StateLabel(Str(it, "state"))}）");
            }
            sb.AppendLine("已确认实际授课进度：" + (progParts.Count > 0 ? string.Join("；", progParts) : "无"));
            sb.AppendLine("请按以上实际进度与偏好安排本次内容；未确认的偏好或进度不得当作事实。");
            LastContextPrompt = sb.ToString().TrimEnd();
            return LastContextPrompt;
        }
        catch (OperationCanceledException) { throw; }
        catch { LastContextPrompt = ""; return ""; }
    }
}
