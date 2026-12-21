using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FinEduApp;

/// <summary>One explicitly picked local image kept only in memory while the inline editor is open.</summary>
internal sealed class ExcerptDraftImage
{
    public string Token = "";
    public string Alt = "";
    public string Name = "";
    public string Mime = "";
    public byte[]? Bytes;
    public ImageSource? Preview;
}

/// <summary>
/// Phase 3B: student-only exact excerpt preview/save inside MainWindow. The source snapshot
/// already contains only selected fragments; this partial never reads a whole answer as fallback.
/// </summary>
public partial class MainWindow
{
    private const string ExcerptUncategorized = "未分类";
    private static readonly string[] ExcerptSubjects =
    {
        "道德与法治", "信息技术", "数学", "语文", "英语", "物理", "化学", "生物", "历史", "地理", "政治", "科学",
    };

    private StudioSource? excerptDraftSource;
    private string excerptDraftAccount = "";
    private string excerptDraftQuestion = "";
    private int excerptDraftMessageIndex = -1;
    private bool excerptEditorBusy;
    private bool excerptTagBusy;
    private bool excerptTagsLoading;
    private bool excerptSuppressEvents;
    private int excerptTagLoadVersion;
    private CancellationTokenSource? excerptCts;
    private readonly List<StudioTag> excerptAvailableTags = new();
    private readonly HashSet<string> excerptSelectedTagIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExcerptDraftImage> excerptDraftImages = new(StringComparer.Ordinal);
    private DispatcherTimer? excerptToastTimer;

    internal bool IsExcerptEditorOpen => ExcerptEditor.Visibility == Visibility.Visible;
    internal StudioSource? ExcerptDraftSource => excerptDraftSource;
    internal string ExcerptDraftMarkdown => ExcerptContent.Text ?? "";

    private void InitializePhase3Excerpt()
    {
        ExcerptMastery.ItemsSource = NotebookShared.MasteryChoices;
        excerptSuppressEvents = true;
        ExcerptMastery.SelectedValue = "unmarked";
        excerptSuppressEvents = false;
        ConfigureExcerptToolbarAction();
        UpdateExcerptSaveState();
        Closed += (_, _) => CancelExcerptForClose();
    }

    private bool CanUseExcerpt => ActiveStudent && !teacher && AccountCurrent && activeSelectionSnapshot?.SourceRole == "assistant";

    private void ConfigureExcerptToolbarAction()
    {
        var snapshot = activeSelectionSnapshot;
        var can = CanUseExcerpt && snapshot is { StructureExact: true } &&
                  snapshot.SourceConversationId.Length > 0 && snapshot.SourceTurnId.Length > 0 &&
                  snapshot.SourceMessageIndex >= 0 &&
                  ExcerptComposer.FromSnapshot(snapshot).Count > 0;
        AddToNotebook.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        AddToNotebook.IsEnabled = can;
    }

    /// <summary>Called by ApplyAccountModes after the active account/role is refreshed.</summary>
    private void OnExcerptAccountModesChanged()
    {
        if (IsExcerptEditorOpen && (excerptDraftAccount != activeAccount || !ActiveStudent))
            CloseExcerptEditor();
        if (!CanUseExcerpt && IsSelectionToolbarVisible)
            DismissSelection(clearLiveSelection: false, notify: true);
        ConfigureExcerptToolbarAction();
    }

