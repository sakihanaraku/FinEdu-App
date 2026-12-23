using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

/// <summary>
/// Exact text selection inside rendered assistant bubbles, a transient action pill, and one
/// replaceable pending quote inline at the start of the existing composer. No second window or UI stack.
/// The notebook excerpt flow reuses this selection API through
/// <see cref="CurrentSelectionSnapshot"/>, <see cref="CurrentSelectionFragments"/> and
/// <see cref="SelectionSnapshotChanged"/>.
/// </summary>
public partial class MainWindow
{
    private const int QuoteMaxLength = 2000;

    private sealed record PendingQuote(TextSelectionSnapshot Snapshot, string Text);

    private PendingQuote? pendingQuote;
    private MarkdownView? activeSelectionView;
    private string? activeWorkbenchStageLabel;
    private TextSelectionSnapshot? activeSelectionSnapshot;
    private MarkdownView? quoteReleaseView;
    private Point quoteReleasePointInView;
    private Point quoteReleasePoint;
    private bool hasQuoteReleasePoint;
    private bool settlingQuoteLayout;
    private long quoteIgnoreScrollUntil;
    private readonly HashSet<MarkdownView> observedSelectionViews = new();

    /// <summary>Raised whenever the reusable selection snapshot changes (null when collapsed).</summary>
    internal event Action<TextSelectionSnapshot?>? SelectionSnapshotChanged;
    internal TextSelectionSnapshot? CurrentSelectionSnapshot => activeSelectionSnapshot;
    internal IReadOnlyList<TextSelectionFragment> CurrentSelectionFragments =>
        activeSelectionSnapshot?.Fragments ?? Array.Empty<TextSelectionFragment>();
    internal string CurrentQuoteText => pendingQuote?.Text ?? "";
    internal bool IsSelectionToolbarVisible => SelectionToolbar.Visibility == Visibility.Visible;

    private void InitializeQuoteWorkflow()
    {
        PreviewMouseDown += QuotePreviewMouseDown;
        PreviewMouseUp += QuotePreviewMouseUp;
        PreviewMouseWheel += QuotePreviewMouseWheel;
        PreviewKeyDown += QuotePreviewKeyDown;
        TaskArea.SizeChanged += (_, _) =>
        {
            if (IsSelectionToolbarVisible) PositionSelectionToolbar();
        };
        TaskArea.IsVisibleChanged += (_, _) =>
        {
            if (!TaskArea.IsVisible && IsSelectionToolbarVisible && activeWorkbenchStageLabel == null) DismissSelection();
        };
        TeachingDesk.IsVisibleChanged += (_, _) =>
        {
            if (!TeachingDesk.IsVisible && IsSelectionToolbarVisible && activeWorkbenchStageLabel != null) DismissSelection();
        };
        TeachingDesk.SizeChanged += (_, _) =>
        {
            if (IsSelectionToolbarVisible && activeWorkbenchStageLabel != null) PositionSelectionToolbar();
        };
    }

    /// <summary>
    /// Drag-selecting text on the teacher stage workbench previews reuses the exact same
    /// floating SelectionToolbar and "添加到对话" quote flow as 备课讨论.
    /// </summary>
    private void OnTeachingPreviewSelectionChanged(MarkdownView view, string stageLabel, TextSelectionSnapshot? snapshot)
    {
        if (snapshot == null || snapshot.Text.Length == 0)
        {
            if (ReferenceEquals(activeSelectionView, view))
            {
                DismissSelection(clearLiveSelection: false, notify: false);
                activeWorkbenchStageLabel = null;
            }
            return;
        }
        if (!TeachingDesk.IsVisible || !teacher || service.Offline) return;

        snapshot.SourceConversationId = "";
        snapshot.SourceRole = "assistant";
        snapshot.SourceTurnId = "";
        snapshot.SourceActionCode = "";
        snapshot.SourceActionLabel = stageLabel;
        snapshot.SourceTurnOrdinal = 0;
        snapshot.SourceMessageIndex = -1;
        snapshot.ReplyToTurnId = "";
        snapshot.IsFollowUp = false;

        activeSelectionView = view;
        activeWorkbenchStageLabel = stageLabel;
        activeSelectionSnapshot = snapshot;
        quoteIgnoreScrollUntil = 0;
        HideQuoteNotice();
        ShowSelectionToolbar();
        SelectionSnapshotChanged?.Invoke(snapshot);
    }

