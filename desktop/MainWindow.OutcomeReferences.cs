using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FinEduApp;

/// <summary>One lesson version frozen from the teacher's 成果版本与审阅 page for chat reference.</summary>
internal sealed class OutcomeReferenceVersion
{
    public string Id { get; init; } = "";
    public int Number { get; init; }
    public string Kind { get; init; } = "lesson";
    public string Content { get; init; } = "";
    public bool Adopted { get; init; }
}

/// <summary>
/// The single outcome project the teacher last opened in 成果版本与审阅, frozen at that moment.
/// A different project (even one sharing the same title) is never mixed into these candidates.
/// </summary>
internal sealed class OutcomeReferenceSnapshot
{
    public string Round2Id { get; init; } = "";
    public string DesktopProjectId { get; init; } = "";
    public string ProjectTitle { get; init; } = "";
    public string DraftText { get; init; } = "";
    public bool DraftExists { get; init; }
    public int DraftRevision { get; init; }
    public string DraftBaseVersionId { get; init; } = "";
    public int DraftBaseVersionNumber { get; init; }
    // 6B：教师在草稿中手动选中的文字优先于整篇草稿；只把选中的原文作为来源，不夹带整篇。
    public string SelectedDraftText { get; init; } = "";
    public int SelectedDraftParagraph { get; init; }
    public IReadOnlyList<OutcomeReferenceVersion> Versions { get; init; } = Array.Empty<OutcomeReferenceVersion>();
    public DateTime CapturedAt { get; init; }
}

/// <summary>
/// Process-lifetime source cache used when the shell is recreated (restart/relogin in tests and in
/// the app's account-switch flow). The authoritative draft itself is persisted by the local
/// service; this cache only lets a follow-up in the same service session recover the visible
/// source without silently attaching a different project's draft.
/// </summary>
internal static class OutcomeReferenceStore
{
    private static readonly Dictionary<string, OutcomeReferenceSnapshot> Snapshots = new(StringComparer.Ordinal);
    internal static OutcomeReferenceSnapshot? Get(string key) =>
        key.Length > 0 && Snapshots.TryGetValue(key, out var snapshot) ? snapshot : null;
    internal static void Set(string key, OutcomeReferenceSnapshot snapshot)
    {
        if (key.Length > 0) Snapshots[key] = snapshot;
    }
    internal static void Clear() => Snapshots.Clear();
}

public partial class MainWindow
{
    private OutcomeReferenceSnapshot? outcomeReferenceSnapshot;
    private string outcomeReferenceKey = "";

    private string CurrentOutcomeReferenceKey()
    {
        var currentService = service;
        return currentService == null ? "" : currentService.AccountRoot + "|" + currentService.OriginKey;
    }

    private OutcomeReferenceSnapshot? CurrentOutcomeReference()
    {
        var key = CurrentOutcomeReferenceKey();
        if (key.Length == 0) return null;
        if (outcomeReferenceKey != key)
        {
            outcomeReferenceKey = key;
            outcomeReferenceSnapshot = OutcomeReferenceStore.Get(key);
        }
        var snapshot = outcomeReferenceSnapshot;
        if (snapshot == null) return null;
        // Only the project currently selected in 教学设计 can auto-attach; switching to another
        // project (even with the same title) makes the old snapshot ineligible until its own
        // 成果版本与审阅 page is opened and captured again.
        var active = TeachingDesk.ActiveOutcomeDesktopProjectId;
        // No selected project (for example a freshly recreated shell before the workbench loads)
        // must also not auto-attach the cached draft: only the project actually loaded in 教学设计
        // can supply the default outcome source.
        if (snapshot.DesktopProjectId.Length == 0 || active.Length == 0 || active != snapshot.DesktopProjectId) return null;
        return snapshot;
    }

    private void CaptureOutcomeReference()
    {
        var key = CurrentOutcomeReferenceKey();
        if (key.Length == 0) return;
        var snapshot = TeachingDesk.BuildOutcomeReferenceSnapshot();
        if (outcomeReferenceKey != key) outcomeReferenceSnapshot = OutcomeReferenceStore.Get(key);
        outcomeReferenceKey = key;
        outcomeReferenceSnapshot = snapshot ?? outcomeReferenceSnapshot;
        if (snapshot != null) OutcomeReferenceStore.Set(key, snapshot);
    }

