using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

public partial class MainWindow
{
    private sealed class NotebookEditState
    {
        public string EntryId = "";
        public string Owner = "";
        public string Content = "";
        public string OriginalEditable = "";
        public string OriginalSubject = "";
        public string OriginalTopic = "";
        public string OriginalNote = "";
        public string OriginalMastery = "unmarked";
        public HashSet<string> OriginalTagIds = new(StringComparer.Ordinal);
        public string Subject = "";
        public string Topic = "";
        public string Note = "";
        public string Mastery = "unmarked";
        public HashSet<string> TagIds = new(StringComparer.Ordinal);
        public List<StudioBlock> OriginalBlocks = new();
        public bool HasStructured;
        public int LoadedPage = 1;
        public string Error = "";
    }

    private NotebookEditState? notebookEditState;
    private bool notebookSaveInFlight;
    private int notebookSaveVersion;
    private TextBox? studyNoteEditContent;
    private TextBox? studyNoteEditSubject;
    private TextBox? studyNoteEditTopic;
    private TextBox? studyNoteEditNote;
    private ComboBox? studyNoteEditMastery;
    private WrapPanel? studyNoteEditTags;
    private TextBox? studyNoteEditNewTag;
    private TextBlock? studyNoteEditError;
    private Button? studyNoteEditSave;
    private Button? studyNoteEditCancel;
    private Button? studyNoteEditAddTag;

    private bool StudyNoteIsTextOnly(StudioBlock block) =>
        (block.Type ?? "").Equals("text", StringComparison.OrdinalIgnoreCase);

    private void NotebookSetFilterEnabled(bool enabled)
    {
        if (notebookSearch != null) notebookSearch.IsEnabled = enabled;
        if (notebookSubject != null) notebookSubject.IsEnabled = enabled;
        if (notebookMasteryFilter != null) notebookMasteryFilter.IsEnabled = enabled;
        if (notebookTagFilter != null) notebookTagFilter.IsEnabled = enabled;
        if (notebookSort != null) notebookSort.IsEnabled = enabled;
    }

    private static bool NotebookEditIsDirty(NotebookEditState state) =>
        !string.Equals(state.Content ?? "", state.OriginalEditable ?? "", StringComparison.Ordinal)
        || !string.Equals(state.Subject ?? "", state.OriginalSubject ?? "", StringComparison.Ordinal)
        || !string.Equals(state.Topic ?? "", state.OriginalTopic ?? "", StringComparison.Ordinal)
        || !string.Equals(state.Note ?? "", state.OriginalNote ?? "", StringComparison.Ordinal)
        || !string.Equals(state.Mastery ?? "unmarked", state.OriginalMastery ?? "unmarked", StringComparison.Ordinal)
        || !state.TagIds.SetEquals(state.OriginalTagIds);

    // Global navigation / exit hooks (used by MainWindow.EnterPage and the logout path):
    //   NotebookHasPendingEdit    — an inline edit or retained draft exists (dirty or not).
    //   NotebookHasUnsavedEdit    — that draft differs from the stored entry.
    //   NotebookSaveInFlight      — a save is on the wire; cancel/discard is refused until it ends.
    //   NotebookLeave()           — retain the draft (never clears it), invalidate page reads.
    //   TryPrepareNotebookLeaveAsync() — ask Continue editing / Save and leave / Discard;
    //                                    true only when navigation may proceed.
    //   NotebookDiscardPendingEdit()   — explicit discard, false while saving.
    private bool NotebookDraftOwnedByActiveAccount =>
        notebookEditState != null && string.Equals(notebookEditState.Owner ?? "", activeAccount ?? "", StringComparison.Ordinal);
    internal bool NotebookHasPendingEdit => NotebookDraftOwnedByActiveAccount;
    internal bool NotebookHasUnsavedEdit => NotebookDraftOwnedByActiveAccount && NotebookEditIsDirty(notebookEditState!);
    internal bool NotebookSaveInFlight => notebookSaveInFlight && NotebookDraftOwnedByActiveAccount;

    private void NotebookClearEditState()
    {
        notebookEditState = null;
        studyNoteEditContent = studyNoteEditSubject = studyNoteEditTopic = studyNoteEditNote = studyNoteEditNewTag = null;
        studyNoteEditMastery = null;
        studyNoteEditTags = null;
        studyNoteEditError = null;
        studyNoteEditSave = null;
        studyNoteEditCancel = null;
        studyNoteEditAddTag = null;
    }

