using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace FinEduApp
{
    /// <summary>
    /// Modal editor used both for creating and for editing a notebook entry.
    /// All state lives in memory until the user saves; failures (validation, duplicate, network, auth)
    /// never clear the inputs and never close the window. Newly uploaded image assets that were not
    /// saved with an entry are deleted on a best-effort basis.
    /// </summary>
    public partial class EntryEditorWindow : Window
    {
        // ------------------------------------------------------------------
        // Nested model
        // ------------------------------------------------------------------
        private sealed class BlockEditor
        {
            public string Kind = "text";
            public Border Card = null!;
            public TextBlock Title = null!;
            public TextBlock Error = null!;
            public Button MoveUp = null!;
            public Button MoveDown = null!;
            public Button Delete = null!;
            public TextBox? Main;
            public TextBox? Second;
            public TextBox? AltBox;
            public CheckBox? OrderedCheck;
            public Image? PreviewImage;
            public TextBlock? PreviewStatus;
            public TextBlock? NameText;
            public string? AssetId;
            public string? Name;
            public string? AssetMime;
            public byte[]? PreviewBytes;
            public bool IsNewAsset;
            public bool PreviewRequested;
        }

        private enum BannerKind { Info, Error, Warning }

        private const string ImageFilter = "图片文件 (*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif";
        private const int TableMaxRows = 100;
        private const int TableMaxCols = 20;

        // ------------------------------------------------------------------
        // Brushes
        // ------------------------------------------------------------------
        private static readonly SolidColorBrush InkBrush = NotebookShared.Brush("#172F39");
        private static readonly SolidColorBrush MutedBrush = NotebookShared.Brush("#5B727B");
        private static readonly SolidColorBrush TealBrush = NotebookShared.Brush("#006C63");
        private static readonly SolidColorBrush LineBrush = NotebookShared.Brush("#DCE5E6");
        private static readonly SolidColorBrush DangerBrush = NotebookShared.Brush("#A23B2A");
        private static readonly SolidColorBrush WarnInkBrush = NotebookShared.Brush("#7A5210");

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------
        private readonly StudioApi _api;
        private readonly StudioEntry? _entry;
        private readonly StudioSource? _source;
        private readonly string? _question;
        private readonly bool _isEdit;
        private readonly List<BlockEditor> _blocks = new();
        private readonly List<StudioTag> _tags = new();
        private readonly HashSet<string> _selectedTagIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingDeletes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _uploadedNewAssets = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource _tagCts = new();
        private readonly CancellationTokenSource _previewCts = new();

        private bool _initializing;
        private bool _loaded;
        private bool _closed;
        private bool _dirty;
        private bool _saving;
        private bool _tagsLoading;
        private bool _tagsCreating;
        private bool _buildingTags;
        private int _uploadingCount;
        private bool _savedOk;
        private bool _allowClose;
        private BannerKind? _bannerKind;

        /// <summary>The created or updated entry after a successful save; null otherwise.</summary>
        internal StudioEntry? SavedEntry { get; private set; }

        // ------------------------------------------------------------------
        // Construction
        // ------------------------------------------------------------------
        internal EntryEditorWindow(StudioApi api, IReadOnlyList<StudioBlock>? initialBlocks = null, StudioEntry? entry = null,
            StudioSource? source = null, string? question = null, IReadOnlyList<StudioTag>? tags = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _entry = entry;
            _source = source;
            _question = question;
            _isEdit = entry is not null;

            InitializeComponent();
            _initializing = true;

            var title = _isEdit ? "编辑整理条目" : "新建整理条目";
            Title = title;
            CaptionTitle.Text = title;
            Heading.Text = title;
            SubHeading.Text = _isEdit
                ? "修改后会更新原条目；编辑不会更改来源、创建时间。"
                : "内容按块整理，保存到仅本机加密的整理本，教师不可访问。";

            // ---- source card (read-only snapshot; never editable / forgeable) ----
            var effectiveQuestion = _isEdit ? _entry!.Source?.Question : (_question ?? _source?.Question);
            var effectiveSource = _isEdit ? _entry!.Source : _source;
            if (effectiveSource is not null || !string.IsNullOrWhiteSpace(effectiveQuestion))
            {
                SourceCard.Visibility = Visibility.Visible;
                var full = (effectiveQuestion ?? "").Trim();
                var summary = StudioExcerpt.SingleLine(full, 400);
                SourceQuestion.Text = summary.Length > 0 ? "问题：" + summary : "问题：（未提供问题摘要）";
                SourceQuestion.ToolTip = full.Length > summary.Length ? full : null;
                var when = NotebookShared.FormatTime(effectiveSource?.At);
                SourceTime.Text = when.Length > 0 ? "摘录于 " + when : "";
                SourceTime.Visibility = when.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                SourceHint.Text = _isEdit
                    ? "来源保持原样，不会因编辑而改变；如需清除已失效的来源，请关闭编辑器后在整理本卡片上操作。"
                    : "来源会随条目一起保存；保存后可在整理本中返回原回答。";
            }

            // ---- mastery ----
            MasteryBox.ItemsSource = NotebookShared.MasteryChoices;
            MasteryBox.SelectedIndex = 0;
            var masteryValue = _isEdit ? (_entry!.Mastery ?? "unmarked") : "unmarked";
            for (var i = 0; i < NotebookShared.MasteryChoices.Count; i++)
            {
                if (NotebookShared.MasteryChoices[i].Value == masteryValue) { MasteryBox.SelectedIndex = i; break; }
            }

            // ---- tags ----
            foreach (var tag in (tags ?? Array.Empty<StudioTag>()).Concat(_isEdit ? (_entry!.Tags ?? new List<StudioTag>()) : Array.Empty<StudioTag>()))
            {
                if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                if (_tags.All(t => t.Id != tag.Id)) _tags.Add(tag);
            }
            if (_isEdit && _entry!.Tags is not null)
            {
                foreach (var tag in _entry.Tags)
                {
                    if (tag is not null && !string.IsNullOrEmpty(tag.Id)) _selectedTagIds.Add(tag.Id);
                }
            }
            RebuildTagChecks();
            TagsHint.Text = "正在读取标签…";
            RetryTagsButton.Visibility = Visibility.Collapsed;

            // ---- metadata ----
            NoteBox.Text = _isEdit ? (_entry!.Note ?? "") : "";
            SubjectBox.Text = _isEdit && !string.IsNullOrWhiteSpace(_entry!.Subject) ? _entry.Subject : "未分类";
            TopicBox.Text = _isEdit && !string.IsNullOrWhiteSpace(_entry!.Topic) ? _entry.Topic : "未分类";

            // ---- content blocks ----
            var truncated = false;
            if (_isEdit)
            {
                foreach (var block in _entry!.Blocks ?? new List<StudioBlock>())
                {
                    if (block is null || _blocks.Count >= NotebookShared.MaxBlocks) continue;
                    AddInitialBlock(block);
                }
            }
            else if (initialBlocks is not null)
            {
                foreach (var block in initialBlocks)
                {
                    if (block is null) continue;
                    if (_blocks.Count >= NotebookShared.MaxBlocks) { truncated = true; break; }
                    AddInitialBlock(block);
                }
            }

            _dirty = !_isEdit && _blocks.Count > 0;
            _initializing = false;

            UpdateBlocksChrome();
            UpdateBusyState();
            if (truncated)
            {
                ShowBanner("摘录内容超过 " + NotebookShared.MaxBlocks + " 个内容块，仅载入前 " + NotebookShared.MaxBlocks + " 块，请检查后再保存。", BannerKind.Warning);
            }

            Loaded += OnWindowLoaded;
        }

        private void AddInitialBlock(StudioBlock block)
        {
            var kind = (block.Type ?? "").Trim().ToLowerInvariant();
            if (kind is not ("text" or "quote" or "formula" or "code" or "list" or "table" or "image"))
            {
                // Unknown/future block type: degrade to an editable text block instead of losing content.
                kind = "text";
            }
            var editor = CreateBlockEditor(kind, block);
            _blocks.Add(editor);
            BlocksPanel.Children.Add(editor.Card);
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------
        private async void OnWindowLoaded(object? sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var first = _blocks.FirstOrDefault()?.Main;
                if (first is not null)
                {
                    first.Focus();
                    first.CaretIndex = first.Text?.Length ?? 0;
                }
                else
                {
                    NoteBox.Focus();
                }
            }
            catch { /* focus is best effort */ }
            await LoadTagsAsync();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_savedOk || _allowClose)
            {
                base.OnClosing(e);
                return;
            }

            if (_saving || _uploadingCount > 0)
            {
                e.Cancel = true;
                ShowBanner(_saving ? "正在保存，请稍候…保存完成前不要关闭窗口。" : "图片正在上传，请稍候再关闭窗口；已填写的内容不会丢失。", BannerKind.Info);
                return;
            }

            if (_dirty)
            {
                var answer = MessageBox.Show(this, "放弃未保存的修改？", "关闭整理条目", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            _allowClose = true;
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            try { _tagCts.Cancel(); } catch { /* ignore */ }
            try { _previewCts.Cancel(); } catch { /* ignore */ }
            if (!_savedOk)
            {
                // Cancelled / closed without saving: best-effort cleanup of every asset uploaded in this session.
                _ = CleanupAssetsAsync(discardAll: true);
            }
            base.OnClosed(e);
        }

        // ------------------------------------------------------------------
        // Banner / busy / dirty helpers
        // ------------------------------------------------------------------
        private void MarkDirty()
        {
            if (_initializing || _saving || _savedOk || _closed) return;
            _dirty = true;
        }

        private void HideTransientBanner()
        {
            if (_initializing || _saving || _savedOk || _closed || _uploadingCount > 0) return;
            if (_bannerKind is BannerKind.Error or BannerKind.Warning) HideBanner();
        }

        private void ShowBanner(string message, BannerKind kind)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                HideBanner();
                return;
            }
            _bannerKind = kind;
            switch (kind)
            {
                case BannerKind.Error:
                    Banner.Background = NotebookShared.Brush("#FDF0EC");
                    Banner.BorderBrush = NotebookShared.Brush("#F2C9BF");
                    BannerText.Foreground = NotebookShared.Brush("#8F2F1E");
                    break;
                case BannerKind.Warning:
                    Banner.Background = NotebookShared.Brush("#FFF7E6");
                    Banner.BorderBrush = NotebookShared.Brush("#F0D9A8");
                    BannerText.Foreground = WarnInkBrush;
                    break;
                default:
                    Banner.Background = NotebookShared.Brush("#EAF6F3");
                    Banner.BorderBrush = NotebookShared.Brush("#BFE3DC");
                    BannerText.Foreground = NotebookShared.Brush("#00564F");
                    break;
            }
            BannerText.Text = message;
            AutomationProperties.SetName(BannerText, message);
            Banner.Visibility = Visibility.Visible;
        }

        private void HideBanner()
        {
            _bannerKind = null;
            Banner.Visibility = Visibility.Collapsed;
            BannerText.Text = "";
        }

        private void UpdateBusyState()
        {
            var busy = _saving || _uploadingCount > 0 || _savedOk || _closed;
            SaveButton.IsEnabled = !busy;
            SaveButton.Content = _saving ? "保存中…" : "保存";
            CancelButton.IsEnabled = !(_saving || _uploadingCount > 0 || _savedOk || _closed);
            foreach (var child in AddBlockBar.Children)
            {
                if (child is Button button) button.IsEnabled = !busy;
            }
            CreateTagButton.IsEnabled = !(_saving || _tagsCreating || _uploadingCount > 0 || _closed);
            CreateTagButton.Content = _tagsCreating ? "新建中…" : "新建并勾选";
        }

        // ------------------------------------------------------------------
        // Standard form handlers
        // ------------------------------------------------------------------
        private void FormTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_initializing) return;
            MarkDirty();
            HideTransientBanner();
        }

        private void MasteryChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            MarkDirty();
            HideTransientBanner();
        }

        // ------------------------------------------------------------------
        // Tags
        // ------------------------------------------------------------------
        private async Task LoadTagsAsync()
        {
            if (_tagsLoading || _closed) return;
            _tagsLoading = true;
            TagsHint.Visibility = Visibility.Visible;
            TagsHint.Foreground = MutedBrush;
            TagsHint.Text = "正在读取标签…";
            RetryTagsButton.Visibility = Visibility.Collapsed;
            try
            {
                var list = await _api.ListTagsAsync(_tagCts.Token);
                if (_closed) return;
                var merged = new List<StudioTag>();
                foreach (var tag in list?.Items ?? new List<StudioTag>())
                {
                    if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                    if (merged.All(t => t.Id != tag.Id)) merged.Add(tag);
                }
                _tags.Clear();
                _tags.AddRange(merged);
                RebuildTagChecks();
                TagsHint.Foreground = MutedBrush;
                TagsHint.Text = merged.Count == 0
                    ? "还没有标签。可在下方输入名称新建并勾选。"
                    : "已读取 " + merged.Count + " 个标签，可多选；未勾选即不关联标签。";
                RetryTagsButton.Visibility = Visibility.Collapsed;
            }
            catch (OperationCanceledException)
            {
                if (!_closed)
                {
                    TagsHint.Foreground = DangerBrush;
                    TagsHint.Text = "标签读取超时，可点击重试；仍可保存条目。";
                    RetryTagsButton.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                if (_closed) return;
                TagsHint.Foreground = DangerBrush;
                TagsHint.Text = _tags.Count == 0
                    ? "标签读取失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 仍可保存条目，未选择任何标签。"
                    : "标签刷新失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 当前显示的是进入编辑器时的标签列表。";
                RetryTagsButton.Visibility = Visibility.Visible;
            }
            finally
            {
                _tagsLoading = false;
            }
        }

        private void RebuildTagChecks()
        {
            _buildingTags = true;
            try
            {
                TagsPanel.Children.Clear();
                var index = 0;
                foreach (var tag in _tags)
                {
                    if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                    var id = tag.Id;
                    var box = new CheckBox
                    {
                        Content = tag.Name ?? "",
                        IsChecked = _selectedTagIds.Contains(id),
                        Margin = new Thickness(0, 0, 16, 7),
                        FontSize = 13,
                        Foreground = InkBrush,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Cursor = Cursors.Hand,
                    };
                    AutomationProperties.SetAutomationId(box, "EditorTag_" + index);
                    AutomationProperties.SetName(box, "标签：" + (tag.Name ?? ""));
                    box.Checked += (_, _) => OnTagToggled(id, true);
                    box.Unchecked += (_, _) => OnTagToggled(id, false);
                    TagsPanel.Children.Add(box);
                    index++;
                }
            }
            finally
            {
                _buildingTags = false;
            }
        }

        private void OnTagToggled(string id, bool selected)
        {
            if (_buildingTags) return;
            if (selected) _selectedTagIds.Add(id);
            else _selectedTagIds.Remove(id);
            if (!_initializing)
            {
                ClearBlockErrors();
                MarkDirty();
                HideTransientBanner();
            }
        }

        private void ShowTagMessage(string message, bool isError)
        {
            TagError.Text = message;
            TagError.Foreground = isError ? DangerBrush : TealBrush;
            TagError.Visibility = Visibility.Visible;
            AutomationProperties.SetName(TagError, message);
        }

        private void HideTagMessage()
        {
            TagError.Visibility = Visibility.Collapsed;
            TagError.Text = "";
        }

        private async void RetryTagsClick(object sender, RoutedEventArgs e) => await LoadTagsAsync();

        private void NewTagKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = CreateTagAsync();
        }

        private async void CreateTagClick(object sender, RoutedEventArgs e) => await CreateTagAsync();

        private async Task CreateTagAsync()
        {
            if (_saving || _closed || _tagsCreating) return;
            var raw = NewTagBox.Text ?? "";
            var error = NotebookShared.ValidateTagName(raw);
            if (error is not null)
            {
                ShowTagMessage(error, isError: true);
                NewTagBox.Focus();
                return;
            }
            var name = raw.Trim();
            var existing = _tags.FirstOrDefault(t => string.Equals((t.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                _selectedTagIds.Add(existing.Id);
                RebuildTagChecks();
                NewTagBox.Text = "";
                MarkDirty();
                ShowTagMessage("标签“" + existing.Name + "”已存在，已为你勾选。", isError: false);
                return;
            }

            _tagsCreating = true;
            UpdateBusyState();
            try
            {
                var env = await _api.CreateTagAsync(name, _tagCts.Token);
                if (_closed) return;
                var tag = env?.Tag;
                if (tag is null || string.IsNullOrEmpty(tag.Id) || string.IsNullOrWhiteSpace(tag.Name))
                {
                    throw new ServiceError("新建标签失败：服务未返回标签信息，请稍后重试。");
                }
                if (_tags.All(t => t.Id != tag.Id)) _tags.Add(tag);
                _selectedTagIds.Add(tag.Id);
                RebuildTagChecks();
                NewTagBox.Text = "";
                MarkDirty();
                ShowTagMessage("已新建并勾选标签“" + tag.Name + "”。", isError: false);
            }
            catch (OperationCanceledException)
            {
                if (!_closed) ShowTagMessage("新建标签超时，请重试；名称已保留在输入框中。", isError: true);
            }
            catch (Exception ex)
            {
                if (_closed) return;
                ShowTagMessage("新建标签失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 名称已保留在输入框中。", isError: true);
            }
            finally
            {
                _tagsCreating = false;
                if (!_closed) UpdateBusyState();
            }
        }

        // ------------------------------------------------------------------
        // Block editor construction
        // ------------------------------------------------------------------
        private static string LabelOf(string kind) => kind switch
        {
            "text" => "文字",
            "quote" => "引用",
            "formula" => "公式",
            "code" => "代码",
            "list" => "列表",
            "table" => "表格",
            "image" => "图片",
            _ => "内容",
        };

        private static TextBlock HintLine(string text) => new()
        {
            Text = text,
            FontSize = 12,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Margin = new Thickness(0, 0, 0, 7),
        };

        private static TextBlock FieldLabel(string text) => new()
        {
            Text = text,
            FontSize = 12.5,
            Foreground = MutedBrush,
            Margin = new Thickness(0, 8, 0, 5),
        };

        private Button MakeSmallButton(string content, string autoId, string name)
        {
            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("CardButton"),
                Margin = new Thickness(6, 0, 0, 0),
            };
            AutomationProperties.SetAutomationId(button, autoId);
            AutomationProperties.SetName(button, name);
            return button;
        }

        private TextBox MakeBox(bool multiline, string autoId, string name, bool mono = false, int maxLength = 0, double minHeight = 0)
        {
            var box = new TextBox
            {
                Style = (Style)FindResource("Field"),
                AcceptsReturn = multiline,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                FontSize = 13.5,
                VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            };
            if (multiline)
            {
                box.MinHeight = minHeight > 0 ? minHeight : 84;
                box.MaxHeight = 280;
                box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                box.Padding = new Thickness(10, 8, 10, 8);
            }
            else
            {
                box.MinHeight = 36;
                box.Padding = new Thickness(10, 6, 10, 6);
            }
            if (mono) box.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
            if (maxLength > 0) box.MaxLength = maxLength;
            AutomationProperties.SetAutomationId(box, autoId);
            AutomationProperties.SetName(box, name);
            box.TextChanged += (_, _) =>
            {
                ClearBlockErrors();
                MarkDirty();
                HideTransientBanner();
            };
            return box;
        }

        private Border BuildCardShell(BlockEditor b, out StackPanel body)
        {
            body = new StackPanel();
            b.Title = new TextBlock
            {
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TealBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            b.MoveUp = MakeSmallButton("上移", "EditorBlockUp", "上移该内容块");
            b.MoveDown = MakeSmallButton("下移", "EditorBlockDown", "下移该内容块");
            b.Delete = MakeSmallButton("删除", "EditorBlockDelete", "删除该内容块");
            b.MoveUp.Click += (_, _) => MoveBlock(b, -1);
            b.MoveDown.Click += (_, _) => MoveBlock(b, 1);
            b.Delete.Click += (_, _) => RemoveBlock(b);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(b.MoveUp);
            buttons.Children.Add(b.MoveDown);
            buttons.Children.Add(b.Delete);
            var header = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(buttons, Dock.Right);
            header.Children.Add(buttons);
            header.Children.Add(b.Title);
            body.Children.Add(header);

            b.Error = new TextBlock
            {
                FontSize = 12,
                Foreground = DangerBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Margin = new Thickness(0, 8, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            body.Children.Add(b.Error);

            b.Card = new Border
            {
                Background = Brushes.White,
                BorderBrush = LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 11, 14, 13),
                Margin = new Thickness(0, 0, 0, 10),
                Child = body,
            };
            return b.Card;
        }

        private BlockEditor CreateBlockEditor(string kind, StudioBlock? source)
        {
            var b = new BlockEditor { Kind = kind };
            BuildCardShell(b, out var body);

            switch (kind)
            {
                case "text":
                {
                    body.Children.Add(HintLine("支持多行文字；保存后会按原顺序显示在整理本卡片中。"));
                    b.Main = MakeBox(true, "EditorBlockText", "文字内容", maxLength: NotebookShared.MaxTextLength);
                    b.Main.Text = source?.Text ?? "";
                    body.Children.Add(b.Main);
                    break;
                }
                case "quote":
                {
                    body.Children.Add(HintLine("摘录一段原文或重点句作为引用。"));
                    b.Main = MakeBox(true, "EditorBlockQuote", "引用内容", maxLength: NotebookShared.MaxTextLength, minHeight: 68);
                    b.Main.Text = source?.Text ?? "";
                    body.Children.Add(b.Main);
                    break;
                }
                case "formula":
                {
                    body.Children.Add(FieldLabel("LaTeX（必填；保留可还原的公式源码）"));
                    b.Main = MakeBox(true, "EditorFormulaLatex", "公式 LaTeX", mono: true, minHeight: 64);
                    b.Main.Text = source?.Latex ?? "";
                    body.Children.Add(b.Main);
                    body.Children.Add(FieldLabel("兜底纯文本（必填；公式无法渲染时显示）"));
                    b.Second = MakeBox(true, "EditorFormulaFallback", "公式兜底纯文本", minHeight: 56);
                    b.Second.Text = source?.Fallback ?? "";
                    body.Children.Add(b.Second);
                    break;
                }
                case "code":
                {
                    body.Children.Add(FieldLabel("代码内容（必填）"));
                    b.Main = MakeBox(true, "EditorCodeText", "代码内容", mono: true, maxLength: NotebookShared.MaxTextLength, minHeight: 104);
                    b.Main.Text = source?.Text ?? "";
                    body.Children.Add(b.Main);
                    body.Children.Add(FieldLabel("语言（可选，如 python / csharp / sql；留空按 text 保存）"));
                    b.Second = MakeBox(false, "EditorCodeLanguage", "代码语言", mono: true);
                    b.Second.Text = source?.Language ?? "";
                    body.Children.Add(b.Second);
                    break;
                }
                case "list":
                {
                    body.Children.Add(HintLine("每行一项；空行会被忽略。"));
                    b.Main = MakeBox(true, "EditorListItems", "列表项，每行一项", maxLength: NotebookShared.MaxTextLength);
                    b.Main.Text = source?.Items is null ? "" : string.Join("\n", source.Items);
                    body.Children.Add(b.Main);
                    b.OrderedCheck = new CheckBox
                    {
                        Content = "有序列表（1. 2. 3. …）",
                        IsChecked = source?.Ordered == true,
                        Margin = new Thickness(0, 9, 0, 0),
                        FontSize = 13,
                        Foreground = InkBrush,
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    AutomationProperties.SetAutomationId(b.OrderedCheck, "EditorListOrdered");
                    AutomationProperties.SetName(b.OrderedCheck, "有序列表");
                    b.OrderedCheck.Checked += (_, _) => { ClearBlockErrors(); MarkDirty(); HideTransientBanner(); };
                    b.OrderedCheck.Unchecked += (_, _) => { ClearBlockErrors(); MarkDirty(); HideTransientBanner(); };
                    body.Children.Add(b.OrderedCheck);
                    break;
                }
                case "table":
                {
                    body.Children.Add(HintLine("每行一条记录，单元格用 | 分隔；首行作为表头。空单元格允许，但每行的列数必须一致。\n示例：\n名称 | 说明\n资产 | 资源\n名称 |  | 备注"));
                    b.Main = MakeBox(true, "EditorTableRows", "表格内容，每行一条记录，单元格用 | 分隔", mono: true, maxLength: NotebookShared.MaxTextLength, minHeight: 110);
                    b.Main.Text = source?.Rows is null ? "" : string.Join("\n", source.Rows.Select(r => string.Join(" | ", r ?? new List<string>())));
                    body.Children.Add(b.Main);
                    break;
                }
                case "image":
                {
                    b.AssetId = source?.AssetId;
                    b.Name = source?.Name ?? "";
                    b.IsNewAsset = false;

                    b.PreviewImage = new Image
                    {
                        MaxHeight = 220,
                        MaxWidth = 520,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Visibility = Visibility.Collapsed,
                        Margin = new Thickness(0, 2, 0, 6),
                    };
                    RenderOptions.SetBitmapScalingMode(b.PreviewImage, BitmapScalingMode.HighQuality);
                    b.PreviewStatus = new TextBlock
                    {
                        FontSize = 12,
                        Foreground = MutedBrush,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 0, 6),
                        Text = "正在加载图片预览…",
                    };
                    var previewHost = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
                    previewHost.Children.Add(b.PreviewImage);
                    previewHost.Children.Add(b.PreviewStatus);
                    body.Children.Add(previewHost);

                    var replace = MakeSmallButton("更换图片…", "EditorImageReplace", "更换图片");
                    replace.Margin = new Thickness(0, 0, 0, 0);
                    replace.Padding = new Thickness(12, 5, 12, 5);
                    replace.Click += async (_, _) => await ReplaceImageAsync(b);
                    var retry = MakeSmallButton("重试预览", "EditorImageRetryPreview", "重试加载图片预览");
                    retry.Click += (_, _) => { b.PreviewRequested = false; LoadPreview(b); };
                    b.NameText = new TextBlock
                    {
                        Text = "文件：" + (string.IsNullOrEmpty(b.Name) ? "（未命名）" : b.Name),
                        FontSize = 12,
                        Foreground = MutedBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(10, 0, 0, 0),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
                    row.Children.Add(replace);
                    row.Children.Add(retry);
                    row.Children.Add(b.NameText);
                    body.Children.Add(row);

                    body.Children.Add(FieldLabel("图片说明（alt，可选；会显示在整理本中）"));
                    b.AltBox = MakeBox(false, "EditorImageAlt", "图片说明 alt");
                    b.AltBox.Text = source?.Alt ?? "";
                    body.Children.Add(b.AltBox);
                    break;
                }
            }
            return b;
        }

        private void AddNewBlock(string kind)
        {
            if (_saving || _closed || _uploadingCount > 0) return;
            if (_blocks.Count >= NotebookShared.MaxBlocks)
            {
                ShowBanner("最多添加 " + NotebookShared.MaxBlocks + " 个内容块，请先删除部分内容块后再添加。", BannerKind.Error);
                return;
            }
            var b = CreateBlockEditor(kind, null);
            _blocks.Add(b);
            BlocksPanel.Children.Add(b.Card);
            ClearBlockErrors();
            HideBanner();
            FooterStatus.Text = "";
            MarkDirty();
            UpdateBlocksChrome();
            try
            {
                b.Card.BringIntoView();
                b.Main?.Focus();
            }
            catch { /* best effort */ }
        }

        private void AddTextClick(object sender, RoutedEventArgs e) => AddNewBlock("text");
        private void AddFormulaClick(object sender, RoutedEventArgs e) => AddNewBlock("formula");
        private void AddTableClick(object sender, RoutedEventArgs e) => AddNewBlock("table");
        private void AddCodeClick(object sender, RoutedEventArgs e) => AddNewBlock("code");
        private void AddListClick(object sender, RoutedEventArgs e) => AddNewBlock("list");
        private void AddQuoteClick(object sender, RoutedEventArgs e) => AddNewBlock("quote");
        private async void AddImageClick(object sender, RoutedEventArgs e) => await AddImageAsync();

        private void UpdateBlocksChrome()
        {
            BlocksEmptyHint.Visibility = _blocks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            for (var i = 0; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                if (b.Title is not null) b.Title.Text = "第 " + (i + 1) + " 块 · " + LabelOf(b.Kind);
                if (b.MoveUp is not null) b.MoveUp.IsEnabled = i > 0;
                if (b.MoveDown is not null) b.MoveDown.IsEnabled = i < _blocks.Count - 1;
            }
        }

        private void ClearBlockErrors()
        {
            foreach (var b in _blocks)
            {
                if (b.Error is not null)
                {
                    b.Error.Visibility = Visibility.Collapsed;
                    b.Error.Text = "";
                }
            }
        }

        private void MoveBlock(BlockEditor b, int delta)
        {
            if (_saving || _closed || _uploadingCount > 0) return;
            var i = _blocks.IndexOf(b);
            if (i < 0) return;
            var j = i + delta;
            if (j < 0 || j >= _blocks.Count) return;
            _blocks[i] = _blocks[j];
            _blocks[j] = b;
            BlocksPanel.Children.Remove(b.Card);
            BlocksPanel.Children.Insert(j, b.Card);
            ClearBlockErrors();
            MarkDirty();
            UpdateBlocksChrome();
            try { b.Card.BringIntoView(); } catch { /* best effort */ }
        }

        private void RemoveBlock(BlockEditor b)
        {
            if (_saving || _closed || _uploadingCount > 0) return;
            if (!_blocks.Remove(b)) return;
            BlocksPanel.Children.Remove(b.Card);
            if (b.Kind == "image") RetireNewAsset(b);
            ClearBlockErrors();
            HideBanner();
            MarkDirty();
            UpdateBlocksChrome();
        }

        // ------------------------------------------------------------------
        // Images: pick / upload / preview / cleanup
        // ------------------------------------------------------------------
        private async Task AddImageAsync()
        {
            if (_saving || _closed || _uploadingCount > 0) return;
            if (_blocks.Count >= NotebookShared.MaxBlocks)
            {
                ShowBanner("最多添加 " + NotebookShared.MaxBlocks + " 个内容块，请先删除部分内容块后再添加图片。", BannerKind.Error);
                return;
            }
            var path = PickImageFile();
            if (path is null) return;
            await AddImageFromPathAsync(path, replace: null);
        }

        private async Task ReplaceImageAsync(BlockEditor b)
        {
            if (_saving || _closed || _uploadingCount > 0 || !_blocks.Contains(b)) return;
            var path = PickImageFile();
            if (path is null) return;
            await AddImageFromPathAsync(path, replace: b);
        }

        private string? PickImageFile()
        {
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = "选择图片（png / jpg / jpeg / webp / gif，单张不超过 6MB）",
                    Filter = ImageFilter,
                    CheckFileExists = true,
                    Multiselect = false,
                    AddExtension = false,
                };
                return dialog.ShowDialog(this) == true ? dialog.FileName : null;
            }
            catch (Exception ex)
            {
                ShowBanner("无法打开文件选择框：" + NotebookShared.ErrorText(ex, "请稍后重试。"), BannerKind.Error);
                return null;
            }
        }

        private async Task AddImageFromPathAsync(string path, BlockEditor? replace)
        {
            if (_closed || _saving) return;

            var name = Path.GetFileName(path) ?? "";
            var nameError = NotebookShared.ValidateImageName(name);
            if (nameError is not null)
            {
                ShowBanner("无法添加图片：" + nameError, BannerKind.Error);
                return;
            }
            var mime = NotebookShared.ImageMime(name);
            if (mime is null)
            {
                ShowBanner("无法添加图片：仅支持 png、jpeg、jpg、webp、gif 格式。", BannerKind.Error);
                return;
            }

            byte[] data;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    ShowBanner("无法添加图片：找不到所选文件，请重新选择。", BannerKind.Error);
                    return;
                }
                if (info.Length == 0)
                {
                    ShowBanner("无法添加图片：所选文件为空，请重新选择。", BannerKind.Error);
                    return;
                }
                if (info.Length > NotebookShared.MaxImageBytes)
                {
                    ShowBanner("无法添加图片：单张图片不能超过 6MB。", BannerKind.Error);
                    return;
                }
                data = await File.ReadAllBytesAsync(path).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                if (_closed) return;
                ShowBanner("读取图片文件失败：" + NotebookShared.ErrorText(ex, "请检查文件后重试。"), BannerKind.Error);
                return;
            }
            if (_closed) return;
            if (data.Length == 0)
            {
                ShowBanner("无法添加图片：所选文件为空，请重新选择。", BannerKind.Error);
                return;
            }
            if (data.Length > NotebookShared.MaxImageBytes)
            {
                ShowBanner("无法添加图片：单张图片不能超过 6MB。", BannerKind.Error);
                return;
            }
            if (replace is null && _blocks.Count >= NotebookShared.MaxBlocks)
            {
                ShowBanner("最多添加 " + NotebookShared.MaxBlocks + " 个内容块，无法再添加图片。", BannerKind.Error);
                return;
            }
            if (replace is not null && !_blocks.Contains(replace)) return;

            _uploadingCount++;
            UpdateBusyState();
            ShowBanner("正在上传图片“" + name + "”…", BannerKind.Info);
            FooterStatus.Text = "正在上传图片“" + name + "”…";
            StudioAsset? asset;
            try
            {
                asset = await _api.UploadAssetAsync(name, mime, data).ConfigureAwait(true);
                if (asset is null || string.IsNullOrWhiteSpace(asset.AssetId))
                {
                    throw new ServiceError("服务未返回图片资产信息，请稍后重试。");
                }
            }
            catch (Exception ex)
            {
                _uploadingCount--;
                if (_closed) return;
                UpdateBusyState();
                var msg = NotebookShared.ErrorText(ex, "请稍后重试。");
                var prefix = ex is AuthRequired
                    ? "登录已失效，图片未上传："
                    : (replace is null ? "图片上传失败，未添加该图片块：" : "更换图片失败，已保留原图片：");
                ShowBanner(prefix + msg + " 其他已填内容不受影响。", BannerKind.Error);
                FooterStatus.Text = "图片上传失败，已填内容已保留。";
                return;
            }

            _uploadingCount--;
            if (_closed)
            {
                // The editor went away while the upload was in flight: this asset is unreferenced.
                _ = DeleteAssetBestEffortAsync(asset.AssetId);
                return;
            }
            if (replace is not null && !_blocks.Contains(replace))
            {
                _ = DeleteAssetBestEffortAsync(asset.AssetId);
                return;
            }

            if (replace is null)
            {
                var b = CreateBlockEditor("image", null);
                b.AssetId = asset.AssetId;
                b.Name = name;
                b.AssetMime = mime;
                b.IsNewAsset = true;
                b.PreviewBytes = data;
                if (b.NameText is not null) b.NameText.Text = "文件：" + name;
                _uploadedNewAssets[asset.AssetId] = name;
                _blocks.Add(b);
                BlocksPanel.Children.Add(b.Card);
                ClearBlockErrors();
                MarkDirty();
                UpdateBlocksChrome();
                FooterStatus.Text = "已添加图片“" + name + "”。";
                try { b.Card.BringIntoView(); } catch { /* best effort */ }
                LoadPreview(b);
            }
            else
            {
                RetireNewAsset(replace);
                replace.AssetId = asset.AssetId;
                replace.Name = name;
                replace.AssetMime = mime;
                replace.IsNewAsset = true;
                replace.PreviewBytes = data;
                replace.PreviewRequested = false;
                if (replace.NameText is not null) replace.NameText.Text = "文件：" + name;
                if (replace.PreviewStatus is not null)
                {
                    replace.PreviewStatus.Foreground = MutedBrush;
                    replace.PreviewStatus.Text = "正在加载图片预览…";
                }
                if (replace.PreviewImage is not null)
                {
                    replace.PreviewImage.Source = null;
                    replace.PreviewImage.Visibility = Visibility.Collapsed;
                }
                _uploadedNewAssets[asset.AssetId] = name;
                ClearBlockErrors();
                MarkDirty();
                FooterStatus.Text = "已更换图片“" + name + "”。";
                LoadPreview(replace);
            }
            UpdateBusyState();
            HideBanner();
        }

        private async void LoadPreview(BlockEditor b)
        {
            if (b.Kind != "image" || b.PreviewImage is null || b.PreviewStatus is null) return;
            if (b.PreviewRequested) return;
            b.PreviewRequested = true;
            var assetId = b.AssetId;
            if (string.IsNullOrEmpty(assetId))
            {
                b.PreviewStatus.Foreground = DangerBrush;
                b.PreviewStatus.Text = "图片尚未上传成功，暂无预览；请重新选择图片。";
                return;
            }
            b.PreviewImage.Visibility = Visibility.Collapsed;
            b.PreviewStatus.Foreground = MutedBrush;
            b.PreviewStatus.Text = "正在加载图片预览…";
            try
            {
                byte[] bytes;
                if (b.PreviewBytes is { Length: > 0 })
                {
                    bytes = b.PreviewBytes;
                }
                else
                {
                    bytes = await _api.DownloadAssetAsync(assetId, _previewCts.Token).ConfigureAwait(true);
                    if (_closed) return;
                    if (bytes is { Length: > 0 }) b.PreviewBytes = bytes;
                }
                if (bytes is null || bytes.Length == 0) throw new InvalidDataException("图片数据为空。");
                var bmp = NotebookShared.DecodeImage(bytes);
                b.PreviewImage.Source = bmp;
                b.PreviewImage.Visibility = Visibility.Visible;
                b.PreviewStatus.Foreground = MutedBrush;
                b.PreviewStatus.Text = (string.IsNullOrEmpty(b.Name) ? "图片" : b.Name) + " · " + bmp.PixelWidth + " × " + bmp.PixelHeight;
            }
            catch (OperationCanceledException)
            {
                if (!_closed)
                {
                    b.PreviewRequested = false;
                    b.PreviewStatus.Foreground = MutedBrush;
                    b.PreviewStatus.Text = "预览加载已取消，可点击“重试预览”。";
                }
            }
            catch (Exception ex)
            {
                if (_closed) return;
                b.PreviewStatus.Foreground = DangerBrush;
                b.PreviewStatus.Text = "预览加载失败：" + NotebookShared.ErrorText(ex, "图片格式可能不受支持。") + "（不影响保存，图片仍会随条目保存）";
            }
        }

        /// <summary>Marks a newly uploaded asset as no longer referenced by a block and tries to delete it.</summary>
        private void RetireNewAsset(BlockEditor b)
        {
            if (!b.IsNewAsset || string.IsNullOrEmpty(b.AssetId)) return;
            var id = b.AssetId!;
            b.IsNewAsset = false;
            _uploadedNewAssets.Remove(id);
            _pendingDeletes.Add(id);
            _ = DeletePendingAssetAsync(id);
        }

        private async Task DeletePendingAssetAsync(string assetId)
        {
            try
            {
                await _api.DeleteAssetAsync(assetId).ConfigureAwait(true);
                _pendingDeletes.Remove(assetId);
            }
            catch
            {
                // Best effort only; a retry happens when the editor is cancelled/closed.
            }
        }

        private async Task DeleteAssetBestEffortAsync(string assetId)
        {
            try { await _api.DeleteAssetAsync(assetId).ConfigureAwait(true); }
            catch { /* best effort only */ }
        }

        /// <summary>
        /// Deletes assets uploaded in this editor session. discardAll=true removes every new upload
        /// (cancel path); discardAll=false only removes assets that were retired from blocks before a
        /// successful save (assets referenced by the saved entry are kept, old assets are cleaned by the backend).
        /// </summary>
        private async Task CleanupAssetsAsync(bool discardAll)
        {
            var ids = new HashSet<string>(_pendingDeletes, StringComparer.Ordinal);
            if (discardAll)
            {
                foreach (var id in _uploadedNewAssets.Keys) ids.Add(id);
            }
            foreach (var id in ids)
            {
                if (string.IsNullOrEmpty(id)) continue;
                try
                {
                    await _api.DeleteAssetAsync(id).ConfigureAwait(true);
                    _pendingDeletes.Remove(id);
                    _uploadedNewAssets.Remove(id);
                }
                catch
                {
                    // Best effort only: never surface cleanup failures as save failures.
                }
            }
        }

        // ------------------------------------------------------------------
        // Validation: build payload blocks from the editors
        // ------------------------------------------------------------------
        private static string BuildTableText(List<List<string>> rows)
        {
            var sb = new StringBuilder();
            var cols = rows[0].Count;
            void AppendRow(List<string> row)
            {
                sb.Append('|');
                foreach (var cell in row) sb.Append(' ').Append(cell).Append(" |");
                sb.AppendLine();
            }
            AppendRow(rows[0]);
            sb.Append('|');
            for (var i = 0; i < cols; i++) sb.Append(" --- |");
            sb.AppendLine();
            for (var r = 1; r < rows.Count; r++) AppendRow(rows[r]);
            return sb.ToString().TrimEnd();
        }

        private static List<string> SplitTableLine(string line)
        {
            var text = line.Trim();
            if (text.StartsWith("|", StringComparison.Ordinal)) text = text[1..];
            if (text.EndsWith("|", StringComparison.Ordinal) && text.Length > 0) text = text[..^1];
            return text.Split('|').Select(c => c.Trim()).ToList();
        }

        private bool TryBuildBlocks(out List<StudioBlock> blocks, out string error)
        {
            blocks = new List<StudioBlock>();
            error = "";
            foreach (var b in _blocks)
            {
                b.Error.Visibility = Visibility.Collapsed;
                b.Error.Text = "";
            }
            if (_blocks.Count == 0)
            {
                error = "还没有内容块：请至少添加一个内容块（文字、公式、表格、图片、代码、列表或引用）后再保存。";
                return false;
            }
            if (_blocks.Count > NotebookShared.MaxBlocks)
            {
                error = "最多添加 " + NotebookShared.MaxBlocks + " 个内容块，请删除多余的内容块后再保存。";
                return false;
            }

            var total = 0;
            for (var i = 0; i < _blocks.Count; i++)
            {
                var b = _blocks[i];
                var prefix = "第 " + (i + 1) + " 个内容块（" + LabelOf(b.Kind) + "）";
                string? err = null;
                TextBox? focus = null;
                StudioBlock? built = null;
                var measured = 0;

                switch (b.Kind)
                {
                    case "text":
                    case "quote":
                    {
                        var text = b.Main!.Text ?? "";
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            err = prefix + "的内容不能为空，请填写后再保存。";
                            focus = b.Main;
                            break;
                        }
                        built = b.Kind == "text" ? StudioBlock.MakeText(text) : StudioBlock.MakeQuote(text);
                        measured = text.Length;
                        break;
                    }
                    case "formula":
                    {
                        var latex = (b.Main!.Text ?? "").Trim();
                        var fallback = (b.Second!.Text ?? "").Trim();
                        if (latex.Length == 0)
                        {
                            err = prefix + "的 LaTeX 不能为空，请填写可还原的公式源码。";
                            focus = b.Main;
                            break;
                        }
                        if (fallback.Length == 0)
                        {
                            err = prefix + "的兜底纯文本不能为空，请填写公式无法渲染时显示的文字。";
                            focus = b.Second;
                            break;
                        }
                        built = StudioBlock.MakeFormula(latex, fallback);
                        measured = latex.Length + fallback.Length;
                        break;
                    }
                    case "code":
                    {
                        var code = b.Main!.Text ?? "";
                        if (string.IsNullOrWhiteSpace(code))
                        {
                            err = prefix + "的代码内容不能为空，请填写后再保存。";
                            focus = b.Main;
                            break;
                        }
                        var language = (b.Second!.Text ?? "").Trim();
                        if (language.Length == 0) language = "text";
                        built = StudioBlock.MakeCode(language, code);
                        measured = code.Length + language.Length;
                        break;
                    }
                    case "list":
                    {
                        var raw = (b.Main!.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                        var items = raw.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                        if (items.Count == 0)
                        {
                            err = prefix + "至少需要一项内容：请每行填写一项。";
                            focus = b.Main;
                            break;
                        }
                        built = StudioBlock.MakeList(b.OrderedCheck?.IsChecked == true, items);
                        measured = items.Sum(x => x.Length) + items.Count * 2;
                        break;
                    }
                    case "table":
                    {
                        var raw = (b.Main!.Text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
                        var lines = raw.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                        if (lines.Count == 0)
                        {
                            err = prefix + "至少需要 1 行 1 列：请按“表头 | 列”的格式逐行填写，单元格用 | 分隔。";
                            focus = b.Main;
                            break;
                        }
                        if (lines.Count > TableMaxRows)
                        {
                            err = prefix + "最多 " + TableMaxRows + " 行，当前 " + lines.Count + " 行，请精简后再保存。";
                            focus = b.Main;
                            break;
                        }
                        var rows = new List<List<string>>();
                        for (var r = 0; r < lines.Count; r++)
                        {
                            var cells = SplitTableLine(lines[r]);
                            if (r == 0)
                            {
                                if (cells.Count > TableMaxCols)
                                {
                                    err = prefix + "最多 " + TableMaxCols + " 列，当前表头有 " + cells.Count + " 列。";
                                    focus = b.Main;
                                    break;
                                }
                                rows.Add(cells);
                            }
                            else
                            {
                                if (cells.Count != rows[0].Count)
                                {
                                    err = prefix + "第 " + (r + 1) + " 行有 " + cells.Count + " 列，与表头的 " + rows[0].Count +
                                          " 列不一致；请用 | 分隔并保持每行列数相同（空单元格也需保留 |）。";
                                    focus = b.Main;
                                    break;
                                }
                                rows.Add(cells);
                            }
                        }
                        if (err is not null) break;
                        built = StudioBlock.MakeTable(rows);
                        built.Text = BuildTableText(rows);
                        measured = built.Text.Length + rows.Sum(row => row.Sum(cell => cell.Length));
                        break;
                    }
                    case "image":
                    {
                        if (string.IsNullOrEmpty(b.AssetId))
                        {
                            err = prefix + "尚未上传成功，请重新选择图片。";
                            break;
                        }
                        var nameErr = NotebookShared.ValidateImageName(b.Name);
                        if (nameErr is not null)
                        {
                            err = prefix + "的文件名无效：" + nameErr;
                            break;
                        }
                        var alt = (b.AltBox?.Text ?? "").Trim();
                        built = StudioBlock.MakeImage(b.AssetId!, b.Name!, alt);
                        measured = (b.Name?.Length ?? 0) + alt.Length;
                        break;
                    }
                    default:
                    {
                        err = prefix + "的类型不受支持，请删除后重新添加。";
                        break;
                    }
                }

                if (err is not null)
                {
                    error = err;
                    b.Error.Text = err;
                    b.Error.Visibility = Visibility.Visible;
                    try
                    {
                        b.Card.BringIntoView();
                        if (focus is not null)
                        {
                            focus.Focus();
                            focus.SelectAll();
                            focus.BringIntoView();
                        }
                    }
                    catch { /* best effort */ }
                    return false;
                }

                total += measured;
                blocks.Add(built!);
            }

            if (total > NotebookShared.MaxTextLength)
            {
                error = "内容文字总量超过 " + NotebookShared.MaxTextLength + " 字上限（当前约 " + total + " 字），请精简后再保存。";
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // Save
        // ------------------------------------------------------------------
        private async void SaveClick(object sender, RoutedEventArgs e)
        {
            try
            {
                await SaveAsync();
            }
            catch (Exception ex)
            {
                if (_closed) return;
                _saving = false;
                ShowBanner("保存失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 你的输入已保留，可修正后重试。", BannerKind.Error);
                FooterStatus.Text = "保存失败，内容已保留。";
                UpdateBusyState();
            }
        }

        private async void CancelClick(object sender, RoutedEventArgs e)
        {
            if (_saving) return;
            Close();
        }

        private async Task SaveAsync()
        {
            if (_saving || _closed || _savedOk) return;
            if (_uploadingCount > 0)
            {
                ShowBanner("图片仍在上传，请稍候再保存；已填写的内容已保留。", BannerKind.Info);
                return;
            }

            // 1) Validate content blocks (does not touch any text the user typed).
            if (!TryBuildBlocks(out var payload, out var blockError))
            {
                ShowBanner(blockError, BannerKind.Error);
                FooterStatus.Text = "请先修正上面的问题；已填写的内容已保留。";
                return;
            }

            // 2) Validate metadata.
            var note = (NoteBox.Text ?? "").Trim();
            if (note.Length > NotebookShared.MaxNoteLength)
            {
                ShowBanner("备注不能超过 " + NotebookShared.MaxNoteLength + " 字（当前 " + note.Length + " 字），请精简后再保存。", BannerKind.Error);
                NoteBox.Focus();
                return;
            }
            var subject = (SubjectBox.Text ?? "").Trim();
            if (subject.Length == 0) subject = "未分类";
            if (subject.Length > NotebookShared.MaxMetaLength)
            {
                ShowBanner("科目不能超过 " + NotebookShared.MaxMetaLength + " 个字符，请精简后再保存。", BannerKind.Error);
                SubjectBox.Focus();
                return;
            }
            var topic = (TopicBox.Text ?? "").Trim();
            if (topic.Length == 0) topic = "未分类";
            if (topic.Length > NotebookShared.MaxMetaLength)
            {
                ShowBanner("知识点不能超过 " + NotebookShared.MaxMetaLength + " 个字符，请精简后再保存。", BannerKind.Error);
                TopicBox.Focus();
                return;
            }
            var mastery = (MasteryBox.SelectedItem as MasteryChoice)?.Value ?? "unmarked";
            var tagIds = _tags.Where(t => t is not null && _selectedTagIds.Contains(t.Id)).Select(t => t.Id).ToList();

            _saving = true;
            HideBanner();
            FooterStatus.Text = "正在保存，请稍候…";
            UpdateBusyState();

            try
            {
                StudioEntryEnvelope? env;
                if (_isEdit)
                {
                    env = await _api.UpdateEntryAsync(_entry!.Id, payload, note, subject, topic, tagIds, mastery).ConfigureAwait(true);
                }
                else
                {
                    env = await _api.CreateEntryAsync(payload, note, subject, topic, tagIds, mastery, _source).ConfigureAwait(true);
                }
                if (_closed) return;
                if (env is null) throw new ServiceError("保存失败：服务未返回结果，请稍后重试。");

                if (env.Duplicate)
                {
                    _savedOk = false;
                    ShowBanner(_isEdit
                        ? "整理本中已有相同内容，未保存修改。可修改内容后重试。"
                        : "整理本中已有相同内容，未新增。可修改内容后重试。", BannerKind.Warning);
                    FooterStatus.Text = _isEdit ? "未保存修改：已有相同内容。" : "未新增：已有相同内容。";
                    return;
                }

                var saved = env.Entry;
                if (saved is null || string.IsNullOrEmpty(saved.Id))
                {
                    throw new ServiceError("保存失败：服务未返回条目信息，请稍后重试。");
                }

                SavedEntry = saved;
                _savedOk = true;
                _allowClose = true;
                _dirty = false;
                FooterStatus.Text = "已保存。";
                // Assets retired during this editing session are unreferenced now that the entry is saved.
                try { await CleanupAssetsAsync(discardAll: false).ConfigureAwait(true); } catch { /* best effort */ }
                try
                {
                    DialogResult = true;
                }
                catch (InvalidOperationException)
                {
                    Close();
                }
            }
            catch (Exception ex)
            {
                if (_closed) return;
                var msg = NotebookShared.ErrorText(ex, "保存失败，请稍后重试。");
                var isDuplicate = ex is ServiceError && msg.Contains("相同内容", StringComparison.Ordinal);
                if (isDuplicate)
                {
                    ShowBanner(ex is AuthRequired
                        ? msg
                        : (_isEdit
                            ? "整理本中已有相同内容，未保存修改。可修改内容后重试。"
                            : "整理本中已有相同内容，未新增。可修改内容后重试。"), BannerKind.Warning);
                    FooterStatus.Text = _isEdit ? "未保存修改：已有相同内容。" : "未新增：已有相同内容。";
                }
                else
                {
                    var suffix = _isEdit ? " 修改未保存，你的输入已保留，可修正后重试。" : " 条目未创建，你的输入已保留，可修正后重试。";
                    ShowBanner(msg + suffix, BannerKind.Error);
                    FooterStatus.Text = "保存失败，内容已保留，可修正后重试。";
                }
            }
            finally
            {
                _saving = false;
                if (!_closed && !_savedOk) UpdateBusyState();
            }
        }
    }
}