    private void OnOutcomeChatRequested(OutcomeReferenceSnapshot snapshot)
    {
        var key = CurrentOutcomeReferenceKey();
        if (key.Length > 0)
        {
            outcomeReferenceKey = key;
            outcomeReferenceSnapshot = snapshot;
            OutcomeReferenceStore.Set(key, snapshot);
        }
        var candidates = BuildOutcomeReferenceCandidates(snapshot);
        var target = candidates.FirstOrDefault(c => c.CurrentSource) ?? candidates.FirstOrDefault();
        if (target == null)
        {
            ShowQuoteNotice("当前成果没有可引用的草稿或版本。");
            return;
        }
        ShowTasks();
        // 学习教练（coach）是学生专用模式；教师成果追问沿用教师的“备课讨论”（tutor），
        // 否则 Run 会被 CanShow 禁用，带回聊天后根本无法发送。
        var chatMode = teacher ? Options.First(o => o.Code == "tutor") : Options.First(o => o.Code == "coach");
        if (mode != chatMode)
        {
            mode = chatMode;
            syncingTeachingStage = true;
            try
            {
                if (teacher) TutorMode.IsChecked = true; else CoachMode.IsChecked = true;
            }
            finally { syncingTeachingStage = false; }
            UpdateComposer();
        }
        pinnedReference = target;
        suppressedReferenceKeys.Clear();
        suppressionQuestion = "";
        referenceSuppressUntilSend = false;
        referenceChoicesOpen = false;
        RefreshInput();
        Prompt.Focus();
    }

    // 只在当前课题与显式引用的成果快照一致时保留这项来源；同名课题或切到别的课题后，
    // 旧的显式引用绝不继续附着在新课题的提问上。
    private void PruneStaleOutcomePin()
    {
        if (pinnedReference is not { Kind: ChatReferenceKind.OutcomeDocument } pin) return;
        var current = CurrentOutcomeReference();
        if (current != null && pin.SourceId == current.Round2Id) return;
        // 教师从成果页显式“带回聊天追问”后，ShowTasks 会关闭工作台（current 清空）。
        // 此时这次显式 pin 的冻结快照仍可用于追问；但一旦工作台出现了别的课题（含同名课题）、
        // 或本账户缓存的成果快照换成了另一项成果，就立即失效，绝不把旧稿带到新课题。
        var active = TeachingDesk.ActiveOutcomeDesktopProjectId;
        if (active.Length == 0 && outcomeReferenceKey == CurrentOutcomeReferenceKey()
            && outcomeReferenceSnapshot is { } snapshot
            && snapshot.Round2Id == pin.SourceId && snapshot.DesktopProjectId.Length > 0)
            return;
        pinnedReference = null;
        referenceChoicesOpen = false;
    }

    private static IEnumerable<string> OutcomeTitleKeywords(string title)
    {
        var clean = (title ?? "").Trim();
        if (clean.Length < 2) yield break;
        yield return clean;
        var stems = new[]
        {
            "教学设计", "导学案", "课堂实录", "复习课", "新授课", "课件", "学案", "教案", "课堂", "设计",
            "图像", "应用", "复习", "练习", "单元",
        };
        foreach (var suffix in stems)
        {
            if (!clean.EndsWith(suffix, StringComparison.Ordinal)) continue;
            var stem = clean[..^suffix.Length].Trim();
            if (stem.Length >= 2 && stem != clean) yield return stem;
        }
    }

    private static string OutcomeShortSource(string round2Id)
    {
        var clean = (round2Id ?? "").Trim();
        if (clean.Length <= 12) return clean;
        return clean[^12..];
    }