    // A draft is account-scoped. When another account signs in, its notebook must never show
    // (or save) the previous account's retained draft; the next open drops it explicitly.
    private void NotebookDropForeignDraft()
    {
        var state = notebookEditState;
        if (state == null) return;
        if (string.Equals(state.Owner ?? "", activeAccount ?? "", StringComparison.Ordinal)) return;
        notebookSaveVersion++;
        notebookSaveInFlight = false;
        NotebookClearEditState();
        notebookBusy = false;
        NotebookSetFilterEnabled(true);
        NotebookUpdateDraftUi();
    }

    private void NotebookUpdateDraftUi()
    {
        if (notebookDraftBar == null || notebookDraftText == null) return;
        var state = notebookEditState;
        if (state == null)
        {
            notebookDraftBar.Visibility = Visibility.Collapsed;
            return;
        }
        notebookDraftBar.Visibility = Visibility.Visible;
        var dirty = NotebookEditIsDirty(state);
        notebookDraftText.Text = notebookSaveInFlight ? "正在保存摘录修改…"
            : !string.IsNullOrEmpty(state.Error) ? "保存失败，未保存的修改仍保留"
            : dirty ? "有未保存的摘录修改" : "正在编辑摘录（尚未保存）";
        notebookDraftText.Foreground = StudyNoteBrush(notebookSaveInFlight ? "#355E58" : "#9A4B17");
        if (notebookDraftResume != null) notebookDraftResume.IsEnabled = !notebookSaveInFlight;
        if (notebookDraftSave != null) notebookDraftSave.IsEnabled = !notebookSaveInFlight;
        if (notebookDraftDiscard != null) notebookDraftDiscard.IsEnabled = !notebookSaveInFlight;
    }

    private void NotebookSetEditControlsEnabled(bool enabled)
    {
        if (studyNoteEditContent != null) studyNoteEditContent.IsEnabled = enabled;
        if (studyNoteEditSubject != null) studyNoteEditSubject.IsEnabled = enabled;
        if (studyNoteEditTopic != null) studyNoteEditTopic.IsEnabled = enabled;
        if (studyNoteEditNote != null) studyNoteEditNote.IsEnabled = enabled;
        if (studyNoteEditMastery != null) studyNoteEditMastery.IsEnabled = enabled;
        if (studyNoteEditTags != null)
            foreach (var check in studyNoteEditTags.Children.OfType<CheckBox>()) check.IsEnabled = enabled;
        if (studyNoteEditAddTag != null) studyNoteEditAddTag.IsEnabled = enabled;
        if (studyNoteEditSave != null) studyNoteEditSave.IsEnabled = enabled;
        if (studyNoteEditCancel != null) studyNoteEditCancel.IsEnabled = enabled;
    }

    private void NotebookResumePendingEdit()
    {
        if (notebookEditState == null) return;
        if (notebookReadingMode)
        {
            notebookReadingMode = false;
            NotebookApplyReadingMode();
            NotebookRenderCards();
        }
        if (studyNoteEditContent != null) studyNoteEditContent.Focus();
    }

    // Explicit discard from the draft bar / global navigation. Never allowed while saving, so
    // a successful save cannot be silently dropped by a racing discard click.
    internal bool NotebookDiscardPendingEdit()
    {
        if (notebookEditState == null) return true;
        if (notebookSaveInFlight)
        {
            NotebookSetStatus("正在保存，暂时不能放弃修改。");
            return false;
        }
        NotebookClearEditState();
        NotebookSetFilterEnabled(true);
        NotebookUpdateDraftUi();
        NotebookSetStatus("已放弃未保存的修改。");
        NotebookRenderCards();
        return true;
    }