    /// <summary>
    /// Both roles render assistant answers/exercises/feedback with the same MarkdownView. Attach
    /// once per view; the handler re-checks the current message and selected conversation.
    /// </summary>
    private void BodyLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not MarkdownView view || !observedSelectionViews.Add(view)) return;
        view.SelectionSnapshotChanged += snapshot => OnBodySelectionSnapshotChanged(view, snapshot);
    }

    private void OnBodySelectionSnapshotChanged(MarkdownView view, TextSelectionSnapshot? snapshot)
    {
        if (snapshot == null || snapshot.Text.Length == 0)
        {
            if (ReferenceEquals(activeSelectionView, view))
                DismissSelection(clearLiveSelection: false, notify: false);
            return;
        }

        if (Selected is not { } entry || view.DataContext is not ChatMessage message ||
            !message.CanSelectBody || !entry.Messages.Contains(message))
        {
            if (ReferenceEquals(activeSelectionView, view))
                DismissSelection(clearLiveSelection: false, notify: false);
            return;
        }

        var index = entry.Messages.IndexOf(message);
        if (index < 0)
        {
            if (ReferenceEquals(activeSelectionView, view))
                DismissSelection(clearLiveSelection: false, notify: false);
            return;
        }

        snapshot.SourceConversationId = entry.ConversationId;
        snapshot.SourceRole = message.Role;
        snapshot.SourceTurnId = message.TurnId;
        snapshot.SourceActionCode = message.ActionCode;
        snapshot.SourceActionLabel = ChatSavedActionLabel(message.ActionCode, entry.Owner ?? "", message.ActionLabel);
        snapshot.SourceTurnOrdinal = QuoteTurnOrdinal(entry.Messages, index);
        snapshot.SourceMessageIndex = index;
        snapshot.ReplyToTurnId = message.ReplyToTurnId;
        snapshot.IsFollowUp = message.ReplyToTurnId.Length > 0 || message.FollowMark.Length > 0;

        activeSelectionView = view;
        activeWorkbenchStageLabel = null;
        activeSelectionSnapshot = snapshot;
        quoteIgnoreScrollUntil = 0;
        if (hasQuoteReleasePoint)
        {
            try
            {
                quoteReleasePointInView = SelectionToolbarLayer.TranslatePoint(quoteReleasePoint, view);
                quoteReleaseView = view;
            }
            catch { quoteReleaseView = null; }
        }
        HideQuoteNotice();
        ShowSelectionToolbar();
        SelectionSnapshotChanged?.Invoke(snapshot);
    }

    private static int QuoteTurnOrdinal(IList<ChatMessage> messages, int index)
    {
        var ordinal = 0;
        for (var i = 0; i <= index && i < messages.Count; i++)
            if (messages[i].Role == "user") ordinal++;
        return Math.Max(1, ordinal);
    }

    private void QuotePreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        quoteReleasePoint = e.GetPosition(SelectionToolbarLayer);
        hasQuoteReleasePoint = true;
    }

    private void QuotePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsSelectionToolbarVisible) return;
        var source = e.OriginalSource as DependencyObject;
        if (IsWithin(source, SelectionToolbar)) return;
        if (activeSelectionView != null && activeSelectionView.IsMouseOver) return;
        DismissSelection();
    }

    private void QuotePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsSelectionToolbarVisible) return;
        if (IsWithin(e.OriginalSource as DependencyObject, SelectionToolbar)) return;
        DismissSelection();
    }

    /// <summary>Esc dismisses the transient selection pill regardless of which bubble or menu has focus.</summary>
    private void QuotePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && TryCancelExcerptEditorForEscape())
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape || !IsSelectionToolbarVisible) return;
        e.Handled = DismissSelectionForEscape();
    }

    private static bool IsWithin(DependencyObject? source, DependencyObject ancestor)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, ancestor)) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void ShowSelectionToolbar()
    {
        var wasVisible = SelectionToolbar.Visibility == Visibility.Visible;
        ConfigureExcerptToolbarAction();
        SelectionToolbar.Visibility = Visibility.Visible;
        PositionSelectionToolbar();
        if (wasVisible) return;
        SelectionToolbar.BeginAnimation(OpacityProperty, null);
        if (SelectionToolbar.RenderTransform is TranslateTransform { IsFrozen: false } offset)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
        }
        Motion.Enter(SelectionToolbar, 4, Motion.Feedback);
    }

    private void PositionSelectionToolbar()
    {
        if (activeSelectionSnapshot == null || SelectionToolbar.Visibility != Visibility.Visible) return;
        var layerWidth = SelectionToolbarLayer.ActualWidth;
        var layerHeight = SelectionToolbarLayer.ActualHeight;
        if (layerWidth < 1 || layerHeight < 1) return;

        SelectionToolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = Math.Max(1, SelectionToolbar.DesiredSize.Width);
        var height = Math.Max(1, SelectionToolbar.DesiredSize.Height);
        const double pad = 6, gap = 8;
        if (activeSelectionView != null && activeSelectionView.TryGetSelectionBounds(SelectionToolbarLayer, out var selectionBounds))
        {
            // Keep the floating bar outside the selected text, preferring the space above it.
            var bx = selectionBounds.Left + (selectionBounds.Width - width) / 2;
            var by = selectionBounds.Top - height - gap;
            if (by < pad) by = selectionBounds.Bottom + gap;
            Canvas.SetLeft(SelectionToolbar, Math.Clamp(bx, pad, Math.Max(pad, layerWidth - width - pad)));
            Canvas.SetTop(SelectionToolbar, Math.Clamp(by, pad, Math.Max(pad, layerHeight - height - pad)));
            return;
        }
        if (!TryGetSelectionAnchor(out var anchor))
            anchor = new Point(layerWidth / 2, layerHeight * 0.35);

        var x = anchor.X - width / 2;
        var y = anchor.Y - height - gap;
        if (y < pad) y = anchor.Y + 16;
        x = Math.Clamp(x, pad, Math.Max(pad, layerWidth - width - pad));
        y = Math.Clamp(y, pad, Math.Max(pad, layerHeight - height - pad));
        Canvas.SetLeft(SelectionToolbar, x);
        Canvas.SetTop(SelectionToolbar, y);
    }

    private bool TryGetSelectionAnchor(out Point anchor)
    {
        anchor = default;
        var view = activeSelectionView;
        if (view == null) return false;
        if (view.SelectionByPointer && ReferenceEquals(quoteReleaseView, view))
        {
            try
            {
                anchor = view.TranslatePoint(quoteReleasePointInView, SelectionToolbarLayer);
                return true;
            }
            catch { }
        }
        if (view.TryGetSelectionAnchor(SelectionToolbarLayer, out anchor))
        {
            if (anchor.X >= -2 && anchor.Y >= -2 && anchor.X <= SelectionToolbarLayer.ActualWidth + 2 &&
                anchor.Y <= SelectionToolbarLayer.ActualHeight + 2) return true;
        }
        if (quoteReleaseView != null)
        {
            try
            {
                anchor = quoteReleaseView.TranslatePoint(quoteReleasePointInView, SelectionToolbarLayer);
                return true;
            }
            catch { }
        }
        return false;
    }

    private void DismissSelection(bool clearLiveSelection = true, bool notify = true)
    {
        var view = activeSelectionView;
        var hadSelection = view != null || activeSelectionSnapshot != null || IsSelectionToolbarVisible;
        activeSelectionView = null;
        activeWorkbenchStageLabel = null;
        activeSelectionSnapshot = null;
        if (SelectionToolbar.Visibility == Visibility.Visible)
        {
            SelectionToolbar.BeginAnimation(OpacityProperty, null);
            if (SelectionToolbar.RenderTransform is TranslateTransform { IsFrozen: false } offset)
            {
                offset.BeginAnimation(TranslateTransform.YProperty, null);
                offset.Y = 0;
            }
            SelectionToolbar.Visibility = Visibility.Collapsed;
        }
        if (clearLiveSelection && view != null) view.ClearSelection();
        if (hadSelection && notify) SelectionSnapshotChanged?.Invoke(null);
    }

    private bool DismissSelectionForEscape()
    {
        if (!IsSelectionToolbarVisible && activeSelectionSnapshot == null) return false;
        DismissSelection();
        return true;
    }

    private void AddSelectionQuoteClick(object sender, RoutedEventArgs e)
    {
        if (activeSelectionSnapshot is not { } snapshot || snapshot.Text.Length == 0) return;
        // The quote token and notice resize the transcript viewport; the resulting layout/scroll events
        // must not be mistaken for the reader scrolling away while this toolbar click is handled.
        quoteIgnoreScrollUntil = Environment.TickCount64 + 600;
        if (activeWorkbenchStageLabel != null)
        {
            if (snapshot.Text.Length > QuoteMaxLength)
            {
                var warning = $"选中文本 {snapshot.Text.Length} 字，超过单条引用上限 {QuoteMaxLength} 字，未添加。请缩短选区后重试。";
                TeachingDesk.ShowStatus(warning, true);
                return;
            }
            var text = snapshot.Text;
            DismissSelection(clearLiveSelection: true, notify: true);
            ShowTasks();
            pendingQuote = new PendingQuote(snapshot, text);
            UpdateQuoteUi();
            HideQuoteNotice();
            RefreshInput();
            Prompt.Focus();
            return;
        }
        if (Selected is not { } entry || snapshot.SourceConversationId != entry.ConversationId)
        {
            DismissSelection();
            return;
        }
        if (snapshot.Text.Length > QuoteMaxLength)
        {
            ShowQuoteNotice($"选中文本 {snapshot.Text.Length} 字，超过单条引用上限 {QuoteMaxLength} 字，未添加。请缩短选区后重试。");
            QueueSelectionToolbarReposition();
            return;
        }
        pendingQuote = new PendingQuote(snapshot, snapshot.Text);
        UpdateQuoteUi();
        HideQuoteNotice();
        RefreshInput();
        QueueSelectionToolbarReposition();
    }

    private void ClearQuoteClick(object sender, RoutedEventArgs e)
    {
        ClearPendingQuote();
        RefreshInput();
        Prompt.Focus();
    }

    private void QueueSelectionToolbarReposition()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsSelectionToolbarVisible) PositionSelectionToolbar();
        }), DispatcherPriority.Loaded);
    }

    private void ClearPendingQuote()
    {
        var hadBar = QuoteBar.Visibility == Visibility.Visible || QuotePreview.Text.Length > 0;
        pendingQuote = null;
        if (hadBar)
        {
            RunQuoteLayoutChange(() =>
            {
                QuoteBar.Visibility = Visibility.Collapsed;
                QuotePreview.Text = "";
                QuotePreview.ToolTip = null;
                AutomationProperties.SetName(QuotePreview, "");
            });
        }
        HideQuoteNotice();
    }

    /// <summary>
    /// A failed send must not lose the quote. The user message keeps its Quote for the failed
    /// bubble/history, and the single composer card is restored as long as the same conversation
    /// is still open and no newer quote replaced it. A draft typed while the failure is being
    /// reported is independent from the quote and must be kept as-is.
    /// </summary>
    private void RestorePendingQuoteAfterFailure(PendingQuote? quote, Entry entry)
    {
        if (quote == null || pendingQuote != null || !AccountCurrent || Selected != entry ||
            entry.Owner != activeAccount || entry.Dropped) return;
        pendingQuote = quote;
        quoteIgnoreScrollUntil = Environment.TickCount64 + 400;
        UpdateQuoteUi();
        HideQuoteNotice();
        RefreshInput();
    }

    private void UpdateQuoteUi()
    {
        var quote = pendingQuote;
        var text = quote?.Text ?? "";
        var excerpt = text.Length == 0 ? "" : System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        if (QuoteBar.Visibility == (quote == null ? Visibility.Collapsed : Visibility.Visible) &&
            QuotePreview.Text == excerpt && (quote == null || (QuotePreview.ToolTip as string) == text)) return;
        RunQuoteLayoutChange(() =>
        {
            QuoteBar.Visibility = quote == null ? Visibility.Collapsed : Visibility.Visible;
            QuotePreview.Text = excerpt;
            QuotePreview.ToolTip = quote == null ? null : text;
            AutomationProperties.SetName(QuotePreview, quote == null ? "" : "已引用：" + text);
        });
    }

    private void ShowQuoteNotice(string message)
    {
        RunQuoteLayoutChange(() =>
        {
            QuoteNotice.Text = message;
            QuoteNotice.Visibility = Visibility.Visible;
        });
    }

    private void HideQuoteNotice()
    {
        if (QuoteNotice.Visibility != Visibility.Visible && QuoteNotice.Text.Length == 0) return;
        RunQuoteLayoutChange(() =>
        {
            QuoteNotice.Text = "";
            QuoteNotice.Visibility = Visibility.Collapsed;
        });
    }

    /// <summary>
    /// Layout changes in the composer alter the conversation viewport. Mark them so the scroll
    /// handler can tell a real reader scroll from the viewport resizing after the quote chip opens.
    /// </summary>
    private void RunQuoteLayoutChange(Action change)
    {
        var previous = settlingQuoteLayout;
        settlingQuoteLayout = true;
        try
        {
            change();
            if (IsLoaded) TaskArea.UpdateLayout();
        }
        catch { }
        finally { settlingQuoteLayout = previous; }
    }
}
