using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FinEduApp
{
    /// <summary>
    /// Small modal tag manager opened from the notebook. Lists tags and supports add / rename / delete.
    /// Deleting a tag only detaches it from entries (the backend keeps entries, notes, content and mastery).
    /// <see cref="Changed"/> tells the notebook whether filters and the entry list should be refreshed.
    /// </summary>
    public partial class NotebookTagsWindow : Window
    {
        private sealed class TagRow
        {
            public StudioTag Tag = null!;
            public Border Container = null!;
            public StackPanel NamePanel = null!;
            public TextBlock NameText = null!;
            public TextBox EditBox = null!;
            public Button RenameButton = null!;
            public Button DeleteButton = null!;
            public Button SaveButton = null!;
            public Button CancelButton = null!;
            public bool Editing;
        }

        private static readonly SolidColorBrush InkBrush = NotebookShared.Brush("#172F39");
        private static readonly SolidColorBrush MutedBrush = NotebookShared.Brush("#5B727B");
        private static readonly SolidColorBrush DangerBrush = NotebookShared.Brush("#A23B2A");
        private static readonly SolidColorBrush LineBrush = NotebookShared.Brush("#DCE5E6");

        private readonly StudioApi _api;
        private readonly List<StudioTag> _tags = new();
        private readonly Dictionary<string, TagRow> _rows = new(StringComparer.Ordinal);
        private bool _loaded;
        private bool _busy;
        private TagRow? _editingRow;

        /// <summary>True when any tag was added, renamed or deleted while the dialog was open.</summary>
        public bool Changed { get; private set; }

        internal NotebookTagsWindow(StudioApi api, IReadOnlyList<StudioTag>? tags = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            InitializeComponent();

            if (tags is not null)
            {
                foreach (var tag in tags)
                {
                    if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                    if (_tags.All(t => t.Id != tag.Id)) _tags.Add(tag);
                }
            }

            Loaded += OnWindowLoaded;
            UpdateFooter();
            UpdateBusyState();
        }

        private async void OnWindowLoaded(object? sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            RebuildList();
            NewTagBox.Focus();
            await RefreshFromServerAsync();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_busy)
            {
                e.Cancel = true;
                ShowBanner("正在处理标签操作，请稍候…", isError: false);
                return;
            }
            if (_editingRow is not null)
            {
                var typed = (_editingRow.EditBox.Text ?? "").Trim();
                if (typed.Length > 0 && !string.Equals(typed, _editingRow.Tag.Name ?? "", StringComparison.Ordinal))
                {
                    var answer = MessageBox.Show(this, "放弃未保存的标签名称修改？", "关闭标签管理", MessageBoxButton.YesNo,
                        MessageBoxImage.Question, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes)
                    {
                        e.Cancel = true;
                        return;
                    }
                }
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
        }

        // ------------------------------------------------------------------
        // Banner / busy / footer
        // ------------------------------------------------------------------
        private void ShowBanner(string message, bool isError, bool isWarning = false)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                HideBanner();
                return;
            }
            if (isError)
            {
                Banner.Background = NotebookShared.Brush("#FDF0EC");
                Banner.BorderBrush = NotebookShared.Brush("#F2C9BF");
                BannerText.Foreground = NotebookShared.Brush("#8F2F1E");
            }
            else if (isWarning)
            {
                Banner.Background = NotebookShared.Brush("#FFF7E6");
                Banner.BorderBrush = NotebookShared.Brush("#F0D9A8");
                BannerText.Foreground = NotebookShared.Brush("#7A5210");
            }
            else
            {
                Banner.Background = NotebookShared.Brush("#EAF6F3");
                Banner.BorderBrush = NotebookShared.Brush("#BFE3DC");
                BannerText.Foreground = NotebookShared.Brush("#00564F");
            }
            BannerText.Text = message;
            AutomationProperties.SetName(BannerText, message);
            Banner.Visibility = Visibility.Visible;
        }

        private void HideBanner()
        {
            Banner.Visibility = Visibility.Collapsed;
            BannerText.Text = "";
        }

        private void UpdateFooter()
        {
            var count = _tags.Count;
            TagsCount.Text = "共 " + count + " 个标签";
            FooterStatus.Text = count == 0 ? "还没有标签" : "共 " + count + " 个标签";
            EmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ListHint.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateBusyState()
        {
            AddButton.IsEnabled = !_busy;
            AddButton.Content = _busy ? "处理中…" : "添加标签";
            NewTagBox.IsEnabled = !_busy;
            foreach (var row in _rows.Values)
            {
                var allow = !_busy;
                row.RenameButton.IsEnabled = allow && !row.Editing;
                row.DeleteButton.IsEnabled = allow && !row.Editing;
                row.SaveButton.IsEnabled = allow && row.Editing;
                row.CancelButton.IsEnabled = allow && row.Editing;
                row.EditBox.IsEnabled = allow && row.Editing;
            }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            UpdateBusyState();
        }

        // ------------------------------------------------------------------
        // List rendering
        // ------------------------------------------------------------------
        private Button MakeRowButton(string content, string autoId, string name, bool danger = false)
        {
            var button = new Button
            {
                Content = content,
                Style = (Style)FindResource("RowBtn"),
                Margin = new Thickness(4, 0, 0, 0),
                Foreground = danger ? DangerBrush : InkBrush,
            };
            AutomationProperties.SetAutomationId(button, autoId);
            AutomationProperties.SetName(button, name);
            return button;
        }

        private void RebuildList()
        {
            _editingRow = null;
            _rows.Clear();
            TagsList.Children.Clear();

            var index = 0;
            foreach (var tag in _tags)
            {
                if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                var captured = tag;
                var capturedIndex = index;

                var nameText = new TextBlock
                {
                    Text = tag.Name ?? "",
                    FontSize = 14,
                    FontWeight = FontWeights.Medium,
                    Foreground = InkBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                AutomationProperties.SetAutomationId(nameText, "TagName_" + capturedIndex);
                AutomationProperties.SetName(nameText, "标签：" + (tag.Name ?? ""));

                var namePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                namePanel.Children.Add(nameText);
                if (tag.Builtin)
                {
                    var badge = new Border
                    {
                        Background = NotebookShared.Brush("#F1F5F5"),
                        BorderBrush = LineBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(6, 1, 6, 2),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock { Text = "内置", FontSize = 11, Foreground = MutedBrush },
                    };
                    namePanel.Children.Add(badge);
                }

                var editBox = new TextBox
                {
                    Style = (Style)FindResource("Field"),
                    MaxLength = NotebookShared.MaxTagNameLength,
                    MinHeight = 36,
                    FontSize = 13.5,
                    Margin = new Thickness(0, 0, 8, 0),
                    Visibility = Visibility.Collapsed,
                };
                AutomationProperties.SetAutomationId(editBox, "TagEdit_" + capturedIndex);
                AutomationProperties.SetName(editBox, "重命名标签 " + (tag.Name ?? ""));

                var renameButton = MakeRowButton("重命名", "TagRename_" + capturedIndex, "重命名标签 " + (tag.Name ?? ""));
                var saveButton = MakeRowButton("保存", "TagSave_" + capturedIndex, "保存标签新名称 " + (tag.Name ?? ""));
                var cancelButton = MakeRowButton("取消", "TagCancel_" + capturedIndex, "取消重命名 " + (tag.Name ?? ""));
                var deleteButton = MakeRowButton("删除", "TagDelete_" + capturedIndex, "删除标签 " + (tag.Name ?? ""), danger: true);
                saveButton.Visibility = Visibility.Collapsed;
                cancelButton.Visibility = Visibility.Collapsed;

                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                buttons.Children.Add(renameButton);
                buttons.Children.Add(saveButton);
                buttons.Children.Add(cancelButton);
                buttons.Children.Add(deleteButton);

                var textColumn = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                textColumn.Children.Add(namePanel);
                textColumn.Children.Add(editBox);

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(textColumn, 0);
                Grid.SetColumn(buttons, 1);
                grid.Children.Add(textColumn);
                grid.Children.Add(buttons);

                var container = new Border
                {
                    Background = Brushes.White,
                    BorderBrush = LineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(14, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = grid,
                };

                var row = new TagRow
                {
                    Tag = captured,
                    Container = container,
                    NamePanel = namePanel,
                    NameText = nameText,
                    EditBox = editBox,
                    RenameButton = renameButton,
                    DeleteButton = deleteButton,
                    SaveButton = saveButton,
                    CancelButton = cancelButton,
                };

                renameButton.Click += (_, _) => BeginEdit(row);
                deleteButton.Click += async (_, _) => await DeleteAsync(row);
                saveButton.Click += async (_, _) => await SaveEditAsync(row);
                cancelButton.Click += (_, _) => CancelEdit(row);
                editBox.KeyDown += async (_, args) =>
                {
                    if (args.Key == Key.Enter)
                    {
                        args.Handled = true;
                        await SaveEditAsync(row);
                    }
                    else if (args.Key == Key.Escape)
                    {
                        args.Handled = true;
                        CancelEdit(row);
                    }
                };
                editBox.GotKeyboardFocus += (_, _) =>
                {
                    if (row.Editing) editBox.SelectAll();
                };

                _rows[tag.Id] = row;
                TagsList.Children.Add(container);
                index++;
            }

            UpdateFooter();
            UpdateBusyState();
        }

        private void ApplyRowMode(TagRow row)
        {
            row.NamePanel.Visibility = row.Editing ? Visibility.Collapsed : Visibility.Visible;
            row.EditBox.Visibility = row.Editing ? Visibility.Visible : Visibility.Collapsed;
            row.RenameButton.Visibility = row.Editing ? Visibility.Collapsed : Visibility.Visible;
            row.DeleteButton.Visibility = row.Editing ? Visibility.Collapsed : Visibility.Visible;
            row.SaveButton.Visibility = row.Editing ? Visibility.Visible : Visibility.Collapsed;
            row.CancelButton.Visibility = row.Editing ? Visibility.Visible : Visibility.Collapsed;
            row.SaveButton.Content = _busy && row.Editing ? "保存中…" : "保存";
            UpdateBusyState();
        }

        private void BeginEdit(TagRow row)
        {
            if (_busy) return;
            if (_editingRow is not null && !ReferenceEquals(_editingRow, row))
            {
                // Only one row can be renamed at a time: discard any other pending inline edit.
                CancelEdit(_editingRow);
            }
            HideBanner();
            row.Editing = true;
            _editingRow = row;
            row.EditBox.Text = row.Tag.Name ?? "";
            ApplyRowMode(row);
            try
            {
                row.EditBox.Focus();
                row.EditBox.SelectAll();
            }
            catch { /* best effort */ }
        }

        private void CancelEdit(TagRow row)
        {
            if (_busy) return;
            row.Editing = false;
            if (ReferenceEquals(_editingRow, row)) _editingRow = null;
            ApplyRowMode(row);
            HideBanner();
            try { row.Container.Focus(); } catch { /* best effort */ }
        }

        private async Task SaveEditAsync(TagRow row)
        {
            if (_busy || !row.Editing) return;
            var raw = row.EditBox.Text ?? "";
            var error = NotebookShared.ValidateTagName(raw);
            if (error is not null)
            {
                ShowBanner(error + " 名称已保留在输入框中。", isError: true);
                row.EditBox.Focus();
                return;
            }
            var name = raw.Trim();
            if (string.Equals(name, (row.Tag.Name ?? "").Trim(), StringComparison.Ordinal))
            {
                // No actual change: leave edit mode without calling the backend.
                row.Editing = false;
                if (ReferenceEquals(_editingRow, row)) _editingRow = null;
                ApplyRowMode(row);
                HideBanner();
                return;
            }
            var duplicate = _tags.FirstOrDefault(t => t.Id != row.Tag.Id &&
                                                      string.Equals((t.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null)
            {
                ShowBanner("已存在同名标签“" + duplicate.Name + "”。名称已保留在输入框中，可修改后重试。", isError: true);
                row.EditBox.Focus();
                return;
            }

            SetBusy(true);
            row.SaveButton.Content = "保存中…";
            HideBanner();
            FooterStatus.Text = "正在重命名标签…";
            try
            {
                var oldName = row.Tag.Name ?? "";
                var env = await _api.RenameTagAsync(row.Tag.Id, name);
                Changed = true;
                row.Editing = false;
                if (ReferenceEquals(_editingRow, row)) _editingRow = null;
                await ReloadTagsCoreAsync(silent: true);
                UpdateFooter();
                FooterStatus.Text = "已重命名标签“" + oldName + "”为“" + name + "”。";
                ShowBanner("已重命名为“" + name + "”；相关条目上的标签已同步更新。", isError: false);
                NewTagBox.Focus();
            }
            catch (Exception ex)
            {
                // Keep the inline editor open with the typed text so nothing is lost.
                if (row.Editing) row.EditBox.Focus();
                FooterStatus.Text = "重命名失败，名称已保留，可修改后重试。";
                ShowBanner("重命名失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 名称已保留在输入框中，可修改后重试。", isError: true);
            }
            finally
            {
                SetBusy(false);
                if (row.Editing) ApplyRowMode(row);
            }
        }

        private async Task DeleteAsync(TagRow row)
        {
            if (_busy || row.Editing) return;
            var name = row.Tag.Name ?? "";
            var answer = MessageBox.Show(this,
                "确定删除标签“" + name + "”吗？\n\n删除后，该标签会从所有整理条目上解除关联；条目本身以及内容、备注、分类与掌握状态都会保留，不会被删除。\n\n此操作不可恢复。",
                "删除标签", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;

            SetBusy(true);
            HideBanner();
            FooterStatus.Text = "正在删除标签…";
            try
            {
                await _api.DeleteTagAsync(row.Tag.Id);
                Changed = true;
                if (ReferenceEquals(_editingRow, row)) _editingRow = null;
                await ReloadTagsCoreAsync(silent: true);
                UpdateFooter();
                FooterStatus.Text = "已删除标签“" + name + "”；相关条目仅解除关联，内容全部保留。";
                ShowBanner("已删除标签“" + name + "”。相关条目仅解除该标签关联，条目、内容、备注、分类与掌握状态均保留。", isError: false);
                NewTagBox.Focus();
            }
            catch (Exception ex)
            {
                FooterStatus.Text = "删除标签失败，标签仍保留。";
                ShowBanner("删除标签失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 标签仍保留。", isError: true);
            }
            finally
            {
                SetBusy(false);
            }
        }

        // ------------------------------------------------------------------
        // Add
        // ------------------------------------------------------------------
        private async void AddClick(object sender, RoutedEventArgs e) => await AddAsync();

        private void NewTagKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            _ = AddAsync();
        }

        private async Task AddAsync()
        {
            if (_busy) return;
            if (_editingRow is not null)
            {
                // An inline rename is pending: do not silently drop it.
                ShowBanner("请先保存或取消正在重命名的标签，再添加新标签。", isError: true);
                _editingRow.EditBox.Focus();
                return;
            }
            var raw = NewTagBox.Text ?? "";
            var error = NotebookShared.ValidateTagName(raw);
            if (error is not null)
            {
                ShowBanner(error + " 输入内容已保留。", isError: true);
                NewTagBox.Focus();
                return;
            }
            var name = raw.Trim();
            var existing = _tags.FirstOrDefault(t => string.Equals((t.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                ShowBanner("已存在同名标签“" + existing.Name + "”，未重复添加。", isError: true);
                NewTagBox.Focus();
                NewTagBox.SelectAll();
                return;
            }

            SetBusy(true);
            HideBanner();
            FooterStatus.Text = "正在添加标签…";
            try
            {
                var env = await _api.CreateTagAsync(name);
                var tag = env?.Tag;
                if (tag is null || string.IsNullOrEmpty(tag.Id) || string.IsNullOrWhiteSpace(tag.Name))
                {
                    throw new ServiceError("服务未返回新标签信息，请稍后重试。");
                }
                Changed = true;
                NewTagBox.Text = "";
                await ReloadTagsCoreAsync(silent: true);
                UpdateFooter();
                FooterStatus.Text = "已添加标签“" + tag.Name + "”。";
                ShowBanner("已添加标签“" + tag.Name + "”。", isError: false);
                NewTagBox.Focus();
            }
            catch (Exception ex)
            {
                FooterStatus.Text = "添加标签失败，输入内容已保留。";
                ShowBanner("添加标签失败：" + NotebookShared.ErrorText(ex, "请稍后重试。") + " 输入内容已保留，可修改后重试。", isError: true);
                NewTagBox.Focus();
            }
            finally
            {
                SetBusy(false);
            }
        }

        // ------------------------------------------------------------------
        // Loading
        // ------------------------------------------------------------------
        private async Task RefreshFromServerAsync()
        {
            if (_busy) return;
            SetBusy(true);
            try
            {
                await ReloadTagsCoreAsync(silent: false);
                UpdateFooter();
            }
            catch (Exception ex)
            {
                var msg = NotebookShared.ErrorText(ex, "请稍后重试。");
                FooterStatus.Text = "标签刷新失败，显示的是进入本窗口时的列表。";
                ShowBanner("标签刷新失败：" + msg + " 当前显示的是进入本窗口时的列表，仍可尝试添加、重命名或删除。", isError: true);
            }
            finally
            {
                SetBusy(false);
            }
        }

        /// <summary>Re-reads the tag list from the backend and rebuilds the rows (caller owns the busy flag).</summary>
        private async Task ReloadTagsCoreAsync(bool silent)
        {
            var list = await _api.ListTagsAsync();
            var fresh = new List<StudioTag>();
            foreach (var tag in list?.Items ?? new List<StudioTag>())
            {
                if (tag is null || string.IsNullOrEmpty(tag.Id)) continue;
                if (fresh.All(t => t.Id != tag.Id)) fresh.Add(tag);
            }
            var before = _tags.Select(t => t.Id + "\u0001" + (t.Name ?? "")).ToList();
            var after = fresh.Select(t => t.Id + "\u0001" + (t.Name ?? "")).ToList();
            if (!before.SequenceEqual(after)) Changed = true;
            _tags.Clear();
            _tags.AddRange(fresh);
            RebuildList();
            UpdateFooter();
        }

        // ------------------------------------------------------------------
        // Simple handlers
        // ------------------------------------------------------------------
        private void CloseClick(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            Close();
        }

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;
            if (_editingRow is not null || _busy) return;
            e.Handled = true;
            Close();
        }
    }
}