    private void NotebookBeginEdit(StudioEntry entry)
    {
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        var structured = entry.Blocks.Where(b => !StudyNoteIsTextOnly(b)).ToList();
        var textBlocks = entry.Blocks.Where(StudyNoteIsTextOnly).Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToList();
        var editable = structured.Count == 0
            ? NotebookMarkdown(entry.Blocks)
            : textBlocks.Count > 0 ? string.Join("\n\n", textBlocks.Select(b => b.Text!.TrimEnd())) : entry.PlainText;
        var mastery = string.IsNullOrWhiteSpace(entry.Mastery) ? "unmarked" : entry.Mastery;
        var tagIds = new HashSet<string>(entry.Tags.Select(t => t.Id), StringComparer.Ordinal);
        notebookEditState = new NotebookEditState
        {
            EntryId = entry.Id,
            Owner = activeAccount ?? "",
            Content = editable,
            OriginalEditable = editable,
            Subject = entry.Subject ?? "",
            Topic = entry.Topic ?? "",
            Note = entry.Note ?? "",
            OriginalSubject = entry.Subject ?? "",
            OriginalTopic = entry.Topic ?? "",
            OriginalNote = entry.Note ?? "",
            OriginalMastery = mastery,
            OriginalTagIds = new HashSet<string>(tagIds, StringComparer.Ordinal),
            Mastery = mastery,
            TagIds = tagIds,
            OriginalBlocks = entry.Blocks.Select(b => b.Clone()).ToList(),
            HasStructured = structured.Count > 0,
            LoadedPage = Math.Max(1, notebookPage),
            Error = ""
        };
        notebookMasked.Remove(entry.Id);
        NotebookSetFilterEnabled(false);
        NotebookSetStatus("正在编辑摘录；点击取消不会写入任何修改。");
        NotebookRenderCards();
    }

