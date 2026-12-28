using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace FinEduApp;

// 7A/7B/7C：只在原教师工作台既有成果浮层内增量提供多班级适配、教学资源收藏/归档与组合导出。
// 不新建中心；本地检索、配套提醒与导出不发模型请求；所有模型调用只走既有 /jobs 显式任务。
public partial class TeachingDeskView
{
    internal bool OutcomeAdaptPending => outcomeAdaptPending;
    internal bool OutcomeClassifyPending => outcomeClassifyPending;
    internal bool OutcomeCompanionPending => outcomeCompanionPending;

    private JsonElement? reuseLibraryDoc;
    private JsonElement? reuseAdoptionsDoc;
    private JsonElement? adaptImpact;
    private JsonElement? outcomeExportPreview;
    private JsonElement? outcomeExportDoc;
    private string reuseMessage = "";
    private string adaptMessage = "";
    private string outcomeExportMessage = "";
    private string reuseQuery = "";
    private string reuseQueryDraft = "";
    private string reusePreviewItemId = "";
    private string reuseTitleDraft = "";
    private TextBox? reuseTitleBox;
    private string adaptSourceVersionId = "";
    private string adaptClass = "";
    private string adaptRequest = "";
    private JsonElement[] adaptClasses = Array.Empty<JsonElement>();
    private readonly HashSet<string> exportSelectedVersionIds = new();
    private ComboBox? adaptClassBox;
    private TextBox? adaptRequestBox;
    private string reuseClassLabel = "";
    private string exportClassId = "";
    private ComboBox? exportClassBox;
    private string exportTitle = "";
    private TextBox? exportTitleBox;
    private bool outcomeAdaptPending;
    private bool outcomeClassifyPending;
    private bool outcomeCompanionPending;
    private string outcomeCompanionJobId = "";
    private readonly Dictionary<string, string> reuseTagDrafts = new();
    private readonly Dictionary<string, string> reuseCopyDrafts = new();
    private readonly Dictionary<string, string> adaptTexts = new();
    private readonly HashSet<string> adaptDirty = new();
    private readonly Dictionary<string, HashSet<int>> adaptSelected = new();
    private readonly Dictionary<string, JsonElement> adaptDrafts = new();
    private JsonElement[] adaptWorks = Array.Empty<JsonElement>();

    private void ResetReuseState()
    {
        reuseLibraryDoc = null;
        reuseAdoptionsDoc = null;
        adaptImpact = null;
        outcomeExportPreview = null;
        outcomeExportDoc = null;
        reuseMessage = "";
        adaptMessage = "";
        outcomeExportMessage = "";
        reuseQuery = "";
        reuseQueryDraft = "";
        reusePreviewItemId = "";
        reuseTitleDraft = "";
        reuseTitleBox = null;
        adaptSourceVersionId = "";
        adaptClass = "";
        adaptRequest = "";
        adaptClasses = Array.Empty<JsonElement>();
        adaptClassBox = null;
        adaptRequestBox = null;
        reuseClassLabel = "";
        exportClassBox = null;
        exportTitle = "";
        exportTitleBox = null;
        outcomeAdaptPending = false;
        outcomeClassifyPending = false;
        outcomeCompanionPending = false;
        outcomeCompanionJobId = "";
        exportSelectedVersionIds.Clear();
        reuseTagDrafts.Clear();
        reuseCopyDrafts.Clear();
        adaptTexts.Clear();
        adaptDirty.Clear();
        adaptSelected.Clear();
        adaptDrafts.Clear();
        adaptWorks = Array.Empty<JsonElement>();
    }

    private async Task<JsonElement> Reuse2(HttpMethod method, string path, IDictionary<string, object?>? body, CancellationToken ct)
    {
        var service = backend ?? throw new ServiceError("本地服务尚未连接。");
        return await service.Round2Request(method, "round2/library" + path, body, ct);
    }

    private async Task LoadReuseCoreAsync(string pid, CancellationToken ct)
    {
        var service = backend ?? throw new ServiceError("本地服务尚未连接。");
        var session = outcomeSession;
        var proj = current;
        bool Current() => session == outcomeSession && pid == outcomeRound2Id && ReferenceEquals(proj, current);
        var q = reuseQuery.Length > 0 ? "?query=" + Uri.EscapeDataString(reuseQuery) : "";
        var classes = Items(await service.Round2Request(HttpMethod.Get, "round2/teaching/classes", null, ct));
        if (!Current()) return;
        var libraryDoc = await service.Round2Request(HttpMethod.Get, "round2/library/items" + q, null, ct);
        if (!Current()) return;
        var adoptionsDoc = await service.Round2Request(HttpMethod.Get, "round2/library/adoptions", null, ct);
        if (!Current()) return;
        // 在局部副本上整理，全部请求完成且仍属当前项目/会话后一次性提交；避免切项目/关闭重开后的晚到结果串入。
        var tagDrafts = new Dictionary<string, string>(reuseTagDrafts);
        var copyDrafts = new Dictionary<string, string>(reuseCopyDrafts);
        foreach (var item in Items(libraryDoc))
        {
            var id = Str(item, "id");
            if (id.Length == 0) continue;
            if (!tagDrafts.ContainsKey(id)) tagDrafts[id] = string.Join("，", Arr(item, "tags").Select(t => t.GetString() ?? ""));
            if (Str(item, "archived") == "true" && Str(item, "reusedFrom").Length > 0 && !copyDrafts.ContainsKey(id))
                copyDrafts[id] = Str(item, "content");
        }
        var generals = outcomeVersions.Where(v => Str(v, "kind") == "lesson" && Str(v, "classId").Length == 0 && Str(v, "adaptedFrom").Length == 0).ToArray();
        var sourceId = adaptSourceVersionId;
        if (sourceId.Length == 0 || !generals.Any(v => Str(v, "id") == sourceId))
            sourceId = generals.OrderByDescending(v => int.TryParse(Str(v, "number"), out var n) ? n : 0).Select(v => Str(v, "id")).FirstOrDefault() ?? "";
        JsonElement? impact = null;
        var drafts = new Dictionary<string, JsonElement>(adaptDrafts);
        var texts = new Dictionary<string, string>(adaptTexts);
        var selected = new Dictionary<string, HashSet<int>>(adaptSelected);
        if (sourceId.Length > 0)
        {
            impact = await Reuse2(HttpMethod.Get, "/adaptations/impact?sourceVersionId=" + Uri.EscapeDataString(sourceId), null, ct);
            if (!Current()) return;
            foreach (var target in Arr(impact ?? default, "targets"))
            {
                var draftId = Str(target, "draftId");
                if (draftId.Length == 0) continue;
                var got = await Reuse2(HttpMethod.Get, "/adaptations/drafts/" + Uri.EscapeDataString(draftId), null, ct);
                if (!Current()) return;
                var draft = Obj(got, "draft");
                if (draft is { } d)
                {
                    drafts[draftId] = d;
                    if (!adaptDirty.Contains(draftId)) texts[draftId] = Str(d, "content");
                }
                var safe = Arr(target, "items").Where(it => Str(it, "canBatch") == "true").Select(it => int.Parse(Str(it, "index"))).ToHashSet();
                selected[draftId] = safe;
            }
        }
        var title = exportTitle.Length == 0 ? OutcomeTitle() + " · 组合导出" : exportTitle;
        var workDoc = await service.Round2Request(HttpMethod.Get, "round2/library/adaptations/drafts?projectId=" + Uri.EscapeDataString(pid), null, ct);
        if (!Current()) return;
        var works = Items(workDoc);
        foreach (var work in works)
        {
            var draftId = Str(work, "id");
            if (draftId.Length == 0) continue;
            drafts[draftId] = work;
            if (!adaptDirty.Contains(draftId)) texts[draftId] = Str(work, "content");
        }
        adaptClasses = classes;
        reuseLibraryDoc = libraryDoc;
        reuseAdoptionsDoc = adoptionsDoc;
        reuseTagDrafts.Clear();
        foreach (var kv in tagDrafts) reuseTagDrafts[kv.Key] = kv.Value;
        reuseCopyDrafts.Clear();
        foreach (var kv in copyDrafts) reuseCopyDrafts[kv.Key] = kv.Value;
        adaptSourceVersionId = sourceId;
        adaptImpact = impact;
        adaptDrafts.Clear();
        foreach (var kv in drafts) adaptDrafts[kv.Key] = kv.Value;
        adaptTexts.Clear();
        foreach (var kv in texts) adaptTexts[kv.Key] = kv.Value;
        adaptSelected.Clear();
        foreach (var kv in selected) adaptSelected[kv.Key] = kv.Value;
        adaptWorks = works;
        exportTitle = title;
    }

    // ------------------------------------------------------------ shared render helpers

