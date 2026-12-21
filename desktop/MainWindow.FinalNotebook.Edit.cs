using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace FinEduApp;

public partial class MainWindow
{
    private sealed class FinalNotebookEditState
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

    private FinalNotebookEditState? finalNotebookEditState;
    private TextBox? finalNoteEditContent;
    private TextBox? finalNoteEditSubject;
    private TextBox? finalNoteEditTopic;
    private TextBox? finalNoteEditNote;
    private ComboBox? finalNoteEditMastery;
    private WrapPanel? finalNoteEditTags;
    private TextBox? finalNoteEditNewTag;
    private TextBlock? finalNoteEditError;
    private Button? finalNoteEditSave;

    private bool FinalNoteIsTextOnly(StudioBlock block) =>
        (block.Type ?? "").Equals("text", StringComparison.OrdinalIgnoreCase);

    private void FinalNotebookSetFilterEnabled(bool enabled)
    {
        if (finalNotebookSearch != null) finalNotebookSearch.IsEnabled = enabled;
        if (finalNotebookSubject != null) finalNotebookSubject.IsEnabled = enabled;
        if (finalNotebookMasteryFilter != null) finalNotebookMasteryFilter.IsEnabled = enabled;
        if (finalNotebookTagFilter != null) finalNotebookTagFilter.IsEnabled = enabled;
        if (finalNotebookSort != null) finalNotebookSort.IsEnabled = enabled;
    }

    private void FinalNotebookBeginEdit(StudioEntry entry)
    {
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        var structured = entry.Blocks.Where(b => !FinalNoteIsTextOnly(b)).ToList();
        var textBlocks = entry.Blocks.Where(FinalNoteIsTextOnly).Where(b => !string.IsNullOrWhiteSpace(b.Text)).ToList();
        var editable = structured.Count == 0
            ? FinalNotebookMarkdown(entry.Blocks)
            : textBlocks.Count > 0 ? string.Join("\n\n", textBlocks.Select(b => b.Text!.TrimEnd())) : entry.PlainText;
        finalNotebookEditState = new FinalNotebookEditState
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
        finalNotebookMasked.Remove(entry.Id);
        FinalNotebookSetFilterEnabled(false);
        FinalNotebookSetStatus("正在编辑摘录；点击取消不会写入任何修改。");
        FinalNotebookRenderCards();
    }

