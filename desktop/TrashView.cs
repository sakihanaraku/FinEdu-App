using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>
/// 原版界面内的回收站页面：会话、整理本条目、教学项目与独立归档删除后先进入这里；
/// 到期条目在打开、刷新或点击「清理到期条目」时彻底删除。支持恢复与二次确认的彻底删除。
/// 内容全部来自本地服务的 /round2/trash 接口，按当前登录账户隔离。
/// </summary>
public sealed class TrashView : UserControl
{
    private Backend? backend;
    private string? accountRoot;
    private CancellationToken lifetime;
    private readonly TextBlock statusText;
    private readonly TextBlock summaryText;
    private readonly StackPanel listPanel;
    private readonly Button refreshButton;
    private readonly Button cleanupButton;
    private readonly TextBox retentionBox;
    private readonly Button retentionSave;
    private readonly Border emptyHint;
    private readonly Dictionary<string, bool> purgeConfirm = new();
    private bool loading;
    private static readonly HashSet<string> DesktopProjectFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "teaching-projects.json", "exercise-generators.json", "review-generators.json", "student-review-generators.json",
    };

    internal int LoadedCount { get; private set; }
    internal string CurrentMessage { get; private set; } = "";

    public TrashView()
    {
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 14;
        Foreground = UiBrush("Ink");
        AutomationProperties.SetName(this, "回收站");
        var root = new DockPanel();

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock { Text = "回收站", FontSize = 25, FontWeight = FontWeights.Bold });
        header.Children.Add(new TextBlock
        {
            Text = "删除的会话、整理本条目、教学项目和独立归档会先进入这里，默认保留 30 天；到期后自动彻底删除。已导出到应用外的副本不受影响；独立归档不随原课题删除。",
            Foreground = UiBrush("Muted"), Margin = new Thickness(1, 5, 0, 0), TextWrapping = TextWrapping.Wrap,
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var back = new Button { Content = "返回工作台", Style = UiStyle("GhostCompact"), HorizontalAlignment = HorizontalAlignment.Right };
        AutomationProperties.SetAutomationId(back, "TrashBack");
        back.Click += (_, _) => BackRequested?.Invoke();
        DockPanel.SetDock(back, Dock.Right);
        footer.Children.Add(back);
        statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, Foreground = UiBrush("Muted"), FontSize = 13,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 12, 0),
        };
        AutomationProperties.SetAutomationId(statusText, "TrashStatus");
        AutomationProperties.SetLiveSetting(statusText, AutomationLiveSetting.Polite);
        footer.Children.Add(statusText);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var top = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        refreshButton = new Button { Content = "刷新", Style = UiStyle("SecondaryCompact"), Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(refreshButton, "TrashRefresh");
        AutomationProperties.SetName(refreshButton, "刷新回收站");
        refreshButton.Click += (_, _) => _ = ReloadAsync();
        top.Children.Add(refreshButton);

        cleanupButton = new Button { Content = "清理到期条目", Style = UiStyle("SecondaryCompact"), Margin = new Thickness(0, 0, 16, 0) };
        AutomationProperties.SetAutomationId(cleanupButton, "TrashCleanup");
        AutomationProperties.SetName(cleanupButton, "清理到期条目");
        cleanupButton.Click += (_, _) => _ = CleanupAsync();
        top.Children.Add(cleanupButton);

        top.Children.Add(new TextBlock
        {
            Text = "保留天数（1–365）：", VerticalAlignment = VerticalAlignment.Center, Foreground = UiBrush("Muted"), FontSize = 12.5,
            Margin = new Thickness(0, 0, 6, 0),
        });
        retentionBox = new TextBox { Width = 52, Height = 30, Padding = new Thickness(6, 4, 6, 4), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(retentionBox, "TrashRetentionBox");
        AutomationProperties.SetName(retentionBox, "回收站保留天数");
        top.Children.Add(retentionBox);
        retentionSave = new Button { Content = "保存", Style = UiStyle("SecondaryCompact"), Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetAutomationId(retentionSave, "TrashRetentionSave");
        AutomationProperties.SetName(retentionSave, "保存回收站保留天数");
        retentionSave.Click += (_, _) => _ = SaveRetentionAsync();
        top.Children.Add(retentionSave);

        summaryText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = UiBrush("Muted"), FontSize = 12.5,
        };
        AutomationProperties.SetAutomationId(summaryText, "TrashSummary");
        top.Children.Add(summaryText);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        // 列表区域：可滚动，条目较多时不挤压头部与状态栏。
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        listPanel = new StackPanel();
        AutomationProperties.SetAutomationId(listPanel, "TrashList");
        emptyHint = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF2, 0xF8, 0xF7)), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(20, 22, 20, 22), Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "回收站是空的。删除的会话、整理本条目、教学项目和独立归档会先进入这里，可以在这里恢复或彻底删除。",
                Foreground = UiBrush("Muted"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            },
        };
        AutomationProperties.SetAutomationId(emptyHint, "TrashEmpty");
        listPanel.Children.Add(emptyHint);
        scroll.Content = listPanel;
        root.Children.Add(scroll);

        Content = root;
    }

    internal event Action? BackRequested;
    /// <summary>Raised after a deleted studio conversation was restored; identifier is the stable session id.</summary>
    internal event Action<string>? SessionRestored;

    private static Brush UiBrush(string key) => (Brush)Application.Current.FindResource(key);

    private static Style? UiStyle(string key) => Application.Current.TryFindResource(key) as Style;

    internal void Open(Backend client, CancellationToken token, string? localAccountRoot = null)
    {
        backend = client;
        accountRoot = localAccountRoot;
        lifetime = token;
        purgeConfirm.Clear();
        CurrentMessage = "";
        statusText.Text = "";
        LoadedCount = 0;
        listPanel.Children.Clear();
        listPanel.Children.Add(emptyHint);
        summaryText.Text = "";
        _ = ReloadAsync();
    }

    internal void Close()
    {
        backend = null;
        accountRoot = null;
        purgeConfirm.Clear();
        LoadedCount = 0;
        CurrentMessage = "";
        statusText.Text = "";
        summaryText.Text = "";
        listPanel.Children.Clear();
        listPanel.Children.Add(emptyHint);
        emptyHint.Visibility = Visibility.Collapsed;
    }

    internal async Task ReloadAsync()
    {
        if (backend is not { } client || loading) return;
        loading = true;
        try
        {
            var data = await client.TrashList(lifetime);
            if (!ReferenceEquals(backend, client)) return;
            Render(data);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException)
        {
            if (ReferenceEquals(backend, client)) SetStatus(ex.Message);
        }
        finally { loading = false; }
    }

    private void SetStatus(string message)
    {
        CurrentMessage = message;
        statusText.Text = message;
    }

    private async Task CleanupAsync()
    {
        if (backend is not { } client || loading) return;
        loading = true;
        try
        {
            var cleaned = await client.TrashCleanup(lifetime);
            if (!ReferenceEquals(backend, client)) return;
            var count = cleaned.Cleaned?.Count ?? 0;
            SetStatus(count > 0 ? $"已彻底删除 {count} 个到期条目。" : "没有到期的回收站条目。");
            loading = false;
            await ReloadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException)
        {
            if (ReferenceEquals(backend, client)) SetStatus(ex.Message);
        }
        finally { loading = false; }
    }

    private async Task SaveRetentionAsync()
    {
        if (backend is not { } client) return;
        var raw = (retentionBox.Text ?? "").Trim();
        if (!int.TryParse(raw, out var days) || days < 1 || days > 365)
        {
            SetStatus("保留天数需为 1 到 365 之间的整数。");
            return;
        }
        try
        {
            var settings = await client.TrashSetRetention(days, lifetime);
            if (!ReferenceEquals(backend, client)) return;
            retentionBox.Text = settings.RetentionDays.ToString();
            SetStatus($"已保存：回收站保留 {settings.RetentionDays} 天。");
            await ReloadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException)
        {
            if (ReferenceEquals(backend, client)) SetStatus(ex.Message);
        }
    }

    private void Render(Round2TrashList data)
    {
        var items = data.Items ?? Array.Empty<Round2TrashItem>();
        listPanel.Children.Clear();
        LoadedCount = items.Length;
        if (data.Settings?.RetentionDays is { } configured && retentionBox.Text != configured.ToString())
            retentionBox.Text = configured.ToString();
        else if (data.RetentionDays > 0 && string.IsNullOrWhiteSpace(retentionBox.Text))
            retentionBox.Text = data.RetentionDays.ToString();
        summaryText.Text = $"共 {items.Length} 条";
        if (items.Length == 0)
        {
            emptyHint.Visibility = Visibility.Visible;
            listPanel.Children.Add(emptyHint);
        }
        else
        {
            emptyHint.Visibility = Visibility.Collapsed;
            for (var i = 0; i < items.Length; i++)
                listPanel.Children.Add(BuildItem(items[i], i));
        }
        if (string.IsNullOrEmpty(CurrentMessage))
            statusText.Text = items.Length == 0 ? "" : $"回收站默认保留 {data.RetentionDays} 天；到期自动彻底删除。";
    }

    private Border BuildItem(Round2TrashItem item, int index)
    {
        var card = new Border
        {
            Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xDB, 0xD9)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetAutomationId(card, $"TrashItem_{index}");
        var grid = new DockPanel();

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);

        var restore = new Button { Content = "恢复", Style = UiStyle("PrimaryCompact"), Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(restore, $"TrashRestore_{index}");
        AutomationProperties.SetName(restore, $"恢复 {item.Title}");
        restore.Click += (_, _) => _ = RestoreAsync(item);
        actions.Children.Add(restore);

        var confirming = purgeConfirm.TryGetValue(item.Id, out var armed) && armed;
        var purge = new Button
        {
            Content = confirming ? "确认彻底删除？" : "彻底删除", Style = UiStyle("SecondaryCompact"),
            Foreground = confirming ? Brushes.White : null,
            Background = confirming ? new SolidColorBrush(Color.FromRgb(0xA2, 0x3B, 0x2A)) : null,
        };
        AutomationProperties.SetAutomationId(purge, $"TrashPurge_{index}");
        AutomationProperties.SetName(purge, confirming ? $"确认彻底删除 {item.Title}" : $"彻底删除 {item.Title}");
        purge.Click += (_, _) => _ = PurgeAsync(item, index);
        actions.Children.Add(purge);
        grid.Children.Add(actions);

        var info = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Title) ? "（未命名）" : item.Title,
            FontWeight = FontWeights.SemiBold, FontSize = 14.5, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (item.ExpiringSoon)
        {
            titleRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xFB, 0xEE, 0xD8)), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "即将到期", FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x5A, 0x14)) },
            });
        }
        info.Children.Add(titleRow);
        var meta = $"类型：{KindLabel(item.SourceKind)} · 移入时间：{LocalTime(item.MovedAt)} · 到期时间：{LocalTime(item.ExpiresAt)}";
        info.Children.Add(new TextBlock { Text = meta, Foreground = UiBrush("Muted"), FontSize = 12.5, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        var remaining = item.DaysRemaining is { } days
            ? (days <= 0 ? "今天到期，将很快自动彻底删除。" : $"剩余约 {Math.Ceiling(days)} 天；恢复后回到原位置，原内容和独立资料保持不变。")
            : "恢复后回到原位置，原内容和独立资料保持不变。";
        info.Children.Add(new TextBlock { Text = remaining, Foreground = UiBrush("Muted"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(info);
        card.Child = grid;
        return card;
    }

    private static string KindLabel(string? kind) => kind switch
    {
        "studio_session" or "session" => "会话",
        "notebook_entry" or "excerpt" => "整理本摘录",
        "notebook_tag" or "excerpt_tag" => "摘录标签",
        "study_archive" or "archive" => "学习档案",
        "teaching_project" or "project" => "课题",
        "outcome_project" => "教学项目",
        "library_archive" => "教学归档",
        "library_favorite" => "教学收藏",
        _ => string.IsNullOrWhiteSpace(kind) ? "本地内容" : kind!,
    };

    private static string LocalTime(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return "—";
        if (DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return iso!;
    }

    private async Task RestoreAsync(Round2TrashItem item)
    {
        if (backend is not { } client) return;
        purgeConfirm.Remove(item.Id);
        SetStatus("正在恢复…");
        try
        {
            if (item.SourceKind == "outcome_project")
            {
                // 教学项目跨本地项目清单与加密成果库两处存储：先取完整桌面快照、写回本机，
                // 再由服务在同一事务恢复成果、绑定、草稿等；任一步失败都不留半恢复状态。
                var got = await client.TrashGet(item.Id, lifetime);
                if (!ReferenceEquals(backend, client)) return;
                if (got.ClientPayload is { ValueKind: JsonValueKind.Object } payload)
                {
                    await RestoreProjectWithDesktopAsync(client, item, payload);
                    return;
                }
            }
            var result = await client.TrashRestore(item.Id, lifetime);
            if (!ReferenceEquals(backend, client)) return;
            SetStatus(result.Restored
                ? item.SourceKind == "library_archive"
                    ? $"已恢复独立归档「{item.Title}」到资源库；原成果版本未被改动。"
                    : item.SourceKind == "library_favorite"
                        ? $"已恢复收藏入口「{item.Title}」；原成果版本未被改动。"
                        : $"已恢复「{item.Title}」到原位置。"
                : "未能恢复该条目，原条目仍保留在回收站。");
            if (result.Restored && item.SourceKind == "session")
            {
                var restoredSession = !string.IsNullOrWhiteSpace(result.RestoredId) ? result.RestoredId : item.SourceId;
                if (!string.IsNullOrWhiteSpace(restoredSession)) SessionRestored?.Invoke(restoredSession);
            }
            await ReloadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException)
        {
            if (ReferenceEquals(backend, client)) SetStatus(ex.Message);
            await ReloadAsync();
        }
    }

    private async Task RestoreProjectWithDesktopAsync(Backend client, Round2TrashItem item, JsonElement payload)
    {
        if (string.IsNullOrWhiteSpace(accountRoot))
        {
            SetStatus("恢复教学项目需要回到已登录的本机工作台后再操作；回收站条目仍保留，未改动本机项目。");
            await ReloadAsync();
            return;
        }
        var kind = JsonText(payload, "kind");
        var file = JsonText(payload, "file");
        if (kind != "desktop-project-v1" || !DesktopProjectFiles.Contains(file) ||
            !payload.TryGetProperty("project", out var projectEl) || projectEl.ValueKind != JsonValueKind.Object)
        {
            SetStatus("回收站中的项目快照无法识别，未改动本机项目；原条目仍保留。");
            await ReloadAsync();
            return;
        }
        TeachingProject? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<TeachingProject>(projectEl.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Id))
                throw new JsonException("missing project id");
        }
        catch (JsonException)
        {
            SetStatus("回收站中的项目快照格式不正确，未改动本机项目；原条目仍保留。");
            await ReloadAsync();
            return;
        }
        var localStore = new TeachingStore(accountRoot, file);
        List<TeachingProject> items;
        try { items = localStore.LoadStrict(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SetStatus("读取本机项目文件失败：" + ex.Message + "；未恢复、未覆盖任何本机项目，回收站条目仍保留。");
            await ReloadAsync();
            return;
        }
        var existing = items.FirstOrDefault(p => p.Id == snapshot.Id);
        if (existing != null && !SameLocalProject(existing, snapshot))
        {
            SetStatus($"本机已有同标识但内容不同的项目「{existing.DisplayTitle}」，未覆盖；回收站条目仍保留，请先核对本机项目。");
            await ReloadAsync();
            return;
        }
        var wasAlreadyPresent = existing != null;
        if (!wasAlreadyPresent) items.Add(snapshot);
        try { localStore.Save(items); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("恢复未完成：写入本机项目文件失败：" + ex.Message + "；本机项目未改动，回收站条目仍保留，可稍后重试。");
            await ReloadAsync();
            return;
        }
        try
        {
            var result = await client.TrashRestore(item.Id, lifetime);
            if (!ReferenceEquals(backend, client)) return;
            if (!result.Restored)
            {
                await RollbackDesktopProjectAsync(item, localStore, items, snapshot,
                    "未能恢复该条目，回收站副本仍保留。");
                return;
            }
            SetStatus($"已恢复教学项目「{item.Title}」到原位置，项目表单与对应成果已回到工作台。");
            await ReloadAsync();
        }
        catch (Exception ex) when (ex is ServiceError or HttpRequestException or OperationCanceledException)
        {
            if (lifetime.IsCancellationRequested) return;
            if (!ReferenceEquals(backend, client)) return;
            // 网络超时/响应丢失可能发生在服务已提交之后。先核对回收站条目是否还在，绝不凭异常猜测后删掉成果快照。
            bool? stillTrashed = null;
            try
            {
                var after = await client.TrashList(lifetime);
                if (!ReferenceEquals(backend, client)) return;
                stillTrashed = (after.Items ?? Array.Empty<Round2TrashItem>()).Any(t => t.Id == item.Id);
            }
            catch (OperationCanceledException) { }
            catch (Exception probe) when (probe is ServiceError or HttpRequestException) { }
            if (stillTrashed == false)
            {
                SetStatus($"已恢复教学项目「{item.Title}」到原位置；服务响应曾中断，但已核对项目已回到工作台且回收站条目已移出。");
                await ReloadAsync();
                return;
            }
            if (stillTrashed == true)
            {
                await RollbackDesktopProjectAsync(item, localStore, items, snapshot,
                    "恢复未完成：" + ex.Message + "；已撤回本次写入的本机项目，回收站副本仍保留。");
                return;
            }
            SetStatus("恢复结果待确认：本机项目已写回，但暂时无法确认对应成果是否恢复：" + ex.Message +
                "。请稍后刷新回收站；若条目仍在，请再次点击恢复（相同内容的本机项目不会重复添加）。");
            await ReloadAsync();
        }
    }

    private async Task RollbackDesktopProjectAsync(Round2TrashItem item, TeachingStore localStore,
        List<TeachingProject> items, TeachingProject snapshot, string reason)
    {
        // 只要后端条目仍在，本机的同标识副本就是未提交的暂存：失败时撤回，保证再次恢复可以幂等重试。
        items.RemoveAll(p => p.Id == snapshot.Id);
        try
        {
            localStore.Save(items);
            SetStatus(reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(reason + " 自动撤回本机项目时写入失败：" + ex.Message +
                "；回收站副本仍在，请勿重复新建，稍后再次恢复可安全接续。");
        }
        await ReloadAsync();
    }

    private static string JsonText(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool SameLocalProject(TeachingProject a, TeachingProject b) =>
        string.Equals(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b), StringComparison.Ordinal);

    private async Task PurgeAsync(Round2TrashItem item, int index)
    {
        if (backend is not { } client) return;
        if (!purgeConfirm.TryGetValue(item.Id, out var armed) || !armed)
        {
            // 第一次点击只进入确认状态：彻底删除不可恢复，必须再点一次。
            purgeConfirm[item.Id] = true;
            await ReloadAsync();
            if (!ReferenceEquals(backend, client)) return;
            SetStatus(item.SourceKind switch
            {
                "outcome_project" => $"再次点击「确认彻底删除」后，将永久删除教学项目「{item.Title}」的对应成果、草稿、适配工作稿、失效收藏入口与回收站快照，无法恢复；独立归档不受影响，已导出到应用外的副本不受影响。",
                "library_archive" => $"再次点击「确认彻底删除」后，将永久删除独立归档「{item.Title}」的正文快照、标签与本地索引，无法恢复；原成果版本与其他归档不受影响，已导出到应用外的副本不受影响。",
                "library_favorite" => $"再次点击「确认彻底删除」后，将永久删除收藏入口「{item.Title}」，无法恢复；原成果版本与已归档版本不受影响。",
                _ => $"再次点击「确认彻底删除」后，将永久删除「{item.Title}」及其兼容副本；此操作不可恢复。",
            });
            return;
        }
        purgeConfirm.Remove(item.Id);
        SetStatus("正在彻底删除…");
        try
        {
            var result = await client.TrashPurge(item.Id, lifetime);
            if (!ReferenceEquals(backend, client)) return;
            SetStatus(result.Purged
                ? item.SourceKind switch
                {
                    "outcome_project" => $"已彻底删除教学项目「{item.Title}」，对应成果、草稿、适配工作稿、失效收藏入口与回收站快照已清理；独立归档、学习记忆与摘录不受影响。",
                    "library_archive" => $"已彻底删除独立归档「{item.Title}」及其本地索引；原成果版本与其他归档不受影响；已导出到应用外的副本不受影响。",
                    "library_favorite" => $"已彻底删除收藏入口「{item.Title}」；原成果版本与已归档版本不受影响。",
                    _ => $"已彻底删除「{item.Title}」，兼容副本与旧库残留一并清理；独立的学习记忆、摘录与归档不受影响。",
                }
                : "该条目未删除，可能已恢复或已彻底删除。");
            await ReloadAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceError or AuthRequired or HttpRequestException)
        {
            if (ReferenceEquals(backend, client)) SetStatus(ex.Message);
            await ReloadAsync();
        }
    }
}
