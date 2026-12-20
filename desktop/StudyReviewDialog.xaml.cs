using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>
/// 学习提醒弹窗：展示本机学习档案里的周报摘要或错题复习提醒。
/// 归档周报按 Markdown 渲染；本机摘要与错题列表按结构化版式排版。
/// 只读展示，「去讨论」只是把问题填回主窗口，不会自动发送。
/// </summary>
public partial class StudyReviewDialog : Window
{
    private bool? choice;

    internal StudyReviewDialog(Window owner, string title, string note, string text,
        string accept, string decline, string? tag = null, string? glyph = null)
    {
        InitializeComponent();
        Owner = owner;
        Title = title;
        AutomationProperties.SetName(this, title);
        TitleText.Text = title;
        HeadingText.Text = title;
        NoteText.Text = note;
        AcceptButton.Content = accept;
        DeclineButton.Content = decline;
        AutomationProperties.SetName(AcceptButton, accept);
        AutomationProperties.SetName(DeclineButton, decline);
        TagText.Text = tag ?? "";
        TagBorder.Visibility = string.IsNullOrWhiteSpace(tag) ? Visibility.Collapsed : Visibility.Visible;
        if (!string.IsNullOrWhiteSpace(glyph)) BadgeGlyph.Text = glyph;
        FooterHint.Text = "提醒只在本机触发；退出应用后，下次登录会补发。";
        // Never grow past the owner: the dialog is read next to the chat it was opened from.
        var ownerWidth = owner.ActualWidth > 0 ? owner.ActualWidth : 760;
        var ownerHeight = owner.ActualHeight > 0 ? owner.ActualHeight : 620;
        Width = Math.Min(760, Math.Max(460, ownerWidth - 80));
        Height = Math.Min(620, Math.Max(400, ownerHeight - 90));
        Render(text);
        Motion.RevealWindow(this);
    }

    /// <summary>Shows the dialog. Returns true for "accept" (go discuss), false for "read", null when dismissed.</summary>
    internal static bool? Ask(Window owner, string title, string note, string text, string accept, string decline,
        string? tag = null, string? glyph = null)
    {
        var dialog = new StudyReviewDialog(owner, title, note, text, accept, decline, tag, glyph);
        dialog.ShowDialog();
        return dialog.choice;
    }

    private void Render(string? text)
    {
        var raw = (text ?? "").Trim();
        if (raw.Length == 0)
        {
            PlainBody.Children.Add(BuildParagraph("暂时没有可回顾的内容。"));
            PlainScroll.Visibility = Visibility.Visible;
            return;
        }
        if (LooksLikeMarkdown(raw))
        {
            MarkdownBody.Text = raw;
            MarkdownBody.Visibility = Visibility.Visible;
            return;
        }
        BuildPlain(raw);
        PlainScroll.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Archived weekly reports are Markdown; the local summary and the mistake list are plain text.
    /// Only real Markdown markers switch the renderer, so "#12 · topic" stays a plain heading.
    /// </summary>
    private static bool LooksLikeMarkdown(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimStart();
            if (line.StartsWith("# ", StringComparison.Ordinal) ||
                line.StartsWith("## ", StringComparison.Ordinal) ||
                line.StartsWith("- ", StringComparison.Ordinal) ||
                line.StartsWith("* ", StringComparison.Ordinal) ||
                line.StartsWith("> ", StringComparison.Ordinal) ||
                line.StartsWith("| ", StringComparison.Ordinal) ||
                line.StartsWith("```", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void BuildPlain(string raw)
    {
        PlainBody.Children.Clear();
        var chunks = raw.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.None)
            .Select(block => block.Replace("\r", "").Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray())
            .Where(lines => lines.Length > 0)
            .ToArray();
        for (int index = 0; index < chunks.Length; index++)
        {
            var lines = chunks[index];
            if (lines[0].StartsWith("#", StringComparison.Ordinal))
            {
                // A mistake entry keeps its question with it: fold the next block in when that
                // block is plain text rather than a new entry or a fact list.
                var entry = new List<string>(lines);
                if (index + 1 < chunks.Length)
                {
                    var next = chunks[index + 1];
                    if (!next[0].StartsWith("#", StringComparison.Ordinal) && !next.Any(line => line.Contains('：')))
                    {
                        entry.AddRange(next);
                        index++;
                    }
                }
                PlainBody.Children.Add(BuildEntry(entry.ToArray()));
                continue;
            }
            if (lines.Any(line => line.Contains('：')))
            {
                PlainBody.Children.Add(BuildFacts(lines));
                continue;
            }
            if (lines.Length == 1)
            {
                var single = lines[0];
                var sentence = single.EndsWith("。", StringComparison.Ordinal) ||
                               single.EndsWith("！", StringComparison.Ordinal) ||
                               single.EndsWith("？", StringComparison.Ordinal);
                if (!sentence)
                {
                    PlainBody.Children.Add(BuildHeading(single));
                    continue;
                }
                PlainBody.Children.Add(index == chunks.Length - 1 ? BuildHint(single) : BuildLead(single));
                continue;
            }
            PlainBody.Children.Add(BuildParagraph(string.Join("\n", lines)));
        }
    }

    private FrameworkElement BuildHeading(string text) => new TextBlock
    {
        Text = text,
        FontSize = 15.5,
        FontWeight = FontWeights.SemiBold,
        Foreground = InkBrush,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 10),
    };

    private FrameworkElement BuildLead(string text) => new TextBlock
    {
        Text = text,
        FontSize = 13.5,
        Foreground = MutedBrush,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 21,
        Margin = new Thickness(0, 0, 0, 8),
    };

    private FrameworkElement BuildParagraph(string text) => new TextBlock
    {
        Text = text,
        FontSize = 13.5,
        Foreground = InkBrush,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 21,
        Margin = new Thickness(0, 0, 0, 8),
    };

    private FrameworkElement BuildHint(string text) => new Border
    {
        Background = new SolidColorBrush(Color.FromRgb(0xED, 0xF6, 0xF4)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0xCD, 0xEB, 0xE3)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 11, 14, 11),
        Margin = new Thickness(0, 4, 0, 2),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 13,
            Foreground = InkBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
        },
    };