    private void AddToNotebookClick(object sender, RoutedEventArgs e)
    {
        if (!CanUseExcerpt || activeSelectionSnapshot is not { StructureExact: true } snapshot) return;
        if (Selected is not { } entry || snapshot.SourceConversationId != entry.ConversationId ||
            snapshot.SourceMessageIndex < 0 || snapshot.SourceMessageIndex >= entry.Messages.Count) return;
        if (!ReferenceEquals(entry.Messages[snapshot.SourceMessageIndex], activeSelectionView?.DataContext)) return;

        var blocks = ExcerptComposer.FromSnapshot(snapshot);
        if (blocks.Count == 0) return;
        if (IsExcerptEditorOpen && !IsSameExcerptAnswer(snapshot))
        {
            ShowExcerptStatus("当前预览来自另一条回答。请先取消或保存，再为这条回答创建新的摘录。", true);
            return;
        }
        if (!IsExcerptEditorOpen && !OpenExcerptDraft(entry, snapshot)) return;

        var current = ExcerptComposer.ParseSaved(ExcerptContent.Text ?? "");
        var signatures = new HashSet<string>(current.Select(ExcerptBlockSignature), StringComparer.Ordinal);
        var additions = new List<StudioBlock>();
        foreach (var block in blocks)
        {
            var signature = ExcerptBlockSignature(block);
            if (signatures.Add(signature)) additions.Add(block);
        }
        if (additions.Count == 0)
        {
            ShowExcerptStatus("所选内容已在当前摘录中，未重复追加。", false);
            return;
        }
        if (current.Count + additions.Count > NotebookShared.MaxBlocks)
        {
            ShowExcerptStatus($"最多添加 {NotebookShared.MaxBlocks} 个内容块；本次未追加，现有预览已保留。", true);
            return;
        }
        foreach (var image in additions.Where(b => b.Type == "image"))
        {
            if (image.AssetId is not { } assetId || !ExcerptComposer.IsDraftImageToken(assetId) || excerptDraftImages.ContainsKey(assetId)) continue;
            excerptDraftImages[assetId] = new ExcerptDraftImage
            {
                Token = assetId, Alt = image.Alt ?? "图片",
            };
        }
        var next = ExcerptComposer.JoinMarkdown(ExcerptContent.Text ?? "", additions);
        ExcerptContent.Text = next;
        ExcerptContent.CaretIndex = ExcerptContent.Text.Length;
        ShowExcerptStatus($"已按选取顺序追加 {additions.Count} 个内容块。", false);
        ConfigureExcerptToolbarAction();
        DismissSelection();
    }

    private bool IsSameExcerptAnswer(TextSelectionSnapshot snapshot) =>
        excerptDraftSource != null && excerptDraftSource.SessionId == snapshot.SourceConversationId &&
        excerptDraftSource.TurnId == snapshot.SourceTurnId && excerptDraftMessageIndex == snapshot.SourceMessageIndex;

    private static string ExcerptBlockSignature(StudioBlock block) => JsonSerializer.Serialize(block);

