using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableAlign = Markdig.Extensions.Tables.TableColumnAlign;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfList = System.Windows.Documents.List;
using WpfListItem = System.Windows.Documents.ListItem;

namespace FinEduApp;

internal sealed class MarkdownTheme
{
    public required SolidColorBrush Text { get; init; }
    public required SolidColorBrush Muted { get; init; }
    public required SolidColorBrush Accent { get; init; }
    public required SolidColorBrush Line { get; init; }
    public required SolidColorBrush InlineCodeBg { get; init; }
    public required SolidColorBrush InlineCodeFg { get; init; }
    public required SolidColorBrush InlineCodeBorder { get; init; }
    public required SolidColorBrush CodeBlockBg { get; init; }
    public required SolidColorBrush CodeHeaderBg { get; init; }
    public required SolidColorBrush CodeFg { get; init; }
    public required SolidColorBrush QuoteBg { get; init; }
    public required SolidColorBrush QuoteFg { get; init; }
    public required SolidColorBrush TableHeaderBg { get; init; }
    public required SolidColorBrush TableAltRowBg { get; init; }
    public required SolidColorBrush MathBlockBg { get; init; }
    public required SolidColorBrush MathBlockBorder { get; init; }
    public required SolidColorBrush ButtonBg { get; init; }
    public required SolidColorBrush ButtonBorder { get; init; }

    public static readonly MarkdownTheme Light = new()
    {
        Text = Freeze("#172F39"),
        Muted = Freeze("#5B727B"),
        Accent = Freeze("#006C63"),
        Line = Freeze("#DCE5E6"),
        InlineCodeBg = Freeze("#EEF4F4"),
        InlineCodeFg = Freeze("#0D4F49"),
        InlineCodeBorder = Freeze("#D4E1E2"),
        CodeBlockBg = Freeze("#F5F8F8"),
        CodeHeaderBg = Freeze("#EBF1F2"),
        CodeFg = Freeze("#172F39"),
        QuoteBg = Freeze("#F4F9F8"),
        QuoteFg = Freeze("#334E57"),
        TableHeaderBg = Freeze("#EDF5F4"),
        TableAltRowBg = Freeze("#FAFCFC"),
        MathBlockBg = Freeze("#F7FBFA"),
        MathBlockBorder = Freeze("#DCE8E6"),
        ButtonBg = Freeze("#FFFFFF"),
        ButtonBorder = Freeze("#CFDCDD"),
    };

    public static readonly MarkdownTheme Inverted = new()
    {
        Text = Freeze("#FFFFFF"),
        Muted = Freeze("#D8F0EA"),
        Accent = Freeze("#C8F6E8"),
        Line = Freeze("#48968D"),
        InlineCodeBg = Freeze("#29FFFFFF"),
        InlineCodeFg = Freeze("#FFFFFF"),
        InlineCodeBorder = Freeze("#44FFFFFF"),
        CodeBlockBg = Freeze("#22000000"),
        CodeHeaderBg = Freeze("#34000000"),
        CodeFg = Freeze("#F4FBF9"),
        QuoteBg = Freeze("#1CFFFFFF"),
        QuoteFg = Freeze("#EAF7F4"),
        TableHeaderBg = Freeze("#28FFFFFF"),
        TableAltRowBg = Freeze("#12FFFFFF"),
        MathBlockBg = Freeze("#1AFFFFFF"),
        MathBlockBorder = Freeze("#3AFFFFFF"),
        ButtonBg = Freeze("#28FFFFFF"),
        ButtonBorder = Freeze("#48FFFFFF"),
    };

    public static readonly MarkdownTheme Error = new()
    {
        Text = Freeze("#A23B2A"),
        Muted = Freeze("#A25D52"),
        Accent = Freeze("#A23B2A"),
        Line = Freeze("#E7B3AA"),
        InlineCodeBg = Freeze("#FBEAE7"),
        InlineCodeFg = Freeze("#8C2D1E"),
        InlineCodeBorder = Freeze("#E7B3AA"),
        CodeBlockBg = Freeze("#FDF1EF"),
        CodeHeaderBg = Freeze("#F7E2DE"),
        CodeFg = Freeze("#8C2D1E"),
        QuoteBg = Freeze("#FDF1EF"),
        QuoteFg = Freeze("#8C2D1E"),
        TableHeaderBg = Freeze("#F7E2DE"),
        TableAltRowBg = Freeze("#FFF9F8"),
        MathBlockBg = Freeze("#FDF1EF"),
        MathBlockBorder = Freeze("#E7B3AA"),
        ButtonBg = Freeze("#FFFFFF"),
        ButtonBorder = Freeze("#E7B3AA"),
    };

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Converts Markdown + LaTeX text into either a shrink-to-fit inline <see cref="TextBlock"/>
/// (for single-paragraph chat bubbles) or a rich WPF <see cref="FlowDocument"/>.
/// </summary>
internal static class MarkdownRenderer
{
    private static readonly FontFamily BodyFont = new("Microsoft YaHei UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New, Microsoft YaHei UI");

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseMathematics()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    public static MarkdownDocument Parse(string markdown)
    {
        var normalized = LatexPreprocessor.NormalizeMarkdown(markdown);
        return Markdown.Parse(normalized, Pipeline);
    }

