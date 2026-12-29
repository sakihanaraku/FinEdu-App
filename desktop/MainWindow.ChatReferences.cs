using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FinEduApp;

// Round 2, 3A/3B: 今日学习 prefill never overwrites an unsent draft, and the 学习教练 question
// carries at most one source-labelled reference. Manual text selection (pending quote) always
// wins; otherwise an explicitly picked practice item/summary or teaching follow-up target is
// used; an ambiguous question number asks the user to choose instead of guessing. Nothing in
// this file starts a generation or submits a turn on its own.
public partial class MainWindow
{
    // ------------------------------------------------------------------ 3A: optional prefill
    private string pendingPrefill = "";

    internal string PendingPrefill => pendingPrefill;
    internal bool PrefillBarVisible => PrefillBar.Visibility == Visibility.Visible;

    /// <summary>
    /// Offers a 今日学习 / 提醒 prompt without touching an unsent draft: an empty composer is
    /// filled immediately (the old behaviour), an occupied one keeps its text and shows the
    /// suggestion as an explicit, dismissable prefill instead of replacing anything.
    /// </summary>
    internal void OfferPrefill(string prompt)
    {
        var text = (prompt ?? "").Trim();
        if (text.Length == 0)
        {
            ClearPrefill();
            return;
        }
        if (string.IsNullOrWhiteSpace(Prompt.Text))
        {
            pendingPrefill = "";
            Prompt.Text = text;
            Prompt.CaretIndex = Prompt.Text.Length;
            UpdatePrefillUi();
            return;
        }
        pendingPrefill = text;
        UpdatePrefillUi();
    }

    private void FillPrefillClick(object sender, RoutedEventArgs e)
    {
        if (pendingPrefill.Length == 0) return;
        var text = pendingPrefill;
        pendingPrefill = "";
        Prompt.Text = text;
        Prompt.CaretIndex = Prompt.Text.Length;
        UpdatePrefillUi();
        RefreshInput();
        Prompt.Focus();
    }

    private void DismissPrefillClick(object sender, RoutedEventArgs e)
    {
        pendingPrefill = "";
        UpdatePrefillUi();
        Prompt.Focus();
    }

    private void ClearPrefill()
    {
        pendingPrefill = "";
        UpdatePrefillUi();
    }

