using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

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

    public MarkdownView()
    {
        InitializeComponent();
        Loaded += (_, _) => RenderContent();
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
        var signature = $"{Compact}|{InvertSurface}|{IsError}|{PlainMode}|{FontSize:F1}|{fgKey}|{raw}";
        if (signature == lastSignature) return;
        lastSignature = signature;

        var theme = IsError ? MarkdownTheme.Error
            : InvertSurface ? MarkdownTheme.Inverted
            : MarkdownTheme.Light;
        var size = FontSize > 0 ? FontSize : 15.0;

        if (raw.Length == 0)
        {
            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.Document = null;
            DocViewer.Visibility = Visibility.Collapsed;
            return;
        }

        if (PlainMode)
        {
            ShowPlain(raw, theme, size);
            return;
        }

        try
        {
            var parsed = MarkdownRenderer.Parse(raw);
            if (Compact && MarkdownRenderer.IsSingleInlineParagraph(parsed, out var paragraph) && paragraph != null)
            {
                DocViewer.Document = null;
                DocViewer.Visibility = Visibility.Collapsed;
                InlineText.FontSize = size;
                InlineText.Foreground = theme.Text;
                InlineText.LineHeight = 24;
                MarkdownRenderer.PopulateInlines(InlineText.Inlines, paragraph.Inline, theme, size);
                InlineText.Visibility = Visibility.Visible;
                return;
            }

            InlineText.Inlines.Clear();
            InlineText.Visibility = Visibility.Collapsed;
            DocViewer.VerticalScrollBarVisibility = Compact ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            DocViewer.Document = MarkdownRenderer.BuildDocument(parsed, theme, size, Compact);
            DocViewer.Visibility = Visibility.Visible;
        }
        catch
        {
            ShowPlain(raw, theme, size);
        }
    }

    private void ShowPlain(string raw, MarkdownTheme theme, double size)
    {
        DocViewer.Document = null;
        DocViewer.Visibility = Visibility.Collapsed;
        InlineText.Inlines.Clear();
        InlineText.FontSize = size;
        InlineText.Foreground = IsError ? theme.Text : (Foreground ?? theme.Text);
        InlineText.LineHeight = Compact ? 24 : 26;
        InlineText.Inlines.Add(new Run(raw));
        InlineText.Visibility = Visibility.Visible;
    }

    private void DocViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // In compact bubble mode, forward mouse wheel events to the outer ConversationScroll.
        if (!Compact) return;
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
