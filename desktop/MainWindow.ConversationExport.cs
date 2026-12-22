using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Microsoft.Win32;

namespace FinEduApp;

// Phase 5B: local-only export of the selected Studio conversation. The overlay, privacy notice,
// editable file name and both save actions live inside MainWindow and reuse StudioExport.
public partial class MainWindow
{
    private bool conversationExportUiBuilt;
    private bool conversationExportOpen;
    private bool conversationExportBusy;
    private bool conversationExportFillingName;
    private bool conversationExportNameEdited;
    private int conversationExportEpoch;
    private Entry? conversationExportEntry;
    private string conversationExportSessionId = "";
    private StudioExportData? conversationExportData;
    private TextBlock? conversationExportSummary;
    private TextBlock? conversationExportNotice;
    private TextBlock? conversationExportStatus;
    private TextBlock? conversationExportLoading;
    private TextBox? conversationExportName;
    private CheckBox? conversationExportIncludeResults;
    private Button? conversationExportWordButton;
    private Button? conversationExportMarkdownButton;
    private Button? conversationExportCancelButton;
    private Border? conversationExportCard;

    private static ExportDocument ConversationExportMap(StudioExportData data)
    {
        var allTurns = (data.Dialogue ?? new List<StudioExportTurn>())
            .Concat(data.Results ?? new List<StudioExportTurn>())
            .Where(t => t != null).ToList();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var turn in allTurns)
            if (!string.IsNullOrWhiteSpace(turn.TurnId))
                labels[turn.TurnId] = !string.IsNullOrWhiteSpace(turn.ActionLabel) ? turn.ActionLabel : turn.Action;
        ExportTurn MapTurn(StudioExportTurn turn) => new()
        {
            ActionLabel = turn.ActionLabel ?? "",
            IsFollowUp = turn.IsFollowUp,
            At = turn.At ?? "",
            TargetLabel = !string.IsNullOrWhiteSpace(turn.TargetTurnId) && labels.TryGetValue(turn.TargetTurnId, out var target) ? target : null,
            Messages = (turn.Messages ?? new List<StudioExportMessage>()).Where(m => m != null).Select(m => new ExportMessage
            {
                Role = m.Role ?? "",
                Content = m.Content ?? "",
                Quote = m.Quote,
                At = m.At ?? "",
                Attachments = m.Attachments?.Where(a => a != null && !string.IsNullOrWhiteSpace(a.Name))
                    .Select(a => $"{a.Name}（{StudioAttachmentInfo.KindLabel(a.Kind)} · {ConversationExportSize(a.Size)}）").ToList()
            }).ToList()
        };
        return new ExportDocument
        {
            Title = data.Title ?? "",
            Role = data.Role ?? "",
            ExportedAt = data.ExportedAt ?? "",
            IncludeResults = data.IncludeResults,
            Dialogue = (data.Dialogue ?? new List<StudioExportTurn>()).Where(t => t != null).Select(MapTurn).ToList(),
            Results = (data.Results ?? new List<StudioExportTurn>()).Where(t => t != null).Select(MapTurn).ToList()
        };
    }

    private static string ConversationExportSize(long size) => size < 1024 ? $"{size} B"
        : size < 1024 * 1024 ? $"{size / 1024.0:0.#} KB" : $"{size / (1024.0 * 1024.0):0.##} MB";

    private void ConversationExportClose()
    {
        conversationExportEpoch++;
        conversationExportOpen = false;
        conversationExportBusy = false;
        conversationExportEntry = null;
        conversationExportSessionId = "";
        conversationExportData = null;
        conversationExportNameEdited = false;
        if (ConversationExportHost != null) ConversationExportHost.Visibility = Visibility.Collapsed;
    }

    // Called by Render after the selection changes. Only Studio-backed conversations whose link
    // has a persisted session id can be exported; otherwise the action stays hidden/disabled.
    private void ConversationExportRefresh()
    {
        if (conversationExportOpen)
        {
            var current = Selected;
            if (current == null || !ReferenceEquals(current, conversationExportEntry) || !AccountCurrent ||
                !chatEntryLinks.TryGetValue(current, out var liveLink) || liveLink.SessionId != conversationExportSessionId)
            {
                ConversationExportClose();
            }
        }
        if (ExportConversation == null) return;
        var entry = Selected is { IsConversation: true } conversation ? conversation : null;
        string sessionId = "";
        if (entry != null && chatEntryLinks.TryGetValue(entry, out var link)) sessionId = link.SessionId ?? "";
        var available = entry != null && entry.Owner == activeAccount && !entry.Active && AccountCurrent && sessionId.Length > 0;
        ExportConversation.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        ExportConversation.IsEnabled = available;
        ExportConversation.ToolTip = available
            ? "将当前对话在本地导出为 Word 或 Markdown（不调用模型）"
            : "当前对话尚未保存到本地会话或仍在生成，暂时不能导出";
    }

    private void ConversationExportEnsureUi()
    {
        if (conversationExportUiBuilt) return;
        conversationExportUiBuilt = true;
        var card = new Border
        {
            Width = 590, MaxWidth = 660, MaxHeight = 720, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Background = Brushes.White,
            BorderBrush = StudyNoteBrush("#B9D8D4"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16), Padding = new Thickness(22, 18, 22, 16),
            Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Direction = 270, Opacity = 0.24, Color = Color.FromRgb(0x0F, 0x2D, 0x2B) }
        };
        conversationExportCard = card;
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var stack = new StackPanel();
        scroll.Content = stack;
        card.Child = scroll;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock
        {
            Text = "导出当前对话", FontSize = 20, FontWeight = FontWeights.SemiBold,
            Foreground = StudyNoteBrush("#173A36"), VerticalAlignment = VerticalAlignment.Center
        });
        var close = StudyNoteButton("关闭");
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Click += (_, _) => ConversationExportClose();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        stack.Children.Add(header);
        stack.Children.Add(StudyNoteLabel("仅导出你在侧栏中选中的这一条对话及其追问；不调用模型、不联网上传。", 12.5));
        conversationExportSummary = new TextBlock
        {
            FontSize = 12.5, Foreground = StudyNoteBrush("#0B6B61"), TextWrapping = TextWrapping.Wrap,
            Background = StudyNoteBrush("#EFF8F6"), Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 2, 0, 10)
        };
        stack.Children.Add(conversationExportSummary);
        conversationExportLoading = new TextBlock { Text = "", FontSize = 12.5, Foreground = StudyNoteBrush("#8A5A17"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(conversationExportLoading);

        conversationExportIncludeResults = new CheckBox
        {
            Content = "同时附加生成结果（如练习、点评等；只包含本会话本地已保存的结果）",
            FontSize = 12.5, Foreground = StudyNoteBrush("#234B47"), Margin = new Thickness(0, 0, 0, 10),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        conversationExportIncludeResults.Click += async (_, _) =>
        {
            if (!conversationExportOpen) return;
            await ConversationExportLoadAsync();
        };
        stack.Children.Add(conversationExportIncludeResults);

        stack.Children.Add(StudyNoteLabel("隐私提醒（文件离开应用加密环境后将变为明文）", 12.5, true));
        conversationExportNotice = new TextBlock
        {
            FontSize = 12.5, Foreground = StudyNoteBrush("#6A4A18"), Background = StudyNoteBrush("#FFF8E8"),
            Padding = new Thickness(10, 8, 10, 8), TextWrapping = TextWrapping.Wrap, LineHeight = 20
        };
        stack.Children.Add(new Border
        {
            BorderBrush = StudyNoteBrush("#EAD6A7"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 12), Child = conversationExportNotice
        });

        stack.Children.Add(StudyNoteLabel("文件名（可修改；保存时自动补全所选格式的扩展名）", 12.5, true));
        conversationExportName = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            FontSize = 13, Padding = new Thickness(8, 6, 8, 6), MaxLength = 120,
            Margin = new Thickness(0, 0, 0, 4), ToolTip = "建议文件名只含安全标题和时间，不含姓名"
        };
        conversationExportName.TextChanged += (_, _) =>
        {
            if (!conversationExportFillingName) conversationExportNameEdited = true;
        };
        stack.Children.Add(conversationExportName);
        stack.Children.Add(StudyNoteLabel("Word 为主格式（.docx）；Markdown 备选格式（.md）。导出时可选择保存位置。", 11.5));

        conversationExportStatus = new TextBlock
        {
            Text = "", FontSize = 12.5, Foreground = StudyNoteBrush("#0B6B61"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 8)
        };
        stack.Children.Add(conversationExportStatus);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        conversationExportWordButton = StudyNoteButton("导出 Word（主）", true);
        conversationExportWordButton.Click += (_, _) => ConversationExportSave(".docx");
        conversationExportMarkdownButton = StudyNoteButton("导出 Markdown");
        conversationExportMarkdownButton.Click += (_, _) => ConversationExportSave(".md");
        conversationExportCancelButton = StudyNoteButton("取消");
        conversationExportCancelButton.Click += (_, _) => ConversationExportClose();
        buttons.Children.Add(conversationExportWordButton);
        buttons.Children.Add(conversationExportMarkdownButton);
        buttons.Children.Add(conversationExportCancelButton);
        stack.Children.Add(buttons);

        ConversationExportHost.Children.Clear();
        ConversationExportHost.Children.Add(card);
    }

    private void ConversationExportSetBusy(bool busy, string status)
    {
        conversationExportBusy = busy;
        if (conversationExportIncludeResults != null) conversationExportIncludeResults.IsEnabled = !busy;
        if (conversationExportWordButton != null) conversationExportWordButton.IsEnabled = !busy && conversationExportData != null;
        if (conversationExportMarkdownButton != null) conversationExportMarkdownButton.IsEnabled = !busy && conversationExportData != null;
        if (conversationExportName != null) conversationExportName.IsEnabled = !busy && conversationExportData != null;
        if (conversationExportLoading != null) conversationExportLoading.Text = status;
    }

    private void ConversationExportOpenClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { IsConversation: true } entry || entry.Owner != activeAccount || !AccountCurrent) return;
        if (entry.Active) { ExportConversation.ToolTip = "请等待当前回答完成后再导出"; return; }
        if (!chatEntryLinks.TryGetValue(entry, out var link) || string.IsNullOrWhiteSpace(link.SessionId)) return;
        ConversationExportEnsureUi();
        conversationExportEpoch++;
        conversationExportOpen = true;
        conversationExportBusy = false;
        conversationExportEntry = entry;
        conversationExportSessionId = link.SessionId;
        conversationExportData = null;
        conversationExportNameEdited = false;
        conversationExportStatus!.Text = "";
        conversationExportSummary!.Text = "正在准备当前对话…";
        conversationExportNotice!.Text = "导出文件将离开 FinEdu 的本地加密环境，以明文保存在你选择的位置。请妥善保管，避免分享给无关人员。";
        conversationExportFillingName = true;
        conversationExportName!.Text = "";
        conversationExportFillingName = false;
        if (conversationExportIncludeResults != null) conversationExportIncludeResults.IsChecked = false;
        if (conversationExportCard != null) conversationExportCard.Visibility = Visibility.Visible;
        ConversationExportHost.Visibility = Visibility.Visible;
        ConversationExportHost.UpdateLayout();
        _ = ConversationExportLoadAsync();
    }

    private async Task ConversationExportLoadAsync()
    {
        if (!conversationExportOpen || conversationExportEntry == null || !AccountCurrent) return;
        if (conversationExportBusy) return;
        var epoch = conversationExportEpoch;
        var entry = conversationExportEntry;
        var sessionId = conversationExportSessionId;
        var includeResults = conversationExportIncludeResults?.IsChecked == true;
        conversationExportData = null;
        ConversationExportSetBusy(true, "正在读取当前对话（仅本地接口，不调用模型）…");
        conversationExportStatus!.Text = "";
        try
        {
            var data = await ChatStudio.ExportSessionAsync(sessionId, includeResults, lifetime.Token);
            if (epoch != conversationExportEpoch || !conversationExportOpen || !AccountCurrent || !ReferenceEquals(Selected, entry)) return;
            if (data == null) throw new InvalidOperationException("导出接口未返回数据。");
            var doc = ConversationExportMap(data);
            conversationExportData = data;
            var messageCount = doc.Dialogue.Sum(t => t.Messages.Count);
            var resultCount = doc.Results.Sum(t => t.Messages.Count);
            conversationExportSummary!.Text = $"共 {doc.Dialogue.Count} 轮对话、{messageCount} 条消息" +
                (includeResults ? $"；附加 {doc.Results.Count} 轮生成结果、{resultCount} 条消息。" : "。生成结果未附加。");
            conversationExportNotice!.Text = StudioExport.PrivacyNotice(doc);
            if (!conversationExportNameEdited || string.IsNullOrWhiteSpace(conversationExportName!.Text))
            {
                var suggestion = StudioExport.SuggestFileName(doc, ".docx");
                conversationExportFillingName = true;
                conversationExportName!.Text = Path.GetFileNameWithoutExtension(suggestion);
                conversationExportFillingName = false;
                conversationExportNameEdited = false;
            }
            ConversationExportSetBusy(false, "");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch != conversationExportEpoch || !conversationExportOpen) return;
            ConversationExportSetBusy(false, "");
            conversationExportSummary!.Text = "当前对话内容尚未读取成功，未写入任何文件。";
            conversationExportLoading!.Text = "读取失败：" + UiFailureText(ex) + "。可切换下方“附加生成结果”重试，或关闭后重试。";
            conversationExportStatus!.Text = "";
        }
        finally
        {
            if (epoch == conversationExportEpoch && conversationExportBusy)
            {
                conversationExportBusy = false;
                if (conversationExportIncludeResults != null) conversationExportIncludeResults.IsEnabled = true;
            }
        }
    }

    private static string ConversationExportSafeBase(string raw)
    {
        var name = (raw ?? "").Trim();
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '-');
        var builder = new System.Text.StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || char.IsSurrogate(ch)) continue;
            builder.Append(ch);
        }
        name = builder.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length > 110) name = name[..110].TrimEnd('.', ' ');
        return name;
    }

    private void ConversationExportSave(string extension)
    {
        if (!conversationExportOpen || conversationExportBusy || conversationExportData == null || !AccountCurrent) return;
        var isMarkdown = extension == ".md";
        var label = isMarkdown ? "Markdown 文档" : "Word 文档";
        var baseName = ConversationExportSafeBase(conversationExportName?.Text ?? "");
        if (baseName.Length == 0)
        {
            conversationExportStatus!.Text = "请先输入有效的文件名（不能为空，也不能只含非法字符）。";
            return;
        }
        if (conversationExportName != null && baseName != conversationExportName.Text)
        {
            conversationExportFillingName = true;
            conversationExportName.Text = baseName;
            conversationExportFillingName = false;
        }
        var doc = ConversationExportMap(conversationExportData);
        var dialog = new SaveFileDialog
        {
            Title = "导出当前对话为" + label,
            Filter = isMarkdown ? "Markdown 文件 (*.md)|*.md" : "Word 文档 (*.docx)|*.docx",
            DefaultExt = extension,
            AddExtension = true,
            OverwritePrompt = true,
            CheckPathExists = true,
            FileName = baseName + extension,
            RestoreDirectory = true
        };
        bool? chosen;
        try { chosen = dialog.ShowDialog(this); }
        catch (Exception ex) { conversationExportStatus!.Text = "无法打开保存位置选择框，未写入文件：" + ex.Message; return; }
        if (chosen != true) { conversationExportStatus!.Text = "已取消导出，未写入文件。"; return; }
        var path = dialog.FileName;
        if (!path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) path += extension;
        conversationExportBusy = true;
        if (conversationExportWordButton != null) conversationExportWordButton.IsEnabled = false;
        if (conversationExportMarkdownButton != null) conversationExportMarkdownButton.IsEnabled = false;
        conversationExportStatus!.Text = "正在写入本地文件…";
        try
        {
            if (isMarkdown) StudioExport.SaveMarkdown(doc, path);
            else StudioExport.SaveDocx(doc, path);
            conversationExportStatus.Text = $"已导出{label}：{path}";
        }
        catch (Exception ex)
        {
            conversationExportStatus.Text = "导出失败，未确认写入：" + ex.Message;
        }
        finally
        {
            conversationExportBusy = false;
            if (conversationExportWordButton != null) conversationExportWordButton.IsEnabled = true;
            if (conversationExportMarkdownButton != null) conversationExportMarkdownButton.IsEnabled = true;
        }
    }
}