    /// <summary>
    /// True when the parsed document is a single plain/inline paragraph with no display-math blocks,
    /// suitable for rendering in a shrink-to-fit chat bubble <see cref="TextBlock"/>.
    /// </summary>
    public static bool IsSingleInlineParagraph(MarkdownDocument doc, out ParagraphBlock? paragraph)
    {
        paragraph = null;
        if (doc.Count != 1 || doc[0] is not ParagraphBlock p || p.Inline == null) return false;
        foreach (var node in p.Inline.Descendants())
        {
            if (node is MathInline m && m.DelimiterCount >= 2) return false;
        }
        paragraph = p;
        return true;
    }

    public static void PopulateInlines(
        InlineCollection target,
        ContainerInline? container,
        MarkdownTheme theme,
        double fontSize)
    {
        target.Clear();
        if (container == null) return;
        AppendInlines(target, container, theme, fontSize);
    }

    public static FlowDocument BuildDocument(
        IEnumerable<MdBlock> doc,
        MarkdownTheme theme,
        double fontSize,
        bool compact,
        SelectionBuildContext? selection = null)
    {
        var flow = new FlowDocument
        {
            FontFamily = BodyFont,
            FontSize = fontSize,
            Foreground = theme.Text,
            PagePadding = new Thickness(0),
            TextAlignment = TextAlignment.Left,
            IsOptimalParagraphEnabled = false,
            IsHyphenationEnabled = false,
        };

        AppendBlocks(flow.Blocks, doc, theme, fontSize, compact, listDepth: 0, selection: selection);

        if (flow.Blocks.FirstBlock is { } first)
            first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
        if (flow.Blocks.LastBlock is { } last)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);

        return flow;
    }

    internal static void AppendBlocks(
        BlockCollection target,
        IEnumerable<MdBlock> container,
        MarkdownTheme theme,
        double fontSize,
        bool compact,
        int listDepth,
        SelectionBuildContext? selection = null,
        string path = "",
        int topLevelIndex = -1)
    {
        var index = 0;
        foreach (var block in container)
        {
            var blockKind = BlockKind(block);
            var blockPath = selection == null ? "" : (path.Length == 0 ? $"{index}:{blockKind}" : $"{path}/{index}:{blockKind}");
            var top = topLevelIndex >= 0 ? topLevelIndex : index;
            var beforeCount = target.Count;
            if (block is ParagraphBlock imageParagraph && TryStandaloneImage(imageParagraph, out var imageAlt))
            {
                blockKind = "image";
                // Answer text is untrusted. A path, file URI, UNC share or mapped drive in
                // Markdown is a placeholder only: never probe, open, decode or fetch it here.
                selection?.SetPendingImage("", imageAlt);
                target.Add(RenderImagePlaceholderBlock(imageAlt, theme, compact));
                selection?.TagAdded(target, beforeCount, blockKind, blockPath, top, block.Span.Start, block.Span.End);
                index++;
                continue;
            }
            switch (block)
            {
                case HeadingBlock heading:
                    target.Add(RenderHeading(heading, theme, fontSize, compact));
                    break;
                case ParagraphBlock paragraph:
                    AppendParagraphOrDisplayMath(target, paragraph, theme, fontSize, compact);
                    break;
                case MathBlock mathBlock:
                    target.Add(RenderMathBlock(ExtractLines(mathBlock), theme, fontSize, compact));
                    break;
                case FencedCodeBlock fenced:
                    target.Add(RenderCodeBlock(ExtractLines(fenced), fenced.Info, theme, compact, selection));
                    break;
                case CodeBlock code:
                    target.Add(RenderCodeBlock(ExtractLines(code), null, theme, compact, selection));
                    break;
                case QuoteBlock quote:
                    target.Add(RenderQuote(quote, theme, fontSize, compact, listDepth, selection, blockPath, top));
                    break;
                case ListBlock list:
                    target.Add(RenderList(list, theme, fontSize, compact, listDepth, selection, blockPath, top));
                    break;
                case MdTable table:
                    target.Add(RenderTable(table, theme, fontSize, compact));
                    break;
                case ThematicBreakBlock:
                    target.Add(RenderRule(theme));
                    break;
                case HtmlBlock html:
                    var rawHtml = ExtractLines(html).Trim();
                    if (rawHtml.Length > 0)
                    {
                        var p = CreateBodyParagraph(theme, fontSize, compact);
                        p.Inlines.Add(new Run(rawHtml));
                        target.Add(p);
                    }
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case ContainerBlock nested:
                    AppendBlocks(target, nested, theme, fontSize, compact, listDepth, selection, blockPath, top);
                    break;
            }
            selection?.TagAdded(target, beforeCount, blockKind, blockPath, top, block.Span.Start, block.Span.End);
            index++;
        }
    }