    private Border FinalNotebookBuildEditCard(StudioEntry entry)
    {
        var state = finalNotebookEditState!;
        var card = new Border
        {
            Background = FinalNoteBrush("#F4FBF9"), BorderBrush = FinalNoteBrush("#5CAFA4"),
            BorderThickness = new Thickness(1.3), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 10), Margin = new Thickness(0, 0, 0, 11)
        };
        var stack = new StackPanel();
        card.Child = stack;
        stack.Children.Add(new TextBlock { Text = "编辑摘录 · 仅确认保存后写入本地加密整理本", FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = FinalNoteBrush("#173A36"), Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(FinalNoteLabel("内容（可修改）"));
        finalNoteEditContent = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            Text = state.Content, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 86, MaxHeight = 230,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13.5,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 6)
        };
        finalNoteEditContent.TextChanged += FinalNoteEditContentChanged;
        stack.Children.Add(finalNoteEditContent);
        if (state.HasStructured)
            stack.Children.Add(FinalNoteLabel("含公式、表格、代码、列表、引用或图片等结构：这里只改文字，其他结构按原顺序保留。", 11.5));
        var fields = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        finalNoteEditSubject = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = state.Subject, Width = 165, MaxLength = 40, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "科目；留空保存为未分类" };
        finalNoteEditTopic = new TextBox { Style = (Style)FindResource("FieldTextBox"), Text = state.Topic, Width = 190, MaxLength = 80, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "知识点；留空保存为未分类" };
        finalNoteEditMastery = new ComboBox { Style = (Style)FindResource("FieldComboBox"), Width = 124, FontSize = 12.5, ItemsSource = FinalNoteMastery.Select(x => new FinalNoteChoice { Value = x.Code, Label = x.Label }).ToList() };
        foreach (FinalNoteChoice choice in finalNoteEditMastery.Items) if (choice.Value == state.Mastery) finalNoteEditMastery.SelectedItem = choice;
        if (finalNoteEditMastery.SelectedItem == null) finalNoteEditMastery.SelectedIndex = 0;
        fields.Children.Add(FinalNoteField("科目", finalNoteEditSubject));
        fields.Children.Add(FinalNoteField("知识点", finalNoteEditTopic));
        fields.Children.Add(FinalNoteField("掌握状态", finalNoteEditMastery));
        stack.Children.Add(fields);
        stack.Children.Add(FinalNoteLabel("备注"));
        finalNoteEditNote = new TextBox
        {
            Style = (Style)FindResource("FieldTextBox"),
            Text = state.Note, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 46, MaxHeight = 100,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 12.5,
            Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 8)
        };
        stack.Children.Add(finalNoteEditNote);
        stack.Children.Add(FinalNoteLabel("标签（可多选；可新建并勾选）"));
        finalNoteEditTags = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var metaTags = finalNotebookMeta?.Tags ?? new List<StudioTag>();
        foreach (var tag in metaTags)
        {
            var check = new CheckBox
            {
                Content = tag.Name, Tag = tag.Id, IsChecked = state.TagIds.Contains(tag.Id),
                Margin = new Thickness(0, 0, 12, 6), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            finalNoteEditTags.Children.Add(check);
        }
        stack.Children.Add(finalNoteEditTags);
        var tagRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        finalNoteEditNewTag = new TextBox { Style = (Style)FindResource("FieldTextBox"), Width = 150, MaxLength = 20, Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5, ToolTip = "新标签名（最多20字）" };
        var addTag = FinalNoteButton("新建并勾选");
        addTag.Click += async (_, _) => await FinalNotebookEditCreateTagAsync();
        finalNoteEditNewTag.KeyDown += async (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Enter) return;
            args.Handled = true;
            await FinalNotebookEditCreateTagAsync();
        };
        tagRow.Children.Add(finalNoteEditNewTag);
        tagRow.Children.Add(addTag);
        stack.Children.Add(tagRow);
        finalNoteEditError = new TextBlock
        {
            Text = "", FontSize = 12.5, Foreground = FinalNoteBrush("#9A4B17"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4)
        };
        stack.Children.Add(finalNoteEditError);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        finalNoteEditSave = FinalNoteButton("保存修改", true);
        finalNoteEditSave.Click += async (_, _) => await FinalNotebookSaveEditAsync();
        var cancel = FinalNoteButton("取消");
        cancel.Click += (_, _) => FinalNotebookCancelEdit();
        buttons.Children.Add(finalNoteEditSave);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        return card;
    }

    private void FinalNoteEditContentChanged(object sender, TextChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, finalNoteEditContent)) return;
        // Content is copied into the in-memory state only; the encrypted store is never written
        // until the explicit save button is clicked.
        if (finalNotebookEditState != null) finalNotebookEditState.Content = finalNoteEditContent?.Text ?? "";
    }

    private void FinalNotebookCaptureEdit()
    {
        var state = finalNotebookEditState;
        if (state == null) return;
        state.Content = finalNoteEditContent?.Text ?? state.Content;
        state.Subject = finalNoteEditSubject?.Text ?? state.Subject;
        state.Topic = finalNoteEditTopic?.Text ?? state.Topic;
        state.Note = finalNoteEditNote?.Text ?? state.Note;
        state.Mastery = (finalNoteEditMastery?.SelectedItem as FinalNoteChoice)?.Value ?? state.Mastery;
        if (finalNoteEditTags != null)
        {
            state.TagIds.Clear();
            foreach (CheckBox check in finalNoteEditTags.Children.OfType<CheckBox>())
                if (check.IsChecked == true && check.Tag is string id) state.TagIds.Add(id);
        }
    }

    private void FinalNotebookCancelEdit()
    {
        if (finalNotebookEditState == null) return;
        finalNotebookEditState = null;
        finalNoteEditContent = finalNoteEditSubject = finalNoteEditTopic = finalNoteEditNote = finalNoteEditNewTag = null;
        finalNoteEditMastery = null;
        finalNoteEditTags = null;
        finalNoteEditError = null;
        finalNoteEditSave = null;
        FinalNotebookSetFilterEnabled(true);
        FinalNotebookSetStatus("已取消编辑，未保存任何修改。");
        FinalNotebookRenderCards();
    }

    private async Task FinalNotebookSaveEditAsync()
    {
        var state = finalNotebookEditState;
        if (state == null || !FinalNotebookActive) return;
        if (finalNotebookBusy) return;
        FinalNotebookCaptureEdit();
        var text = (state.Content ?? "").Trim();
        if (text.Length == 0 && !state.HasStructured)
        {
            if (finalNoteEditError != null) finalNoteEditError.Text = "摘录内容不能为空。";
            FinalNotebookSetStatus("保存失败，输入已保留：摘录内容不能为空。");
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
                if (FinalNoteIsTextOnly(original))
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
        finalNotebookBusy = true;
        if (finalNoteEditError != null) finalNoteEditError.Text = "";
        if (finalNoteEditSave != null) finalNoteEditSave.IsEnabled = false;
        var epoch = finalNotebookEpoch;
        try
        {
            await FinalNoteApi.UpdateEntryAsync(state.EntryId, blocks, note, subject, topic,
                state.TagIds.ToList(), state.Mastery, lifetime.Token);
            if (epoch != finalNotebookEpoch) return;
            finalNotebookEditState = null;
            finalNoteEditContent = finalNoteEditSubject = finalNoteEditTopic = finalNoteEditNote = finalNoteEditNewTag = null;
            finalNoteEditMastery = null;
            finalNoteEditTags = null;
            finalNoteEditError = null;
            finalNoteEditSave = null;
            FinalNotebookSetFilterEnabled(true);
            FinalNotebookSetStatus("已保存修改。");
            await FinalNotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch != finalNotebookEpoch) return;
            var message = FinalFailureText(ex);
            if (finalNoteEditError != null) finalNoteEditError.Text = "保存失败，输入已保留：" + message;
            else FinalNotebookSetStatus("保存失败，输入已保留：" + message);
            if (finalNoteEditSave != null) finalNoteEditSave.IsEnabled = true;
        }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }

    private async Task FinalNotebookEditCreateTagAsync()
    {
        if (finalNotebookEditState == null || finalNotebookBusy) return;
        FinalNotebookCaptureEdit();
        var name = finalNoteEditNewTag?.Text.Trim() ?? "";
        if (name.Length == 0)
        {
            if (finalNoteEditError != null) finalNoteEditError.Text = "请输入新标签名。";
            return;
        }
        finalNotebookBusy = true;
        if (finalNoteEditError != null) finalNoteEditError.Text = "";
        var epoch = finalNotebookEpoch;
        try
        {
            var result = await FinalNoteApi.CreateTagAsync(name, lifetime.Token);
            if (epoch != finalNotebookEpoch || finalNotebookEditState == null) return;
            if (finalNoteEditNewTag != null) finalNoteEditNewTag.Text = "";
            var tag = result.Tag;
            finalNotebookMeta ??= new StudioMeta();
            if (finalNotebookMeta.Tags.All(t => t.Id != tag.Id)) finalNotebookMeta.Tags.Add(tag);
            finalNotebookEditState.TagIds.Add(tag.Id);
            finalNoteEditTags?.Children.Add(new CheckBox
            {
                Content = tag.Name, Tag = tag.Id, IsChecked = true,
                Margin = new Thickness(0, 0, 12, 6), FontSize = 12.5,
                VerticalContentAlignment = VerticalAlignment.Center
            });
            FinalNotebookRenderTagManager();
            if (finalNoteEditError != null) finalNoteEditError.Text = "已新建并勾选标签：" + tag.Name;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == finalNotebookEpoch && finalNoteEditError != null)
                finalNoteEditError.Text = "新建标签失败，输入已保留：" + FinalFailureText(ex);
        }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }

    private async Task FinalNotebookQuickMasteryAsync(StudioEntry entry, string code)
    {
        if (!FinalNotebookActive) return;
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        if (entry.Mastery == code) { FinalNotebookSetStatus("当前已是该掌握状态。"); return; }
        finalNotebookBusy = true;
        var epoch = finalNotebookEpoch;
        try
        {
            var result = await FinalNoteApi.SetMasteryAsync(entry.Id, code, lifetime.Token);
            if (epoch != finalNotebookEpoch) return;
            entry.Mastery = result.Entry.Mastery;
            entry.MasteryLabel = result.Entry.MasteryLabel;
            entry.UpdatedAt = result.Entry.UpdatedAt;
            FinalNotebookSetStatus("已更新掌握状态：" + FinalNoteMasteryLabel(code));
            await FinalNotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == finalNotebookEpoch) FinalNotebookSetStatus("更新掌握状态失败：" + FinalFailureText(ex)); }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }

    private async Task FinalNotebookDeleteEntryAsync(StudioEntry entry)
    {
        if (!FinalNotebookActive) return;
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var confirm = MessageBox.Show(this, "确定删除这条摘录吗？删除后无法恢复（关联的本地图片也会清理）。", "删除摘录",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        finalNotebookBusy = true;
        var epoch = finalNotebookEpoch;
        try
        {
            await FinalNoteApi.DeleteEntryAsync(entry.Id, lifetime.Token);
            if (epoch != finalNotebookEpoch) return;
            finalNotebookMasked.Remove(entry.Id);
            finalNotebookEntries.Remove(entry);
            FinalNotebookSetStatus("已删除摘录。");
            await FinalNotebookRefreshAsync(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == finalNotebookEpoch) FinalNotebookSetStatus("删除摘录失败：" + FinalFailureText(ex)); }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }

    private async Task FinalNotebookClearSourceAsync(StudioEntry entry)
    {
        if (!FinalNotebookActive) return;
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var confirm = MessageBox.Show(this, "清除这条摘录与原对话的关联吗？摘录内容和原对话本身都不会被删除，清除后无法再从整理本跳转。", "清除来源",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        finalNotebookBusy = true;
        var epoch = finalNotebookEpoch;
        try
        {
            var result = await FinalNoteApi.ClearSourceAsync(entry.Id, lifetime.Token);
            if (epoch != finalNotebookEpoch) return;
            entry.Source = result.Entry.Source;
            entry.SourceState = result.Entry.SourceState;
            FinalNotebookSetStatus("已清除来源关联，摘录仍保留。");
            FinalNotebookRenderCards();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (epoch == finalNotebookEpoch) FinalNotebookSetStatus("清除来源失败：" + FinalFailureText(ex)); }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }

    private async Task FinalNotebookJumpToSourceAsync(StudioEntry entry)
    {
        if (!FinalNotebookActive) return;
        if (finalNotebookEditState != null) { FinalNotebookSetStatus("请先保存或取消正在编辑的摘录。"); return; }
        if (finalNotebookBusy) { FinalNotebookSetStatus("正在处理上一项操作，请稍候。"); return; }
        var source = entry.Source;
        if (source == null || string.IsNullOrWhiteSpace(source.SessionId))
        {
            FinalNotebookSetStatus("这条摘录没有可用的原对话来源。");
            return;
        }
        if (entry.SourceState == "cleared")
        {
            FinalNotebookSetStatus("来源关联已清除，无法跳转到原对话。摘录内容仍保留。");
            return;
        }
        finalNotebookBusy = true;
        var epoch = finalNotebookEpoch;
        var api = FinalNoteApi;
        try
        {
            if (entry.SourceState == "invalid")
            {
                var check = await api.CheckSourceAsync(entry.Id, lifetime.Token);
                if (epoch != finalNotebookEpoch) return;
                entry.Source = check.Entry.Source;
                entry.SourceState = check.Entry.SourceState;
                if (entry.SourceState != "valid")
                {
                    FinalNotebookSetStatus("来源已失效：原回答可能已被删除，摘录内容仍完整保留。可清除来源关联。");
                    FinalNotebookRenderCards();
                    return;
                }
            }
            FinalNotebookSetStatus("正在定位原对话的这一轮…");
            Entry? targetEntry = null;
            foreach (var candidate in entries)
                if (phase2EntryLinks.TryGetValue(candidate, out var candidateLink) &&
                    candidateLink.SessionId == source.SessionId) { targetEntry = candidate; break; }
            if (targetEntry == null)
            {
                var detail = await api.GetSessionAsync(source.SessionId, lifetime.Token);
                if (epoch != finalNotebookEpoch || !AccountCurrent) return;
                var turns = detail.Turns?.ToList() ?? new List<StudioTurn>();
                var ids = new HashSet<string>(turns.Where(t => t != null).Select(t => t.Id), StringComparer.Ordinal);
                var page = 2;
                while (turns.Count < detail.TurnTotal && page <= 100)
                {
                    var next = await api.GetTurnsAsync(source.SessionId, page++, 50, lifetime.Token);
                    if (epoch != finalNotebookEpoch || !AccountCurrent) return;
                    if (next?.Items is not { Count: > 0 }) break;
                    foreach (var turn in next.Items) if (turn != null && ids.Add(turn.Id)) turns.Add(turn);
                    if (!next.HasMore) break;
                }
                turns = turns.OrderBy(t => t.Ordinal).ThenBy(t => t.CreatedAt, StringComparer.Ordinal).ToList();
                targetEntry = Phase2HydrateEntry(detail.Session, turns, activeAccount!);
                if (targetEntry == null)
                {
                    FinalNotebookSetStatus("来源已失效：原会话中没有可定位的回答。摘录内容仍保留。");
                    return;
                }
                entries.Add(targetEntry);
                FinalPopulateFilters();
                Render();
            }
            if (epoch != finalNotebookEpoch || !AccountCurrent) return;
            // The real turn id is authoritative. Never fall back to an unrelated answer in another turn.
            var targetMessage = targetEntry.Messages.FirstOrDefault(m => m.Role != "user" && m.TurnId == source.TurnId);
            if (targetMessage == null)
            {
                FinalNotebookSetStatus("来源已失效：这一轮回答已不在原会话中，未跳转到其他回答。");
                return;
            }
            if (!ReferenceEquals(Selected, targetEntry)) History.SelectedItem = targetEntry;
            if (!ReferenceEquals(Selected, targetEntry))
            {
                FinalNotebookSetStatus("无法在侧栏中打开原对话；摘录内容仍保留。");
                return;
            }
            // Return from the inline notebook to the original conversation before locating the
            // turn, so long sources can actually be scrolled into view in the chat page.
            EnterPage(TaskArea);
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (AccountCurrent && Selected == targetEntry) FinalRevealMessage(targetEntry, targetMessage);
            }), DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (epoch == finalNotebookEpoch)
                FinalNotebookSetStatus("来源跳转失败（不会打开其他回答）：" + FinalFailureText(ex));
        }
        finally { if (epoch == finalNotebookEpoch) finalNotebookBusy = false; }
    }
}
