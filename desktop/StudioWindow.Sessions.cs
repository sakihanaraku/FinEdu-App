using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FinEduApp;

// Session history, pagination, search, rename/classification and left-rail turn location.
public partial class StudioWindow
{
    private int _sessionTotal;

    private async Task LoadSessionsAsync()
    {
        var result = await _api.ListSessionsAsync(1, 30, _sessionQuery.Length > 0 ? _sessionQuery : null, _lifetime.Token);
        _sessions.Clear();
        _sessions.AddRange(result.Items);
        _sessionTotal = result.Total;
        _sessionPage = 1;
        _hasMoreSessions = result.HasMore;
        _expandedSessions.RemoveWhere(id => !_sessions.Any(s => s.Id == id));
        SyncCurrentFromList();
        RenderSessionList();
    }

    private void SyncCurrentFromList()
    {
        if (_current == null) return;
        var found = _sessions.FirstOrDefault(s => s.Id == _current.Id);
        if (found != null) _current = found;
    }

    private async Task RefreshSessionsAfterTurnAsync(string? reloadExpandedId = null)
    {
        try
        {
            await LoadSessionsAsync();
            if (reloadExpandedId != null && _expandedSessions.Contains(reloadExpandedId))
            {
                var turns = await _api.GetTurnsAsync(reloadExpandedId, 1, 50, _lifetime.Token);
                _sessionTurnCache[reloadExpandedId] = new SessionTurns
                {
                    Items = turns.Items.OrderBy(t => t.Ordinal).ToList(),
                    Page = 1,
                    HasMore = turns.HasMore
                };
                RenderSessionList();
            }
        }
        catch (OperationCanceledException) { }
        catch (ServiceError) { /* history refresh failure must not lose the generated answer */ }
        catch { }
    }

    private void RenderSessionList()
    {
        if (SessionListPanel == null) return;
        SessionListPanel.Children.Clear();
        if (_sessions.Count == 0)
        {
            SessionListPanel.Children.Add(new TextBlock
            {
                Text = _sessionQuery.Length > 0
                    ? "没有找到匹配的会话。\n可以换一个关键词，或清空搜索查看全部历史。"
                    : "还没有会话记录。\n点击上方“新建会话”，发送第一条问题后会自动保存。",
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6C858B")),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 10, 4, 10),
                LineHeight = 20
            });
        }
        for (var i = 0; i < _sessions.Count; i++)
        {
            SessionListPanel.Children.Add(BuildSessionCard(_sessions[i], i));
        }
        SessionCountText.Text = _sessionTotal > 0
            ? (_sessionQuery.Length > 0 ? $"匹配 {_sessionTotal} 个" : $"共 {_sessionTotal} 个") + (_hasMoreSessions ? " · 可加载更多" : "")
            : "";
        LoadMoreSessionsButton.Visibility = _hasMoreSessions ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreSessionsButton.Content = _hasMoreSessions ? $"加载更多会话（已显示 {_sessions.Count}/{_sessionTotal}）" : "加载更多会话";
        _searchButton = SessionSearchBox.Parent is Grid g
            ? g.Children.OfType<Button>().FirstOrDefault()
            : _searchButton;
    }

    private Button? _searchButton;