    private static string BlockKind(MdBlock block) => block switch
    {
        HeadingBlock => "heading",
        ParagraphBlock => "paragraph",
        MathBlock => "math",
        FencedCodeBlock => "code-fence",
        CodeBlock => "code",
        QuoteBlock => "quote",
        ListBlock => "list",
        MdTable => "table",
        ThematicBreakBlock => "rule",
        HtmlBlock => "html",
        _ => "container",
    };

    // Preview must not queue behind Word/PNG pagination on the export dispatcher.
    private static readonly Lazy<Task<System.Windows.Threading.Dispatcher>> Preview =
        new(() => DeliveryBuilder.StartWorker("FinEdu math preview"));

    internal static async Task<LatexRenderer.Batch> PrepareAsync(IEnumerable<MdBlock> blocks,
        MarkdownTheme theme, double size, CancellationToken token)
    {
        var worker = await Preview.Value.ConfigureAwait(false);
        var batch = new LatexRenderer.Batch();
        void Visit(IEnumerable<MdBlock> nodes, double fontSize)
        {
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (node is MathBlock display)
                    batch.Prepare(ExtractLines(display).Trim(), true, fontSize, theme.Text);
                else if (node is ContainerBlock nested)
                    Visit(nested, node is MdTable ? fontSize - 0.5 : fontSize);
                else if (node is LeafBlock { Inline: { } inline })
                {
                    var actual = node is HeadingBlock h ? HeadingSize(h.Level, fontSize) : fontSize;
                    foreach (var math in inline.Descendants().OfType<MathInline>())
                    {
                        token.ThrowIfCancellationRequested();
                        batch.Prepare(math.Content.ToString().Trim(), math.DelimiterCount >= 2, actual, theme.Text);
                    }
                }
            }
        }
        await worker.InvokeAsync(() => Visit(blocks, size),
            System.Windows.Threading.DispatcherPriority.Normal, token).Task.ConfigureAwait(false);
        return batch;
    }

    private static double HeadingSize(int level, double size) =>
        size + (level switch { 1 => 5.5, 2 => 3, 3 => 1, 4 => 0, _ => -0.5 });

    private static Paragraph RenderHeading(HeadingBlock heading, MarkdownTheme theme, double fontSize, bool compact)
    {
        var size = HeadingSize(heading.Level, fontSize);
        var (weight, top, bottom, color) = heading.Level switch
        {
            1 => (FontWeights.Bold, compact ? 10.0 : 14.0, 8.0, theme.Text),
            2 => (FontWeights.Bold, compact ? 9.0 : 12.0, 6.0, theme.Text),
            3 => (FontWeights.SemiBold, compact ? 8.0 : 10.0, 5.0, theme.Accent),
            4 => (FontWeights.SemiBold, 7.0, 4.0, theme.Text),
            _ => (FontWeights.SemiBold, 6.0, 4.0, theme.Muted),
        };

        var p = new Paragraph
        {
            FontSize = size,
            FontWeight = weight,
            Foreground = color,
            LineHeight = size * 1.45,
            LineStackingStrategy = LineStackingStrategy.MaxHeight,
            Margin = new Thickness(0, top, 0, bottom),
        };
        if (heading.Level == 1)
        {
            p.BorderBrush = theme.Line;
            p.BorderThickness = new Thickness(0, 0, 0, 1);
            p.Padding = new Thickness(0, 0, 0, 5);
        }
        if (heading.Inline != null)
            AppendInlines(p.Inlines, heading.Inline, theme, size);
        return p;
    }

    private static void AppendParagraphOrDisplayMath(
        BlockCollection target,
        ParagraphBlock paragraph,
        MarkdownTheme theme,
        double fontSize,
        bool compact)
    {
        if (paragraph.Inline == null) return;

        // If a paragraph consists solely of a single $$...$$ MathInline, render it as a centered block.
        var children = paragraph.Inline.ToList();
        if (children.Count == 1 && children[0] is MathInline solo && solo.DelimiterCount >= 2)
        {
            target.Add(RenderMathBlock(solo.Content.ToString(), theme, fontSize, compact));
            return;
        }

        // Split paragraphs that embed $$...$$ display math inline into cleanly separated blocks.
        if (children.Any(c => c is MathInline m && m.DelimiterCount >= 2))
        {
            Paragraph? current = null;
            foreach (var child in children)
            {
                if (child is MathInline m && m.DelimiterCount >= 2)
                {
                    if (current != null && current.Inlines.Count > 0)
                    {
                        target.Add(current);
                        current = null;
                    }
                    target.Add(RenderMathBlock(m.Content.ToString(), theme, fontSize, compact));
                }
                else
                {
                    current ??= CreateBodyParagraph(theme, fontSize, compact);
                    AppendSingleInline(current.Inlines, child, theme, fontSize);
                }
            }
            if (current != null && current.Inlines.Count > 0)
                target.Add(current);
            return;
        }

        var p = CreateBodyParagraph(theme, fontSize, compact);
        AppendInlines(p.Inlines, paragraph.Inline, theme, fontSize);
        if (p.Inlines.Count > 0) target.Add(p);
    }

    private static Paragraph CreateBodyParagraph(MarkdownTheme theme, double fontSize, bool compact) => new()
    {
        FontSize = fontSize,
        Foreground = theme.Text,
        LineHeight = compact ? 24 : 26,
        LineStackingStrategy = LineStackingStrategy.MaxHeight,
        Margin = new Thickness(0, 0, 0, compact ? 7 : 9),
    };

    // Image MIME is used only after the student explicitly picks a local file in the
    // excerpt editor. Answer Markdown is never resolved to a filesystem path.
    internal static string? LocalImageMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => null,
    };

    private static bool TryStandaloneImage(ParagraphBlock paragraph, out string alt)
    {
        alt = "";
        var children = paragraph.Inline?.ToList() ?? new List<MdInline>();
        var meaningful = children.Where(c => c is not LineBreakInline l || l.IsHard).ToList();
        if (meaningful.Count != 1 || meaningful[0] is not LinkInline { IsImage: true } link) return false;
        alt = ExtractInlinePlainText(link).Trim();
        return true;
    }

    private static BlockUIContainer RenderImagePlaceholderBlock(string alt, MarkdownTheme theme, bool compact)
    {
        var caption = alt.Length > 0 ? $"图片占位：{alt}" : "图片占位";
        var stack = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
        stack.Children.Add(new TextBlock
        {
            Text = caption,
            Foreground = theme.Text,
            FontWeight = FontWeights.SemiBold,
            FontSize = compact ? 12.5 : 13,
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = "未读取本机文件或网络。学生可在摘录预览中主动选择对应本地图片。",
            Foreground = theme.Muted,
            FontSize = compact ? 11 : 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        });
        AutomationProperties.SetName(stack, caption + "，仅占位，未读取文件");
        return new BlockUIContainer(new Border
        {
            Background = theme.QuoteBg,
            BorderBrush = theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Child = stack,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, compact ? 7 : 9),
        });
    }

    private static Section RenderQuote(
        QuoteBlock quote,
        MarkdownTheme theme,
        double fontSize,
        bool compact,
        int listDepth,
        SelectionBuildContext? selection = null,
        string path = "",
        int topLevelIndex = -1)
    {
        var section = new Section
        {
            Background = theme.QuoteBg,
            BorderBrush = theme.Accent,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Foreground = theme.QuoteFg,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 4, 0, compact ? 8 : 10),
        };
        AppendBlocks(section.Blocks, quote, theme, fontSize, compact, listDepth, selection, path, topLevelIndex);
        if (section.Blocks.FirstBlock is { } first)
            first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
        if (section.Blocks.LastBlock is { } last)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        return section;
    }

    private static WpfList RenderList(
        ListBlock listBlock,
        MarkdownTheme theme,
        double fontSize,
        bool compact,
        int depth,
        SelectionBuildContext? selection = null,
        string path = "",
        int topLevelIndex = -1)
    {
        var isTaskList = listBlock.OfType<ListItemBlock>().Any(HasLeadingTaskCheckbox);
        var wpfList = new WpfList
        {
            Margin = new Thickness(0, depth == 0 ? 2 : 3, 0, depth == 0 ? (compact ? 8 : 10) : 3),
            Padding = new Thickness(isTaskList ? 14 : 22, 0, 0, 0),
            MarkerOffset = 6,
            MarkerStyle = isTaskList
                ? TextMarkerStyle.None
                : listBlock.IsOrdered
                    ? TextMarkerStyle.Decimal
                    : depth switch
                    {
                        0 => TextMarkerStyle.Disc,
                        1 => TextMarkerStyle.Circle,
                        _ => TextMarkerStyle.Square,
                    },
        };
        if (listBlock.IsOrdered && int.TryParse(listBlock.OrderedStart, out var start) && start > 0)
            wpfList.StartIndex = start;

        var itemIndex = 0;
        foreach (var itemBlock in listBlock.OfType<ListItemBlock>())
        {
            var li = new WpfListItem { Margin = new Thickness(0, 0, 0, 3) };
            var itemPath = selection == null ? "" : $"{path}/{itemIndex}:list-item";
            AppendBlocks(li.Blocks, itemBlock, theme, fontSize, compact, depth + 1, selection, itemPath, topLevelIndex);
            if (li.Blocks.LastBlock is { } last)
                last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
            wpfList.ListItems.Add(li);
            itemIndex++;
        }

        return wpfList;
    }

    private static bool HasLeadingTaskCheckbox(ListItemBlock item) =>
        item.FirstOrDefault() is ParagraphBlock { Inline.FirstChild: TaskList };

    private static BlockUIContainer RenderMathBlock(
        string rawLatex,
        MarkdownTheme theme,
        double fontSize,
        bool compact)
    {
        var trimmed = rawLatex.Trim();
        UIElement content;
        if (LatexRenderer.TryRender(trimmed, displayMode: true, fontSize, theme.Text, out var formula) && formula != null)
        {
            content = new Image
            {
                Source = formula.Image,
                Width = formula.Width,
                Height = formula.Height,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true,
            };
        }
        else
        {
            content = new TextBlock
            {
                Text = trimmed,
                FontFamily = MonoFont,
                FontSize = fontSize - 1,
                FontStyle = FontStyles.Italic,
                Foreground = theme.Text,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }

        var scroll = CreateHorizontalScroll(content);
        var card = new Border
        {
            Background = theme.MathBlockBg,
            BorderBrush = theme.MathBlockBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, compact ? 8 : 10, 14, compact ? 8 : 10),
            Child = scroll,
            ToolTip = trimmed.Length > 0 ? $"LaTeX：{trimmed}" : null,
        };

        if (trimmed.Length > 0)
        {
            var menu = new ContextMenu();
            var copyItem = new MenuItem { Header = "复制 LaTeX 公式" };
            copyItem.Click += (_, _) => TrySetClipboard(trimmed);
            menu.Items.Add(copyItem);
            card.ContextMenu = menu;
        }

        return new BlockUIContainer(card)
        {
            Margin = new Thickness(0, 4, 0, compact ? 8 : 10),
        };
    }

    private static System.Windows.Documents.Block RenderCodeBlock(
        string code,
        string? info,
        MarkdownTheme theme,
        bool compact,
        SelectionBuildContext? selection = null)
    {
        var language = (info ?? "").Trim();
        var space = language.IndexOf(' ');
        if (space >= 0) language = language[..space];
        var headerLabel = language.Length > 0 ? language : "code";

        // In selectable student answers a code block is a real Paragraph so WPF can select
        // any half-line. The non-selectable renderers keep the original card with copy button.
        if (selection != null)
        {
            var codeParagraph = new Paragraph
            {
                Background = theme.CodeBlockBg,
                Foreground = theme.CodeFg,
                BorderBrush = theme.Line,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 4, 0, compact ? 8 : 10),
                FontFamily = MonoFont,
                FontSize = 13.5,
                LineHeight = 21,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                ToolTip = $"可拖选代码片段 · {headerLabel}",
            };
            var normalized = (code ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0) codeParagraph.Inlines.Add(new LineBreak());
                codeParagraph.Inlines.Add(new Run(lines[i]));
            }
            return codeParagraph;
        }

        var copyBtn = new Button
        {
            Content = "复制",
            FontFamily = BodyFont,
            FontSize = 11.5,
            Padding = new Thickness(9, 2, 9, 2),
            Background = theme.ButtonBg,
            Foreground = theme.Muted,
            BorderBrush = theme.ButtonBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        copyBtn.Click += (_, _) =>
        {
            if (!TrySetClipboard(code)) return;
            copyBtn.Content = "已复制";
            copyBtn.Foreground = theme.Accent;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                copyBtn.Content = "复制";
                copyBtn.Foreground = theme.Muted;
            };
            timer.Start();
        };

        var headerDock = new DockPanel();
        DockPanel.SetDock(copyBtn, Dock.Right);
        headerDock.Children.Add(copyBtn);
        headerDock.Children.Add(new TextBlock
        {
            Text = headerLabel,
            FontFamily = MonoFont,
            FontSize = 12,
            Foreground = theme.Muted,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var header = new Border
        {
            Background = theme.CodeHeaderBg,
            BorderBrush = theme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 5, 10, 5),
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Child = headerDock,
        };

        var codeBox = new TextBox
        {
            Text = code,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = theme.CodeFg,
            FontFamily = MonoFont,
            FontSize = 13.5,
            Padding = new Thickness(12, 10, 12, 10),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var scroll = CreateHorizontalScroll(codeBox);
        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(scroll);

        var card = new Border
        {
            Background = theme.CodeBlockBg,
            BorderBrush = theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = stack,
        };

        return new BlockUIContainer(card)
        {
            Margin = new Thickness(0, 4, 0, compact ? 8 : 10),
        };
    }

    private static BlockUIContainer RenderTable(
        MdTable mdTable,
        MarkdownTheme theme,
        double fontSize,
        bool compact)
    {
        var rows = mdTable.OfType<MdTableRow>().ToList();
        var colCount = Math.Max(
            mdTable.ColumnDefinitions.Count,
            rows.Select(r => r.Count).DefaultIfEmpty(0).Max());
        if (colCount == 0 || rows.Count == 0)
            return new BlockUIContainer(new Border());

        var grid = new Grid();
        for (var c = 0; c < colCount; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (var r = 0; r < rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var dataRowIndex = 0;
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var isHeader = row.IsHeader;
            Brush rowBg = isHeader
                ? theme.TableHeaderBg
                : (dataRowIndex++ % 2 == 1 ? theme.TableAltRowBg : Brushes.Transparent);

            for (var c = 0; c < colCount; c++)
            {
                var align = c < mdTable.ColumnDefinitions.Count
                    ? mdTable.ColumnDefinitions[c].Alignment
                    : null;
                var textAlign = align switch
                {
                    MdTableAlign.Center => TextAlignment.Center,
                    MdTableAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left,
                };

                var tb = new TextBlock
                {
                    FontFamily = BodyFont,
                    FontSize = fontSize - 0.5,
                    FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = theme.Text,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = textAlign,
                    LineHeight = 22,
                    LineStackingStrategy = LineStackingStrategy.MaxHeight,
                    MaxWidth = colCount <= 2 ? 360 : 240,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                if (c < row.Count && row[c] is MdTableCell cell)
                {
                    var firstPara = true;
                    foreach (var cellBlock in cell)
                    {
                        if (cellBlock is ParagraphBlock cp && cp.Inline != null)
                        {
                            if (!firstPara) tb.Inlines.Add(new LineBreak());
                            AppendInlines(tb.Inlines, cp.Inline, theme, fontSize - 0.5);
                            firstPara = false;
                        }
                    }
                }

                var cellBorder = new Border
                {
                    Background = rowBg,
                    BorderBrush = theme.Line,
                    BorderThickness = new Thickness(
                        0,
                        0,
                        c < colCount - 1 ? 1 : 0,
                        r < rows.Count - 1 ? (isHeader ? 1.5 : 1) : 0),
                    Padding = new Thickness(11, isHeader ? 8 : 7, 11, isHeader ? 8 : 7),
                    Child = tb,
                };
                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
        }

        var scroll = CreateHorizontalScroll(grid);
        var card = new Border
        {
            Background = ReferenceEquals(theme, MarkdownTheme.Inverted) ? Brushes.Transparent : Brushes.White,
            BorderBrush = theme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            ClipToBounds = true,
            Child = scroll,
        };

        return new BlockUIContainer(card)
        {
            Margin = new Thickness(0, 4, 0, compact ? 8 : 10),
        };
    }

    private static BlockUIContainer RenderRule(MarkdownTheme theme) => new(new Border
    {
        Height = 1,
        Background = theme.Line,
        Margin = new Thickness(0, 6, 0, 6),
    })
    {
        Margin = new Thickness(0, 4, 0, 8),
    };

    private static void AppendInlines(
        InlineCollection target,
        ContainerInline container,
        MarkdownTheme theme,
        double fontSize)
    {
        foreach (var child in container)
            AppendSingleInline(target, child, theme, fontSize);
    }

    private static void AppendSingleInline(
        InlineCollection target,
        MdInline inline,
        MarkdownTheme theme,
        double fontSize)
    {
        switch (inline)
        {
            case LiteralInline literal:
                target.Add(new Run(literal.Content.ToString()));
                break;

            case LineBreakInline lb:
                target.Add(lb.IsHard ? new LineBreak() : new Run(" "));
                break;

            case EmphasisInline emphasis:
                Span span;
                if (emphasis.DelimiterChar == '~' && emphasis.DelimiterCount == 2)
                {
                    span = new Span();
                    span.TextDecorations.Add(TextDecorations.Strikethrough);
                }
                else if (emphasis.DelimiterCount >= 3)
                {
                    span = new Bold { FontStyle = FontStyles.Italic };
                }
                else if (emphasis.DelimiterCount == 2)
                {
                    span = new Bold();
                }
                else
                {
                    span = new Italic();
                }
                AppendInlines(span.Inlines, emphasis, theme, fontSize);
                target.Add(span);
                break;

            case CodeInline code:
                target.Add(RenderCodeInline(code.Content, theme, fontSize));
                break;

            case MathInline math:
                target.Add(RenderMathInline(math.Content.ToString(), math.DelimiterCount >= 2, theme, fontSize));
                break;

            case TaskList task:
                target.Add(new Run(task.Checked ? "☑ " : "☐ ")
                {
                    Foreground = task.Checked ? theme.Accent : theme.Muted,
                    FontWeight = FontWeights.SemiBold,
                });
                break;

            case LinkInline link:
                if (link.IsImage)
                {
                    // Never fetch remote images automatically (keeps network surface strictly bounded).
                    var alt = ExtractInlinePlainText(link).Trim();
                    target.Add(new Run(alt.Length > 0 ? $"[图片：{alt}]" : "[图片]") { Foreground = theme.Muted });
                }
                else
                {
                    AppendLink(target, link.Url, link, null, theme, fontSize);
                }
                break;

            case AutolinkInline auto:
                AppendLink(target, auto.Url, null, auto.Url, theme, fontSize);
                break;

            case HtmlInline html:
                target.Add(new Run(html.Tag));
                break;

            case HtmlEntityInline entity:
                target.Add(new Run(entity.Transcoded.ToString()));
                break;

            case ContainerInline nested:
                AppendInlines(target, nested, theme, fontSize);
                break;
        }
    }

    private static WpfInline RenderCodeInline(string content, MarkdownTheme theme, double fontSize)
    {
        if (content.Length <= 48 && !content.Contains('\n'))
        {
            var codeSize = Math.Max(11.5, fontSize - 1.5);
            var pill = new Border
            {
                Background = theme.InlineCodeBg,
                BorderBrush = theme.InlineCodeBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(1.5, 0, 1.5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = content,
                    FontFamily = MonoFont,
                    FontSize = codeSize,
                    LineHeight = Math.Ceiling(codeSize * 1.25),
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = theme.InlineCodeFg,
                },
            };
            return new InlineUIContainer(pill)
            {
                BaselineAlignment = BaselineAlignment.Center,
                Tag = new SelectionInlineAtomTag
                {
                    Kind = "inline-code", Content = content, Restorable = CodeAtomMarkdown(content),
                },
            };
        }

        return new Run($" {content} ")
        {
            FontFamily = MonoFont,
            FontSize = Math.Max(11.5, fontSize - 1.5),
            Background = theme.InlineCodeBg,
            Foreground = theme.InlineCodeFg,
            Tag = new SelectionInlineAtomTag
            {
                Kind = "inline-code", Content = content, Restorable = CodeAtomMarkdown(content),
            },
        };
    }

    private static string CodeAtomMarkdown(string content)
    {
        var longest = 0;
        var run = 0;
        foreach (var ch in content)
        {
            if (ch == '`') { run++; longest = Math.Max(longest, run); }
            else run = 0;
        }
        var fence = new string('`', longest + 1);
        var pad = content.StartsWith('`') || content.EndsWith('`') ? " " : "";
        return fence + pad + content + pad + fence;
    }

    private static WpfInline RenderMathInline(string rawLatex, bool display, MarkdownTheme theme, double fontSize)
    {
        var trimmed = rawLatex.Trim();
        var atom = new SelectionInlineAtomTag
        {
            Kind = "math",
            Content = trimmed,
            Display = display,
            Restorable = display ? $"$${trimmed}$$" : $"${trimmed}$",
        };
        if (LatexRenderer.TryRender(trimmed, display, fontSize, theme.Text, out var formula) && formula != null)
        {
            var img = new Image
            {
                Source = formula.Image,
                Width = formula.Width,
                Height = formula.Height,
                Stretch = Stretch.None,
                Margin = new Thickness(1, 0, 1, 0),
                SnapsToDevicePixels = true,
                ToolTip = trimmed.Length > 0 ? $"LaTeX：{trimmed}" : null,
            };
            return new InlineUIContainer(img) { BaselineAlignment = BaselineAlignment.Center, Tag = atom };
        }

        return new Run(trimmed.Length > 0 ? $" {trimmed} " : rawLatex)
        {
            FontFamily = MonoFont,
            FontStyle = FontStyles.Italic,
            FontSize = Math.Max(12, fontSize - 1),
            Background = theme.InlineCodeBg,
            Foreground = theme.InlineCodeFg,
            Tag = atom,
        };
    }

    private static void AppendLink(
        InlineCollection target,
        string? rawUrl,
        ContainerInline? labelContainer,
        string? fallbackText,
        MarkdownTheme theme,
        double fontSize)
    {
        Uri? uri = null;
        var isSafeHttp = !string.IsNullOrWhiteSpace(rawUrl) &&
                         Uri.TryCreate(rawUrl, UriKind.Absolute, out uri) &&
                         (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                          uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

        if (!isSafeHttp || uri == null)
        {
            if (labelContainer != null) AppendInlines(target, labelContainer, theme, fontSize);
            else if (!string.IsNullOrEmpty(fallbackText)) target.Add(new Run(fallbackText));
            return;
        }

        var hyperlink = new Hyperlink
        {
            NavigateUri = uri,
            Foreground = theme.Accent,
            ToolTip = uri.AbsoluteUri,
            Cursor = Cursors.Hand,
        };
        hyperlink.RequestNavigate += (_, e) =>
        {
            e.Handled = true;
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch { }
        };

        if (labelContainer != null) AppendInlines(hyperlink.Inlines, labelContainer, theme, fontSize);
        else hyperlink.Inlines.Add(new Run(fallbackText ?? uri.AbsoluteUri));
        target.Add(hyperlink);
    }

    private static ScrollViewer CreateHorizontalScroll(UIElement child)
    {
        var scroll = new ScrollViewer
        {
            Content = child,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false,
        };
        // Forward vertical mouse wheel events to parent scroll container so nested tables,
        // code blocks, and wide formulas never trap vertical scrolling.
        scroll.PreviewMouseWheel += (sender, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift) return;
            if (sender is not UIElement element) return;
            e.Handled = true;
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender,
            };
            if (VisualTreeHelper.GetParent(element) is UIElement parent)
                parent.RaiseEvent(forwarded);
        };
        return scroll;
    }

    private static string ExtractLines(LeafBlock leaf)
    {
        var sb = new StringBuilder();
        var lines = leaf.Lines;
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(lines.Lines[i].Slice.ToString());
        }
        return sb.ToString();
    }

    private static string ExtractInlinePlainText(ContainerInline container)
    {
        var sb = new StringBuilder();
        foreach (var child in container)
        {
            switch (child)
            {
                case LiteralInline lit: sb.Append(lit.Content.ToString()); break;
                case CodeInline code: sb.Append(code.Content); break;
                case ContainerInline nested: sb.Append(ExtractInlinePlainText(nested)); break;
            }
        }
        return sb.ToString();
    }

    private static bool TrySetClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (COMException)
        {
            return false;
        }
    }
}