    /// <summary>Label/value rows for the local weekly summary (任务完成 / 本周错题 / …).</summary>
    private FrameworkElement BuildFacts(string[] lines)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var at = line.IndexOf('：');
            if (at > 0 && at <= 12)
            {
                var label = new TextBlock
                {
                    Text = line[..at],
                    Foreground = MutedBrush,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 14, 0),
                };
                var value = new TextBlock
                {
                    Text = line[(at + 1)..].Trim(),
                    Foreground = InkBrush,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(label, 0);
                Grid.SetColumn(value, 1);
                row.Children.Add(label);
                row.Children.Add(value);
            }
            else
            {
                var text = new TextBlock
                {
                    Text = line,
                    Foreground = MutedBrush,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                };
                Grid.SetColumn(text, 0);
                Grid.SetColumnSpan(text, 2);
                row.Children.Add(text);
            }
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(row, index);
            grid.Children.Add(row);
        }
        return grid;
    }

    /// <summary>One due mistake: "#12 · 二次函数 · 2026-12-20" plus the question.</summary>
    private FrameworkElement BuildEntry(string[] lines)
    {
        var content = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        content.Children.Add(new TextBlock
        {
            Text = lines[0].TrimStart('#').Trim(),
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = InkBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        for (int index = 1; index < lines.Length; index++)
            content.Children.Add(new TextBlock
            {
                Text = lines[index],
                FontSize = 13.5,
                Foreground = InkBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 21,
                Margin = new Thickness(0, 4, 0, 0),
            });
        var accent = new Border
        {
            Width = 3,
            Background = new SolidColorBrush(Color.FromRgb(0x9F, 0xD9, 0xCC)),
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 2, 0, 2),
        };
        DockPanel.SetDock(accent, Dock.Left);
        var dock = new DockPanel();
        dock.Children.Add(accent);
        dock.Children.Add(content);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xFA, 0xF8)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Child = dock,
        };
    }

    private Brush InkBrush => (Brush)FindResource("Ink");

    private Brush MutedBrush => (Brush)FindResource("Muted");

    private void AcceptClick(object sender, RoutedEventArgs e)
    {
        choice = true;
        Close();
    }

    private void DeclineClick(object sender, RoutedEventArgs e)
    {
        choice = false;
        Close();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        e.Handled = true;
        choice = null;
        Close();
    }
}
