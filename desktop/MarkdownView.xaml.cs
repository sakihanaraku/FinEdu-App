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

    private string? lastSignature;
    public bool Progressive { get; set; }
    internal bool RememberRecent { get; set; }
    private readonly List<(string Signature, FlowDocument Document)> recent = new();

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
        DocViewer.PreviewMouseDown += DocumentPointerDown;
        DocViewer.PreviewMouseLeftButtonUp += DocumentPointerUp;
        DocViewer.PreviewGotKeyboardFocus += (_, _) => RestoreSelection();
        DocViewer.PreviewKeyDown += (_, _) => RestoreSelection();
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
    /// Raised with the text a left-button drag over the rendered document ended on, and with an
    /// empty string when a new press starts or the document is replaced, so a host can show or
    /// hide its own actions for the current selection.
    /// </summary>
    public event EventHandler<string>? SelectionSettled;

    private void RaiseSelection(string text) => SelectionSettled?.Invoke(this, text);

    private void DocumentPointerDown(object sender, MouseButtonEventArgs e)
    {
        RestoreSelection();
        // A new press starts a new selection: drop the previous text so a stale action bar
        // never quotes text the reader can no longer see highlighted.
        RaiseSelection("");
    }

    private void DocumentPointerUp(object sender, MouseButtonEventArgs e)
    {
        var text = DocViewer.Visibility == Visibility.Visible && DocViewer.Document != null &&
                   DocViewer.Selection is { } selection
            ? selection.Text
            : "";
        RaiseSelection(text ?? "");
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
        if (d is MarkdownView view) view.RenderContent();
    }

    private void RenderContent()
    {
        var raw = Text ?? "";
        AutomationProperties.SetName(this, raw);

        var fgKey = Foreground is SolidColorBrush scb ? scb.Color.ToString() : "";
        var styleKey = $"{Compact}|{InvertSurface}|{IsError}|{PlainMode}|{FontSize:F1}|{fgKey}";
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
            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.Document = null;
            DocViewer.Visibility = Visibility.Collapsed;
            return;
        }

        if (PlainMode)
        {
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
                DocViewer.Visibility = Visibility.Visible;
                ScrollToHome();
                return;
            }
            _ = RenderArticleAsync(raw, theme, size, styleKey, documentVersion, math);
            return;
        }
        try
        {
            var parsed = MarkdownRenderer.Parse(raw);
            if (ShowInline(parsed, theme, size)) return;

            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.VerticalScrollBarVisibility = Compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            DocViewer.Document = MarkdownRenderer.BuildDocument(parsed, theme, size, Compact);
            DocViewer.Visibility = Visibility.Visible;
        }
        catch
        {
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
            InlineText.Inlines.Clear();
            MarkdownRenderer.PopulateInlines(InlineText.Inlines, paragraph.Inline, theme, size);
            InlineText.Visibility = Visibility.Visible;
            return true;
        }
        return false;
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
        try
        {
            var parsed = await Task.Run(() => MarkdownRenderer.Parse(raw), token);
            if (version != documentVersion) return;
            var flow = MarkdownRenderer.BuildDocument(Array.Empty<Markdig.Syntax.Block>(), theme, size, Compact);
            foreach (var chunk in parsed.Chunk(4))
            {
                var batch = math ? await MarkdownRenderer.PrepareAsync(chunk, theme, size, token)
                    : new LatexRenderer.Batch();
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (version != documentVersion) return;
                var inline = false;
                batch.Apply(() =>
                {
                    inline = Compact && parsed.Count == 1 && ShowInline(parsed, theme, size);
                    if (!inline) MarkdownRenderer.AppendBlocks(flow.Blocks, chunk, theme, size, Compact, 0);
                });
                if (inline) return;
                if (DocViewer.Document == null)
                {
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
                recent.Add((lastSignature, flow));
            }
        }
        catch (Exception) when (version != documentVersion) { }
        catch { ShowPlain(raw, theme, size, styleKey); }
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