    private Border NotebookBuildEditCard(StudioEntry entry)
    {
        var state = notebookEditState!;
        var card = new Border
        {
            Background = StudyNoteBrush("#F4FBF9"), BorderBrush = StudyNoteBrush("#5CAFA4"),
            BorderThickness = new Thickness(1.3), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 10), Margin = new Thickness(0, 0, 0, 11)
        };
        var stack = new StackPanel();
        card.Child = stack;
        stack.Children.Add(new TextBlock { Text = "编辑摘录 · 仅确认保存后写入本地加密整理本", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = StudyNoteBrush("#173A36"), Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(StudyNoteLabel("内容（可修改）"));
        studyNoteEditContent = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            Text = state.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 86, MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13.5,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 6)
        };
        studyNoteEditContent.TextChanged += StudyNoteEditContentChanged;
        stack.Children.Add(studyNoteEditContent);
        if (state.HasStructured)
            stack.Children.Add(StudyNoteLabel("含公式、表格、代码、列表、引用或图片等结构：这里只改文字，其他结构按原顺序保留。", 11.5));
        var fields = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        studyNoteEditSubject = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = state.Subject, Width = 165, MaxLength = 40, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "科目；留空保存为未分类" };
        studyNoteEditTopic = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = state.Topic, Width = 190, MaxLength = 80, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "知识点；留空保存为未分类" };
        studyNoteEditSubject.TextChanged += StudyNoteEditTextChanged;
        studyNoteEditTopic.TextChanged += StudyNoteEditTextChanged;
        studyNoteEditMastery = new ComboBox { Style = (Style)FindResource("FieldComboBox"), Width = 124, FontSize = 12.5, ItemsSource = StudyNoteMastery.Select(x => new StudyNoteChoice { Value = x.Code, Label = x.Label }).ToList() };
        foreach (StudyNoteChoice choice in studyNoteEditMastery.Items) if (choice.Value == state.Mastery) studyNoteEditMastery.SelectedItem = choice;
        if (studyNoteEditMastery.SelectedItem == null) studyNoteEditMastery.SelectedIndex = 0;
        studyNoteEditMastery.SelectionChanged += StudyNoteEditMasteryChanged;
        fields.Children.Add(StudyNoteField("科目", studyNoteEditSubject));
        fields.Children.Add(StudyNoteField("知识点", studyNoteEditTopic));
        fields.Children.Add(StudyNoteField("掌握状态", studyNoteEditMastery));
        stack.Children.Add(fields);
        stack.Children.Add(StudyNoteLabel("备注"));
        studyNoteEditNote = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            Text = state.Note, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 46, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12.5,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 8)
        };
        studyNoteEditNote.TextChanged += StudyNoteEditTextChanged;
        stack.Children.Add(studyNoteEditNote);
        stack.Children.Add(StudyNoteLabel("标签（可多选；可新建并勾选）"));
        studyNoteEditTags = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var metaTags = notebookMeta?.Tags ?? new List<StudioTag>();
        foreach (var tag in metaTags)
        {
            var check = new CheckBox
            {
                Content = tag.Name, Tag = tag.Id, IsChecked = state.TagIds.Contains(tag.Id),
                Margin = new Thickness(0, 0, 12, 6), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            check.Checked += StudyNoteEditTagChanged;
            check.Unchecked += StudyNoteEditTagChanged;
            studyNoteEditTags.Children.Add(check);
        }
        stack.Children.Add(studyNoteEditTags);
        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        studyNoteEditNewTag = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 150, MaxLength = 20, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "新标签名（最多20字）" };
        studyNoteEditAddTag = StudyNoteButton("新建并勾选");
        studyNoteEditAddTag.Click += async (_, _) => await NotebookEditCreateTagAsync();
        studyNoteEditNewTag.KeyDown += async (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            await NotebookEditCreateTagAsync();
        };
        tagRow.Children.Add(studyNoteEditNewTag);
        tagRow.Children.Add(studyNoteEditAddTag);
        stack.Children.Add(tagRow);
        studyNoteEditError = new TextBlock
        {
            Text = state.Error ?? "", FontSize = 12.5, Foreground = StudyNoteBrush("#9A4B17"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4)
        };
        stack.Children.Add(studyNoteEditError);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        studyNoteEditSave = StudyNoteButton("保存修改", true);
        studyNoteEditSave.Click += async (_, _) => await NotebookSaveEditAsync();
        studyNoteEditCancel = StudyNoteButton("取消");
        studyNoteEditCancel.Click += (_, _) => NotebookCancelEdit();
        buttons.Children.Add(studyNoteEditSave);
        buttons.Children.Add(studyNoteEditCancel);
        stack.Children.Add(buttons);
        // A save in flight locks the form (including cancel/discard): the pending snapshot is
        // exactly what is being persisted, so it cannot be edited or discarded mid-flight.
        NotebookSetEditControlsEnabled(!notebookSaveInFlight);
        NotebookUpdateDraftUi();
        return card;
    }

    private void StudyNoteEditContentChanged(object sender, TextChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, studyNoteEditContent)) return;
        // Content is copied into the in-memory state only; the encrypted store is never written
        // until the explicit save button is clicked.
        if (notebookEditState != null) notebookEditState.Content = studyNoteEditContent?.Text ?? "";
        NotebookUpdateDraftUi();
    }

    // Every metadata field is mirrored live into the pending snapshot, so a rebuild (paging,
    // refresh, reading-mode toggle, navigation and reopen) can never fall back to stale values.
    private void StudyNoteEditTextChanged(object sender, TextChangedEventArgs e)
    {
        var state = notebookEditState;
        if (state == null) return;
        if (ReferenceEquals(sender, studyNoteEditSubject)) state.Subject = studyNoteEditSubject?.Text ?? "";
        else if (ReferenceEquals(sender, studyNoteEditTopic)) state.Topic = studyNoteEditTopic?.Text ?? "";
        else if (ReferenceEquals(sender, studyNoteEditNote)) state.Note = studyNoteEditNote?.Text ?? "";
        else return;
        NotebookUpdateDraftUi();
    }

    private void StudyNoteEditMasteryChanged(object sender, SelectionChangedEventArgs e)
    {
        var state = notebookEditState;
        if (state == null || !ReferenceEquals(sender, studyNoteEditMastery)) return;
        if ((studyNoteEditMastery?.SelectedItem as StudyNoteChoice)?.Value is { Length: > 0 } code) state.Mastery = code;
        NotebookUpdateDraftUi();
    }

    private void StudyNoteEditTagChanged(object sender, RoutedEventArgs e)
    {
        var state = notebookEditState;
        if (state == null || studyNoteEditTags == null) return;
        state.TagIds.Clear();
        foreach (CheckBox check in studyNoteEditTags.Children.OfType<CheckBox>())
            if (check.IsChecked == true && check.Tag is string id) state.TagIds.Add(id);
        NotebookUpdateDraftUi();
    }

    private void NotebookCaptureEdit()
    {
        var state = notebookEditState;
        if (state == null) return;
        state.Content = studyNoteEditContent?.Text ?? state.Content;
        state.Subject = studyNoteEditSubject?.Text ?? state.Subject;
        state.Topic = studyNoteEditTopic?.Text ?? state.Topic;
        state.Note = studyNoteEditNote?.Text ?? state.Note;
        state.Mastery = (studyNoteEditMastery?.SelectedItem as StudyNoteChoice)?.Value ?? state.Mastery;
        if (studyNoteEditTags != null)
        {
            state.TagIds.Clear();
            foreach (CheckBox check in studyNoteEditTags.Children.OfType<CheckBox>())
                if (check.IsChecked == true && check.Tag is string id) state.TagIds.Add(id);
        }
    }

    private void NotebookCancelEdit()
    {
        if (notebookEditState == null) return;
        if (notebookSaveInFlight)
        {
            NotebookSetStatus("正在保存修改，暂时不能取消。");
            return;
        }
        NotebookClearEditState();
        NotebookUpdateDraftUi();
        NotebookSetFilterEnabled(true);
        NotebookSetStatus("已取消编辑，未保存任何修改。");
        NotebookRenderCards();
    }

    private async Task NotebookSaveEditAsync()
    {
        var state = notebookEditState;
        if (state == null) return;
        if (notebookSaveInFlight) return;
        if (!AccountCurrent || !string.Equals(state.Owner ?? "", activeAccount ?? "", StringComparison.Ordinal)) return;
        NotebookCaptureEdit();
        var text = (state.Content ?? "").Trim();
        if (text.Length == 0 && !state.HasStructured)
        {
            state.Error = "摘录内容不能为空。";
            if (studyNoteEditError != null) studyNoteEditError.Text = "保存失败，输入已保留：" + state.Error;
            NotebookSetStatus("保存失败，输入已保留：" + state.Error);
            NotebookUpdateDraftUi();
            return;
        }
        List<StudioBlock> blocks;
        if (!state.HasStructured)
        {
            blocks = new List<StudioBlock> { StudioBlock.MakeText(text) };
        }
        else if (text == (state.OriginalEditable ?? "").Trim())
        {
            blocks = state.OriginalBlocks.Select(b => b.Clone()).ToList();
        }
        else
        {
            blocks = new List<StudioBlock>();
            var inserted = false;
            foreach (var original in state.OriginalBlocks)
            {
                if (StudyNoteIsTextOnly(original))
                {
                    if (!inserted && text.Length > 0) { blocks.Add(StudioBlock.MakeText(text)); inserted = true; }
                    continue;
                }
                blocks.Add(original.Clone());
            }
            if (!inserted && text.Length > 0) blocks.Insert(0, StudioBlock.MakeText(text));
        }
        var subject = string.IsNullOrWhiteSpace(state.Subject) ? "未分类" : state.Subject.Trim();
        var topic = string.IsNullOrWhiteSpace(state.Topic) ? "未分类" : state.Topic.Trim();
        var note = (state.Note ?? "").Trim();
        var saveVersion = ++notebookSaveVersion;
        notebookSaveInFlight = true;
        notebookBusy = true;
        state.Error = "";
        if (studyNoteEditError != null) studyNoteEditError.Text = "";
        // Single-flight: the whole form (including cancel and the draft-bar discard) is locked
        // while the snapshot is on the wire, so the saved snapshot cannot mutate mid-flight.
        NotebookSetEditControlsEnabled(false);
        NotebookUpdateDraftUi();
        try
        {
            var result = await StudyNoteApi.UpdateEntryAsync(state.EntryId, blocks, note, subject, topic,
                state.TagIds.ToList(), state.Mastery, lifetime.Token);
            if (saveVersion != notebookSaveVersion) return;
            // A successful save finishes even when the user navigated away while it was on the
            // wire: the page epoch is deliberately NOT part of this check.
            notebookSaveInFlight = false;
            notebookBusy = false;
            if (ReferenceEquals(notebookEditState, state))
            {
                NotebookClearEditState();
                NotebookSetFilterEnabled(true);
            }
            var saved = result?.Entry;
            if (saved != null && !string.IsNullOrEmpty(saved.Id))
            {
                var index = notebookEntries.FindIndex(x => x.Id == saved.Id);
                if (index >= 0) notebookEntries[index] = saved;
            }
            NotebookSetStatus("已保存修改。");
            NotebookUpdateDraftUi();
            if (NotebookActive)
            {
                // Reload every page already loaded (the entry may have moved under an active
                // filter) and then re-read the reading outline when it is the visible mode.
                await NotebookRefreshAsync(false);
                if (notebookReadingMode) await NotebookRefreshReadingAsync();
            }
        }
        catch (OperationCanceledException)
        {
            if (saveVersion != notebookSaveVersion) return;
            NotebookSaveEditFailed(state, "保存已取消。");
        }
        catch (Exception ex)
        {
            if (saveVersion != notebookSaveVersion) return;
            NotebookSaveEditFailed(state, UiFailureText(ex));
        }
    }

    // Failure keeps the draft snapshot and its inputs, stores the error on the draft itself (so
    // it survives a rebuild after navigation) and unlocks retry with the same state.
    private void NotebookSaveEditFailed(NotebookEditState state, string message)
    {
        notebookSaveInFlight = false;
        notebookBusy = false;
        state.Error = "保存失败，输入已保留：" + message;
        if (!ReferenceEquals(notebookEditState, state)) return;
        if (studyNoteEditError != null) studyNoteEditError.Text = state.Error;
        NotebookSetEditControlsEnabled(true);
        NotebookSetStatus(state.Error);
        NotebookUpdateDraftUi();
    }

    private async Task NotebookEditCreateTagAsync()
    {
        if (notebookEditState == null || notebookBusy || notebookSaveInFlight) return;
        NotebookCaptureEdit();
        var name = studyNoteEditNewTag?.Text.Trim() ?? "";
        if (name.Length == 0)
        {
            if (studyNoteEditError != null) studyNoteEditError.Text = "请输入新标签名。";
            return;
        }
        notebookBusy = true;
        if (studyNoteEditError != null) studyNoteEditError.Text = "";
        var epoch = notebookEpoch;
        try
        {
            var result = await StudyNoteApi.CreateTagAsync(name, lifetime.Token);
            if (epoch != notebookEpoch || notebookEditState == null) return;
            if (studyNoteEditNewTag != null) studyNoteEditNewTag.Text = "";
            var tag = result.Tag;
            notebookMeta ??= new StudioMeta();
            if (notebookMeta.Tags.All(t => t.Id != tag.Id)) notebookMeta.Tags.Add(tag);
            notebookEditState.TagIds.Add(tag.Id);
            var check = new CheckBox
            {
                Content = tag.Name, Tag = tag.Id, IsChecked = true,
                Margin = new Thickness(0, 0, 12, 6), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            check.Checked += StudyNoteEditTagChanged;
            check.Unchecked += StudyNoteEditTagChanged;
            studyNoteEditTags?.Children.Add(check);
            // The filter dropdown must learn about the new tag immediately, not only after the
            // next full refresh; tag manager rows are rebuilt from the same meta.
            NotebookPopulateFilters();
            if (studyNoteEditError != null) studyNoteEditError.Text = "已新建并勾选标签：" + tag.Name;
            NotebookUpdateDraftUi();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == notebookEpoch && studyNoteEditError != null)
                studyNoteEditError.Text = "新建标签失败，输入已保留：" + UiFailureText(ex);
        }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookQuickMasteryAsync(StudioEntry entry, string code)
    {
        if (!NotebookActive) return;
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        if (entry.Mastery == code) { NotebookSetStatus("当前已是该掌握状态。"); return; }
        notebookBusy = true;
        var epoch = notebookEpoch;
        try
        {
            var result = await StudyNoteApi.SetMasteryAsync(entry.Id, code, lifetime.Token);
            if (epoch != notebookEpoch) return;
            entry.Mastery = result.Entry.Mastery;
            entry.MasteryLabel = result.Entry.MasteryLabel;
            entry.UpdatedAt = result.Entry.UpdatedAt;
            NotebookSetStatus("已更新掌握状态：" + StudyNoteMasteryLabel(code));
            await NotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("更新掌握状态失败：" + UiFailureText(ex)); }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookDeleteEntryAsync(StudioEntry entry)
    {
        if (!NotebookActive) return;
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var confirm = MessageBox.Show(this, "确定删除这条摘录吗？删除后无法恢复（关联的本地图片也会清理）。", "删除摘录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        notebookBusy = true;
        var epoch = notebookEpoch;
        try
        {
            await StudyNoteApi.DeleteEntryAsync(entry.Id, lifetime.Token);
            if (epoch != notebookEpoch) return;
            notebookMasked.Remove(entry.Id);
            notebookEntries.Remove(entry);
            NotebookSetStatus("已删除摘录。");
            await NotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("删除摘录失败：" + UiFailureText(ex)); }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookClearSourceAsync(StudioEntry entry)
    {
        if (!NotebookActive) return;
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var confirm = MessageBox.Show(this, "清除这条摘录与原对话的关联吗？摘录内容和原对话本身都不会被删除，清除后无法再从整理本跳转。", "清除来源",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        notebookBusy = true;
        var epoch = notebookEpoch;
        try
        {
            var result = await StudyNoteApi.ClearSourceAsync(entry.Id, lifetime.Token);
            if (epoch != notebookEpoch) return;
            entry.Source = result.Entry.Source;
            entry.SourceState = result.Entry.SourceState;
            NotebookSetStatus("已清除来源关联，摘录仍保留。");
            NotebookRenderCards();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == notebookEpoch) NotebookSetStatus("清除来源失败：" + UiFailureText(ex)); }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookJumpToSourceAsync(StudioEntry entry)
    {
        if (!NotebookActive) return;
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var source = entry.Source;
        if (source == null || string.IsNullOrWhiteSpace(source.SessionId))
        {
            NotebookSetStatus("这条摘录没有可用的原对话来源。");
            return;
        }
        if (entry.SourceState == "cleared")
        {
            NotebookSetStatus("来源关联已清除，无法跳转到原对话。摘录内容仍保留。");
            return;
        }
        notebookBusy = true;
        var epoch = notebookEpoch;
        var api = StudyNoteApi;
        try
        {
            if (entry.SourceState == "invalid")
            {
                var check = await api.CheckSourceAsync(entry.Id, lifetime.Token);
                if (epoch != notebookEpoch) return;
                entry.Source = check.Entry.Source;
                entry.SourceState = check.Entry.SourceState;
                if (entry.SourceState != "valid")
                {
                    NotebookSetStatus("来源已失效：原回答可能已被删除，摘录内容仍完整保留。可清除来源关联。");
                    NotebookRenderCards();
                    return;
                }
            }
            NotebookSetStatus("正在定位原对话的这一轮…");
            Entry? targetEntry = null;
            foreach (var candidate in entries)
                if (chatEntryLinks.TryGetValue(candidate, out var candidateLink) &&
                    candidateLink.SessionId == source.SessionId) { targetEntry = candidate; break; }
            if (targetEntry == null)
            {
                var detail = await api.GetSessionAsync(source.SessionId, lifetime.Token);
                if (epoch != notebookEpoch || !AccountCurrent) return;
                var turns = detail.Turns?.ToList() ?? new List<StudioTurn>();
                var ids = new HashSet<string>(turns.Where(t => t != null).Select(t => t.Id), StringComparer.Ordinal);
                var page = 2;
                while (turns.Count < detail.TurnTotal && page <= 100)
                {
                    var next = await api.GetTurnsAsync(source.SessionId, page++, 50, lifetime.Token);
                    if (epoch != notebookEpoch || !AccountCurrent) return;
                    if (next?.Items is not { Count: > 0 }) break;
                    foreach (var turn in next.Items) if (turn != null && ids.Add(turn.Id)) turns.Add(turn);
                    if (!next.HasMore) break;
                }
                turns = turns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                targetEntry = ChatHydrateEntry(detail.Session, turns, activeAccount!);
                if (targetEntry == null)
                {
                    NotebookSetStatus("来源已失效：原会话中没有可定位的回答。摘录内容仍保留。");
                    return;
                }
                entries.Add(targetEntry);
                TaskSidebarPopulateFilters();
                Render();
            }
            if (epoch != notebookEpoch || !AccountCurrent) return;
            // The real turn id is authoritative. Never fall back to an unrelated answer in another turn.
            var targetMessage = targetEntry.Messages.FirstOrDefault(m => m.Role != "user" && m.TurnId == source.TurnId);
            if (targetMessage == null)
            {
                NotebookSetStatus("来源已失效：这一轮回答已不在原会话中，未跳转到其他回答。");
                return;
            }
            if (!ReferenceEquals(Selected, targetEntry)) History.SelectedItem = targetEntry;
            if (!ReferenceEquals(Selected, targetEntry))
            {
                NotebookSetStatus("无法在侧栏中打开原对话；摘录内容仍保留。");
                return;
            }
            // Return from the inline notebook to the original conversation before locating the
            // turn, so long sources can actually be scrolled into view in the chat page.
            EnterPage(TaskArea);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (AccountCurrent && Selected == targetEntry) TaskSidebarRevealMessage(targetEntry, targetMessage);
            }), DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == notebookEpoch)
                NotebookSetStatus("来源跳转失败（不会打开其他回答）：" + UiFailureText(ex));
        }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    // ---------------------------------------------------------------------------------------
    // Global navigation / exit hooks. EnterPage already calls NotebookLeave(), which now keeps
    // the draft automatically. Callers that want an explicit decision before leaving (sidebar
    // navigation, logout, window close) await TryPrepareNotebookLeaveAsync():
    //   true  -> it is safe to navigate now (no draft, or the user chose Save and leave and the
    //            save succeeded, or Discard and leave);
    //   false -> stay on the page (Continue editing, save failed, or a save is still pending).
    // The prompt is only shown for a pending draft; clean state costs nothing.
    // ---------------------------------------------------------------------------------------
    internal async Task<bool> TryPrepareNotebookLeaveAsync()
    {
        // Never prompt/save a draft left behind by a different account.
        NotebookDropForeignDraft();
        for (var guard = 0; guard < 40; guard++)
        {
            var state = notebookEditState;
            if (state == null) return true;
            // A pristine editor (opened, nothing typed) needs no decision: leave and keep it.
            if (!notebookSaveInFlight && !NotebookEditIsDirty(state)) return true;
            if (notebookSaveInFlight)
            {
                // A save already on the wire wins: wait for its single-flight completion.
                // Success clears the draft; failure keeps it and navigation is refused.
                for (var waited = 0; waited < 3000 && notebookSaveInFlight; waited++) await Task.Delay(10);
                if (notebookEditState == null) return true;
                if (notebookSaveInFlight) return false;
                continue;
            }
            var choice = NotebookAskLeaveChoice();
            if (choice == NotebookLeaveChoice.ContinueEditing) return false;
            if (choice == NotebookLeaveChoice.DiscardAndLeave) return NotebookDiscardPendingEdit();
            await NotebookSaveEditAsync();
            return notebookEditState == null;
        }
        return false;
    }

    private NotebookLeaveChoice NotebookAskLeaveChoice()
    {
        var detail = notebookEditState == null ? "" : NotebookEditIsDirty(notebookEditState)
            ? "有未保存的摘录修改。" : "正在编辑摘录（尚未保存）。";
        var dialog = new NotebookLeavePromptWindow(detail);
        if (IsVisible) dialog.Owner = this;
        dialog.ShowDialog();
        return dialog.Choice;
    }
}

internal enum NotebookLeaveChoice
{
    ContinueEditing,
    SaveAndLeave,
    DiscardAndLeave
}

/// <summary>Three-way leave prompt for a pending notebook edit: continue / save and leave / discard.</summary>
internal sealed class NotebookLeavePromptWindow : Window
{
    public NotebookLeaveChoice Choice { get; private set; } = NotebookLeaveChoice.ContinueEditing;
    public Button ContinueButton { get; }
    public Button SaveButton { get; }
    public Button DiscardButton { get; }

    public NotebookLeavePromptWindow(string detail)
    {
        Title = "整理本有未保存的修改";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        MinWidth = 420;
        MaxWidth = 560;
        Background = Brushes.White;
        var stack = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        stack.Children.Add(new TextBlock
        {
            Text = "整理本里还有未保存的摘录修改。", FontSize = 16, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x3A, 0x36)), TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock
        {
            Text = (detail ?? "") + "\n「保存并离开」会先把这次修改写入本地整理本；「放弃并离开」会丢弃这次修改；「继续编辑」留在当前页面。",
            FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0x51, 0x64, 0x61)),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), LineHeight = 20
        });
        ContinueButton = MakeButton("继续编辑", "NotebookLeaveContinue");
        SaveButton = MakeButton("保存并离开", "NotebookLeaveSave");
        DiscardButton = MakeButton("放弃并离开", "NotebookLeaveDiscard");
        ContinueButton.IsDefault = true;
        ContinueButton.IsCancel = true;
        ContinueButton.Click += (_, _) => { Choice = NotebookLeaveChoice.ContinueEditing; Close(); };
        SaveButton.Click += (_, _) => { Choice = NotebookLeaveChoice.SaveAndLeave; Close(); };
        DiscardButton.Click += (_, _) => { Choice = NotebookLeaveChoice.DiscardAndLeave; Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(ContinueButton);
        buttons.Children.Add(SaveButton);
        buttons.Children.Add(DiscardButton);
        stack.Children.Add(buttons);
        Content = stack;
    }

    private static Button MakeButton(string text, string automationId)
    {
        var button = new Button { Content = text, MinWidth = 88, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetAutomationId(button, automationId);
        return button;
    }
}