    private void UpdatePrefillUi()
    {
        if (PrefillBar == null) return;
        var visible = pendingPrefill.Length > 0 && !string.IsNullOrWhiteSpace(Prompt.Text) &&
                      Prompt.Text.Trim() != pendingPrefill;
        PrefillBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) return;
        var preview = ChatReferenceRules.Shorten(pendingPrefill, 46);
        PrefillText.Text = $"今日学习建议可填入：{preview}（当前原稿保持不变）";
        AutomationProperties.SetName(PrefillText, $"可选的今日学习预填：{preview}；当前输入的原稿已保留");
    }

    // ------------------------------------------------------------------ 3B: reference selection
    private PracticeCoachReferenceSet practiceReferences = PracticeCoachReferenceSet.Empty;
    private ChatReference? pinnedReference;
    private readonly HashSet<string> suppressedReferenceKeys = new(StringComparer.Ordinal);
    private string suppressionQuestion = "";
    private bool referenceSuppressUntilSend;
    private bool referenceChoicesOpen;
    private ChatReferenceResolution currentResolution = ChatReferenceResolution.None;
    private ChatReference? currentReference;
    private IReadOnlyList<ChatReference> currentSwitchOptions = Array.Empty<ChatReference>();

    internal ChatReference? CurrentReference => currentReference;
    internal PracticeCoachReferenceSet PracticeReferences => practiceReferences;
    internal IReadOnlyList<ChatReference> ReferenceSwitchOptions => currentSwitchOptions;
    internal bool ReferenceBarVisible => ReferenceBar.Visibility == Visibility.Visible;

    /// <summary>Snapshot the practice page's local records before that page is closed.</summary>
    private void CapturePracticeReferenceCandidates()
    {
        var set = PracticeLoop.BuildCoachReference();
        if (set.Entries.Count > 0) practiceReferences = set;
    }

    /// <summary>
    /// The student asked the coach about one practice question or the whole set. This only opens
    /// the existing 学习教练 conversation and pins the reference; nothing is sent automatically.
    /// </summary>
    internal void OnPracticeReferenceRequested(PracticeCoachReference source)
    {
        if (source == null) return;
        CapturePracticeReferenceCandidates();
        if (practiceReferences.Entries.Count == 0)
            practiceReferences = new PracticeCoachReferenceSet { Entries = [source] };
        var fresh = practiceReferences.Entries.FirstOrDefault(e => e.Key == source.Key) ?? source;
        ShowTasks();
        var coach = Options.First(o => o.Code == "coach");
        if (mode != coach)
        {
            mode = coach;
            syncingTeachingStage = true;
            try { CoachMode.IsChecked = true; }
            finally { syncingTeachingStage = false; }
            UpdateComposer();
        }
        pinnedReference = ChatReference.FromPractice(fresh);
        suppressedReferenceKeys.Clear();
        suppressionQuestion = "";
        referenceSuppressUntilSend = false;
        referenceChoicesOpen = false;
        RefreshInput();
        Prompt.Focus();
    }

    /// <summary>Called after the coach entry points changed data (practice handoff).</summary>
    private void RefreshPracticeReferenceCandidates()
    {
        CapturePracticeReferenceCandidates();
    }

    /// <summary>All candidates for the current composer: practice entries and the targeted teaching result.</summary>
    private List<ChatReference> BuildReferenceCandidates(ChatReference? pinned)
    {
        var list = practiceReferences.Entries.Select(ChatReference.FromPractice).ToList();
        var outcome = CurrentOutcomeReference();
        var outcomeReferences = outcome != null ? BuildOutcomeReferenceCandidates(outcome) : new List<ChatReference>();
        // 从成果页显式“带回聊天追问”后工作台已关闭（没有激活课题），此时同一个冻结快照仍要
        // 提供完整来源切换（例如切回已采用的第 2 版），而不只是当初 pin 住的那一项。
        // 账号/快照/课题不一致的 pin 已由 PruneStaleOutcomePin 清掉，这里绝不复用其它课题的快照。
        if (outcome == null && pinned is { Kind: ChatReferenceKind.OutcomeDocument }
            && outcomeReferenceKey == CurrentOutcomeReferenceKey() && outcomeReferenceSnapshot is { } frozen
            && frozen.Round2Id == pinned.SourceId)
            outcomeReferences = BuildOutcomeReferenceCandidates(frozen);
        list.AddRange(outcomeReferences);
        if (pinned is { Kind: ChatReferenceKind.OutcomeDocument } && outcomeReferences.All(c => c.Key != pinned.Key))
            list.Add(pinned);
        var teaching = TeachingReferenceCandidates().ToList();
        var target = teaching.FirstOrDefault(c => c.CurrentSource);
        if (target != null)
        {
            // The targeted result is the one auto-attached; the other results of this
            // conversation stay available as switch alternatives for an explicit version pick.
            list.Add(target);
            list.AddRange(teaching.Where(c => c.Key != target.Key));
        }
        if (pinned is { Kind: ChatReferenceKind.TeachingResult })
            list.AddRange(teaching.Where(c => c.Key != pinned.Key && c.Key != target?.Key));
        return list;
    }

    /// <summary>
    /// 教师追问: only the assistant result explicitly chosen as the directed follow-up target can
    /// be attached automatically, so an older lesson version stays the source even when the
    /// workbench has already produced a newer draft. Other results are offered only as switch
    /// alternatives once such a target is pinned.
    /// </summary>
    private IEnumerable<ChatReference> TeachingReferenceCandidates()
    {
        if (Selected is not { IsConversation: true } entry) yield break;
        var target = SelectedFollowTarget;
        var results = entry.Messages.Where(m => m.Role == "assistant" && m.CanFollowUp &&
            m.ActionCode is "design" or "exercise" or "feedback" or "lesson" or "quiz" or "review" &&
            m.Text.Length > 0).ToList();
        for (var i = results.Count - 1; i >= 0; i--)
        {
            var m = results[i];
            var label = m.ActionLabel.Length > 0 ? m.ActionLabel : "教学";
            var title = $"{label}结果 · {m.Time}";
            var body = ChatReferenceRules.Shorten(m.Text.ReplaceLineEndings("\n"), 1400);
            var text = $"【引用 · {label}结果（{m.Time}） · 来源消息：{m.TurnId}】\n{body}";
            var keywords = new List<string>();
            foreach (var term in (m.SourcePrompt ?? "").Split(
                         [' ', '，', '。', '、', '；', '：', ',', '.', ';', ':', '?', '？', '!', '！', '\n', '\r', '\t'],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                var clean = term.Trim();
                if (clean.Length >= 2 && !keywords.Contains(clean)) keywords.Add(clean);
            }
            if (m.ActionLabel.Length > 0) keywords.Add(m.ActionLabel);
            yield return new ChatReference
            {
                Kind = ChatReferenceKind.TeachingResult,
                Key = $"chat:{m.TurnId}",
                SourceId = m.TurnId,
                SourceLabel = title,
                Title = title,
                Preview = ChatReferenceRules.Shorten((m.SourcePrompt ?? "").Length > 0 ? m.SourcePrompt! : m.Text, 44),
                Text = text,
                Keywords = keywords,
                CurrentSource = ReferenceEquals(target, m),
            };
        }
    }

    private ChatReference? ResolveReferenceForSend(string question)
    {
        if (CurrentQuoteText.Length > 0) return null;
        PruneStaleOutcomePin();
        var candidates = BuildReferenceCandidates(pinnedReference);
        var suppressed = suppressedReferenceKeys.Count > 0 &&
                         (referenceSuppressUntilSend || suppressionQuestion == question);
        var resolution = ChatReferenceRules.Resolve(question, pinnedReference, candidates, suppressed);
        return resolution.Chosen;
    }

    /// <summary>The explicit quote channel text for this turn: manual selection first, then the reference.</summary>
    internal string EffectiveQuoteText =>
        CurrentQuoteText.Length > 0 ? CurrentQuoteText : (ResolveReferenceForSend(Prompt.Text ?? "")?.Text ?? "");

    private void UpdateReferenceUi()
    {
        if (ReferenceBar == null) return;
        PruneStaleOutcomePin();
        var question = Prompt.Text ?? "";
        if (!referenceSuppressUntilSend && suppressionQuestion.Length > 0 && suppressionQuestion != question)
        {
            suppressedReferenceKeys.Clear();
            suppressionQuestion = "";
        }
        var candidates = BuildReferenceCandidates(pinnedReference);
        var manual = CurrentQuoteText.Length > 0;
        ChatReferenceResolution resolution;
        if (manual)
        {
            resolution = ChatReferenceResolution.None;
            referenceChoicesOpen = false;
        }
        else
        {
            var suppressed = suppressedReferenceKeys.Count > 0 &&
                             (referenceSuppressUntilSend || suppressionQuestion == question);
            resolution = ChatReferenceRules.Resolve(question, pinnedReference, candidates, suppressed);
        }
        currentResolution = resolution;
        currentReference = manual ? null : resolution.Chosen;
        currentSwitchOptions = manual || (currentReference == null && !resolution.NeedsChoice)
            ? Array.Empty<ChatReference>()
            : ChatReferenceRules.SwitchOptions(pinnedReference, resolution, candidates);

        var shown = currentReference;
        if (shown == null && !resolution.NeedsChoice)
        {
            ReferenceBar.Visibility = Visibility.Collapsed;
            ReferenceText.Text = "";
            ReferenceDetail.Text = "";
            ReferenceDetail.ToolTip = null;
            SwitchReference.Visibility = Visibility.Collapsed;
            ReferenceChoices.Visibility = Visibility.Collapsed;
            ReferenceChoices.Children.Clear();
            referenceChoicesOpen = false;
            return;
        }

        ReferenceBar.Visibility = Visibility.Visible;
        if (shown != null)
        {
            var manualPin = pinnedReference != null && pinnedReference.Key == shown.Key;
            var prefix = manualPin ? "手动引用" : "本次提问将引用";
            ReferenceText.Text = $"{prefix}：{shown.Title}";
            AutomationProperties.SetName(ReferenceText, $"{prefix}：{shown.Title}；{shown.Preview}");
            ReferenceDetail.Text = ChatReferenceRules.Shorten(shown.Text, 150);
            ReferenceDetail.ToolTip = shown.Text;
            AutomationProperties.SetName(ReferenceDetail, "引用内容：" + ChatReferenceRules.Shorten(shown.Text, 80));
        }
        else
        {
            ReferenceText.Text = resolution.Notice;
            AutomationProperties.SetName(ReferenceText, resolution.Notice);
            ReferenceDetail.Text = "";
            ReferenceDetail.ToolTip = null;
        }

        var options = currentSwitchOptions;
        SwitchReference.Visibility = options.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        var showChoices = (referenceChoicesOpen || resolution.NeedsChoice) && options.Count > 0;
        ReferenceChoices.Visibility = showChoices ? Visibility.Visible : Visibility.Collapsed;
        ReferenceChoices.Children.Clear();
        if (!showChoices) return;
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            var label = (option.Key == shown?.Key ? "✓ " : "") + option.Title;
            var button = new Button
            {
                Content = label,
                Tag = option,
                Style = (Style)FindResource("ChatAction"),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 11.5,
                ToolTip = option.Preview,
            };
            AutomationProperties.SetAutomationId(button, $"ReferenceChoice_{i}");
            AutomationProperties.SetName(button, "引用来源：" + option.Title);
            button.Click += ReferenceChoiceClick;
            ReferenceChoices.Children.Add(button);
        }
    }

    private void SwitchReferenceClick(object sender, RoutedEventArgs e)
    {
        if (currentSwitchOptions.Count <= 1) return;
        referenceChoicesOpen = !referenceChoicesOpen;
        UpdateReferenceUi();
    }

    private void ReferenceChoiceClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChatReference choice }) return;
        pinnedReference = choice;
        suppressedReferenceKeys.Clear();
        suppressionQuestion = "";
        referenceSuppressUntilSend = false;
        referenceChoicesOpen = false;
        RefreshInput();
        Prompt.Focus();
    }

    private void RemoveReferenceClick(object sender, RoutedEventArgs e)
    {
        if (currentReference == null && pinnedReference == null && !currentResolution.NeedsChoice)
        {
            referenceChoicesOpen = false;
            UpdateReferenceUi();
            return;
        }
        var question = Prompt.Text ?? "";
        suppressionQuestion = question;
        var removedOutcome = currentReference?.Kind == ChatReferenceKind.OutcomeDocument ||
                             pinnedReference?.Kind == ChatReferenceKind.OutcomeDocument;
        referenceSuppressUntilSend = removedOutcome || string.IsNullOrWhiteSpace(question);
        suppressedReferenceKeys.Clear();
        if (currentResolution.NeedsChoice)
        {
            foreach (var option in currentResolution.Alternatives) suppressedReferenceKeys.Add(option.Key);
        }
        else if (currentReference != null)
        {
            suppressedReferenceKeys.Add(currentReference.Key);
        }
        if (pinnedReference != null)
        {
            suppressedReferenceKeys.Add(pinnedReference.Key);
            pinnedReference = null;
        }
        referenceChoicesOpen = false;
        UpdateReferenceUi();
        Prompt.Focus();
    }

    /// <summary>Clear only the composer selection state (kept candidates stay for the next question).</summary>
    private void ClearReferenceSelection(bool clearPrefill)
    {
        pinnedReference = null;
        suppressedReferenceKeys.Clear();
        suppressionQuestion = "";
        referenceSuppressUntilSend = false;
        referenceChoicesOpen = false;
        if (clearPrefill) pendingPrefill = "";
    }

    private void ResetChatReferences()
    {
        ClearReferenceSelection(clearPrefill: true);
        practiceReferences = PracticeCoachReferenceSet.Empty;
        outcomeReferenceKey = "";
        outcomeReferenceSnapshot = null;
        currentResolution = ChatReferenceResolution.None;
        currentReference = null;
        currentSwitchOptions = Array.Empty<ChatReference>();
        UpdatePrefillUi();
        UpdateReferenceUi();
    }
}