    private List<ChatReference> BuildOutcomeReferenceCandidates(OutcomeReferenceSnapshot snapshot)
    {
        var list = new List<ChatReference>();
        var title = snapshot.ProjectTitle.Length > 0 ? snapshot.ProjectTitle : "教学成果";
        var shortSource = OutcomeShortSource(snapshot.Round2Id);
        var keywords = OutcomeTitleKeywords(title).ToList();
        var draftText = snapshot.DraftText ?? "";
        var selectedText = (snapshot.SelectedDraftText ?? "").Trim();
        var hasDraft = snapshot.DraftExists && draftText.Trim().Length > 0;
        if (hasDraft && selectedText.Length > 0)
        {
            var baseNote = snapshot.DraftBaseVersionNumber > 0 ? $" · 基于第{snapshot.DraftBaseVersionNumber}版" : "";
            var paragraph = snapshot.SelectedDraftParagraph + 1;
            list.Add(new ChatReference
            {
                Kind = ChatReferenceKind.OutcomeDocument,
                Key = $"outcome:{snapshot.Round2Id}:selection",
                SourceId = snapshot.Round2Id,
                SourceLabel = $"课题《{title}》在编教案草稿第{paragraph}段选段（来源 {shortSource}）",
                Title = $"教案草稿选段（第{paragraph}段） · {title}",
                Preview = ChatReferenceRules.Shorten(selectedText, 44),
                Text = $"【引用 · 教案成果草稿选段（尚未形成版本） · 课题：{title} · 来源：{snapshot.Round2Id} · 草稿修订：{snapshot.DraftRevision} · 第{paragraph}段{baseNote}】\n{selectedText}",
                Keywords = keywords,
                CurrentSource = true,
            });
        }
        if (hasDraft)
        {
            var baseNote = snapshot.DraftBaseVersionNumber > 0 ? $" · 基于第{snapshot.DraftBaseVersionNumber}版" : "";
            list.Add(new ChatReference
            {
                Kind = ChatReferenceKind.OutcomeDocument,
                Key = $"outcome:{snapshot.Round2Id}:draft",
                SourceId = snapshot.Round2Id,
                SourceLabel = $"课题《{title}》在编教案草稿（来源 {shortSource}）",
                Title = $"教案草稿 · {title}",
                Preview = ChatReferenceRules.Shorten(draftText, 44),
                Text = $"【引用 · 教案成果草稿（尚未形成版本） · 课题：{title} · 来源：{snapshot.Round2Id} · 草稿修订：{snapshot.DraftRevision}{baseNote}】\n{draftText}",
                Keywords = keywords,
                CurrentSource = selectedText.Length == 0,
            });
        }
        var versions = snapshot.Versions
            .Where(v => (v.Content ?? "").Trim().Length > 0)
            .OrderByDescending(v => v.Adopted)
            .ThenByDescending(v => v.Number)
            .ToList();
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            var adoptedNote = v.Adopted ? "已采用原版" : "候选版本";
            var sourceLabel = $"课题《{title}》教案第{v.Number}版（{adoptedNote}，来源 {shortSource}）";
            list.Add(new ChatReference
            {
                Kind = ChatReferenceKind.OutcomeDocument,
                Key = $"outcome:{snapshot.Round2Id}:v:{v.Id}",
                SourceId = snapshot.Round2Id,
                SourceLabel = sourceLabel,
                Title = $"教案第{v.Number}版（{(v.Adopted ? "已采用" : "候选")}） · {title}",
                Preview = ChatReferenceRules.Shorten(v.Content, 44),
                Text = $"【引用 · 教案{adoptedNote} · 第{v.Number}版 · 课题：{title} · 来源：{snapshot.Round2Id} · 版本：{v.Id}】\n{v.Content}",
                Keywords = keywords,
                // With a live draft the draft is the primary source. Without one, the adopted
                // version wins; if nothing is adopted yet, the newest version is the fallback.
                CurrentSource = !hasDraft && ((v.Adopted) || (!versions.Any(x => x.Adopted) && i == 0)),
            });
        }
        return list;
    }

    /// <summary>Called from the constructor to wire the 6A/6B outcome snapshot to the existing coach.</summary>
    private void InitializeOutcomeReferences()
    {
        TeachingDesk.OutcomeChanged += CaptureOutcomeReference;
        TeachingDesk.OutcomeChatRequested += OnOutcomeChatRequested;
    }
}