    private Border ReuseCard(UIElement child) => new()
    {
        Background = OutcomeRowBrush, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
        Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 6), Child = child,
    };

    private TextBox ReuseTextBox(string text, string id, string name, double height, bool readOnly = false, bool multiline = true)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = readOnly, AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap, Height = height,
            FontSize = 12.5, Padding = new Thickness(8), BorderBrush = Line, BorderThickness = new Thickness(1),
            Background = Brushes.White, Foreground = Ink, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 2, 8, 2),
        };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, name);
        return box;
    }

    private void SetAdaptMessage(string message, bool problem = false) => adaptMessage = message;

    private async Task SaveAdaptDraftFileAsync(string draftId, CancellationToken ct, bool autoSaved)
    {
        if (!adaptDrafts.TryGetValue(draftId, out var draft)) draft = default;
        var rev = int.TryParse(Str(draft, "revision"), out var r) ? r : 0;
        var content = adaptTexts.GetValueOrDefault(draftId, Str(draft, "content"));
        var got = await Reuse2(HttpMethod.Put, "/adaptations/drafts/" + Uri.EscapeDataString(draftId),
            new Dictionary<string, object?> { ["content"] = content, ["baseRevision"] = rev, ["autoSaved"] = autoSaved }, ct);
        if (Obj(got, "draft") is { } saved)
        {
            adaptDrafts[draftId] = saved;
            adaptDirty.Remove(draftId);
            adaptTexts[draftId] = Str(saved, "content");
        }
    }

    private async Task SaveDirtyAdaptDraftsAsync(CancellationToken ct)
    {
        foreach (var draftId in adaptDirty.ToArray())
        {
            if (!adaptDrafts.ContainsKey(draftId)) continue;
            await SaveAdaptDraftFileAsync(draftId, ct, false);
        }
    }

    // ------------------------------------------------------------ 7A actions

    private void AdaptSelectSourceClick(string sourceId)
    {
        adaptSourceVersionId = sourceId;
        _ = OutcomeActionAsync(async ct =>
        {
            adaptMessage = "正在定位受影响的班级与段落…";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
            adaptMessage = adaptImpact is { } imp && int.TryParse(Str(imp, "pendingCount"), out var p) && p > 0
                ? $"已定位受影响班级与待处理段落（{p} 项）；只会同步选中的无冲突段落。"
                : "当前通用版下没有待同步的班级工作稿。";
        });
    }

    private void AdaptRefreshClick() => AdaptSelectSourceClick(adaptSourceVersionId);

    private void AdaptGenerateClick()
    {
        if (outcomeAdaptPending || outcomeBusy) return;
        if (adaptClassBox != null) adaptClass = (adaptClassBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (adaptRequestBox != null) adaptRequest = adaptRequestBox.Text ?? "";
        _ = StartAdaptAiAsync();
    }

    private string AdaptClassLabel(string classId)
    {
        if (classId.Length == 0) return "通用";
        var klass = adaptClasses.FirstOrDefault(c => Str(c, "id") == classId);
        if (klass.ValueKind == JsonValueKind.Object)
        {
            var grade = Str(klass, "grade");
            var name = Str(klass, "name");
            var year = Str(klass, "schoolYear");
            return (grade.Length > 0 ? grade + " · " : "") + name + (year.Length > 0 ? " · " + year : "");
        }
        return "班级档案不可用（" + classId + "）";
    }

    private async Task<string> DescribeTargetClassForAdaptAsync(string classId, string classLabel, CancellationToken ct)
    {
        // 只读取并组装目标班级自己的已确认资料，绝不把其他班级的列表或背景放进提示词。
        var service = backend ?? throw new ServiceError("本地服务尚未连接。");
        var sb = new System.Text.StringBuilder();
        var classes = await service.Round2Request(HttpMethod.Get, "round2/teaching/classes", null, ct);
        var klass = Items(classes).FirstOrDefault(c => Str(c, "id") == classId);
        if (klass.ValueKind != JsonValueKind.Object)
            throw new ServiceError("未找到所选班级档案；请重新打开成果页并从第5阶段班级档案选择真实班级，未发起模型请求。");
        var cid = Str(klass, "id");
        var grade = Str(klass, "grade");
        sb.AppendLine("目标班级档案：" + Str(klass, "name"));
        sb.AppendLine("年级：" + grade + "；学年：" + Str(klass, "schoolYear"));
        sb.AppendLine("班级背景：" + Str(klass, "background"));
        var progress = await service.Round2Request(HttpMethod.Get, "round2/teaching/progress/" + Uri.EscapeDataString(cid), null, ct);
        var progressText = string.Join("；", Items(progress).Select(x => Str(x, "topic") + "=" + Str(x, "state")));
        sb.AppendLine("目标班已确认授课进度：" + (progressText.Length > 0 ? progressText : "尚无已确认进度"));
        var subject = current?.Subject ?? "";
        var pref = await service.Round2Request(HttpMethod.Get,
            "round2/teaching/preferences/effective?subject=" + Uri.EscapeDataString(subject) + "&grade=" + Uri.EscapeDataString(grade) + "&classId=" + Uri.EscapeDataString(cid), null, ct);
        var prefText = string.Join("；", Items(pref).Select(x => Str(x, "key") + "=" + Str(x, "value")));
        sb.AppendLine("目标班适用且已确认的偏好：" + (prefText.Length > 0 ? prefText : "无"));
        sb.AppendLine("目标班显示名（仅界面区分，不用于查找档案）：" + classLabel);
        return sb.ToString();
    }

    private async Task StartAdaptAiAsync()
    {
        var p = current;
        var service = backend;
        var pid = outcomeRound2Id;
        if (service == null || p == null || pid.Length == 0) return;
        var source = outcomeVersions.FirstOrDefault(v => Str(v, "id") == adaptSourceVersionId && Str(v, "classId").Length == 0 && Str(v, "adaptedFrom").Length == 0);
        if (source.ValueKind != JsonValueKind.Object)
        {
            adaptMessage = "请先选定一份通用教案版本。";
            RenderOutcome();
            return;
        }
        if (adaptClass.Length == 0)
        {
            adaptMessage = "请先从第5阶段真实班级档案选择目标班级；不会按手输名称或同名班级推断资料。";
            RenderOutcome();
            return;
        }
        var selectedClassLabel = AdaptClassLabel(adaptClass);
        if (string.IsNullOrWhiteSpace(service.Username) || !HasModel)
        {
            adaptMessage = "尚未连接模型，不能生成班级适配稿；请先在原工作台选择模型并连接本地服务。";
            RenderOutcome();
            return;
        }
        var username = service.Username ?? "";
        var session = outcomeSession;
        bool AccountSame() => ReferenceEquals(backend, service) && service.Username == username;
        bool ViewingSame() => AccountSame() && session == outcomeSession && ReferenceEquals(current, p) && outcomeRound2Id == pid && outcomeOverlay?.Visibility == Visibility.Visible;
        outcomeAdaptPending = true;
        adaptMessage = $"AI 正在为{selectedClassLabel}生成适配稿（仅使用该目标班所需资料，不改采用）…";
        RenderOutcome();
        JobInfo? job = null;
        var ct = CancellationToken.None;
        try
        {
            var classInfo = await DescribeTargetClassForAdaptAsync(adaptClass, selectedClassLabel, ct);
            if (!AccountSame() || session != outcomeSession) return;
            var prompt = $"【班级适配稿生成｜{selectedClassLabel}】\n请依据下面这份通用教案版本，只结合目标班级自己的背景、已确认进度和偏好，生成该班适配稿正文。保留通用结构，按需调整例题、活动或讲解；只输出适配后的完整教案正文，不要解释，不要提及其他班级。\n"
                + $"\n【通用教案｜第{Str(source, "number")}版】\n{ReuseClip(Str(source, "content"), 4300)}\n"
                + $"\n【仅目标班级资料】\n{ReuseClip(classInfo.Trim(), 1200)}\n"
                + (adaptRequest.Trim().Length > 0 ? $"\n【教师本次适配要求】\n{ReuseClip(adaptRequest.Trim(), 500)}\n" : "");
            job = await service.Submit("lesson", prompt, ModelId, Effort, ct);
        }
        catch (Exception ex)
        {
            if (AccountSame() && session == outcomeSession) adaptMessage = (ex is ServiceError or HttpRequestException ? "操作未完成：" : "操作失败：") + ex.Message;
            job = null;
        }
        if (job != null)
        {
            var answer = "";
            var state = "";
            for (var i = 0; i < 400; i++)
            {
                await Task.Delay(300, CancellationToken.None);
                if (!AccountSame() || session != outcomeSession) break;
                try
                {
                    var snap = await service.Poll(job.Id, CancellationToken.None);
                    state = snap.State;
                    if (state == "completed") { answer = snap.Answer ?? ""; break; }
                    if (state is "failed" or "cancelled") break;
                }
                catch (Exception ex)
                {
                    state = "failed";
                    if (ViewingSame()) adaptMessage = "查询适配稿生成进度失败：" + ex.Message;
                    break;
                }
            }
            if (AccountSame() && session == outcomeSession)
            {
                try
                {
                    if (state != "completed" || string.IsNullOrWhiteSpace(answer))
                    {
                        if (ViewingSame()) adaptMessage = $"AI 未能完成{selectedClassLabel}适配稿（{state}）；未形成候选版本，通用版与其他班未变化。";
                    }
                    else
                    {
                        var resp = await service.Round2Request(HttpMethod.Post, "round2/library/adaptations", new Dictionary<string, object?>
                        {
                            ["sourceVersionId"] = adaptSourceVersionId, ["classId"] = adaptClass, ["content"] = answer.Trim(),
                        }, CancellationToken.None);
                        var version = Obj(resp, "version");
                        if (ViewingSame())
                        {
                            adaptMessage = $"AI 已为{selectedClassLabel}生成适配候选第{Str(version ?? default, "number")}版；未自动采用，通用版与其他班未变化。";
                            await LoadOutcomeCoreAsync(pid, CancellationToken.None);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ViewingSame()) adaptMessage = (ex is ServiceError or HttpRequestException ? "操作未完成：" : "操作失败：") + ex.Message;
                }
            }
        }
        if (AccountSame() && session == outcomeSession)
        {
            outcomeAdaptPending = false;
            if (ViewingSame()) RenderOutcome();
        }
    }

    private static string ReuseClip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private void AdaptSyncClick(string aid, bool all)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await SaveDirtyAdaptDraftsAsync(ct);
            var target = Arr(adaptImpact ?? default, "targets").FirstOrDefault(t => Str(t, "adaptationVersionId") == aid);
            if (target.ValueKind != JsonValueKind.Object) throw new ServiceError("请先重新定位受影响班级与段落。");
            var draftId = Str(target, "draftId");
            var rev = int.TryParse(Str(target, "revision"), out var n) ? n : 0;
            object accept = all ? "all" : adaptSelected.GetValueOrDefault(draftId, new HashSet<int>()).OrderBy(x => x).ToArray();
            var body = new Dictionary<string, object?>
            {
                ["sourceVersionId"] = adaptSourceVersionId,
                ["targets"] = new object[] { new Dictionary<string, object?> { ["adaptationVersionId"] = aid, ["baseRevision"] = rev, ["accept"] = accept } },
            };
            var got = await Reuse2(HttpMethod.Post, "/adaptations/sync", body, ct);
            var updated = Arr(got, "updated").FirstOrDefault();
            var applied = Arr(updated, "applied").Select(x => x.GetRawText()).ToArray();
            var pending = Arr(updated, "pending").Length;
            adaptMessage = applied.Length == 0
                ? "所选段落无需重复同步；未选段落、采用版本与其他班保持不变。"
                : $"已同步{AdaptClassLabel(Str(updated, "classId"))}选中的 {applied.Length} 段；待处理 {pending} 项" + (Str(updated, "complete") == "true" ? "（已全部同步）" : "（未标记为全部完成）") + "；未自动采用，可撤销。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void AdaptOverrideClick(string aid, int index)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await SaveDirtyAdaptDraftsAsync(ct);
            var target = Arr(adaptImpact ?? default, "targets").FirstOrDefault(t => Str(t, "adaptationVersionId") == aid);
            if (target.ValueKind != JsonValueKind.Object) throw new ServiceError("请先重新定位受影响班级与段落。");
            var rev = int.TryParse(Str(target, "revision"), out var n) ? n : 0;
            var body = new Dictionary<string, object?>
            {
                ["sourceVersionId"] = adaptSourceVersionId,
                ["targets"] = new object[] { new Dictionary<string, object?>
                {
                    ["adaptationVersionId"] = aid, ["baseRevision"] = rev, ["accept"] = new[] { index }, ["confirmConflicts"] = true,
                } },
            };
            var got = await Reuse2(HttpMethod.Post, "/adaptations/sync", body, ct);
            var updated = Arr(got, "updated").FirstOrDefault();
            adaptMessage = $"已逐项确认第 {index + 1} 段；待处理 {Arr(updated, "pending").Length} 项；采用版本未变，可撤销。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void AdaptSaveDraftClick(string draftId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await SaveAdaptDraftFileAsync(draftId, ct, false);
            adaptMessage = "本班工作稿已保存；未手改的受影响段落可继续按差异确认，同步后需重新确认才会形成候选版本。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void AdaptConfirmDraftClick(string draftId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            if (adaptDirty.Contains(draftId)) await SaveAdaptDraftFileAsync(draftId, ct, false);
            var got = await Reuse2(HttpMethod.Post, "/adaptations/drafts/" + Uri.EscapeDataString(draftId) + "/confirm",
                new Dictionary<string, object?>(), ct);
            var version = Obj(got, "version");
            adaptMessage = Str(got, "created") == "true"
                ? $"已形成本班新适配候选第{Str(version ?? default, "number")}版；未自动采用，原采用版本不变。"
                : "当前工作稿内容与已确认候选相同，没有重复新增版本。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void AdaptUndoClick(string draftId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await Reuse2(HttpMethod.Post, "/adaptations/drafts/" + Uri.EscapeDataString(draftId) + "/undo", new Dictionary<string, object?>(), ct);
            adaptMessage = "已撤销最近一次同步，本班工作稿恢复为同步前内容；正式采用版本与未选段落未受影响。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    // ------------------------------------------------------------ 7B actions

    private void LibraryFavoriteClick(string versionId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await Reuse2(HttpMethod.Post, "/items", new Dictionary<string, object?> { ["versionId"] = versionId, ["favorite"] = true }, ct);
            reuseMessage = "已手动收藏该版本，仅为快捷入口，不复制正文；取消收藏不影响原成果或归档。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibraryArchiveClick(string versionId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            await Reuse2(HttpMethod.Post, "/items", new Dictionary<string, object?> { ["versionId"] = versionId, ["archive"] = true }, ct);
            reuseMessage = "已手动归档该版本，独立保存正文快照与本地索引；之后可更正标签、检索和跨年复用。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibraryUnfavoriteClick(string itemId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var got = await Reuse2(HttpMethod.Patch, "/items/" + Uri.EscapeDataString(itemId), new Dictionary<string, object?> { ["favorite"] = false }, ct);
            reuseMessage = Str(got, "removedFavorite") == "true" && Obj(got, "item") == null
                ? "已取消收藏并清理该快捷入口；原成果与版本保持不变。" : "已取消收藏标记；归档正文与索引保持不变。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibraryDeleteClick(string itemId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var got = await Reuse2(HttpMethod.Delete, "/items/" + Uri.EscapeDataString(itemId), null, ct);
            var archived = Str(got, "archived") == "true";
            if (reusePreviewItemId == itemId)
            {
                reusePreviewItemId = "";
                reuseTitleDraft = "";
                reuseTitleBox = null;
            }
            reuseMessage = archived
                ? "已把这份独立归档移到回收站，可在原回收站恢复或彻底删除；原成果与其他归档不受影响。"
                : "已把这条收藏入口移到回收站，可在原回收站恢复或彻底删除；原成果、已归档版本不受影响。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private static string[] ParseReuseTags(string text) => (text ?? "").Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().Take(20).ToArray();

    private void LibrarySaveTagsClick(string itemId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var tags = ParseReuseTags(reuseTagDrafts.GetValueOrDefault(itemId, ""));
            var got = await Reuse2(HttpMethod.Patch, "/items/" + Uri.EscapeDataString(itemId), new Dictionary<string, object?> { ["tags"] = tags }, ct);
            if (Obj(got, "item") is { } item) reuseTagDrafts[itemId] = string.Join("，", Arr(item, "tags").Select(t => t.GetString() ?? ""));
            reuseMessage = "已保存更正后的本地标签；检索仅在本机服务与本地索引进行，不上传资料、不调用模型。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibrarySearchClick()
    {
        if (outcomeBusy) return;
        reuseQuery = (reuseQueryDraft ?? "").Trim();
        _ = OutcomeActionAsync(async ct =>
        {
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
            reuseMessage = reuseQuery.Length > 0 ? $"本地检索“{reuseQuery}”完成；没有调用模型或在线服务。" : "已显示全部已收录资源；本地筛选未调用模型。";
        });
    }

    private void LibraryClearSearchClick()
    {
        reuseQueryDraft = "";
        reuseQuery = "";
        LibrarySearchClick();
    }

    private void LibrarySaveCopyClick(string itemId)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var got = await Reuse2(HttpMethod.Put, "/items/" + Uri.EscapeDataString(itemId) + "/content",
                new Dictionary<string, object?> { ["content"] = reuseCopyDrafts.GetValueOrDefault(itemId, "") }, ct);
            if (Obj(got, "item") is { } item) reuseCopyDrafts[itemId] = Str(item, "content");
            reuseMessage = "已保存复用副本正文；归档原文保持不变。";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibraryPreviewReuseClick(string itemId)
    {
        var item = Items(reuseLibraryDoc ?? default).FirstOrDefault(x => Str(x, "id") == itemId);
        if (item.ValueKind != JsonValueKind.Object) return;
        reusePreviewItemId = itemId;
        reuseTitleDraft = Str(item, "title") + "（跨年复用）";
        reuseMessage = "复用前请预览并核对正文中的姓名、班级与学校信息。";
        RenderOutcome();
    }

    private void LibraryCancelReuseClick()
    {
        reusePreviewItemId = "";
        reuseMessage = "已取消复用，未创建新课题。";
        RenderOutcome();
    }

    private void LibraryConfirmReuseClick(string itemId)
    {
        if (outcomeBusy) return;
        if (reuseTitleBox != null) reuseTitleDraft = (reuseTitleBox.Text ?? "").Trim();
        _ = OutcomeActionAsync(async ct =>
        {
            var got = await Reuse2(HttpMethod.Post, "/items/" + Uri.EscapeDataString(itemId) + "/reuse",
                new Dictionary<string, object?> { ["targetTitle"] = reuseTitleDraft }, ct);
            var project = Obj(got, "project");
            var version = Obj(got, "version");
            reuseMessage = $"已复用为独立新课题《{Str(project ?? default, "title")}》，生成未采用的新版本第{Str(version ?? default, "number")}版；不继承旧班背景、进度或采用标记，请核对正文姓名与班级信息。";
            reusePreviewItemId = "";
            await LoadOutcomeCoreAsync(outcomeRound2Id, ct);
        });
    }

    private void LibraryAiTagsClick(string itemId)
    {
        if (outcomeClassifyPending || outcomeBusy) return;
        var item = Items(reuseLibraryDoc ?? default).FirstOrDefault(x => Str(x, "id") == itemId);
        if (item.ValueKind != JsonValueKind.Object || Str(item, "archived") != "true")
        {
            reuseMessage = "仅已归档的正文可由教师主动发起 AI 标签建议；仅收藏入口没有正文可分类。";
            RenderOutcome();
            return;
        }
        _ = StartClassificationAsync(itemId, item);
    }

    private async Task StartClassificationAsync(string itemId, JsonElement item)
    {
        var p = current;
        var service = backend;
        var pid = outcomeRound2Id;
        if (service == null || p == null) return;
        var username = service.Username ?? "";
        var session = outcomeSession;
        bool AccountSame() => ReferenceEquals(backend, service) && service.Username == username;
        bool ViewingSame() => AccountSame() && session == outcomeSession && ReferenceEquals(current, p) && outcomeRound2Id == pid && outcomeOverlay?.Visibility == Visibility.Visible;
        if (!HasModel)
        {
            reuseMessage = "尚未连接模型，不能发起 AI 标签建议；仍可使用手动标签与本地检索。";
            RenderOutcome();
            return;
        }
        outcomeClassifyPending = true;
        reuseMessage = "AI 正在为这份已归档资源建议标签；尚未修改原标签，也不会上传资源库。";
        RenderOutcome();
        JobInfo? job = null;
        try
        {
            var prompt = "【教学资源分类】\n请只为下面这份教师主动选择归档的虚构教学资源建议 3–6 个简短中文检索标签（可含学科、年级、章节、知识点或易错主题）。只输出 JSON：{\"tags\":[\"标签\"]}，不要输出解释。标签只是建议，之后须由教师更正并保存。\n"
                + $"标题：{ReuseClip(Str(item, "title"), 160)}\n学科：{Str(item, "subject")}\n年级：{Str(item, "grade")}\n现有标签：{string.Join("，", Arr(item, "tags").Select(t => t.GetString() ?? ""))}\n"
                + $"归档正文：\n{ReuseClip(Str(item, "content"), 4800)}\n";
            job = await service.Submit("lesson", prompt, ModelId, Effort, CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (AccountSame() && session == outcomeSession) reuseMessage = "操作未完成：" + ex.Message;
            job = null;
        }
        if (job != null)
        {
            var answer = "";
            var state = "";
            for (var i = 0; i < 400; i++)
            {
                await Task.Delay(300, CancellationToken.None);
                if (!AccountSame() || session != outcomeSession) break;
                try
                {
                    var snap = await service.Poll(job.Id, CancellationToken.None);
                    state = snap.State;
                    if (state == "completed") { answer = snap.Answer ?? ""; break; }
                    if (state is "failed" or "cancelled") break;
                }
                catch (Exception ex)
                {
                    state = "failed";
                    if (ViewingSame()) reuseMessage = "查询标签建议失败：" + ex.Message;
                    break;
                }
            }
            if (AccountSame() && session == outcomeSession && ReferenceEquals(current, p))
            {
                try
                {
                    if (state == "completed" && TryParseReuseTags(answer, out var tags) && tags.Count > 0)
                    {
                        reuseTagDrafts[itemId] = string.Join("，", tags);
                        reuseMessage = "AI 已给出标签建议并填入输入框；请核对、更正后点「保存标签」，目前未自动写入归档。";
                    }
                    else if (ViewingSame()) reuseMessage = "AI 未返回可用的标签建议；原标签未变，可手动修改标签。";
                }
                catch (Exception ex)
                {
                    if (ViewingSame()) reuseMessage = "标签建议处理失败，原标签未变：" + ex.Message;
                }
            }
        }
        if (AccountSame() && session == outcomeSession)
        {
            outcomeClassifyPending = false;
            if (ViewingSame())
            {
                await LoadOutcomeCoreAsync(pid, CancellationToken.None);
                RenderOutcome();
            }
        }
    }

    private static bool TryParseReuseTags(string answer, out List<string> tags)
    {
        tags = new List<string>();
        var start = answer.IndexOf('{');
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        try
        {
            using var doc = JsonDocument.Parse(answer[start..(end + 1)]);
            if (doc.RootElement.TryGetProperty("tags", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String) continue;
                    var t = (el.GetString() ?? "").Trim();
                    if (t.Length > 0 && t.Length <= 40 && !tags.Contains(t)) tags.Add(t);
                    if (tags.Count >= 8) break;
                }
            }
            return true;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ 7C actions

    private void UpdateExportClassSelection()
    {
        if (exportClassBox == null) return;
        var newId = (exportClassBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (newId == exportClassId) return;
        exportClassId = newId;
        exportSelectedVersionIds.Clear();
        outcomeExportPreview = null;
        outcomeExportMessage = "导出范围已切换，请重新逐项勾选所需已采用成果并预览；不会自动沿用其他班或旧范围的选择。";
        RenderOutcome();
    }

    private string ReuseExportClassId => exportClassId;

    private Dictionary<string, object?> ReuseExportBody()
    {
        return new Dictionary<string, object?>
        {
            ["title"] = string.IsNullOrWhiteSpace(exportTitle) ? OutcomeTitle() + " · 组合导出" : exportTitle.Trim(),
            ["classId"] = ReuseExportClassId,
            ["versionIds"] = exportSelectedVersionIds.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
    }

    private sealed record ExportCandidate(string VersionId, string Kind, string KindLabel, int Number, string Title, string ClassId, string ScopeLabel, bool IsFallback);
    private string ExportScopeLabel(string cls) => cls.Length == 0 ? "通用已采用" : "本班已采用";
    private string ExportKindLabel(string kind) => kind switch { "lesson" => "教案", "exercise" => "练习", "review" => "复测", _ => kind };

    private List<ExportCandidate> CurrentExportCandidates()
    {
        var rows = new List<ExportCandidate>();
        foreach (var kind in new[] { "lesson", "exercise", "review" })
        {
            JsonElement? chosen = null;
            var cls = "";
            if (exportClassId.Length > 0)
            {
                var own = outcomeVersions.Where(v => Str(v, "projectId") == outcomeRound2Id && Str(v, "kind") == kind && Str(v, "adopted") == "true" && Str(v, "classId") == exportClassId)
                    .OrderByDescending(v => int.TryParse(Str(v, "number"), out var n) ? n : 0).FirstOrDefault();
                if (own.ValueKind == JsonValueKind.Object) { chosen = own; cls = exportClassId; }
            }
            if (chosen == null)
            {
                var general = outcomeVersions.Where(v => Str(v, "projectId") == outcomeRound2Id && Str(v, "kind") == kind && Str(v, "adopted") == "true" && Str(v, "classId").Length == 0)
                    .OrderByDescending(v => int.TryParse(Str(v, "number"), out var n) ? n : 0).FirstOrDefault();
                if (general.ValueKind == JsonValueKind.Object) { chosen = general; cls = ""; }
            }
            if (chosen is { ValueKind: JsonValueKind.Object } cv)
            {
                var isFallback = exportClassId.Length > 0 && cls.Length == 0;
                rows.Add(new ExportCandidate(Str(cv, "id"), kind, ExportKindLabel(kind), int.TryParse(Str(cv, "number"), out var num) ? num : 0,
                    Str(cv, "title"), cls, isFallback ? "通用回落（本班无此类型已采用版）" : ExportScopeLabel(cls), isFallback));
            }
        }
        return rows;
    }

    private void ExportPreviewClick()
    {
        if (outcomeBusy) return;
        if (exportTitleBox != null) exportTitle = exportTitleBox.Text ?? exportTitle;
        UpdateExportClassSelection();
        _ = OutcomeActionAsync(async ct =>
        {
            var body = ReuseExportBody();
            if (((List<string>)body["versionIds"]!).Count == 0)
            {
                outcomeExportMessage = "请先逐项勾选本次要导出的已采用成果（本页不会默认全选，也不会改用其他班成果）；原预览/清单未自动改变。";
                RenderOutcome();
                return;
            }
            var got = await Reuse2(HttpMethod.Post, "/exports/preview", body, ct);
            outcomeExportPreview = Obj(got, "preview");
            var fb = int.TryParse(Str(outcomeExportPreview ?? default, "fallbackCount"), out var fallbackCount) ? fallbackCount : 0;
            outcomeExportMessage = fb > 0
                ? $"组合导出预览已更新：含 {fb} 项明确的通用回落（见预览标识，不写入文件）；仅含本次勾选的已采用版本，不调用模型。"
                : "组合导出预览已更新：仅含本次逐项勾选的所选范围已采用正式版本；轻提示不会写入文件，也不调用模型。";
        });
    }

    private void ExportCreateClick()
    {
        if (outcomeBusy) return;
        if (exportTitleBox != null) exportTitle = exportTitleBox.Text ?? exportTitle;
        UpdateExportClassSelection();
        _ = OutcomeActionAsync(async ct =>
        {
            var body = ReuseExportBody();
            if (((List<string>)body["versionIds"]!).Count == 0)
            {
                outcomeExportMessage = "请先逐项勾选要导出的已采用成果；原导出清单未变，不会自动补选或替换。";
                RenderOutcome();
                return;
            }
            var got = await Reuse2(HttpMethod.Post, "/exports", body, ct);
            outcomeExportDoc = Obj(got, "export");
            outcomeExportMessage = "已生成组合导出记录；下载的 Word / Markdown 只含本次逐项勾选的已采用正文，不含提示、回落说明、草稿、其他班或其他课题。";
        });
    }

    private void ExportSaveClick(string fmt)
    {
        if (outcomeBusy) return;
        _ = OutcomeActionAsync(async ct =>
        {
            var service = backend ?? throw new ServiceError("本地服务尚未连接。");
            if (outcomeExportDoc is not { } doc) throw new ServiceError("还没有可下载的组合导出，请先预览并创建导出。");
            var id = Str(doc, "id");
            if (id.Length == 0) throw new ServiceError("导出记录标识缺失。");
            var bytes = await service.Round2DownloadAsync(id, fmt, ct);
            var ext = fmt == "docx" ? "docx" : "md";
            var label = fmt == "docx" ? "Word" : "Markdown";
            var dir = Environment.GetEnvironmentVariable("ROUND2_EXPORT_DIR") ?? "";
            string? path = null;
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, $"round2-export-{id}.{ext}");
            }
            else
            {
                var dialog = new SaveFileDialog
                {
                    Title = "组合导出为" + label, DefaultExt = "." + ext, Filter = $"{label}|*.{ext}",
                    FileName = $"组合导出-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}", OverwritePrompt = true,
                };
                if (dialog.ShowDialog() == true) path = dialog.FileName;
            }
            if (string.IsNullOrWhiteSpace(path))
            {
                outcomeExportMessage = "已取消保存，未写入导出文件；原导出选择与采用清单未变。";
                return;
            }
            File.WriteAllBytes(path, bytes);
            outcomeExportMessage = $"已保存{label}到本机（明文文件，请妥善保管）：{Path.GetFileName(path)}";
        });
    }

    private void CompanionUpdateClick(JsonElement notice)
    {
        if (outcomeCompanionPending || outcomeBusy) return;
        _ = StartCompanionUpdateAsync(notice);
    }

    private async Task StartCompanionUpdateAsync(JsonElement notice)
    {
        var p = current;
        var service = backend;
        var pid = outcomeRound2Id;
        if (service == null || p == null) return;
        var username = service.Username ?? "";
        var session = outcomeSession;
        bool AccountSame() => ReferenceEquals(backend, service) && service.Username == username;
        bool ViewingSame() => AccountSame() && session == outcomeSession && ReferenceEquals(current, p) && outcomeRound2Id == pid && outcomeOverlay?.Visibility == Visibility.Visible;
        var lessonId = Str(notice, "lessonVersionId");
        var exerciseId = Str(notice, "exerciseVersionId");
        var classId = Str(notice, "classId");
        var lesson = outcomeVersions.FirstOrDefault(v => Str(v, "id") == lessonId);
        var exercise = outcomeVersions.FirstOrDefault(v => Str(v, "id") == exerciseId);
        if (lesson.ValueKind != JsonValueKind.Object || exercise.ValueKind != JsonValueKind.Object || lessonId.Length == 0)
        {
            outcomeExportMessage = "未找到唯一可依据的教案/配套练习版本，不推断、不发起更新。";
            RenderOutcome();
            return;
        }
        if (!HasModel)
        {
            outcomeExportMessage = "尚未连接模型，不能主动生成更新候选；仍可直接按原选择导出，轻提示不阻断。";
            RenderOutcome();
            return;
        }
        outcomeCompanionPending = true;
        outcomeCompanionJobId = "";
        outcomeExportMessage = "AI 正在依据当前采用教案生成新版练习候选；未改变采用清单，可停止。";
        RenderOutcome();
        JobInfo? job = null;
        try
        {
            var prompt = "【配套练习主动更新】\n请依据下面当前已采用的教案新版，生成一套新的配套练习候选正文，保留原练习中仍有用的题型并同步调整到新教案。只输出练习正文，不要解释，不要写版本提示。\n"
                + $"\n【当前采用教案｜第{Str(lesson, "number")}版】\n{ReuseClip(Str(lesson, "content"), 4000)}\n"
                + $"\n【原配套练习｜基于第{Str(exercise, "basedOnLessonNumber")}版教案（仅作参考）】\n{ReuseClip(Str(exercise, "content"), 2600)}\n";
            job = await service.Submit("lesson", prompt, ModelId, Effort, CancellationToken.None);
            if (AccountSame() && session == outcomeSession) outcomeCompanionJobId = job.Id;
        }
        catch (Exception ex)
        {
            if (AccountSame() && session == outcomeSession) outcomeExportMessage = "操作未完成：" + ex.Message + "；采用清单未变。";
            job = null;
        }
        if (job != null)
        {
            var answer = "";
            var state = "";
            for (var i = 0; i < 400; i++)
            {
                await Task.Delay(300, CancellationToken.None);
                if (!AccountSame() || session != outcomeSession) break;
                try
                {
                    var snap = await service.Poll(job.Id, CancellationToken.None);
                    state = snap.State;
                    if (state == "completed") { answer = snap.Answer ?? ""; break; }
                    if (state is "failed" or "cancelled") break;
                }
                catch (Exception ex)
                {
                    state = "failed";
                    if (ViewingSame()) outcomeExportMessage = "查询更新候选进度失败：" + ex.Message + "；采用清单未变。";
                    break;
                }
            }
            if (AccountSame() && session == outcomeSession)
            {
                try
                {
                    if (state == "completed" && !string.IsNullOrWhiteSpace(answer))
                    {
                        var resp = await service.Round2Request(HttpMethod.Post, "round2/outcomes/projects/" + Uri.EscapeDataString(pid) + "/versions",
                            new Dictionary<string, object?>
                            {
                                ["kind"] = "exercise", ["title"] = Str(exercise, "title") + " · 配套更新候选", ["content"] = answer.Trim(),
                                ["source"] = "generated", ["adopt"] = false, ["basedOnVersionId"] = lessonId,
                                ["explicitBasedOn"] = true, ["classId"] = classId,
                            }, CancellationToken.None);
                        var made = Obj(resp, "version");
                        if (ViewingSame())
                        {
                            outcomeExportMessage = $"AI 已生成更新练习候选第{Str(made ?? default, "number")}版（待核对手动采用）；采用清单与原导出选择仍未变。";
                            await LoadOutcomeCoreAsync(pid, CancellationToken.None);
                        }
                    }
                    else if (ViewingSame())
                    {
                        outcomeExportMessage = $"AI 未能完成配套练习更新（{state}）；未形成候选版本，采用清单与已采用成果未受影响。";
                    }
                }
                catch (Exception ex)
                {
                    if (ViewingSame()) outcomeExportMessage = "操作未完成：" + ex.Message + "；原采用清单未变。";
                }
            }
        }
        if (AccountSame() && session == outcomeSession)
        {
            outcomeCompanionPending = false;
            outcomeCompanionJobId = "";
            if (ViewingSame()) RenderOutcome();
        }
    }

    private void CancelCompanionClick()
    {
        var service = backend;
        var jobId = outcomeCompanionJobId;
        if (service == null || jobId.Length == 0) return;
        outcomeExportMessage = "正在停止更新候选生成；已采用成果与清单不变。";
        _ = Task.Run(async () =>
        {
            try { await service.Cancel(jobId, CancellationToken.None); } catch { }
        });
    }

    // ------------------------------------------------------------ render

    private void BuildOutcomeReuseSections()
    {
        if (outcomeBody == null) return;
        var pid = outcomeRound2Id;
        var generalNotice = outcomeAdoptions is { } oa && Obj(oa, "notice") is { } gn ? gn : (JsonElement?)null;

        outcomeBody.Children.Add(SectionTitle("采用清单 · 配套版本轻提示与主动更新"));
        var notices = new List<(string Label, JsonElement Notice)>();
        if (generalNotice is { } g) notices.Add(("当前采用", g));
        var libAdopt = Items(reuseAdoptionsDoc ?? default).FirstOrDefault(x => Str(x, "projectId") == pid);
        foreach (var cls in Arr(libAdopt, "classes"))
        {
            if (Obj(cls, "notice") is { } cn) notices.Add((Str(cls, "classId"), cn));
        }
        if (notices.Count == 0)
            outcomeBody.Children.Add(NoteText("当前没有已知来源的配套版本差异，不推断教学内容冲突。仅试生成新版但不改变采用时不会误报；提醒与主动更新不会自动修改采用清单。", Muted, 12, new Thickness(0, 0, 8, 4)));
        foreach (var (label, notice) in notices)
        {
            var classId = Str(notice, "classId");
            var lessonId = Str(notice, "lessonVersionId");
            var scope = classId.Length > 0 ? $"{classId} · " : "";
            var line = NoteText($"轻提示（仅本地比较，不调用模型，不阻断导出）：{scope}{Str(notice, "message")}", Ink, 12.5, new Thickness(0, 0, 8, 2));
            AutomationProperties.SetAutomationId(line, label == "当前采用" ? "TeachingOutcomeAdoptionNotice" : "TeachingOutcomeAdoptionNotice_" + classId);
            outcomeBody.Children.Add(line);
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            row.Children.Add(OutcomeButton("按当前采用教案主动更新练习（仅生成候选）",
                label == "当前采用" ? "TeachingOutcomeUpdateCompanion_" + lessonId : $"TeachingOutcomeUpdateCompanion_{classId}_{lessonId}",
                () => CompanionUpdateClick(notice), enabled: !outcomeCompanionPending));
            outcomeBody.Children.Add(row);
        }
        outcomeBody.Children.Add(NoteText("可直接按原选择导出；文件正文不会包含任何提示。主动更新只新增未采用的练习候选，取消或失败都不影响已采用成果。", Muted, 11.5, new Thickness(0, 0, 8, 4)));

        // ---------------- 7A
        outcomeBody.Children.Add(SectionTitle("多班级适配与逐段同步（独立草稿/采用，不丢本班手改）"));
        outcomeBody.Children.Add(NoteText("选定通用教案版本和目标班级后，由原有 AI 任务按需生成适配稿；提示词只带目标班级自己的资料，不发送其他班级。可独立保存、确认候选、采用；通用版更新只用本地比较定位班级与段落。", Muted, 12, new Thickness(0, 0, 8, 4)));
        var generals = outcomeVersions.Where(v => Str(v, "kind") == "lesson" && Str(v, "classId").Length == 0 && Str(v, "adaptedFrom").Length == 0).ToArray();
        var sourceRow = new WrapPanel();
        foreach (var gv in generals)
        {
            var gid = Str(gv, "id");
            sourceRow.Children.Add(OutcomeButton($"通用教案第{Str(gv, "number")}版《{OutcomeShorten(Str(gv, "title"), 18)}》",
                "TeachingOutcomeAdaptSource_" + gid, () => AdaptSelectSourceClick(gid), primary: gid == adaptSourceVersionId));
        }
        outcomeBody.Children.Add(sourceRow);
        var classChoices = adaptClasses.Where(k => Str(k, "id").Length > 0).Select(k => new ComboBoxItem
        {
            Content = AdaptClassLabel(Str(k, "id")), Tag = Str(k, "id"),
        }).ToList();
        var classBox = new ComboBox
        {
            ItemsSource = classChoices, SelectedItem = classChoices.FirstOrDefault(i => (string?)i.Tag == adaptClass),
            IsEditable = false, Width = 300, Height = 30,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 8, 3),
        };
        AutomationProperties.SetAutomationId(classBox, "TeachingOutcomeAdaptClass");
        AutomationProperties.SetName(classBox, "目标班级（仅来自第5阶段班级档案，按真实稳定班级ID）");
        adaptClassBox = classBox;
        classBox.SelectionChanged += (_, _) => { if (!outcomeBusy) adaptClass = (classBox.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; };
        outcomeBody.Children.Add(classBox);
        if (classChoices.Count == 0)
            outcomeBody.Children.Add(NoteText("尚无班级档案。请先在原工作台「教学背景 → 班级档案」建立或选择真实班级；本页不提供手输班名，也不会按名称猜测资料。", OutcomeWarnBrush, 12, new Thickness(0, 0, 8, 4)));
        var adaptReq = ReuseTextBox(adaptRequest, "TeachingOutcomeAdaptRequest", "本次班级适配要求（可选）", 34, multiline: false);
        adaptReq.TextChanged += (_, _) => { if (!outcomeBusy) adaptRequest = adaptReq.Text ?? ""; };
        adaptRequestBox = adaptReq;
        outcomeBody.Children.Add(adaptReq);
        var adaptRow = new WrapPanel();
        adaptRow.Children.Add(OutcomeButton(outcomeAdaptPending ? "AI 正在生成班级适配稿…" : "请 AI 生成该班适配稿（只取目标班资料）",
            "TeachingOutcomeAdaptGenerate", AdaptGenerateClick, primary: true, enabled: !outcomeAdaptPending));
        adaptRow.Children.Add(OutcomeButton("重新定位受影响班级与段落", "TeachingOutcomeAdaptRefresh", AdaptRefreshClick));
        outcomeBody.Children.Add(adaptRow);
        var adaptLine = NoteText(adaptMessage, adaptMessage.StartsWith("AI 未能", StringComparison.Ordinal) || adaptMessage.StartsWith("尚未", StringComparison.Ordinal) ? OutcomeWarnBrush : Muted, 12, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(adaptLine, "TeachingOutcomeAdaptMessage");
        outcomeBody.Children.Add(adaptLine);
        var targets = Arr(adaptImpact ?? default, "targets");
        if (adaptSourceVersionId.Length > 0 && targets.Length == 0)
            outcomeBody.Children.Add(NoteText("所选通用版下没有未完成的班级工作稿；已全部同步或还没有适配稿。", Muted, 12, new Thickness(0, 2, 8, 6)));
        foreach (var target in targets)
        {
            var aid = Str(target, "adaptationVersionId");
            var draftId = Str(target, "draftId");
            var clsId = Str(target, "classId");
            adaptDrafts.TryGetValue(draftId, out var draft);
            var pending = Str(target, "pending");
            var conflicts = Str(target, "conflicts");
            var candidate = outcomeVersions.FirstOrDefault(v => Str(v, "id") == aid);
            var adoptedText = candidate.ValueKind == JsonValueKind.Object && Str(candidate, "adopted") == "true" ? "当前已采用（内容不会被同步改写）" : "候选/未采用";
            var card = new StackPanel();
            var head = NoteText($"{AdaptClassLabel(clsId)} · 基于通用第{Str(target, "baseVersionNumber")}版 · {adoptedText} · 待处理 {pending} 段 · 冲突/需逐项确认 {conflicts} 段{(adaptDirty.Contains(draftId) ? " · 有未保存手改" : "")}",
                Ink, 12.5, new Thickness(0, 0, 6, 2));
            AutomationProperties.SetAutomationId(head, "TeachingOutcomeAdaptTarget_" + draftId);
            card.Children.Add(head);
            var draftBox = ReuseTextBox(adaptTexts.GetValueOrDefault(draftId, Str(draft, "content")), "TeachingOutcomeAdaptDraft_" + draftId,
                AdaptClassLabel(clsId) + " 适配工作稿", 100);
            draftBox.TextChanged += (_, _) =>
            {
                if (outcomeBusy) return;
                adaptTexts[draftId] = draftBox.Text ?? "";
                adaptDirty.Add(draftId);
            };
            card.Children.Add(draftBox);
            var buttons = new WrapPanel { Margin = new Thickness(0, 3, 0, 2) };
            buttons.Children.Add(OutcomeButton("保存本班草稿", "TeachingOutcomeAdaptSave_" + draftId, () => AdaptSaveDraftClick(draftId)));
            buttons.Children.Add(OutcomeButton("确认形成本班候选新版", "TeachingOutcomeAdaptConfirm_" + draftId, () => AdaptConfirmDraftClick(draftId)));
            buttons.Children.Add(OutcomeButton("同步选中的无冲突段落", "TeachingOutcomeAdaptSyncSelected_" + draftId, () => AdaptSyncClick(aid, false), primary: true));
            if (Str(draft, "undoAvailable") == "true")
                buttons.Children.Add(OutcomeButton("撤销最近一次同步", "TeachingOutcomeAdaptUndo_" + draftId, () => AdaptUndoClick(draftId)));
            card.Children.Add(buttons);
            foreach (var it in Arr(target, "items"))
            {
                var idx = int.TryParse(Str(it, "index"), out var parsed) ? parsed : 0;
                var already = Str(it, "alreadyApplied") == "true";
                var conflict = Str(it, "conflict") == "true";
                var row = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
                if (already)
                {
                    row.Children.Add(NoteText($"✓ 第{idx + 1} 段已同步为新通用版内容（不重复应用）", OutcomeAddBrush, 12, new Thickness(0, 0, 6, 0)));
                }
                else if (!conflict)
                {
                    var cb = new CheckBox
                    {
                        Content = $"可安全同步 · 第{idx + 1} 段（勾选=纳入本次批量）", IsChecked = adaptSelected.GetValueOrDefault(draftId, new HashSet<int>()).Contains(idx),
                        Foreground = Ink, FontSize = 12.5, Margin = new Thickness(0, 0, 8, 0),
                    };
                    AutomationProperties.SetAutomationId(cb, $"TeachingOutcomeAdaptItem_{draftId}_{idx}");
                    cb.Checked += (_, _) => { if (!adaptSelected.TryGetValue(draftId, out var set)) adaptSelected[draftId] = set = new HashSet<int>(); set.Add(idx); };
                    cb.Unchecked += (_, _) => { if (adaptSelected.TryGetValue(draftId, out var set)) set.Remove(idx); };
                    row.Children.Add(cb);
                }
                else
                {
                    var why = Str(it, "reason") switch
                    {
                        "both_modified" => "本班已改写，与新通用版不一致（不进入批量）",
                        "local_deleted" => "本班已删除该段（不进入批量）",
                        "source_deleted" => "新通用版已删除该段（不进入批量）",
                        _ => "位置或来源需逐项确认（不进入批量）",
                    };
                    row.Children.Add(NoteText($"第{idx + 1} 段 · {why}", OutcomeWarnBrush, 12.5, new Thickness(0, 0, 6, 2)));
                    row.Children.Add(OutcomeButton("确认仅覆盖此段", $"TeachingOutcomeAdaptOverride_{draftId}_{idx}", () => AdaptOverrideClick(aid, idx)));
                }
                row.Children.Add(NoteText("通用新版：" + OutcomeShorten(Str(it, "newText"), 220), OutcomeAddBrush, 11.5, new Thickness(0, 1, 6, 0)));
                row.Children.Add(NoteText("本班当前：" + OutcomeShorten(Str(it, "currentText"), 220), Muted, 11.5, new Thickness(0, 1, 6, 0)));
                card.Children.Add(row);
            }
            outcomeBody.Children.Add(ReuseCard(card));
        }

        var targetDraftIds = targets.Select(t => Str(t, "draftId")).ToHashSet();
        foreach (var work in adaptWorks.Where(w => !targetDraftIds.Contains(Str(w, "id"))))
        {
            var draftId = Str(work, "id");
            var clsId = Str(work, "classId");
            var aid = Str(work, "adaptationVersionId");
            var candidate = outcomeVersions.FirstOrDefault(v => Str(v, "id") == aid);
            var baseVersion = outcomeVersions.FirstOrDefault(v => Str(v, "id") == Str(work, "baseSourceVersionId"));
            var card = new StackPanel();
            var head = NoteText($"{AdaptClassLabel(clsId)} · 班级适配工作稿 · 基于通用第{Str(baseVersion, "number")}版 · {(candidate.ValueKind == JsonValueKind.Object && Str(candidate, "adopted") == "true" ? "当前已采用（同步不会改写已采用版）" : "候选/未采用")} · 与所选通用版无待同步差异{(adaptDirty.Contains(draftId) ? " · 有未保存手改" : "")}",
                Ink, 12.5, new Thickness(0, 0, 6, 2));
            AutomationProperties.SetAutomationId(head, "TeachingOutcomeAdaptTarget_" + draftId);
            card.Children.Add(head);
            var draftBox = ReuseTextBox(adaptTexts.GetValueOrDefault(draftId, Str(work, "content")), "TeachingOutcomeAdaptDraft_" + draftId,
                AdaptClassLabel(clsId) + " 适配工作稿", 100);
            draftBox.TextChanged += (_, _) =>
            {
                if (outcomeBusy) return;
                adaptTexts[draftId] = draftBox.Text ?? "";
                adaptDirty.Add(draftId);
            };
            card.Children.Add(draftBox);
            var buttons = new WrapPanel { Margin = new Thickness(0, 3, 0, 2) };
            buttons.Children.Add(OutcomeButton("保存本班草稿", "TeachingOutcomeAdaptSave_" + draftId, () => AdaptSaveDraftClick(draftId)));
            buttons.Children.Add(OutcomeButton("确认形成本班候选新版", "TeachingOutcomeAdaptConfirm_" + draftId, () => AdaptConfirmDraftClick(draftId)));
            if (Str(work, "undoAvailable") == "true")
                buttons.Children.Add(OutcomeButton("撤销最近一次同步", "TeachingOutcomeAdaptUndo_" + draftId, () => AdaptUndoClick(draftId)));
            card.Children.Add(buttons);
            outcomeBody.Children.Add(ReuseCard(card));
        }

        // ---------------- 7B
        outcomeBody.Children.Add(SectionTitle("教学资源（手动收藏 / 归档 · AI 建议标签 · 本地检索 · 跨年复用）"));
        outcomeBody.Children.Add(NoteText("只有教师主动点收藏或归档才入库；仅生成或采用不会自动收录。收藏只是指向原成果版本的快捷入口，不复制正文；归档独立保存正文快照。换教师不可见；本地检索和复用预览不调用模型、不自动上传。", Muted, 12, new Thickness(0, 0, 8, 4)));
        var libraryItems = Items(reuseLibraryDoc ?? default).ToArray();
        var collectRow = new WrapPanel();
        foreach (var v in outcomeVersions)
        {
            var vid = Str(v, "id");
            var item = libraryItems.FirstOrDefault(x => Str(x, "sourceVersionId") == vid);
            var hasItem = item.ValueKind == JsonValueKind.Object;
            var isFavorite = hasItem && Str(item, "favorite") == "true";
            var isArchived = hasItem && Str(item, "archived") == "true";
            var classPrefix = Str(v, "classId").Length > 0 ? AdaptClassLabel(Str(v, "classId")) + " · " : "";
            collectRow.Children.Add(NoteText($"{classPrefix}{OutcomeKindLabel(Str(v, "kind"))}第{Str(v, "number")}版", Ink, 11.5, new Thickness(0, 4, 4, 0)));
            if (!isFavorite)
                collectRow.Children.Add(OutcomeButton("收藏", "TeachingOutcomeFavorite_" + vid, () => LibraryFavoriteClick(vid)));
            if (!isArchived)
                collectRow.Children.Add(OutcomeButton("归档", "TeachingOutcomeArchive_" + vid, () => LibraryArchiveClick(vid)));
            if (isArchived) collectRow.Children.Add(NoteText("已归档", OutcomeAddBrush, 11.5, new Thickness(4, 4, 8, 0)));
        }
        outcomeBody.Children.Add(collectRow);
        var searchRow = new WrapPanel();
        var queryBox = ReuseTextBox(reuseQueryDraft, "TeachingOutcomeLibraryQuery", "本地检索关键词（标题/标签/正文）", 32, multiline: false);
        queryBox.Width = 260;
        queryBox.TextChanged += (_, _) => { if (!outcomeBusy) reuseQueryDraft = queryBox.Text ?? ""; };
        searchRow.Children.Add(queryBox);
        searchRow.Children.Add(OutcomeButton("本地检索", "TeachingOutcomeLibrarySearch", LibrarySearchClick, primary: true));
        searchRow.Children.Add(OutcomeButton("清空检索", "TeachingOutcomeLibraryClearSearch", LibraryClearSearchClick));
        outcomeBody.Children.Add(searchRow);
        var libLine = NoteText(reuseMessage, Muted, 12, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(libLine, "TeachingOutcomeLibraryMessage");
        outcomeBody.Children.Add(libLine);
        outcomeBody.Children.Add(NoteText($"当前显示 {libraryItems.Length} 条资源" + (reuseQuery.Length > 0 ? $" · 本地检索“{reuseQuery}”" : "") + " · 检索不调用模型。", Muted, 11.5, new Thickness(0, 0, 8, 4)));
        foreach (var item in libraryItems)
        {
            var iid = Str(item, "id");
            var archived = Str(item, "archived") == "true";
            var favorite = Str(item, "favorite") == "true";
            var reusedFrom = Str(item, "reusedFrom");
            var card = new StackPanel();
            var title = NoteText($"{(archived ? "已归档" : "仅收藏")} · {OutcomeKindLabel(Str(item, "kind"))}《{Str(item, "title")}》" +
                (Str(item, "sourceNumber").Length > 0 && Str(item, "sourceNumber") != "0" ? $" · 源自第{Str(item, "sourceNumber")}版" : "") +
                (reusedFrom.Length > 0 ? " · 独立复用副本" : "") + $" · 标签：{string.Join("、", Arr(item, "tags").Select(t => t.GetString() ?? ""))}",
                Ink, 12.5, new Thickness(0, 0, 6, 2));
            AutomationProperties.SetAutomationId(title, "TeachingOutcomeLibraryItem_" + iid);
            card.Children.Add(title);
            card.Children.Add(NoteText(archived ? "归档正文摘要：" + OutcomeShorten(Str(item, "excerpt"), 140) : "仅收藏：不保存正文；删除原课题后入口失效并被清理。", Muted, 11.5, new Thickness(0, 0, 6, 2)));
            var tagRow = new WrapPanel();
            var tagBox = ReuseTextBox(reuseTagDrafts.GetValueOrDefault(iid, string.Join("，", Arr(item, "tags").Select(t => t.GetString() ?? ""))),
                "TeachingOutcomeTags_" + iid, "分类标签（逗号分隔，可更正）", 32, multiline: false);
            tagBox.Width = 280;
            tagBox.TextChanged += (_, _) => { if (!outcomeBusy) reuseTagDrafts[iid] = tagBox.Text ?? ""; };
            tagRow.Children.Add(tagBox);
            tagRow.Children.Add(OutcomeButton("保存标签", "TeachingOutcomeSaveTags_" + iid, () => LibrarySaveTagsClick(iid)));
            if (archived)
                tagRow.Children.Add(OutcomeButton(outcomeClassifyPending ? "AI 分类中…" : "AI 建议标签（需核对）", "TeachingOutcomeAiTags_" + iid,
                    () => LibraryAiTagsClick(iid), enabled: !outcomeClassifyPending));
            card.Children.Add(tagRow);
            if (archived && reusedFrom.Length > 0)
            {
                var copyBox = ReuseTextBox(reuseCopyDrafts.GetValueOrDefault(iid, Str(item, "content")), "TeachingOutcomeLibraryCopy_" + iid, "复用副本正文（可改，原文只读）", 78);
                copyBox.TextChanged += (_, _) => { if (!outcomeBusy) reuseCopyDrafts[iid] = copyBox.Text ?? ""; };
                card.Children.Add(copyBox);
                card.Children.Add(OutcomeButton("保存复用副本", "TeachingOutcomeLibrarySaveCopy_" + iid, () => LibrarySaveCopyClick(iid)));
            }
            var itemRow = new WrapPanel();
            if (archived)
                itemRow.Children.Add(OutcomeButton("预览并复用到新课题", "TeachingOutcomePreviewReuse_" + iid, () => LibraryPreviewReuseClick(iid), primary: true));
            if (favorite)
                itemRow.Children.Add(OutcomeButton(archived ? "取消收藏标记（保留归档）" : "取消收藏", "TeachingOutcomeUnfavorite_" + iid, () => LibraryUnfavoriteClick(iid)));
            itemRow.Children.Add(OutcomeButton(archived ? "删除归档（移入回收站）" : "删除收藏入口（移入回收站）",
                "TeachingOutcomeDeleteLibrary_" + iid, () => LibraryDeleteClick(iid)));
            card.Children.Add(itemRow);
            if (reusePreviewItemId == iid)
            {
                card.Children.Add(NoteText("复用提示：将新建独立课题与未采用的新版本，不继承旧班背景、教学进度或采用标记；请先核对正文中的姓名、班级、学校等信息。", OutcomeWarnBrush, 12, new Thickness(0, 5, 6, 2)));
                var preview = ReuseTextBox(Str(item, "content"), "TeachingOutcomeReusePreview", "跨年复用正文预览", 110, readOnly: true);
                card.Children.Add(preview);
                var titleBox = ReuseTextBox(reuseTitleDraft, "TeachingOutcomeReuseTitle", "新课题名称", 32, multiline: false);
                titleBox.TextChanged += (_, _) => { if (!outcomeBusy) reuseTitleDraft = titleBox.Text ?? ""; };
                reuseTitleBox = titleBox;
                card.Children.Add(titleBox);
                var reuseRow = new WrapPanel();
                reuseRow.Children.Add(OutcomeButton("确认复用为新课题", "TeachingOutcomeConfirmReuse_" + iid, () => LibraryConfirmReuseClick(iid), primary: true));
                reuseRow.Children.Add(OutcomeButton("取消复用", "TeachingOutcomeCancelReuse", LibraryCancelReuseClick));
                card.Children.Add(reuseRow);
            }
            outcomeBody.Children.Add(ReuseCard(card));
        }
        if (libraryItems.Length == 0)
            outcomeBody.Children.Add(NoteText(reuseQuery.Length > 0 ? "本地检索没有命中；不会上传或调用模型补全。" : "资源库为空：在上方对某个正式版本点「收藏」或「归档」才会收录。", Muted, 12, new Thickness(0, 2, 8, 6)));

        // ---------------- 7C
        outcomeBody.Children.Add(SectionTitle("组合导出与配套版本提醒（逐项勾选已采用成果）"));
        outcomeBody.Children.Add(NoteText("先选导出范围，再由教师逐项勾选本次所需成果；不会默认全选，也不会拿其他班适配稿顶替。所选班级本班没有某类型已采用版时，通用回落单独列为候选并在此明确标识，不默默替换；取消勾选即可排除。提示、回落标识只在本页与预览，不写入 Word / Markdown。预览后若采用清单变化，原勾选保持且创建会被拒绝，不自动改选。", Muted, 12, new Thickness(0, 0, 8, 4)));
        var exportRow = new WrapPanel();
        var exportClassChoices = new List<ComboBoxItem> { new() { Content = "通用（不指定班级，仅通用已采用）", Tag = "" } };
        foreach (var cid in adaptClasses.Select(k => Str(k, "id")).Concat(outcomeVersions.Select(v => Str(v, "classId"))).Where(x => x.Length > 0).Distinct())
            exportClassChoices.Add(new ComboBoxItem { Content = AdaptClassLabel(cid), Tag = cid });
        var exportClass = new ComboBox
        {
            ItemsSource = exportClassChoices, SelectedItem = exportClassChoices.FirstOrDefault(i => (string?)i.Tag == exportClassId),
            Width = 320, Height = 30,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 8, 3),
        };
        AutomationProperties.SetAutomationId(exportClass, "TeachingOutcomeExportClass");
        AutomationProperties.SetName(exportClass, "组合导出的班级或通用范围（按真实班级档案ID）");
        exportClass.SelectionChanged += (_, _) => UpdateExportClassSelection();
        exportClassBox = exportClass;
        exportRow.Children.Add(new TextBlock { Text = "导出班级：", VerticalAlignment = VerticalAlignment.Center, Foreground = Ink, Margin = new Thickness(0, 0, 4, 0) });
        exportRow.Children.Add(exportClass);
        var exportTitleBoxLocal = ReuseTextBox(exportTitle, "TeachingOutcomeExportTitle", "组合导出标题", 32, multiline: false);
        exportTitleBoxLocal.Width = 280;
        exportTitleBoxLocal.TextChanged += (_, _) => { if (!outcomeBusy) exportTitle = exportTitleBoxLocal.Text ?? ""; };
        exportTitleBox = exportTitleBoxLocal;
        exportRow.Children.Add(exportTitleBoxLocal);
        outcomeBody.Children.Add(exportRow);
        var candidates = CurrentExportCandidates();
        foreach (var c in candidates)
        {
            var pick = new CheckBox
            {
                Content = $"[{c.ScopeLabel}] {c.KindLabel}《{c.Title}》第{c.Number}版" + (c.IsFallback ? " — 本班未采用，明确回落通用版" : ""),
                IsChecked = exportSelectedVersionIds.Contains(c.VersionId), Margin = new Thickness(0, 3, 10, 3),
                Foreground = c.IsFallback ? OutcomeWarnBrush : Ink, FontSize = 12.5,
            };
            AutomationProperties.SetAutomationId(pick, "TeachingOutcomeExportPick_" + c.VersionId);
            var vid = c.VersionId;
            pick.Checked += (_, _) => { if (!outcomeBusy) exportSelectedVersionIds.Add(vid); };
            pick.Unchecked += (_, _) => { if (!outcomeBusy) exportSelectedVersionIds.Remove(vid); };
            outcomeBody.Children.Add(pick);
        }
        if (candidates.Count == 0)
            outcomeBody.Children.Add(NoteText("当前导出范围没有已采用的正式成果；请先在采用清单中手动采用，或改用其他范围（不会自动用其他班替代）。", Muted, 12, new Thickness(0, 0, 8, 4)));
        foreach (var staleId in exportSelectedVersionIds.Where(id => candidates.All(c => c.VersionId != id)).OrderBy(x => x, StringComparer.Ordinal).ToList())
        {
            var sv = outcomeVersions.FirstOrDefault(v => Str(v, "id") == staleId);
            var sd = sv.ValueKind == JsonValueKind.Object
                ? $"{ExportKindLabel(Str(sv, "kind"))}《{Str(sv, "title")}》第{Str(sv, "number")}版（{AdaptClassLabel(Str(sv, "classId"))}）"
                : "版本 " + staleId;
            var stalePick = new CheckBox
            {
                Content = "已失效／超出当前范围（保留原勾选，不自动替换）：" + sd,
                IsChecked = true, Margin = new Thickness(0, 3, 10, 3), Foreground = OutcomeWarnBrush, FontSize = 12.5,
            };
            AutomationProperties.SetAutomationId(stalePick, "TeachingOutcomeExportPick_" + staleId);
            stalePick.Unchecked += (_, _) => { if (!outcomeBusy) exportSelectedVersionIds.Remove(staleId); };
            outcomeBody.Children.Add(stalePick);
        }
        outcomeBody.Children.Add(NoteText($"已勾选 {exportSelectedVersionIds.Count} 项；预览/创建只提交这些明确版本。勾选不调用模型、不改变采用清单。", Muted, 11.5, new Thickness(0, 0, 8, 4)));
        var exportButtons = new WrapPanel();
        exportButtons.Children.Add(OutcomeButton("组合导出预览（仅已采用）", "TeachingOutcomeExportPreview", ExportPreviewClick, primary: true));
        exportButtons.Children.Add(OutcomeButton("创建导出记录", "TeachingOutcomeExportCreate", ExportCreateClick));
        if (outcomeCompanionPending)
            exportButtons.Children.Add(OutcomeButton("停止更新候选生成", "TeachingOutcomeCancelCompanion", CancelCompanionClick));
        outcomeBody.Children.Add(exportButtons);
        if (outcomeExportPreview is { } prev)
        {
            var pcard = new StackPanel();
            pcard.Children.Add(NoteText("组合导出预览（尚未创建导出记录）：", Ink, 12.5, new Thickness(0, 0, 6, 2)));
            var prevItems = Arr(prev, "items");
            for (var pi = 0; pi < prevItems.Length; pi++)
            {
                var ei = prevItems[pi];
                var isFallback = Str(ei, "adoptionScope") == "generalFallback";
                var scopeText = Str(ei, "adoptionScopeLabel");
                if (scopeText.Length == 0) scopeText = isFallback ? "通用已采用（明确回落）" : (Str(ei, "classId").Length > 0 ? "本班已采用" : "通用已采用");
                var pline = NoteText($"· [{scopeText}] {Str(ei, "kindLabel")}《{Str(ei, "title")}》第{Str(ei, "number")}版" + (Str(ei, "classId").Length > 0 ? $" · {AdaptClassLabel(Str(ei, "classId"))}" : ""),
                    isFallback ? OutcomeWarnBrush : Ink, 12, new Thickness(0, 0, 6, 0));
                AutomationProperties.SetAutomationId(pline, "TeachingOutcomeExportPreviewItem_" + pi);
                pcard.Children.Add(pline);
            }
            var fallbackRows = Arr(prev, "fallbacks");
            for (var fi = 0; fi < fallbackRows.Length; fi++)
            {
                var fline = NoteText("通用回落说明（不写入文件）：" + Str(fallbackRows[fi], "message"), OutcomeWarnBrush, 12, new Thickness(0, 4, 6, 1));
                AutomationProperties.SetAutomationId(fline, "TeachingOutcomeExportFallback_" + fi);
                pcard.Children.Add(fline);
            }
            var pn = Arr(prev, "notices");
            for (var ni = 0; ni < pn.Length; ni++)
            {
                var notice = pn[ni];
                var cid = Str(notice, "classId");
                var lid = Str(notice, "lessonVersionId");
                var nline = NoteText("配套提醒（不写入文件，不阻断导出）：" + Str(notice, "message"), Muted, 12, new Thickness(0, 4, 6, 1));
                AutomationProperties.SetAutomationId(nline, "TeachingOutcomeExportNotice_" + ni);
                pcard.Children.Add(nline);
                pcard.Children.Add(OutcomeButton("依据当前采用教案主动生成更新练习候选", $"TeachingOutcomeExportUpdate_{(cid.Length > 0 ? cid + "_" : "")}{lid}",
                    () => CompanionUpdateClick(notice), enabled: !outcomeCompanionPending));
            }
            var md = ReuseTextBox(Str(prev, "markdown"), "TeachingOutcomeExportMarkdown", "组合导出 Markdown 正文预览（只含所选正文）", 140, readOnly: true);
            pcard.Children.Add(md);
            outcomeBody.Children.Add(ReuseCard(pcard));
        }
        var exMsg = NoteText(outcomeExportMessage, Muted, 12, new Thickness(0, 0, 8, 4));
        AutomationProperties.SetAutomationId(exMsg, "TeachingOutcomeExportMessage");
        outcomeBody.Children.Add(exMsg);
        if (outcomeExportDoc is { } edoc)
        {
            var dcard = new StackPanel();
            var savedFallback = int.TryParse(Str(edoc, "fallbackCount"), out var sf) ? sf : 0;
            dcard.Children.Add(NoteText($"导出记录已保存 · 《{Str(edoc, "title")}》 · 共 {Arr(edoc, "items").Length} 项" + (savedFallback > 0 ? $"（含 {savedFallback} 项明确通用回落）" : "") + " · 文件只包含已选正文，不含提示、回落说明、草稿、其他班、其他课题或隐私标记。", Ink, 12, new Thickness(0, 0, 6, 2)));
            var drow = new WrapPanel();
            drow.Children.Add(OutcomeButton("导出 Word（.docx）", "TeachingOutcomeExportSaveDocx", () => ExportSaveClick("docx"), primary: true));
            drow.Children.Add(OutcomeButton("导出 Markdown（.md）", "TeachingOutcomeExportSaveMd", () => ExportSaveClick("md")));
            dcard.Children.Add(drow);
            outcomeBody.Children.Add(ReuseCard(dcard));
        }
        outcomeBody.Children.Add(NoteText("提示：导出文件离开加密环境后为明文，请妥善保管；默认标题和文件名不含学生姓名。普通“导出当前对话”仍保留原追问与引用，不受组合导出影响。", Muted, 11.5, new Thickness(0, 2, 8, 6)));
    }
}
