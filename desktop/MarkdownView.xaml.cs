using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FinEduApp;

public partial class MarkdownView : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", OnRenderPropertyChanged));

    public static readonly DependencyProperty CompactProperty = DependencyProperty.Register(
        nameof(Compact), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnRenderPropertyChanged));

    public static readonly DependencyProperty InvertSurfaceProperty = DependencyProperty.Register(
        nameof(InvertSurface), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnRenderPropertyChanged));

    public static readonly DependencyProperty IsErrorProperty = DependencyProperty.Register(
        nameof(IsError), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnRenderPropertyChanged));

    public static readonly DependencyProperty PlainModeProperty = DependencyProperty.Register(
        nameof(PlainMode), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnRenderPropertyChanged));

    // Studio answers must stay text-selectable even for a single short paragraph. The legacy
    // compact TextBlock path is intentionally kept for the main window's streaming animation.
    public static readonly DependencyProperty SelectableProperty = DependencyProperty.Register(
        nameof(Selectable), typeof(bool), typeof(MarkdownView),
        new PropertyMetadata(false, OnRenderPropertyChanged));

    // The user bubble centers its own text inside the bubble. The chat template switches this
    // to Center for role=user; every other surface keeps the default left alignment.
    public static readonly DependencyProperty ContentTextAlignmentProperty = DependencyProperty.Register(
        nameof(ContentTextAlignment), typeof(TextAlignment), typeof(MarkdownView),
        new PropertyMetadata(TextAlignment.Left, OnContentTextAlignmentChanged));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool Compact
    {
        get => (bool)GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public bool InvertSurface
    {
        get => (bool)GetValue(InvertSurfaceProperty);
        set => SetValue(InvertSurfaceProperty, value);
    }

    public bool IsError
    {
        get => (bool)GetValue(IsErrorProperty);
        set => SetValue(IsErrorProperty, value);
    }

    public bool PlainMode
    {
        get => (bool)GetValue(PlainModeProperty);
        set => SetValue(PlainModeProperty, value);
    }

    public bool Selectable
    {
        get => (bool)GetValue(SelectableProperty);
        set => SetValue(SelectableProperty, value);
    }

    public TextAlignment ContentTextAlignment
    {
        get => (TextAlignment)GetValue(ContentTextAlignmentProperty);
        set => SetValue(ContentTextAlignmentProperty, value);
    }

    private string? lastSignature;
    private string selectedText = "";
    private MarkdownSelectionMap? selectionMap;
    private TextSelectionSnapshot? selectedSnapshot;
    private bool selectionByPointer;
    private SelectionBlockInfo? pointerBlock;
    private Point pointerBlockOrigin;
    /// <summary>Raised after the user changes the text selection inside this rendered answer.</summary>
    internal event Action<string>? SelectedTextChanged;
    /// <summary>Raised with the reusable selection snapshot, or null when the selection is cleared/invalidated.</summary>
    internal event Action<TextSelectionSnapshot?>? SelectionSnapshotChanged;
    internal TextSelectionSnapshot? CurrentSelectionSnapshot => selectedSnapshot;
    internal bool SelectionByPointer => selectionByPointer;
    /// <summary>Last non-empty visible text selected by the user (read by the quote/excerpt actions).</summary>
    internal string SelectedText
    {
        get
        {
            // Also read the live WPF selection so accessibility-driven selection (UIA TextPattern)
            // and rapid click-before-dispatcher capture behave exactly like a mouse selection.
            try
            {
                var live = (DocViewer.Selection?.Text ?? "").Replace("\r", "").Trim();
                if (live.Length > 0) return live;
            }
            catch { }
            return selectedText;
        }
    }
    public bool Progressive { get; set; }
    internal bool RememberRecent { get; set; }
    private readonly List<(string Signature, FlowDocument Document, MarkdownSelectionMap Map)> recent = new();

    internal void ClearRecent()
    {
        recent.Clear();
        if (Text.Length > 0) Text = "";
    }
    private CancellationTokenSource? pending;
    private int documentVersion;
    internal bool Rendering { get; private set; }

    // Only the pending/error plain stream is incremental: each newly arrived suffix gets its own
    // run so that earlier text is never rebuilt or re-faded. Rich markdown always goes through the
    // original full render, so cross-chunk emphasis, fences, lists and formulas are parsed exactly
    // as they are for a completed message.
    private const int MaxPlainRuns = 12;
    private string plainStyleKey = "";
    private string plainText = "";

    public MarkdownView()
    {
        InitializeComponent();
        Loaded += (_, _) => RenderContent();
        DocViewer.PreviewMouseDown += (_, _) => { selectionByPointer = true; RestoreSelection(); RaiseSelection(""); };
        DocViewer.PreviewMouseLeftButtonDown += DocViewerBlockMouseDown;
        DocViewer.PreviewMouseLeftButtonUp += DocViewerBlockMouseUp;
        DocViewer.PreviewGotKeyboardFocus += (_, _) => RestoreSelection();
        DocViewer.PreviewKeyDown += (_, _) => { selectionByPointer = false; RestoreSelection(); };
        DocViewer.PreviewMouseUp += (_, _) => Dispatcher.BeginInvoke(new Action(CaptureSelection), System.Windows.Threading.DispatcherPriority.Background);
        DocViewer.PreviewKeyUp += (_, _) => Dispatcher.BeginInvoke(new Action(CaptureSelection), System.Windows.Threading.DispatcherPriority.Background);
        DocViewer.LostKeyboardFocus += (_, _) => Dispatcher.BeginInvoke(new Action(CaptureSelection), System.Windows.Threading.DispatcherPriority.Background);
        Unloaded += (_, _) =>
        {
            if (!Rendering) return;
            lastSignature = null;
            documentVersion++;
            Rendering = false;
            pending?.Cancel();
            RestoreSelection();
        };
    }

    private bool selectionDeferred;

    /// <summary>
    /// Raised with the text a selection ended on, and with an empty string when the selection
    /// collapses or the document is replaced, so a host can show or hide actions for it.
    /// </summary>
    public event EventHandler<string>? SelectionSettled;

    private void RaiseSelection(string text) => SelectionSettled?.Invoke(this, text);
    private void CaptureSelection()
    {
        string live;
        try { live = (DocViewer.Selection?.Text ?? "").Replace("\r", "").Trim(); }
        catch { live = ""; }
        TextSelectionSnapshot? captured = null;
        try
        {
            if (DocViewer.Selection != null && !DocViewer.Selection.IsEmpty)
                captured = MarkdownSelectionCapture.Capture(DocViewer.Document, selectionMap, DocViewer.Selection, live);
        }
        catch { captured = null; }
        var next = captured != null && captured.Text.Length > 0 ? captured.Text : live;
        // Re-selecting the same visible text at a new place (or dragging a different range
        // that happens to have the same text) must refresh the anchor/provenance snapshot.
        if (next.Length == 0)
        {
            if (selectedText.Length == 0 && selectedSnapshot == null) { RaiseSelection(""); return; }
            selectedText = "";
            selectedSnapshot = null;
            SelectedTextChanged?.Invoke("");
            SelectionSnapshotChanged?.Invoke(null);
            RaiseSelection("");
            return;
        }
        var changed = next != selectedText;
        selectedText = next;
        selectedSnapshot = captured ?? new TextSelectionSnapshot { Text = live, RawMarkdown = selectionMap?.RawMarkdown ?? "" };
        if (changed) SelectedTextChanged?.Invoke(next);
        SelectionSnapshotChanged?.Invoke(selectedSnapshot);
        RaiseSelection(next);
    }

    private static SelectionBlockInfo? FindBlockInfo(object original)
    {
        DependencyObject? node = original as DependencyObject;
        while (node != null)
        {
            if (node is FrameworkElement element && element.Tag is SelectionBlockInfo fromElement) return fromElement;
            if (node is FrameworkContentElement content && content.Tag is SelectionBlockInfo fromContent) return fromContent;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void DocViewerBlockMouseDown(object sender, MouseButtonEventArgs e)
    {
        pointerBlock = FindBlockInfo(e.OriginalSource);
        pointerBlockOrigin = e.GetPosition(DocViewer);
    }

    private void DocViewerBlockMouseUp(object sender, MouseButtonEventArgs e)
    {
        var block = pointerBlock;
        pointerBlock = null;
        if (block == null || e.ChangedButton != MouseButton.Left) return;
        if (!ReferenceEquals(block, FindBlockInfo(e.OriginalSource))) return;
        var delta = e.GetPosition(DocViewer) - pointerBlockOrigin;
        if (Math.Abs(delta.X) > 4 || Math.Abs(delta.Y) > 4) return;
        try
        {
            // A plain click on a rendered formula/table card is an explicit request for that
            // indivisible block only. It never reaches surrounding paragraphs.
            selectionByPointer = true;
            DocViewer.Selection.Select(block.Block.ContentStart, block.Block.ContentEnd);
        }
        catch { }
    }

    /// <summary>Clear remembered selection after the rendered content is replaced.</summary>
    internal void ResetSelection()
    {
        var hadText = selectedText.Length > 0;
        var hadSnapshot = selectedSnapshot != null;
        selectedText = "";
        selectedSnapshot = null;
        if (hadText) SelectedTextChanged?.Invoke("");
        if (hadText || hadSnapshot) SelectionSnapshotChanged?.Invoke(null);
        RaiseSelection("");
    }

    /// <summary>
    /// Collapse the live WPF selection and notify listeners. The quote flow uses this when the
    /// transient quote pill is dismissed, so a later re-selection of the same text still fires.
    /// </summary>
    internal void ClearSelection()
    {
        var hadSelection = selectedText.Length > 0 || selectedSnapshot != null;
        var hadLiveSelection = false;
        try
        {
            var selection = DocViewer.Selection;
            if (selection != null && !selection.IsEmpty)
            {
                hadLiveSelection = true;
                var caret = selection.Start;
                selection.Select(caret, caret);
            }
        }
        catch { }
        selectedText = "";
        selectedSnapshot = null;
        RaiseSelection("");
        if (!hadSelection && !hadLiveSelection) return;
        SelectedTextChanged?.Invoke("");
        SelectionSnapshotChanged?.Invoke(null);
    }

    /// <summary>
    /// Best-effort caret anchor for keyboard-driven selections. Pointer selections are positioned
    /// from the recorded release point instead, because this coordinate space is viewer-specific.
    /// </summary>
    internal bool TryGetSelectionAnchor(UIElement relativeTo, out Point anchor)
    {
        anchor = default;
        try
        {
            var selection = DocViewer.Selection;
            if (selection == null || selection.IsEmpty) return false;
            var pointer = selection.End.GetInsertionPosition(LogicalDirection.Backward);
            var rect = pointer?.GetCharacterRect(LogicalDirection.Backward) ?? default;
            if (rect.IsEmpty || double.IsNaN(rect.Left) || double.IsInfinity(rect.Left)) return false;
            var screen = DocViewer.PointToScreen(new Point(rect.Left, rect.Bottom));
            anchor = relativeTo.PointFromScreen(screen);
            return !double.IsNaN(anchor.X) && !double.IsNaN(anchor.Y);
        }
        catch { return false; }
    }

    /// <summary>Visible bounds of the current selection, so floating actions stay off the selected text.</summary>
    internal bool TryGetSelectionBounds(UIElement relativeTo, out Rect bounds)
    {
        bounds = default;
        try
        {
            var selection = DocViewer.Selection;
            if (selection == null || selection.IsEmpty) return false;
            var first = selection.Start.GetInsertionPosition(LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward) ?? default;
            var last = selection.End.GetInsertionPosition(LogicalDirection.Backward)?.GetCharacterRect(LogicalDirection.Backward) ?? default;
            if (first.IsEmpty || last.IsEmpty) return false;
            var a = relativeTo.PointFromScreen(DocViewer.PointToScreen(new Point(first.Left, first.Top)));
            var b = relativeTo.PointFromScreen(DocViewer.PointToScreen(new Point(last.Right, last.Bottom)));
            bounds = new Rect(new Point(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y)), new Point(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
            return !bounds.IsEmpty && !double.IsNaN(bounds.X) && !double.IsNaN(bounds.Y);
        }
        catch { return false; }
    }

    private void RestoreSelection()
    {
        if (!selectionDeferred) return;
        selectionDeferred = false;
        DocViewer.IsSelectionEnabled = true;
    }

    public void ScrollToHome()
    {
        var viewer = FindDescendant<ScrollViewer>(DocViewer);
        viewer?.ScrollToHome();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ForegroundProperty || e.Property == FontSizeProperty)
            RenderContent();
    }

    private static void OnRenderPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MarkdownView view)
        {
            view.ResetSelection();
            view.RenderContent();
        }
    }

    /// <summary>
    /// The alignment is a pure layout hint. It is applied to the content that is already on screen
    /// instead of rebuilding the Markdown, so a bubble that switches alignment never re-parses the
    /// body and never re-lays out an answer the user is selecting at that moment.
    /// </summary>
    private static void OnContentTextAlignmentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MarkdownView view) return;
        view.ApplyTextAlignment(view.DocViewer.Document);
        view.InlineText.TextAlignment = view.ContentTextAlignment;
    }

    private void RenderContent()
    {
        var raw = Text ?? "";
        AutomationProperties.SetName(this, raw);

        var fgKey = Foreground is SolidColorBrush scb ? scb.Color.ToString() : "";
        var styleKey = $"{Compact}|{Selectable}|{InvertSurface}|{IsError}|{PlainMode}|{FontSize:F1}|{fgKey}";
        var signature = $"{styleKey}|{raw}";
        if (signature == lastSignature) return;
        RaiseSelection("");
        pending?.Cancel();
        if (selectionDeferred)
        {
            DocViewer.Document = null;
            RestoreSelection();
        }
        lastSignature = signature;
        documentVersion++;
        Rendering = false;

        var theme = IsError ? MarkdownTheme.Error
            : InvertSurface ? MarkdownTheme.Inverted
            : MarkdownTheme.Light;
        var size = FontSize > 0 ? FontSize : 15.0;

        if (raw.Length == 0)
        {
            ResetPlainStreaming();
            selectionMap = null;
            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.Document = null;
            DocViewer.Visibility = Visibility.Collapsed;
            return;
        }

        if (PlainMode)
        {
            selectionMap = null;
            ShowPlain(raw, theme, size, styleKey);
            return;
        }

        ResetPlainStreaming();
        var math = raw.Contains('$') || raw.Contains(@"\(") || raw.Contains(@"\[");
        if (Progressive && (math || raw.Length >= 480))
        {
            var cached = recent.FindIndex(x => x.Signature == signature);
            if (cached >= 0)
            {
                var hit = recent[cached];
                recent.RemoveAt(cached);
                recent.Add(hit);
                InlineText.Inlines.Clear();
                InlineText.Visibility = Visibility.Collapsed;
                DocViewer.Document = hit.Document;
                ApplyTextAlignment(hit.Document);
                DocViewer.Visibility = Visibility.Visible;
                selectionMap = hit.Map;
                ScrollToHome();
                return;
            }
            _ = RenderArticleAsync(raw, theme, size, styleKey, documentVersion, math);
            return;
        }
        try
        {
            var parsed = MarkdownRenderer.Parse(raw);
            if (!Selectable && ShowInline(parsed, theme, size))
            {
                selectionMap = null;
                return;
            }

            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.VerticalScrollBarVisibility = Compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            var selection = new SelectionBuildContext(LatexPreprocessor.NormalizeMarkdown(raw));
            DocViewer.Document = MarkdownRenderer.BuildDocument(parsed, theme, size, Compact, selection);
            ApplyTextAlignment(DocViewer.Document);
            selectionMap = selection.Map;
            DocViewer.Visibility = Visibility.Visible;
        }
        catch
        {
            selectionMap = null;
            ShowPlain(raw, theme, size, styleKey);
        }
    }

    private bool ShowInline(Markdig.Syntax.MarkdownDocument parsed, MarkdownTheme theme, double size)
    {
        if (Compact && MarkdownRenderer.IsSingleInlineParagraph(parsed, out var paragraph) && paragraph != null)
        {
            DocViewer.Document = null;
            DocViewer.Visibility = Visibility.Collapsed;
            InlineText.FontSize = size;
            InlineText.Foreground = theme.Text;
            InlineText.LineHeight = 24;
            InlineText.TextAlignment = ContentTextAlignment;
            InlineText.Inlines.Clear();
            MarkdownRenderer.PopulateInlines(InlineText.Inlines, paragraph.Inline, theme, size);
            InlineText.Visibility = Visibility.Visible;
            return true;
        }
        return false;
    }

    // Paragraphs, including later batches, inherit alignment from the document.
    private void ApplyTextAlignment(FlowDocument? document)
    {
        if (document != null && document.TextAlignment != ContentTextAlignment)
            document.TextAlignment = ContentTextAlignment;
    }

    // Parse the complete source once so reference links, lists and math keep their context.
    // WPF objects stay on the dispatcher; yield between groups of top-level blocks.
    private async Task RenderArticleAsync(string raw, MarkdownTheme theme, double size, string styleKey, int version, bool math)
    {
        Rendering = true;
        using var source = new CancellationTokenSource();
        pending = source;
        var token = source.Token;
        if (!Compact || InlineText.Visibility != Visibility.Visible || InlineText.Text != raw)
        {
            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
        }
        DocViewer.Document = null;
        DocViewer.Visibility = Visibility.Collapsed;
        selectionMap = null;
        try
        {
            var parsed = await Task.Run(() => MarkdownRenderer.Parse(raw), token);
            if (version != documentVersion) return;
            var selection = new SelectionBuildContext(LatexPreprocessor.NormalizeMarkdown(raw));
            selectionMap = selection.Map;
            var flow = MarkdownRenderer.BuildDocument(Array.Empty<Markdig.Syntax.Block>(), theme, size, Compact, selection);
            foreach (var chunk in parsed.Chunk(4))
            {
                var batch = math ? await MarkdownRenderer.PrepareAsync(chunk, theme, size, token)
                    : new LatexRenderer.Batch();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (version != documentVersion) return;
                var inline = false;
                batch.Apply(() =>
                {
                    inline = !Selectable && Compact && parsed.Count == 1 && ShowInline(parsed, theme, size);
                    if (!inline) MarkdownRenderer.AppendBlocks(flow.Blocks, chunk, theme, size, Compact, 0, selection);
                });
                if (inline)
                {
                    selectionMap = null;
                    return;
                }
                if (DocViewer.Document == null)
                {
                    ApplyTextAlignment(flow);
                    if (flow.Blocks.FirstBlock is { } first)
                        first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
                    InlineText.Visibility = Visibility.Collapsed;
                    InlineText.Inlines.Clear();
                    DocViewer.VerticalScrollBarVisibility = Compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
                    // A live selection creates a WPF TextStore. Each subsequent append can
                    // force a synchronous text-services lock on the UI thread. Attach once
                    // after the last batch, or on the first interaction with the document.
                    if (parsed.Count > chunk.Length && DocViewer.IsSelectionEnabled)
                    {
                        selectionDeferred = true;
                        DocViewer.IsSelectionEnabled = false;
                    }
                    DocViewer.Document = flow;
                    DocViewer.Visibility = Visibility.Visible;
                }
            }
            if (flow.Blocks.LastBlock is { } last)
                last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
            if (RememberRecent && raw.Length <= 50000 && lastSignature != null)
            {
                if (recent.Count == 2) recent.RemoveAt(0);
                recent.Add((lastSignature, flow, selection.Map));
            }
        }
        catch (Exception) when (version != documentVersion) { }
        catch { selectionMap = null; ShowPlain(raw, theme, size, styleKey); }
        finally
        {
            if (pending == source) pending = null;
            if (version == documentVersion)
            {
                Rendering = false;
                RestoreSelection();
            }
        }
    }

    private void ResetPlainStreaming()
    {
        plainStyleKey = "";
        plainText = "";
    }

    private void ShowPlain(string raw, MarkdownTheme theme, double size, string styleKey)
    {
        DocViewer.Document = null;
        DocViewer.Visibility = Visibility.Collapsed;
        InlineText.FontSize = size;
        InlineText.Foreground = IsError ? theme.Text : (Foreground ?? theme.Text);
        InlineText.LineHeight = Compact ? 24 : 26;
        InlineText.TextAlignment = ContentTextAlignment;
        var color = (InlineText.Foreground as SolidColorBrush)?.Color ?? theme.Text.Color;

        var canAppend = plainStyleKey == styleKey && InlineText.Visibility == Visibility.Visible &&
                        raw.Length > plainText.Length && raw.StartsWith(plainText, StringComparison.Ordinal);
        if (canAppend)
        {
            var delta = raw[plainText.Length..];
            // Keep the run list bounded during very long streams: fold the older runs into one
            // resting run, then add only the new suffix with a fade.
            if (InlineText.Inlines.Count >= MaxPlainRuns)
            {
                InlineText.Inlines.Clear();
                InlineText.Inlines.Add(CreatePlainRun(plainText, color, animate: false));
            }
            if (delta.Length > 0) InlineText.Inlines.Add(CreatePlainRun(delta, color, animate: true));
        }
        else
        {
            InlineText.Inlines.Clear();
            plainStyleKey = styleKey;
            plainText = "";
            InlineText.Inlines.Add(CreatePlainRun(raw, color, animate: false));
        }
        plainText = raw;
        InlineText.Visibility = Visibility.Visible;
    }

    private static Run CreatePlainRun(string text, Color color, bool animate)
    {
        var brush = new SolidColorBrush(color);
        var run = new Run(text) { Foreground = brush };
        if (animate && Motion.Enabled && color.A > 0)
        {
            var animation = new ColorAnimation(
                Color.FromArgb(0, color.R, color.G, color.B), color, TimeSpan.FromMilliseconds(Motion.Stream))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            };
            brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
        }
        return run;
    }

    private readonly ReadingWheel readingWheel = new();

    private void DocViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // In compact bubble mode, forward mouse wheel events to the outer ConversationScroll.
        if (!Compact)
        {
            if (DocViewer.Template?.FindName("PART_ContentHost", DocViewer) is ScrollViewer viewer)
                readingWheel.TryScroll(viewer, e);
            return;
        }
        e.Handled = true;
        var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = this,
        };
        if (VisualTreeHelper.GetParent(this) is UIElement parent)
            parent.RaiseEvent(forwarded);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }
}