    private bool OpenExcerptDraft(Entry entry, TextSelectionSnapshot snapshot)
    {
        if (!CanUseExcerpt || snapshot.SourceRole != "assistant" || snapshot.SourceConversationId.Length == 0 ||
            snapshot.SourceTurnId.Length == 0 || snapshot.SourceMessageIndex < 0 ||
            snapshot.SourceMessageIndex >= entry.Messages.Count) return false;
        var message = entry.Messages[snapshot.SourceMessageIndex];
        var question = ExcerptOriginalQuestion(entry, message, snapshot.SourceMessageIndex);
        var source = new StudioSource
        {
            SessionId = snapshot.SourceConversationId,
            TurnId = snapshot.SourceTurnId,
            MessageId = ExcerptMessageId(snapshot.SourceTurnId, snapshot.SourceMessageIndex),
            Question = question.Length > 0 ? question : null,
            At = DateTimeOffset.Now.ToString("o"),
        };

        CancelExcerptCts();
        excerptCts = new CancellationTokenSource();
        excerptTagLoadVersion++;
        excerptDraftSource = source;
        excerptDraftQuestion = question;
        excerptDraftMessageIndex = snapshot.SourceMessageIndex;
        excerptDraftAccount = activeAccount ?? "";
        excerptAvailableTags.Clear();
        excerptSelectedTagIds.Clear();
        excerptDraftImages.Clear();
        excerptEditorBusy = false;
        excerptTagBusy = false;
        excerptTagsLoading = true;

        excerptSuppressEvents = true;
        ExcerptContent.Text = "";
        ExcerptPreview.Text = "";
        ExcerptSubject.Text = ExcerptSubjectGuess(question);
        ExcerptTopic.Text = ExcerptUncategorized;
        ExcerptNote.Text = "";
        ExcerptNewTag.Text = "";
        ExcerptMastery.SelectedValue = "unmarked";
        ExcerptStatus.Text = "";
        ExcerptTagNotice.Text = "正在读取标签…";
        ExcerptTagsPanel.Children.Clear();
        ExcerptImageRows.Children.Clear();
        ExcerptImagesPanel.Visibility = Visibility.Collapsed;
        ExcerptCreateTag.IsEnabled = false;
        excerptSuppressEvents = false;
        ExcerptEditor.IsEnabled = true;

        var action = string.IsNullOrWhiteSpace(snapshot.SourceActionLabel) ? "AI 回答" : snapshot.SourceActionLabel;
        var turn = Math.Max(1, snapshot.SourceTurnOrdinal);
        ExcerptSourceMeta.Text = $"{action} · 第 {turn} 轮 · 回答 {snapshot.SourceMessageIndex + 1}";
        ExcerptSourceMeta.ToolTip = $"来自本会话第 {turn} 轮的回答 · 会话 {source.SessionId} · 轮次 {source.TurnId} · 消息 {source.MessageId}";
        ExcerptQuestion.Text = question.Length > 0 ? $"原问题：{question}" : "原问题：未保留";
        ExcerptQuestion.ToolTip = question.Length > 0 ? question : null;

        ExcerptEditor.Visibility = Visibility.Visible;
        ExcerptEditor.BeginAnimation(OpacityProperty, null);
        if (ExcerptEditor.RenderTransform is TranslateTransform { IsFrozen: false } offset)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
        }
        Motion.Enter(ExcerptEditor, 6, Motion.Feedback);
        UpdateExcerptSaveState();
        var token = excerptCts.Token;
        _ = LoadExcerptTagsAsync(excerptTagLoadVersion, token);
        return true;
    }

    private static string ExcerptMessageId(string turnId, int index)
    {
        var raw = $"{turnId}:m{index}";
        if (raw.Length <= 64) return raw;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "m-" + Convert.ToHexString(hash).ToLowerInvariant()[..40];
    }

    private static string ExcerptOriginalQuestion(Entry entry, ChatMessage message, int index)
    {
        string Clip(string value) => value.Trim().Length <= 2000 ? value.Trim() : value.Trim()[..2000];
        if (!string.IsNullOrWhiteSpace(message.SourcePrompt)) return Clip(message.SourcePrompt);
        var lastUser = "";
        for (var i = Math.Min(index - 1, entry.Messages.Count - 1); i >= 0; i--)
        {
            var previous = entry.Messages[i];
            if (previous.Role != "user") continue;
            var text = previous.Text ?? "";
            if (lastUser.Length == 0) lastUser = text;
            if (message.TurnId.Length > 0 && previous.TurnId == message.TurnId && text.Trim().Length > 0)
                return Clip(text);
        }
        return lastUser.Trim().Length > 0 ? Clip(lastUser) : "";
    }

    private static string ExcerptSubjectGuess(string question)
    {
        foreach (var subject in ExcerptSubjects)
            if (question.Contains(subject, StringComparison.Ordinal)) return subject;
        return ExcerptUncategorized;
    }

    private async Task LoadExcerptTagsAsync(int version, CancellationToken ct)
    {
        string? error = null;
        var items = new List<StudioTag>();
        try
        {
            var list = await new StudioApi(service).ListTagsAsync(ct);
            if (list?.Items != null)
            {
                foreach (var tag in list.Items)
                    if (!string.IsNullOrWhiteSpace(tag.Id) && tag.Name.Length > 0) items.Add(tag);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { error = NotebookShared.ErrorText(ex, "请稍后重试。"); }
        if (version != excerptTagLoadVersion || ct.IsCancellationRequested || !IsExcerptEditorOpen) return;
        excerptTagsLoading = false;
        excerptAvailableTags.Clear();
        excerptAvailableTags.AddRange(items);
        for (var i = excerptAvailableTags.Count - 1; i >= 0; i--)
        {
            var tag = excerptAvailableTags[i];
            if (excerptAvailableTags.FindIndex(x => x.Id == tag.Id) != i) excerptAvailableTags.RemoveAt(i);
        }
        var existingIds = new HashSet<string>(excerptAvailableTags.Select(t => t.Id), StringComparer.Ordinal);
        excerptSelectedTagIds.RemoveWhere(id => !existingIds.Contains(id));
        RebuildExcerptTags();
        if (error != null)
        {
            ExcerptTagNotice.Text = $"标签读取失败：{error} 仍可直接保存摘录。";
            ExcerptTagNotice.Foreground = NotebookShared.Brush("#9B4A3D");
        }
        else
        {
            SetExcerptTagNotice(excerptAvailableTags.Count == 0 ? "暂无标签，可在下方新建。" : $"已选 {excerptSelectedTagIds.Count} 个标签。", false);
        }
        UpdateExcerptSaveState();
    }

    private void RebuildExcerptTags()
    {
        var previous = excerptSuppressEvents;
        excerptSuppressEvents = true;
        try
        {
            ExcerptTagsPanel.Children.Clear();
            foreach (var tag in excerptAvailableTags)
            {
                var box = new CheckBox
                {
                    Content = tag.Name,
                    Tag = tag.Id,
                    IsChecked = excerptSelectedTagIds.Contains(tag.Id),
                    Margin = new Thickness(0, 0, 11, 4),
                    FontSize = 12,
                    Foreground = NotebookShared.Brush("#17313A"),
                    ToolTip = tag.Builtin ? "内置标签" : "自定义标签",
                };
                AutomationProperties.SetName(box, $"标签 {tag.Name}");
                AutomationProperties.SetAutomationId(box, "ExcerptTag_" + tag.Id);
                box.Checked += ExcerptTagCheckChanged;
                box.Unchecked += ExcerptTagCheckChanged;
                ExcerptTagsPanel.Children.Add(box);
            }
            if (excerptAvailableTags.Count == 0)
            {
                ExcerptTagsPanel.Children.Add(new TextBlock
                {
                    Text = "未加载到可用标签", FontSize = 11.5, Foreground = NotebookShared.Brush("#71868C"), Margin = new Thickness(0, 0, 0, 4),
                });
            }
        }
        finally { excerptSuppressEvents = previous; }
    }

    private void ExcerptTagCheckChanged(object sender, RoutedEventArgs e)
    {
        if (excerptSuppressEvents || sender is not CheckBox { Tag: string id } box) return;
        if (box.IsChecked == true) excerptSelectedTagIds.Add(id); else excerptSelectedTagIds.Remove(id);
        SetExcerptTagNotice($"已选 {excerptSelectedTagIds.Count} 个标签。", false);
        UpdateExcerptSaveState();
    }

    private void SetExcerptTagNotice(string text, bool error)
    {
        ExcerptTagNotice.Text = text;
        ExcerptTagNotice.Foreground = NotebookShared.Brush(error ? "#9B4A3D" : "#71868C");
    }

    private void ExcerptContentChanged(object sender, TextChangedEventArgs e)
    {
        if (excerptSuppressEvents) return;
        ExcerptPreview.Text = ExcerptContent.Text ?? "";
        RebuildExcerptImages();
        ClearExcerptStatus();
        UpdateExcerptSaveState();
    }

    /// <summary>
    /// Answer Markdown contains opaque slots only. Rows are rebuilt from the current draft text;
    /// choosing a file is the sole path that can attach local bytes to a slot.
    /// </summary>
    private void RebuildExcerptImages()
    {
        if (ExcerptImageRows == null || ExcerptImagesPanel == null) return;
        ExcerptImageRows.Children.Clear();
        var tokens = new List<string>();
        foreach (var image in ExcerptComposer.ParseSaved(ExcerptContent.Text ?? "").Where(b => b.Type == "image"))
        {
            if (image.AssetId is not { } assetId || !ExcerptComposer.IsDraftImageToken(assetId)) continue;
            if (!excerptDraftImages.TryGetValue(assetId, out var slot))
            {
                slot = new ExcerptDraftImage { Token = assetId };
                excerptDraftImages[assetId] = slot;
            }
            slot.Alt = string.IsNullOrWhiteSpace(image.Alt) ? "图片" : image.Alt!;
            if (!tokens.Contains(assetId)) tokens.Add(assetId);
        }
        if (tokens.Count == 0)
        {
            ExcerptImagesPanel.Visibility = Visibility.Collapsed;
            return;
        }
        ExcerptImagesPanel.Visibility = Visibility.Visible;
        foreach (var token in tokens)
        {
            var slot = excerptDraftImages[token];
            var row = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = $"图片占位：{slot.Alt}", FontWeight = FontWeights.SemiBold, FontSize = 12,
                Foreground = NotebookShared.Brush("#17313A"), TextWrapping = TextWrapping.Wrap,
            });
            if (slot.Preview != null)
            {
                var picture = new Image
                {
                    Source = slot.Preview, MaxHeight = 170, MaxWidth = 360, Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 2),
                };
                RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
                AutomationProperties.SetName(picture, "已选本地图片预览");
                row.Children.Add(picture);
            }
            var bytesLength = slot.Bytes?.Length ?? 0;
            row.Children.Add(new TextBlock
            {
                Text = slot.Bytes == null
                    ? "尚未选择本地图片；仅图片占位不能保存。未读取路径或网络。"
                    : $"已从本机主动选择「{slot.Name}」（{slot.Mime}，{bytesLength:N0} 字节）。仅在内存预览；确认保存后才会本地加密保存。",
                Foreground = slot.Bytes == null ? NotebookShared.Brush("#9B4A3D") : NotebookShared.Brush("#71868C"),
                FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 5),
            });
            var pick = new Button
            {
                Content = slot.Bytes == null ? "选择本地图片…" : "更换本地图片…",
                Tag = token, Style = (Style)FindResource("ChatAction"), HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 4, 10, 4),
            };
            AutomationProperties.SetAutomationId(pick, "ExcerptPickImage");
            AutomationProperties.SetName(pick, slot.Bytes == null ? "选择本地图片" : "更换本地图片");
            pick.Click += ExcerptPickImageClick;
            row.Children.Add(pick);
            ExcerptImageRows.Children.Add(new Border
            {
                BorderBrush = NotebookShared.Brush("#DCEBE7"), BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 2, 0, 3), Child = row,
            });
        }
    }

    private async void ExcerptPickImageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string token } || !IsExcerptEditorOpen || excerptEditorBusy || excerptTagBusy || excerptTagsLoading) return;
        string selectedPath;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择要摘录的本地图片", Filter = "图片 (*.png;*.jpg;*.jpeg;*.gif;*.webp)|*.png;*.jpg;*.jpeg;*.gif;*.webp",
                CheckFileExists = true, Multiselect = false, AddExtension = false,
            };
            if (dialog.ShowDialog(this) != true)
            {
                if (IsExcerptEditorOpen && !excerptEditorBusy) ShowExcerptStatus("未选择图片，草稿、输入和已选图片保持不变。", false);
                return;
            }
            selectedPath = dialog.FileName;
        }
        catch (Exception ex)
        {
            if (IsExcerptEditorOpen) ShowExcerptStatus("无法打开本地图片选择器：" + NotebookShared.ErrorText(ex, "草稿和输入已保留。"), true);
            return;
        }
        await AcceptExcerptPickedImageFileAsync(token, selectedPath);
    }

    /// <summary>Reads a file only after the student explicitly picked it in the excerpt editor.</summary>
    internal async Task AcceptExcerptPickedImageFileAsync(string token, string selectedPath)
    {
        if (!IsExcerptEditorOpen || excerptEditorBusy || !excerptDraftImages.ContainsKey(token)) return;
        var ct = excerptCts?.Token ?? CancellationToken.None;
        try
        {
            var mime = MarkdownRenderer.LocalImageMime(selectedPath);
            if (mime == null)
            {
                ShowExcerptStatus("仅支持 PNG、JPG、GIF、WebP 本地图片，未更改草稿或已选图片。", true);
                return;
            }
            var file = new FileInfo(selectedPath);
            if (!file.Exists)
            {
                ShowExcerptStatus("所选本地图片不存在或不可用，未更改草稿或已选图片。", true);
                return;
            }
            if (file.Length <= 0 || file.Length > 6 * 1024 * 1024)
            {
                ShowExcerptStatus("所选图片为空或超过 6 MB，未更改草稿或已选图片。", true);
                return;
            }
            var bytes = await File.ReadAllBytesAsync(file.FullName, ct);
            if (!IsExcerptEditorOpen || excerptEditorBusy || ct.IsCancellationRequested || !excerptDraftImages.ContainsKey(token)) return;
            if (bytes.Length == 0 || bytes.Length > 6 * 1024 * 1024)
            {
                ShowExcerptStatus("所选图片为空或超过 6 MB，未更改草稿或已选图片。", true);
                return;
            }
            AcceptExcerptPickedImage(token, file.Name, mime, bytes);
        }
        catch (OperationCanceledException)
        {
            if (IsExcerptEditorOpen) ShowExcerptStatus("读取所选图片已取消，草稿和输入已保留。", true);
        }
        catch (Exception ex)
        {
            if (IsExcerptEditorOpen)
                ShowExcerptStatus("读取所选本地图片失败：" + NotebookShared.ErrorText(ex, "请重试或更换图片。") + " 草稿和输入已保留。", true);
        }
    }

    internal bool AcceptExcerptPickedImage(string token, string name, string mime, byte[] bytes)
    {
        if (!IsExcerptEditorOpen || excerptEditorBusy || !excerptDraftImages.TryGetValue(token, out var slot)) return false;
        if (bytes.Length == 0 || bytes.Length > 6 * 1024 * 1024 || !TryLoadExcerptImagePreview(bytes, out var preview))
        {
            ShowExcerptStatus("所选文件不是可用的本地图片或超过限制，未更改草稿或已选图片。", true);
            return false;
        }
        slot.Bytes = bytes.ToArray();
        slot.Name = string.IsNullOrWhiteSpace(name) ? "本地图片" : Path.GetFileName(name);
        slot.Mime = mime;
        slot.Preview = preview;
        ShowExcerptStatus($"已选择本地图片「{slot.Name}」并加载预览；点击确认保存前尚未写入任何内容。", false);
        RebuildExcerptImages();
        return true;
    }

    private static bool TryLoadExcerptImagePreview(byte[] bytes, out ImageSource? preview)
    {
        preview = null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0) return false;
            preview = bitmap;
            return true;
        }
        catch { return false; }
    }

    private void ExcerptFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (excerptSuppressEvents || excerptEditorBusy) return;
        ClearExcerptStatus();
    }

    private void ExcerptMasteryChanged(object sender, SelectionChangedEventArgs e)
    {
        if (excerptSuppressEvents || excerptEditorBusy) return;
        ClearExcerptStatus();
    }

    private void ClearExcerptStatus()
    {
        if (!excerptEditorBusy && IsExcerptEditorOpen) ExcerptStatus.Text = "";
    }

    private void ShowExcerptStatus(string text, bool error)
    {
        ExcerptStatus.Text = text;
        ExcerptStatus.Foreground = NotebookShared.Brush(error ? "#9B4A3D" : "#0B6258");
        AutomationProperties.SetName(ExcerptStatus, text);
    }

    private void UpdateExcerptSaveState()
    {
        ExcerptSave.IsEnabled = !excerptEditorBusy && !excerptTagBusy && !excerptTagsLoading &&
            !string.IsNullOrWhiteSpace(ExcerptContent.Text);
        ExcerptCreateTag.IsEnabled = !excerptEditorBusy && !excerptTagBusy && !excerptTagsLoading && IsExcerptEditorOpen;
    }

    private void SetExcerptBusy(bool busy)
    {
        excerptEditorBusy = busy;
        ExcerptEditor.IsEnabled = !busy;
        if (!busy)
        {
            ExcerptEditor.IsEnabled = true;
            ExcerptSave.Content = "确认保存";
            ExcerptCancel.Content = "取消";
        }
        else
        {
            ExcerptSave.Content = "保存中…";
            ExcerptCancel.Content = "取消";
        }
        UpdateExcerptSaveState();
    }

    private void ExcerptCancelClick(object sender, RoutedEventArgs e)
    {
        if (excerptEditorBusy) return;
        CloseExcerptEditor();
    }

    private bool TryCancelExcerptEditorForEscape()
    {
        if (!IsExcerptEditorOpen || excerptEditorBusy) return false;
        CloseExcerptEditor();
        return true;
    }

    private void ExcerptNewTagKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = CreateExcerptTagAsync();
    }

    private void ExcerptCreateTagClick(object sender, RoutedEventArgs e) => _ = CreateExcerptTagAsync();

    private async Task CreateExcerptTagAsync()
    {
        if (!IsExcerptEditorOpen || excerptEditorBusy || excerptTagBusy || excerptTagsLoading) return;
        var raw = ExcerptNewTag.Text ?? "";
        var validation = NotebookShared.ValidateTagName(raw);
        if (validation != null)
        {
            SetExcerptTagNotice(validation + " 输入已保留。", true);
            ExcerptNewTag.Focus();
            return;
        }
        var name = raw.Trim();
        var existing = excerptAvailableTags.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            excerptSelectedTagIds.Add(existing.Id);
            RebuildExcerptTags();
            ExcerptNewTag.Text = "";
            SetExcerptTagNotice($"已有同名标签，已直接勾选「{existing.Name}」。", false);
            UpdateExcerptSaveState();
            return;
        }
        var ct = excerptCts?.Token ?? CancellationToken.None;
        excerptTagBusy = true;
        SetExcerptTagNotice($"正在新建标签「{name}」…", false);
        UpdateExcerptSaveState();
        try
        {
            var env = await new StudioApi(service).CreateTagAsync(name, ct);
            if (!IsExcerptEditorOpen || ct.IsCancellationRequested) return;
            if (env?.Tag == null || string.IsNullOrWhiteSpace(env.Tag.Id)) throw new ServiceError("新建标签返回无效，请稍后重试。");
            if (!excerptAvailableTags.Any(t => t.Id == env.Tag.Id)) excerptAvailableTags.Add(env.Tag);
            excerptSelectedTagIds.Add(env.Tag.Id);
            ExcerptNewTag.Text = "";
            RebuildExcerptTags();
            SetExcerptTagNotice($"已新建并勾选「{env.Tag.Name}」。", false);
        }
        catch (OperationCanceledException)
        {
            if (IsExcerptEditorOpen) SetExcerptTagNotice("新建标签已取消，输入已保留。", true);
        }
        catch (Exception ex)
        {
            if (IsExcerptEditorOpen)
                SetExcerptTagNotice("新建标签失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 输入已保留。", true);
        }
        finally
        {
            excerptTagBusy = false;
            if (IsExcerptEditorOpen) UpdateExcerptSaveState();
        }
    }

    private async void ExcerptSaveClick(object sender, RoutedEventArgs e) => await SaveExcerptAsync();

    private async Task SaveExcerptAsync()
    {
        if (!IsExcerptEditorOpen || excerptEditorBusy || excerptTagBusy || excerptTagsLoading) return;
        if (!ActiveStudent || teacher || !AccountCurrent)
        {
            ShowExcerptStatus("仅学生账户可以保存摘录。", true);
            return;
        }
        if (excerptDraftSource is not { } source) return;
        var content = ExcerptContent.Text ?? "";
        var blocks = ExcerptComposer.ParseSaved(content);
        if (blocks.Count == 0)
        {
            ShowExcerptStatus("摘录内容不能为空，且需包含可保存的摘录。", true);
            ExcerptContent.Focus();
            return;
        }
        if (blocks.Count > NotebookShared.MaxBlocks)
        {
            ShowExcerptStatus($"摘录内容超过 {NotebookShared.MaxBlocks} 个内容块，请精简后再保存。输入已保留。", true);
            ExcerptContent.Focus();
            return;
        }
        var draftImages = new Dictionary<string, ExcerptDraftImage>(StringComparer.Ordinal);
        foreach (var image in blocks.Where(b => b.Type == "image"))
        {
            if (image.AssetId is not { } assetId || !ExcerptComposer.IsDraftImageToken(assetId) ||
                !excerptDraftImages.TryGetValue(assetId, out var slot) ||
                slot.Bytes == null || slot.Preview == null)
            {
                ShowExcerptStatus("还有图片占位未选择本地图片。请在预览区主动选择对应图片；或取消该图片摘录后再保存。输入已保留。", true);
                return;
            }
            draftImages[assetId] = slot;
        }
        var subject = (ExcerptSubject.Text ?? "").Trim();
        if (subject.Length == 0) subject = ExcerptUncategorized;
        if (subject.Length > NotebookShared.MaxMetaLength)
        {
            ShowExcerptStatus($"科目不能超过 {NotebookShared.MaxMetaLength} 个字符，请精简后再保存。输入已保留。", true);
            ExcerptSubject.Focus();
            return;
        }
        var topic = (ExcerptTopic.Text ?? "").Trim();
        if (topic.Length == 0) topic = ExcerptUncategorized;
        if (topic.Length > NotebookShared.MaxMetaLength)
        {
            ShowExcerptStatus($"知识点不能超过 {NotebookShared.MaxMetaLength} 个字符，请精简后再保存。输入已保留。", true);
            ExcerptTopic.Focus();
            return;
        }
        var note = (ExcerptNote.Text ?? "").Trim();
        if (note.Length > NotebookShared.MaxNoteLength)
        {
            ShowExcerptStatus($"备注不能超过 {NotebookShared.MaxNoteLength} 字，请精简后再保存。输入已保留。", true);
            ExcerptNote.Focus();
            return;
        }
        var mastery = ExcerptMastery.SelectedValue as string ?? "unmarked";
        if (NotebookShared.MasteryChoices.All(choice => choice.Value != mastery)) mastery = "unmarked";
        var tags = excerptAvailableTags.Where(t => excerptSelectedTagIds.Contains(t.Id)).Select(t => t.Id).Distinct().ToList();
        var ct = excerptCts?.Token ?? CancellationToken.None;

        SetExcerptBusy(true);
        ShowExcerptStatus("正在保存到整理本…", false);
        var uploadedAssets = new List<string>();
        var entrySaved = false;
        try
        {
            var api = new StudioApi(service);
            var uploadedByToken = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var image in blocks.Where(b => b.Type == "image"))
            {
                var token = image.AssetId;
                if (string.IsNullOrEmpty(token)) throw new ServiceError("图片草稿标识缺失，输入已保留。");
                if (uploadedByToken.TryGetValue(token, out var existingAssetId))
                {
                    image.AssetId = existingAssetId;
                    continue;
                }
                var slot = draftImages[token];
                // uploadAssetAsync is the existing local encrypted asset endpoint. It is called
                // only here, after explicit file choice and confirmation, never while rendering.
                var asset = await api.UploadAssetAsync(slot.Name, slot.Mime, slot.Bytes!, ct);
                if (asset == null || string.IsNullOrWhiteSpace(asset.AssetId))
                    throw new ServiceError("本地图片加密保存失败，输入已保留。");
                uploadedAssets.Add(asset.AssetId);
                uploadedByToken[token] = asset.AssetId;
                image.AssetId = asset.AssetId;
                if (!string.IsNullOrWhiteSpace(asset.Name)) image.Name = asset.Name;
                image.Alt = string.IsNullOrWhiteSpace(image.Alt) ? image.Name : image.Alt;
            }
            var envelope = await api.CreateEntryAsync(
                blocks, note, subject, topic, tags, mastery, source, ct);
            if (!IsExcerptEditorOpen || ct.IsCancellationRequested) return;
            if (envelope == null) throw new ServiceError("本地服务返回为空，请稍后重试。");
            if (envelope.Duplicate)
            {
                var duplicateMessage = string.IsNullOrWhiteSpace(envelope.Message)
                    ? "整理本中已有相同内容，未重复保存。可修改内容后重试，或取消保留现状。"
                    : envelope.Message!;
                ShowExcerptStatus(duplicateMessage + " 输入已保留。", true);
                return;
            }
            if (envelope.Entry == null || string.IsNullOrWhiteSpace(envelope.Entry.Id))
                throw new ServiceError("保存结果无效，请稍后重试。");
            entrySaved = true;
            CloseExcerptEditor();
            ShowExcerptToast();
        }
        catch (OperationCanceledException)
        {
            if (IsExcerptEditorOpen) ShowExcerptStatus("保存已取消或超时，输入已保留，可重试。", true);
        }
        catch (Exception ex)
        {
            if (IsExcerptEditorOpen)
                ShowExcerptStatus("保存失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 输入已保留。", true);
        }
        finally
        {
            if (!entrySaved && uploadedAssets.Count > 0)
                await CleanupExcerptAssetsAsync(uploadedAssets);
            if (IsExcerptEditorOpen) SetExcerptBusy(false);
        }
    }

    private async Task CleanupExcerptAssetsAsync(IEnumerable<string> assetIds)
    {
        try
        {
            var api = new StudioApi(service);
            foreach (var id in assetIds)
            {
                try { await api.DeleteAssetAsync(id, CancellationToken.None); }
                catch { }
            }
        }
        catch { }
    }

    private void CloseExcerptEditor()
    {
        CancelExcerptCts();
        excerptTagLoadVersion++;
        excerptEditorBusy = false;
        excerptTagBusy = false;
        excerptTagsLoading = false;
        ExcerptEditor.IsEnabled = true;
        ExcerptEditor.BeginAnimation(OpacityProperty, null);
        if (ExcerptEditor.RenderTransform is TranslateTransform { IsFrozen: false } offset)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
        }
        ExcerptEditor.Visibility = Visibility.Collapsed;
        excerptSuppressEvents = true;
        try
        {
            ExcerptContent.Text = "";
            ExcerptPreview.Text = "";
            ExcerptSubject.Text = "";
            ExcerptTopic.Text = "";
            ExcerptNote.Text = "";
            ExcerptNewTag.Text = "";
            ExcerptStatus.Text = "";
            ExcerptTagNotice.Text = "";
            ExcerptQuestion.Text = "";
            ExcerptQuestion.ToolTip = null;
            ExcerptSourceMeta.Text = "";
            ExcerptSourceMeta.ToolTip = null;
            ExcerptMastery.SelectedValue = "unmarked";
            ExcerptTagsPanel.Children.Clear();
        }
        finally { excerptSuppressEvents = false; }
        excerptAvailableTags.Clear();
        excerptSelectedTagIds.Clear();
        excerptDraftImages.Clear();
        ExcerptImageRows.Children.Clear();
        ExcerptImagesPanel.Visibility = Visibility.Collapsed;
        excerptDraftSource = null;
        excerptDraftQuestion = "";
        excerptDraftMessageIndex = -1;
        excerptDraftAccount = "";
        ExcerptSave.Content = "确认保存";
        ExcerptSave.IsEnabled = false;
        ExcerptCreateTag.IsEnabled = false;
    }

    private void CancelExcerptCts()
    {
        var cts = excerptCts;
        excerptCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void CancelExcerptForClose()
    {
        excerptTagLoadVersion++;
        ExcerptEditor.IsEnabled = true;
        CancelExcerptCts();
        excerptToastTimer?.Stop();
        excerptEditorBusy = false;
        excerptTagBusy = false;
    }

    private void ShowExcerptToast()
    {
        excerptToastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
        excerptToastTimer.Stop();
        excerptToastTimer.Tick -= ExcerptToastTick;
        excerptToastTimer.Tick += ExcerptToastTick;
        ExcerptToast.Visibility = Visibility.Visible;
        ExcerptToast.BeginAnimation(OpacityProperty, null);
        Motion.Enter(ExcerptToast, 4, Motion.Feedback);
        excerptToastTimer.Start();
    }

    private void ExcerptToastTick(object? sender, EventArgs e)
    {
        excerptToastTimer?.Stop();
        ExcerptToast.BeginAnimation(OpacityProperty, null);
        ExcerptToast.Visibility = Visibility.Collapsed;
    }
}