    private Border BuildSessionCard(StudioSessionSummary session, int index)
    {
        var active = _current?.Id == session.Id;
        var expanded = _expandedSessions.Contains(session.Id);
        var card = new Border
        {
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#EAF6F3" : "#FFFFFF")),
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#9BCFC7" : "#DDE9E7")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 7)
        };
        var root = new StackPanel();

        // The main body is a button so the whole title area is keyboard/accessible-clickable.
        var openButton = new Button
        {
            Style = (Style)FindResource("SGhost"),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 1, 2, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Cursor = Cursors.Hand,
            ToolTip = "打开会话"
        };
        SetAutomation(openButton, $"StudioSessionOpen_{index}", "打开会话：" + session.DisplayTitle);
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = session.DisplayTitle,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#155951" : "#203B40")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap
        });
        if (!string.IsNullOrWhiteSpace(session.MetaLine))
        {
            body.Children.Add(new TextBlock
            {
                Text = session.MetaLine,
                FontSize = 11.5,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5B727B")),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }
        body.Children.Add(new TextBlock
        {
            Text = session.TurnCount > 0
                ? $"{(string.IsNullOrWhiteSpace(session.LastActionLabel) ? "已有对话" : "最近：" + session.LastActionLabel)} · {session.TurnCount} 个动作"
                : "尚未开始 · 还没有动作记录",
            FontSize = 11,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#748B91")),
            Margin = new Thickness(0, 3, 0, 0)
        });
        openButton.Content = body;
        openButton.Click += async (_, _) =>
        {
            if (_busy || _opening) return;
            if (_current?.Id == session.Id) return;
            await OpenSessionFromListAsync(session.Id);
        };
        root.Children.Add(openButton);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(1, 5, 0, 0) };
        var expandButton = SmallButton(expanded ? "▾ 收起动作" : "▸ 展开动作", $"StudioSessionExpand_{index}",
            (expanded ? "收起" : "展开") + "会话动作记录", null!);
        expandButton.Click += async (_, _) => await ToggleExpandAsync(session.Id);
        tools.Children.Add(expandButton);
        var editButton = SmallButton("编辑", $"StudioSessionEdit_{index}", "编辑会话分类", null!);
        editButton.Click += async (_, _) => await EditSessionAsync(session);
        tools.Children.Add(editButton);
        var deleteButton = SmallButton("删除", $"StudioSessionDelete_{index}", "删除会话", null!);
        deleteButton.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9A4A36"));
        deleteButton.Click += async (_, _) => await DeleteSessionAsync(session);
        tools.Children.Add(deleteButton);
        root.Children.Add(tools);

        if (expanded)
        {
            var turnBox = new StackPanel { Margin = new Thickness(4, 4, 0, 2) };
            if (!_sessionTurnCache.TryGetValue(session.Id, out var cache))
            {
                turnBox.Children.Add(new TextBlock
                {
                    Text = "正在载入动作记录…",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#748B91")),
                    Margin = new Thickness(3, 2, 0, 2)
                });
            }
            else if (cache.Items.Count == 0)
            {
                turnBox.Children.Add(new TextBlock
                {
                    Text = "该会话还没有动作记录。",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#748B91")),
                    Margin = new Thickness(3, 2, 0, 2)
                });
            }
            else
            {
                foreach (var turn in cache.Items)
                {
                    var label = $"{OrdinalLabel(turn.Ordinal)} {turn.ActionLabel}{(turn.IsFollowUp ? "（追问）" : "")} · {TurnStateLabel(turn.State)}";
                    var turnButton = new Button
                    {
                        Style = (Style)FindResource("SGhost"),
                        Content = label,
                        FontSize = 11.5,
                        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#36565C")),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(4, 3, 4, 3),
                        Margin = new Thickness(0, 0, 0, 1),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Cursor = Cursors.Hand,
                        ToolTip = "定位到这一轮对话"
                    };
                    SetAutomation(turnButton, $"StudioSessionTurn_{index}_{turn.Ordinal}", "定位动作：" + label);
                    var captured = turn;
                    turnButton.Click += async (_, _) => await OpenAtTurnAsync(session.Id, captured.Id, null);
                    turnBox.Children.Add(turnButton);
                }
                if (cache.HasMore)
                {
                    turnBox.Children.Add(new TextBlock
                    {
                        Text = "仅列出最近 50 个动作；打开会话可继续加载更早记录。",
                        FontSize = 10.5,
                        Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#82979C")),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(4, 4, 2, 0)
                    });
                }
            }
            root.Children.Add(turnBox);
        }

        card.Child = root;
        return card;
    }

    private static string OrdinalLabel(int ordinal)
    {
        if (ordinal <= 0) return "•";
        return ordinal <= 20 ? $"{ordinal}." : $"#{ordinal}";
    }

    private static string TurnStateLabel(string state) => state switch
    {
        "queued" => "排队中",
        "running" => "生成中",
        "completed" => "已生成",
        "failed" => "生成失败",
        "cancelled" => "已停止",
        _ => state
    };

    private async Task OpenSessionFromListAsync(string sessionId)
    {
        if (_busy || _opening) return;
        await OpenSessionAsync(sessionId, clearPrompt: true);
    }

    private async Task ToggleExpandAsync(string sessionId)
    {
        if (_busy || _opening) return;
        if (_expandedSessions.Contains(sessionId))
        {
            _expandedSessions.Remove(sessionId);
            RenderSessionList();
            return;
        }
        _expandedSessions.Add(sessionId);
        if (!_sessionTurnCache.ContainsKey(sessionId))
        {
            RenderSessionList();
            try
            {
                var turns = await _api.GetTurnsAsync(sessionId, 1, 50, _lifetime.Token);
                _sessionTurnCache[sessionId] = new SessionTurns
                {
                    Items = turns.Items.OrderBy(t => t.Ordinal).ToList(),
                    Page = 1,
                    HasMore = turns.HasMore
                };
            }
            catch (OperationCanceledException) { return; }
            catch (ServiceError ex)
            {
                _sessionTurnCache.Remove(sessionId);
                ShowNotice("动作记录加载失败：" + ex.Message, error: true);
                _expandedSessions.Remove(sessionId);
            }
            catch
            {
                _sessionTurnCache.Remove(sessionId);
                ShowNotice("动作记录加载失败，请稍后重试。", error: true);
                _expandedSessions.Remove(sessionId);
            }
        }
        RenderSessionList();
    }

    /// <summary>Open a session (if needed) and highlight the requested turn/message.</summary>
    private async Task OpenAtTurnAsync(string sessionId, string turnId, string? messageId)
    {
        if (_busy || _opening) return;
        if (_current?.Id != sessionId)
        {
            var opened = await OpenSessionAsync(sessionId, clearPrompt: true, highlightTurnId: turnId, highlightMessageId: messageId);
            if (!opened) return;
        }
        else
        {
            await LocateTurnAsync(sessionId, turnId, messageId);
        }
        if (!IsVisible) Show();
        Activate();
    }

    private async Task<bool> OpenSessionAsync(string sessionId, bool clearPrompt = true, string? highlightTurnId = null,
        string? highlightMessageId = null)
    {
        if (_busy) return false;
        var previousOpening = _opening;
        _opening = true;
        UpdateComposerState();
        try
        {
            var detail = await _api.GetSessionAsync(sessionId, _lifetime.Token);
            _current = detail.Session;
            _turns = detail.Turns.OrderBy(t => t.Ordinal).ToList();
            _turnPage = 1;
            _hasOlderTurns = detail.HasOlder;
            _highlightTurnId = highlightTurnId;
            _highlightMessageId = highlightMessageId;
            _followUpTurnId = null;
            _quote = null;
            _pendingTurn = null;
            ResetSecondRoundForSessionChange();
            ResetContextSelection(silent: true);
            _visibleSuggestionMessageId = "";
            _visibleSuggestionTurnId = "";
            if (clearPrompt) PromptBox.Clear();

            var located = highlightTurnId == null || _turns.Any(t => t.Id == highlightTurnId);
            if (!located && highlightTurnId != null)
            {
                var fetched = await FetchTurnsThroughAsync(sessionId, highlightTurnId);
                if (fetched.Found)
                {
                    _turns = fetched.Turns;
                    _turnPage = fetched.LastPage;
                    _hasOlderTurns = fetched.HasMore;
                    located = true;
                }
            }

            UpdateHeaderUi();
            UpdateEmptyState();
            RenderTurns(scrollToBottom: highlightTurnId == null, scrollToHighlight: highlightTurnId != null);
            UpdateAttachmentUi();
            RenderSessionList();
            ShowNotice(located ? (highlightTurnId != null ? "已定位到所选对话记录。" : "") : "未找到目标动作，已打开会话。", error: highlightTurnId != null && !located);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ServiceError ex)
        {
            ShowNotice("打开会话失败：" + ex.Message, error: true);
            return false;
        }
        catch
        {
            ShowNotice("打开会话失败，请稍后重试。", error: true);
            return false;
        }
        finally
        {
            _opening = previousOpening;
            UpdateComposerState();
        }
    }

    private sealed class FetchedTurns
    {
        public bool Found { get; set; }
        public List<StudioTurn> Turns { get; set; } = new();
        public int LastPage { get; set; } = 1;
        public bool HasMore { get; set; }
    }

    /// <summary>Page forward from newest until the target turn is found (bounded), merging newest→oldest pages.</summary>
    private async Task<FetchedTurns> FetchTurnsThroughAsync(string sessionId, string targetTurnId)
    {
        var merged = new Dictionary<string, StudioTurn>();
        var page = 1;
        var lastPage = 1;
        var hasMore = false;
        for (var guard = 0; guard < 40; guard++)
        {
            var result = await _api.GetTurnsAsync(sessionId, page, 50, _lifetime.Token);
            foreach (var turn in result.Items) merged[turn.Id] = turn;
            lastPage = result.Page > 0 ? result.Page : page;
            hasMore = result.HasMore;
            if (result.Items.Any(t => t.Id == targetTurnId))
            {
                return new FetchedTurns
                {
                    Found = true,
                    Turns = merged.Values.OrderBy(t => t.Ordinal).ToList(),
                    LastPage = lastPage,
                    HasMore = hasMore
                };
            }
            if (!result.HasMore || result.Items.Count == 0) break;
            page = lastPage + 1;
        }
        return new FetchedTurns { Found = false, Turns = merged.Values.OrderBy(t => t.Ordinal).ToList(), LastPage = lastPage, HasMore = hasMore };
    }

    /// <summary>Locate a turn within the currently open session, fetching older pages when required.</summary>
    private async Task<bool> LocateTurnAsync(string sessionId, string turnId, string? messageId)
    {
        if (_current?.Id != sessionId) return false;
        _highlightTurnId = turnId;
        _highlightMessageId = messageId;
        if (_turns.Any(t => t.Id == turnId))
        {
            RenderTurns(scrollToBottom: false, scrollToHighlight: true);
            ShowNotice("已定位到所选记录。");
            return true;
        }
        var previousOpening = _opening;
        _opening = true;
        UpdateComposerState();
        try
        {
            ShowNotice("正在加载更多历史记录并定位…");
            var fetched = await FetchTurnsThroughAsync(sessionId, turnId);
            if (!fetched.Found)
            {
                ShowNotice("该记录已不可用，可能已被删除或超出了可加载范围。", error: true);
                return false;
            }
            _turns = fetched.Turns;
            _turnPage = fetched.LastPage;
            _hasOlderTurns = fetched.HasMore;
            UpdateHeaderUi();
            RenderTurns(scrollToBottom: false, scrollToHighlight: true);
            UpdateEmptyState();
            ShowNotice("已加载更多历史并定位到所选记录。");
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ServiceError ex)
        {
            ShowNotice("定位历史记录失败：" + ex.Message, error: true);
            return false;
        }
        catch
        {
            ShowNotice("定位历史记录失败，请稍后重试。", error: true);
            return false;
        }
        finally
        {
            _opening = previousOpening;
            UpdateComposerState();
        }
    }

    private async Task LoadMoreTurnsAsync()
    {
        if (_busy || _opening || _current == null || !_hasOlderTurns) return;
        var previousOpening = _opening;
        _opening = true;
        UpdateComposerState();
        try
        {
            var next = _turnPage + 1;
            var result = await _api.GetTurnsAsync(_current.Id, next, 50, _lifetime.Token);
            var merged = _turns.Concat(result.Items).GroupBy(t => t.Id).Select(g => g.First()).OrderBy(t => t.Ordinal).ToList();
            _turns = merged;
            _turnPage = result.Page > 0 ? result.Page : next;
            _hasOlderTurns = result.HasMore;
            var oldHeight = ConversationScroll.ScrollableHeight;
            var oldOffset = ConversationScroll.VerticalOffset;
            RenderTurns(scrollToBottom: false);
            // Keep the reading position anchored when older content is prepended.
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                ConversationScroll.UpdateLayout();
                var delta = ConversationScroll.ScrollableHeight - oldHeight;
                if (delta > 0) ConversationScroll.ScrollToVerticalOffset(oldOffset + delta);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
            UpdateHeaderUi();
            ShowNotice($"已加载更早的 {result.Items.Count} 个动作，共显示 {_turns.Count} 个。");
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex) { ShowNotice("加载更早记录失败：" + ex.Message, error: true); }
        catch { ShowNotice("加载更早记录失败，请稍后重试。", error: true); }
        finally
        {
            _opening = previousOpening;
            UpdateComposerState();
        }
    }

    // ------------------------------------------------------------------ new / rename / delete

    private void NewSessionClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        StartDraft(clearPrompt: true, clearNotice: true);
        PromptBox.Focus();
        ShowNotice("已新建空白会话；发送第一条问题后保存到历史。");
    }

    private void StartDraft(bool clearPrompt, bool clearNotice)
    {
        _current = null;
        _turns = new List<StudioTurn>();
        _turnPage = 1;
        _hasOlderTurns = false;
        _highlightTurnId = null;
        _highlightMessageId = null;
        _pendingTurn = null;
        _followUpTurnId = null;
        _quote = null;
        ResetSecondRoundForSessionChange();
        _dismissedSuggestions.Clear();
        _visibleSuggestionMessageId = "";
        _visibleSuggestionTurnId = "";
        ResetContextSelection(silent: true);
        if (clearPrompt) PromptBox.Clear();
        if (clearNotice) ShowNotice("");
        UpdateHeaderUi();
        UpdateEmptyState();
        RenderTurns(scrollToBottom: false);
        UpdateAttachmentUi();
        RenderSessionList();
        UpdateComposerState();
    }

    private void EditInfoClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening) return;
        if (_current == null)
        {
            ShowNotice("请先打开或开始一段会话，再编辑分类。");
            return;
        }
        _ = EditSessionAsync(_current);
    }

    private async Task EditSessionAsync(StudioSessionSummary session)
    {
        if (_busy || _opening) return;
        var dialog = new Window
        {
            Title = "编辑会话分类",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            MinWidth = 440,
            MaxWidth = 600
        };
        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 18) };
        root.Children.Add(new TextBlock
        {
            Text = _isStudent ? "编辑学习会话信息" : "编辑备课课题信息",
            FontSize = 18,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#203B40"))
        });
        root.Children.Add(new TextBlock
        {
            Text = "分类只影响展示与检索，不会改变历史消息内容；留空则由系统自动生成或保持未分类。",
            FontSize = 12,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#5B727B")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 12)
        });

        TextBox MakeBox(string value, string automationId, string name)
        {
            var box = new TextBox
            {
                Text = value ?? "",
                Style = (Style)FindResource("SInput"),
                Height = 36,
                Margin = new Thickness(0, 0, 0, 9)
            };
            SetAutomation(box, automationId, name);
            return box;
        }
        void AddField(string label, TextBox box)
        {
            root.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#45646A")),
                Margin = new Thickness(0, 0, 0, 4)
            });
            root.Children.Add(box);
        }

        var titleBox = MakeBox(session.Title, "StudioEditTitle", "会话标题");
        titleBox.MaxLength = 80;
        var subjectBox = MakeBox(session.Subject, "StudioEditSubject", "学科");
        subjectBox.MaxLength = 30;
        var stageBox = MakeBox(session.Stage, "StudioEditStage", "学段或年级");
        stageBox.MaxLength = 30;
        var topicBox = MakeBox(session.Topic, "StudioEditTopic", "知识点或课题");
        topicBox.MaxLength = 60;
        AddField("标题", titleBox);
        AddField("学科", subjectBox);
        AddField("学段 / 年级", stageBox);
        AddField("知识点 / 课题", topicBox);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)FindResource("SGhost"),
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(16, 7, 16, 7)
        };
        var save = new Button
        {
            Content = "保存分类",
            Style = (Style)FindResource("SPrimary"),
            IsDefault = true,
            Padding = new Thickness(16, 7, 16, 7)
        };
        SetAutomation(save, "StudioEditSave", "保存分类");
        SetAutomation(cancel, "StudioEditCancel", "取消编辑");
        save.Click += (_, _) => { dialog.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        root.Children.Add(buttons);
        dialog.Content = root;
        if (dialog.ShowDialog() != true) return;

        var fields = new Dictionary<string, object?>
        {
            ["title"] = titleBox.Text.Trim(),
            ["subject"] = subjectBox.Text.Trim(),
            ["stage"] = stageBox.Text.Trim(),
            ["topic"] = topicBox.Text.Trim()
        };
        _opening = true;
        UpdateComposerState();
        ShowNotice("正在保存会话分类…");
        try
        {
            var envelope = await _api.PatchSessionAsync(session.Id, fields, _lifetime.Token);
            ApplyUpdatedSession(envelope.Session);
            RenderSessionList();
            UpdateHeaderUi();
            ShowNotice("会话分类已保存。");
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex) { ShowNotice("保存分类失败：" + ex.Message, error: true); }
        catch { ShowNotice("保存分类失败，请稍后重试。", error: true); }
        finally
        {
            _opening = false;
            UpdateComposerState();
        }
    }

    private void ApplyUpdatedSession(StudioSessionSummary updated)
    {
        var index = _sessions.FindIndex(s => s.Id == updated.Id);
        if (index >= 0) _sessions[index] = updated;
        if (_current?.Id == updated.Id)
        {
            // Keep the open conversation's loaded turn data while refreshing classification metadata.
            _current = updated;
        }
    }

    private async Task DeleteSessionAsync(StudioSessionSummary session)
    {
        if (_busy || _opening) return;
        var body = _isStudent
            ? "删除后，该会话下的全部消息、引用与建议将永久删除，无法恢复。\n\n独立保存的学习记忆和整理本摘录不会随之删除。"
            : "删除后，该课题下的全部动作、讨论和生成结果将永久删除，无法恢复。\n\n独立整理本不受影响。";
        var confirmed = ConfirmDialog(
            $"{(_isStudent ? "删除会话" : "删除课题")}“{Excerpt(session.DisplayTitle, 36)}”？\n\n{body}",
            _isStudent ? "删除学习会话" : "删除备课课题");
        if (!confirmed) return;

        _opening = true;
        UpdateComposerState();
        ShowNotice("正在删除…");
        var wasCurrent = _current?.Id == session.Id;
        try
        {
            await _api.DeleteSessionAsync(session.Id, _lifetime.Token);
            _expandedSessions.Remove(session.Id);
            _sessionTurnCache.Remove(session.Id);
            if (wasCurrent) StartDraft(clearPrompt: true, clearNotice: true);
            await LoadSessionsAsync();
            if (wasCurrent)
            {
                UpdateHeaderUi();
                UpdateEmptyState();
                RenderTurns(scrollToBottom: false);
                UpdateAttachmentUi();
            }
            ShowNotice(wasCurrent ? "会话已删除，已回到新建会话。" : "会话已删除。");
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex) { ShowNotice("删除失败：" + ex.Message, error: true); }
        catch { ShowNotice("删除失败，请稍后重试。", error: true); }
        finally
        {
            _opening = false;
            UpdateComposerState();
        }
    }

    // ------------------------------------------------------------------ search & pagination

    private async void SessionSearchClick(object sender, RoutedEventArgs e) => await ApplySearchAsync(SessionSearchBox.Text);

    private async void SessionSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await ApplySearchAsync(SessionSearchBox.Text);
    }

    private async void SessionSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initializedUi) return;
        if (string.IsNullOrWhiteSpace(SessionSearchBox.Text) && _sessionQuery.Length > 0 && !_busy && !_opening)
        {
            await ApplySearchAsync("");
            return;
        }
        if (string.IsNullOrEmpty(SessionSearchBox.Text))
            SessionSearchHint.Text = "搜索会话（回车）";
        else if (_sessionQuery.Length == 0 || !string.Equals(SessionSearchBox.Text.Trim(), _sessionQuery, StringComparison.Ordinal))
            SessionSearchHint.Text = "回车或点击“搜索”";
    }

    private async Task ApplySearchAsync(string rawQuery)
    {
        if (_busy || _opening) return;
        var query = (rawQuery ?? "").Trim();
        var previousQuery = _sessionQuery;
        var previousExpanded = _expandedSessions.ToList();
        _opening = true;
        UpdateComposerState();
        _searchButton ??= (SessionSearchBox.Parent as Grid)?.Children.OfType<Button>().FirstOrDefault();
        if (_searchButton != null) _searchButton.IsEnabled = false;
        try
        {
            _sessionQuery = query;
            _expandedSessions.Clear();
            await LoadSessionsAsync();
            SessionSearchHint.Text = query.Length == 0
                ? "搜索会话（回车）"
                : (_sessionTotal == 0 ? "没有匹配的会话" : $"找到 {_sessionTotal} 个匹配会话");
            ShowNotice(query.Length == 0 ? "" : $"正在查看搜索“{Excerpt(query, 30)}”的结果。");
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex)
        {
            _sessionQuery = previousQuery;
            _expandedSessions.Clear();
            foreach (var id in previousExpanded) _expandedSessions.Add(id);
            ShowNotice("搜索失败：" + ex.Message, error: true);
        }
        catch
        {
            _sessionQuery = previousQuery;
            _expandedSessions.Clear();
            foreach (var id in previousExpanded) _expandedSessions.Add(id);
            ShowNotice("搜索失败，请稍后重试。", error: true);
        }
        finally
        {
            _opening = false;
            if (_searchButton != null) _searchButton.IsEnabled = true;
            UpdateComposerState();
        }
    }

    private async void LoadMoreSessionsClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _opening || !_hasMoreSessions) return;
        _opening = true;
        UpdateComposerState();
        try
        {
            var next = _sessionPage + 1;
            var result = await _api.ListSessionsAsync(next, 30, _sessionQuery.Length > 0 ? _sessionQuery : null, _lifetime.Token);
            var known = new HashSet<string>(_sessions.Select(s => s.Id));
            foreach (var item in result.Items)
            {
                if (known.Add(item.Id)) _sessions.Add(item);
            }
            _sessionPage = result.Page > 0 ? result.Page : next;
            _sessionTotal = result.Total;
            _hasMoreSessions = result.HasMore;
            SyncCurrentFromList();
            RenderSessionList();
            ShowNotice($"已加载更多会话，当前显示 {_sessions.Count}/{_sessionTotal} 个。");
        }
        catch (OperationCanceledException) { }
        catch (ServiceError ex) { ShowNotice("加载更多会话失败：" + ex.Message, error: true); }
        catch { ShowNotice("加载更多会话失败，请稍后重试。", error: true); }
        finally
        {
            _opening = false;
            UpdateComposerState();
        }
    }

    private void UpdateHeaderUi()
    {
        if (HeaderTitle == null) return;
        if (_current == null)
        {
            HeaderTitle.Text = _isStudent ? "新学习对话" : "新备课课题";
            SubjectBadgeText.Text = "综合";
            HeaderMeta.Text = _isStudent
                ? "新会话 · 首次回答后自动识别学科与知识点，可手动调整"
                : "新课题 · 首次回答后自动识别学科与知识点，可手动调整";
            return;
        }
        HeaderTitle.Text = _current.DisplayTitle;
        var subject = string.IsNullOrWhiteSpace(_current.Subject) ? "综合" : _current.Subject;
        SubjectBadgeText.Text = subject.Length > 16 ? subject[..16] : subject;
        var meta = _current.MetaLine;
        var prefix = meta.Length > 0 ? meta : "尚未分类，可点击“编辑分类”补充";
        var suffix = _current.TurnCount > 0 ? $" · 共 {_current.TurnCount} 个动作" : " · 尚未开始";
        HeaderMeta.Text = prefix + suffix + (_hasOlderTurns ? " · 还有更早记录" : "");
    }

    private void UpdateEmptyState()
    {
        if (EmptyPanel == null) return;
        var empty = _turns.Count == 0 && !_opening;
        EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;
        if (_isStudent)
        {
            switch (_currentAction)
            {
                case "practice":
                    EmptyTitle.Text = "开始一轮针对性练习";
                    EmptySubtitle.Text = "同一个会话里可以继续使用学习教练、练习生成和作业点评；切换动作不会新建会话。";
                    EmptyTip1.Text = "· 说明想练习的知识点、题型、数量或难度；也可以要求“仿照刚才的错题”。";
            EmptyTip2.Text = "· 练习会按本轮问题自动筛选相关学习记忆摘要，仅随该次请求发送，不发送完整记忆库。";
                    EmptyTip3.Text = "· 左侧展开历史会话，可直接定位到任意一次动作记录。";
                    break;
                case "review":
                    EmptyTitle.Text = "提交作业，获得具体点评";
                    EmptySubtitle.Text = "作业点评与学习教练、练习生成使用同一个会话，前文背景会自然衔接。";
                    EmptyTip1.Text = "· 贴出作业内容或转写文字，说明老师的要求与你最不确定的地方。";
                    EmptyTip2.Text = "· 点评只依据当前会话与本次问题，不会自动带入档案或记忆。";
                    EmptyTip3.Text = "· 回答生成后，可划选文字引用，或摘录到独立整理本。";
                    break;
                default:
                    EmptyTitle.Text = "开始一段学习对话";
                    EmptySubtitle.Text = "一个会话可以连续使用学习教练、练习生成和作业点评；切换动作不会新建会话。";
                    EmptyTip1.Text = "· 在左侧展开任一历史会话，可以直接定位到某一次动作记录。";
                    EmptyTip2.Text = "· 回答生成后，在回答中划选文字可“引用选中”，或把回答摘录保存到整理本。";
            EmptyTip3.Text = "· 智能建议与引用只在当前会话内生效；教练与练习会按本轮问题自动筛选必要摘要，仅随该次请求发送。";
                    break;
            }
        }
        else
        {
            EmptyTitle.Text = "开始一个备课课题";
            EmptySubtitle.Text = "一个课题可以连续进行备课讨论、备课设计、练习生成和作业点评；四个入口相互独立，不会替学生生成学习建议。";
            EmptyTip1.Text = "· 在左侧展开课题，可查看各次动作记录；点击任意记录回到同一课题定位。";
            EmptyTip2.Text = "· 在备课设计、练习生成或作业点评的结果下点击“针对此结果追问”，继续调整要求。";
            EmptyTip3.Text = "· 导出时默认只含备课讨论，独立生成的结果需你主动勾选附带。";
        }
    }
}
