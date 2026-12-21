using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FinEduApp;

public partial class MainWindow
{
    private sealed class NotebookEditState
    {
        public string EntryId = "";
        public string Content = "";
        public string OriginalEditable = "";
        public string Subject = "";
        public string Topic = "";
        public string Note = "";
        public string Mastery = "unmarked";
        public HashSet<string> TagIds = new(StringComparer.Ordinal);
        public List<StudioBlock> OriginalBlocks = new();
        public bool HasStructured;
    }

    private NotebookEditState? notebookEditState;
    private TextBox? studyNoteEditContent;
    private TextBox? studyNoteEditSubject;
    private TextBox? studyNoteEditTopic;
    private TextBox? studyNoteEditNote;
    private ComboBox? studyNoteEditMastery;
    private WrapPanel? studyNoteEditTags;
    private TextBox? studyNoteEditNewTag;
    private TextBlock? studyNoteEditError;
    private Button? studyNoteEditSave;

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

    private void NotebookBeginEdit(StudioEntry entry)
    {
        if (notebookBusy) { NotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        if (notebookEditState != null) { NotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        var structured = entry.Blocks.Where(b => !StudyNoteIsTextOnly(b)).ToList();
        var textBlocks = entry.Blocks.Where(StudyNoteIsTextOnly).Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToList();
        var editable = structured.Count == 0
            ? NotebookMarkdown(entry.Blocks)
            : textBlocks.Count > 0 ? string.Join("\n\n", textBlocks.Select(b => b.Text!.TrimEnd())) : entry.PlainText;
        notebookEditState = new NotebookEditState
        {
            EntryId = entry.Id,
            Content = editable,
            OriginalEditable = editable,
            Subject = entry.Subject ?? "",
            Topic = entry.Topic ?? "",
            Note = entry.Note ?? "",
            Mastery = string.IsNullOrWhiteSpace(entry.Mastery) ? "unmarked" : entry.Mastery,
            TagIds = new HashSet<string>(entry.Tags.Select(t => t.Id), StringComparer.Ordinal),
            OriginalBlocks = entry.Blocks.Select(b => b.Clone()).ToList(),
            HasStructured = structured.Count > 0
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
        studyNoteEditMastery = new ComboBox { Style = (Style)FindResource("FieldComboBox"), Width = 124, FontSize = 12.5, ItemsSource = StudyNoteMastery.Select(x => new StudyNoteChoice { Value = x.Code, Label = x.Label }).ToList() };
        foreach (StudyNoteChoice choice in studyNoteEditMastery.Items) if (choice.Value == state.Mastery) studyNoteEditMastery.SelectedItem = choice;
        if (studyNoteEditMastery.SelectedItem == null) studyNoteEditMastery.SelectedIndex = 0;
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
            studyNoteEditTags.Children.Add(check);
        }
        stack.Children.Add(studyNoteEditTags);
        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        studyNoteEditNewTag = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 150, MaxLength = 20, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "新标签名（最多20字）" };
        var addTag = StudyNoteButton("新建并勾选");
        addTag.Click += async (_, _) => await NotebookEditCreateTagAsync();
        studyNoteEditNewTag.KeyDown += async (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            await NotebookEditCreateTagAsync();
        };
        tagRow.Children.Add(studyNoteEditNewTag);
        tagRow.Children.Add(addTag);
        stack.Children.Add(tagRow);
        studyNoteEditError = new TextBlock
        {
            Text = "", FontSize = 12.5, Foreground = StudyNoteBrush("#9A4B17"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4)
        };
        stack.Children.Add(studyNoteEditError);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        studyNoteEditSave = StudyNoteButton("保存修改", true);
        studyNoteEditSave.Click += async (_, _) => await NotebookSaveEditAsync();
        var cancel = StudyNoteButton("取消");
        cancel.Click += (_, _) => NotebookCancelEdit();
        buttons.Children.Add(studyNoteEditSave);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        return card;
    }

    private void StudyNoteEditContentChanged(object sender, TextChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, studyNoteEditContent)) return;
        // Content is copied into the in-memory state only; the encrypted store is never written
        // until the explicit save button is clicked.
        if (notebookEditState != null) notebookEditState.Content = studyNoteEditContent?.Text ?? "";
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
        notebookEditState = null;
        studyNoteEditContent = studyNoteEditSubject = studyNoteEditTopic = studyNoteEditNote = studyNoteEditNewTag = null;
        studyNoteEditMastery = null;
        studyNoteEditTags = null;
        studyNoteEditError = null;
        studyNoteEditSave = null;
        NotebookSetFilterEnabled(true);
        NotebookSetStatus("已取消编辑，未保存任何修改。");
        NotebookRenderCards();
    }

    private async Task NotebookSaveEditAsync()
    {
        var state = notebookEditState;
        if (state == null || !NotebookActive) return;
        if (notebookBusy) return;
        NotebookCaptureEdit();
        var text = (state.Content ?? "").Trim();
        if (text.Length == 0 && !state.HasStructured)
        {
            if (studyNoteEditError != null) studyNoteEditError.Text = "摘录内容不能为空。";
            NotebookSetStatus("保存失败，输入已保留：摘录内容不能为空。");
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
        notebookBusy = true;
        if (studyNoteEditError != null) studyNoteEditError.Text = "";
        if (studyNoteEditSave != null) studyNoteEditSave.IsEnabled = false;
        var epoch = notebookEpoch;
        try
        {
            await StudyNoteApi.UpdateEntryAsync(state.EntryId, blocks, note, subject, topic,
                state.TagIds.ToList(), state.Mastery, lifetime.Token);
            if (epoch != notebookEpoch) return;
            notebookEditState = null;
            studyNoteEditContent = studyNoteEditSubject = studyNoteEditTopic = studyNoteEditNote = studyNoteEditNewTag = null;
            studyNoteEditMastery = null;
            studyNoteEditTags = null;
            studyNoteEditError = null;
            studyNoteEditSave = null;
            NotebookSetFilterEnabled(true);
            NotebookSetStatus("已保存修改。");
            await NotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch != notebookEpoch) return;
            var message = UiFailureText(ex);
            if (studyNoteEditError != null) studyNoteEditError.Text = "保存失败，输入已保留：" + message;
            else NotebookSetStatus("保存失败，输入已保留：" + message);
            if (studyNoteEditSave != null) studyNoteEditSave.IsEnabled = true;
        }
        finally { if (epoch == notebookEpoch) notebookBusy = false; }
    }

    private async Task NotebookEditCreateTagAsync()
    {
        if (notebookEditState == null || notebookBusy) return;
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
            studyNoteEditTags?.Children.Add(new CheckBox
            {
                Content = tag.Name, Tag = tag.Id, IsChecked = true,
                Margin = new Thickness(0, 0, 12, 6), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            });
            NotebookRenderTagManager();
            if (studyNoteEditError != null) studyNoteEditError.Text = "已新建并勾选标签：" + tag.Name;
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
}
