using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace FinEduApp;

internal record Mode(string Code, string Name, string Question, string Example);

internal sealed class ChatMessage(string role, string text, string state = "normal") : INotifyPropertyChanged
{
    private string content = text;
    private string status = state;
    private bool failed;

    public string Role { get; } = role;
    public string Text { get => content; set { if (content == value) return; content = value; Changed(nameof(Text)); } }
    public string State { get => status; set { if (status == value) return; status = value; Changed(nameof(State)); } }
    /// <summary>A question whose turn failed or was cancelled; excluded from later history.</summary>
    public bool Failed { get => failed; set { if (failed == value) return; failed = value; Changed(nameof(Failed)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}

internal sealed class Entry(Mode mode, string prompt) : INotifyPropertyChanged
{
    private JobInfo info = new("", "sending", "", "");
    private string? customTitle;

    public Mode Mode { get; } = mode;
    public bool IsConversation => Mode.Code == "tutor";
    public string Prompt { get; } = prompt;
    public ObservableCollection<ChatMessage> Messages { get; } = [];
    public ChatMessage? Pending { get; set; }
    public ChatMessage? PendingUser { get; set; }
    public bool Dropped { get; set; }
    public string Title => !string.IsNullOrWhiteSpace(customTitle) ? customTitle! : Prompt.ReplaceLineEndings(" ");
    public string Caption { get; } = $"{mode.Name} · {DateTime.Now:HH:mm}";
    public JobInfo Info => info;
    public bool Active => info.State is "sending" or "queued" or "running";
    public string Label => info.State switch
    {
        "sending" => "提交中", "queued" => "排队中", "running" => "生成中",
        "completed" => "已完成", "cancelled" => "已取消", _ => "失败"
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Update(JobInfo value)
    {
        if (!Active) return; // An older poll must not undo a cancellation.
        info = value;
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    /// <summary>Starts a new turn in an existing tutor conversation (the entry was completed).</summary>
    public void BeginTurn()
    {
        info = new("", "sending", "", "");
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    public void Rename(string title)
    {
        customTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        PropertyChanged?.Invoke(this, new(nameof(Title)));
    }
}

public partial class MainWindow : Window
{
    private const int MaxEntries = 100;
    private const int MaxActiveTasks = 15;
    // Must stay within backend/api.py: history <= 24 items, each <= 8000 chars,
    // prompt + history <= 28000 chars (POST /jobs body cap 200000 bytes).
    private const int MaxHistoryMessages = 24;
    private const int MaxHistoryMessageChars = 8000;
    private const int MaxHistoryChars = 20000;

    private static readonly Mode[] Options = [
        new("tutor", "知识答疑", "你想弄懂什么？", "请用初中生能理解的例子，解释单利与复利的区别，并用 1000 元、年利率 3% 演示三年后的结果。"),
        new("lesson", "备课设计", "这节课要教什么？", "为高一学生设计一节 45 分钟的概率入门课，以抽签游戏导入，包含分组活动和随堂评价。"),
        new("quiz", "练习生成", "想练习哪些知识点？", "为初二学生设计 5 道一次函数练习题，难度递增，包含一道生活应用题，答案与题目分开。"),
        new("review", "作业点评", "贴入原题和学生的作答", "原题：解方程 2(x - 3) = 8。学生作答：2x - 3 = 8，所以 x = 5.5。请指出出错步骤，并提供一道巩固练习。")
    ];
    private readonly Backend service = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly ObservableCollection<Entry> entries = [];
    private readonly AppMeta meta = AppMeta.Load();
    private readonly TranslateTransform modeTextOffset = new();
    private ModelInfo[] models = [];
    private ModelInfo? selectedModel;
    private string selectedEffort = "none";
    private string modelNotice = "";
    private bool modelNoticeIsError;
    private bool modelBusy;
    private bool modelCanRefresh;
    private int modelLoad;
    private Status? status;
    private Mode mode = Options[0];
    private Entry? Selected => History.SelectedItem as Entry;

    /// <summary>True when the composer is asking a follow-up inside the selected tutor conversation.</summary>
    private bool Following => mode.Code == "tutor" && Selected is { IsConversation: true };
    private bool FollowingActive => mode.Code == "tutor" && Selected is { IsConversation: true, Active: true };

    public MainWindow()
    {
        InitializeComponent();
        ApplyMeta();
        FitToWorkArea();
        History.ItemsSource = entries;
        service.Exited += OnBackendExited;
        ModelSelector.ModelPicked += PickModel;
        ModelSelector.EffortPicked += PickEffort;
        ModelSelector.ResetRequested += ResetModelSelection;
        ModelSelector.RefreshRequested += ReloadModelsAsync;
        Question.RenderTransform = Hint.RenderTransform = modeTextOffset;
        ((RadioButton)Modes.Children[0]).IsChecked = true;
        UpdateComposer();
        Render();
        RenderModelMenu();
        RefreshInput();
    }

    private void ApplyMeta()
    {
        if (meta.Name.Length > 0) BrandName.Text = meta.Name;
        var title = BrandName.Text;
        if (meta.Version.Length > 0) title += $" v{meta.Version}";
        if (meta.Description.Length > 0) title += $" · {meta.Description}";
        Title = title;
        if (meta.Codename.Length == 0) return;
        // alpha (amber) and beta (mint) are the recognized release stages; anything else is neutral.
        var (background, border, foreground) = meta.Codename switch
        {
            "alpha" => ("#453523", "#8A6430", "#F5C87A"),
            "beta" => ("#1E4543", "#3F7E75", "#96E6CC"),
            _ => ("#244247", "#3F6066", "#C7DBDC")
        };
        VersionPill.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
        VersionPill.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(border));
        VersionPillText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(foreground));
        VersionPillText.Text = meta.Codename.ToUpperInvariant();
        VersionPill.ToolTip = meta.Version.Length > 0
            ? $"{BrandName.Text} v{meta.Version} · {meta.Codename} 版本"
            : $"{BrandName.Text} · {meta.Codename} 版本";
        VersionPill.Visibility = Visibility.Visible;
    }

    private void FitToWorkArea()
    {
        // A 1160x790 default window must stay fully visible on small screens with high scaling.
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateFrame(VisualTreeHelper.GetDpi(this));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateFrame(newDpi);
    }

    private void UpdateFrame(DpiScale scale)
    {
        // Windows maximizes the outer HWND beyond the work area by the sizing frame.
        if (Content is not FrameworkElement root) return;
        if (WindowState != WindowState.Maximized)
        {
            root.Margin = default;
            return;
        }
        const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;
        uint dpi = (uint)Math.Round(scale.PixelsPerInchX);
        int padding = GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        double x = (GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + padding) / scale.DpiScaleX;
        double y = (GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + padding) / scale.DpiScaleY;
        root.Margin = new Thickness(x, y, x, y);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (await EnsureStartedAsync())
        {
            Prompt.Focus();
            await ShowStatusAsync();
        }
    }

    private async Task<bool> EnsureStartedAsync()
    {
        if (status != null) return true;
        try
        {
            status = await service.StartAsync(lifetime.Token);
            return true;
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            KeyState.Text = ex is ServiceError ? ex.Message : "本地服务启动失败，请检查依赖后重启。";
            EmptyText.Text = "本地服务不可用，点击左下角「设置」重试";
            Settings.IsEnabled = true;
            RefreshInput();
            return false;
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { return false; }
    }

    private void OnBackendExited()
    {
        if (lifetime.IsCancellationRequested || status == null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (lifetime.IsCancellationRequested || status == null) return;
            status = null;
            ClearModels("本地服务已断开，点击「设置」重试或重启应用。");
            Settings.IsEnabled = true;
            KeyState.Text = "本地服务已断开，点击「设置」重试或重启应用。";
            foreach (var entry in entries.Where(x => x.Active).ToList())
                ApplyUpdate(entry, new("", "failed", "", "本地服务已断开，请重启应用。"));
            RefreshInput();
        });
    }

    private Task ShowStatusAsync()
    {
        if (status == null) return Task.CompletedTask;
        Settings.IsEnabled = true;
        KeyState.Text = status.LoadError ? "读取失败，请重新设置" : !status.Configured ? "尚未配置密钥" :
            status.Remembered ? "已配置 · 当前用户加密保存" : "已配置 · 仅本次使用";
        return RefreshModelsAsync();
    }

    private void ClearModels(string notice)
    {
        modelLoad++;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        SetModelState(notice, false, false, false);
    }

    private async void ReloadModelsAsync() => await RefreshModelsAsync();

    private async Task RefreshModelsAsync()
    {
        var previousModelId = selectedModel?.Id;
        var previousEffort = selectedEffort;
        modelLoad++;
        var request = modelLoad;
        var ct = lifetime.Token;
        models = [];
        selectedModel = null;
        selectedEffort = "none";
        if (status == null)
        {
            SetModelState("本地服务已断开，点击「设置」重试或重启应用。", false, false, false);
            return;
        }
        if (!status.Configured)
        {
            SetModelState("配置密钥后加载模型", false, false, false);
            return;
        }
        SetModelState("正在读取 DeepSeek 模型列表…", false, true, false);
        try
        {
            var loaded = await service.Models(ct);
            if (request != modelLoad || ct.IsCancellationRequested) return;
            models = loaded;
            var previous = loaded.FirstOrDefault(x => x.Id == previousModelId);
            var next = previous ?? loaded.FirstOrDefault();
            selectedModel = next;
            selectedEffort = next == null ? "none"
                : previous != null && (previousEffort == "none" || next.Levels.Contains(previousEffort)) ? previousEffort
                : DefaultEffort(next);
            var failure = next == null ? "未找到可用的文本模型，请刷新重试。" : "";
            SetModelState(failure, failure.Length > 0, false, true);
        }
        catch (Exception ex)
        {
            if (request != modelLoad || ct.IsCancellationRequested) return;
            models = [];
            selectedModel = null;
            selectedEffort = "none";
            SetModelState(ex is ServiceError ? ex.Message : "无法读取模型列表，请刷新重试。", true, false,
                status?.Configured == true);
        }
        finally
        {
            if (request == modelLoad && !ct.IsCancellationRequested) RefreshInput();
        }
    }

    private void SetModelState(string notice, bool isError, bool busy, bool canRefresh)
    {
        modelNotice = notice;
        modelNoticeIsError = isError;
        modelBusy = busy;
        modelCanRefresh = canRefresh;
        RenderModelMenu();
    }

    private void RenderModelMenu() =>
        ModelSelector.SetState(models, selectedModel, selectedEffort, modelNotice, modelNoticeIsError, modelBusy, modelCanRefresh);

    private void PickModel(ModelInfo model)
    {
        if (selectedModel == null || selectedModel.Id != model.Id)
            selectedEffort = DefaultEffort(model);
        else if (selectedEffort != "none" && !model.Levels.Contains(selectedEffort))
            selectedEffort = DefaultEffort(model);
        selectedModel = model;
        RenderModelMenu();
        RefreshInput();
    }

    private void PickEffort(string effort)
    {
        if (selectedModel == null) return;
        selectedEffort = effort == "none" || selectedModel.Levels.Contains(effort) ? effort : DefaultEffort(selectedModel);
        RenderModelMenu();
        RefreshInput();
    }

    private void ResetModelSelection()
    {
        var first = models.FirstOrDefault();
        if (first == null) return;
        selectedModel = first;
        selectedEffort = DefaultEffort(first);
        RenderModelMenu();
        RefreshInput();
    }

    private static string DefaultEffort(ModelInfo model) =>
        model.DefaultLevel is { Length: > 0 } level && model.Levels.Contains(level) ? level : "none";

    private async void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (status == null)
        {
            if (!await EnsureStartedAsync() || status == null) return;
            _ = ShowStatusAsync();
        }
        var dialog = new SettingsWindow(service, status, lifetime.Token) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Changed) { status = dialog.Current; await ShowStatusAsync(); }
    }

    private const double SidebarExpandedWidth = 258;
    private const double SidebarCollapsedWidth = 76;
    private bool sidebarCollapsed;

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        PositionSidebarToggle();
    }

    private void PositionSidebarToggle()
    {
        double width = sidebarCollapsed ? SidebarCollapsedWidth : SidebarExpandedWidth;
        double height = SidebarToggle.ActualHeight > 0 ? SidebarToggle.ActualHeight : SidebarToggle.Height;
        // Center the handle at roughly one third of the window height.
        double top = Math.Max(0, ActualHeight / 3 - height / 2);
        SidebarToggle.Margin = new Thickness(width, top, 0, 0);
    }

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        sidebarCollapsed = !sidebarCollapsed;
        double width = sidebarCollapsed ? SidebarCollapsedWidth : SidebarExpandedWidth;
        SidebarColumn.Width = new GridLength(width);
        PositionSidebarToggle();

        BrandDetails.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        BrandRow.HorizontalAlignment = sidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        HeaderStack.Margin = sidebarCollapsed ? new Thickness(16, 26, 16, 0) : new Thickness(20, 26, 20, 0);
        HistoryHeader.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        HistoryArea.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;

        NewTaskButton.Content = sidebarCollapsed ? "＋" : "＋   新建任务";
        NewTaskButton.FontSize = sidebarCollapsed ? 20 : 14;
        NewTaskButton.Margin = sidebarCollapsed ? new Thickness(0, 18, 0, 0) : new Thickness(0, 28, 0, 26);
        NewTaskButton.Padding = sidebarCollapsed ? new Thickness(0) : new Thickness(0, 11, 0, 11);
        NewTaskButton.Height = sidebarCollapsed ? 44 : double.NaN;

        SidebarFooter.Margin = sidebarCollapsed ? new Thickness(16, 20, 16, 16) : new Thickness(20, 20, 20, 24);
        FooterDivider.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        ApiTitle.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        KeyState.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        Settings.Width = sidebarCollapsed ? 44 : double.NaN;
        Settings.Height = sidebarCollapsed ? 44 : double.NaN;
        Settings.Padding = sidebarCollapsed ? new Thickness(0) : new Thickness(15, 8, 15, 8);
        SettingsGlyph.Visibility = sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;
        SettingsText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;

        SidebarGlyphFlip.ScaleX = sidebarCollapsed ? -1 : 1;
        SidebarToggle.ToolTip = sidebarCollapsed ? "展开侧栏" : "收起侧栏";
        AutomationProperties.SetName(SidebarToggle, sidebarCollapsed ? "展开侧栏" : "收起侧栏");
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        var previous = Array.IndexOf(Options, mode);
        var index = Modes.Children.IndexOf((RadioButton)sender);
        mode = Options[index];
        // Picking another mode starts a task of that mode: do not keep an entry of the old mode
        // selected (its result would otherwise stay on screen while the composer targets the new mode).
        if (previous != index && Selected is { } selected && Array.IndexOf(Options, selected.Mode) != index)
            History.SelectedItem = null;
        UpdateComposer();
        Render();
        RefreshInput();
        if (!IsLoaded || previous == index) return;

        var animate = SystemParameters.ClientAreaAnimation;
        PositionModeAccent(animate);
        modeTextOffset.BeginAnimation(TranslateTransform.XProperty,
            animate ? Transition(12 * Math.Sign(index - previous), 0) : null);
        var fade = animate ? Transition(0.25, 1) : null;
        Question.BeginAnimation(OpacityProperty, fade);
        Hint.BeginAnimation(OpacityProperty, fade);
    }

    private void ModesResized(object sender, SizeChangedEventArgs e) => PositionModeAccent(false);

    private void PositionModeAccent(bool animate)
    {
        var button = (RadioButton)Modes.Children[Array.IndexOf(Options, mode)];
        var center = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), Modes);
        var target = center.X - ModeAccent.Width / 2;
        // Start from the visible position even if the previous slide is still running.
        var from = AccentOffset.X;
        AccentOffset.X = target;
        AccentOffset.BeginAnimation(TranslateTransform.XProperty, animate ? Transition(from, target) : null);
    }

    private static DoubleAnimation Transition(double from, double to) =>
        new(from, to, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

    private void NewTask(object sender, RoutedEventArgs e)
    {
        History.SelectedItem = null;
        UpdateComposer();
        Render();
        ClearInput(sender, e);
    }
    private void ClearInput(object sender, RoutedEventArgs e) { Prompt.Clear(); Prompt.Focus(); }
    private void UseExample(object sender, RoutedEventArgs e) { Prompt.Text = mode.Example; Prompt.Focus(); Prompt.CaretIndex = Prompt.Text.Length; }
    private void PromptChanged(object sender, TextChangedEventArgs e) => RefreshInput();

    private void UpdateComposer()
    {
        Question.Text = Following ? "你想继续追问什么？" : mode.Question;
        Hint.Text = Following ? "输入追问内容，按 Ctrl + Enter 发送；或点「新建任务」开始新对话" : "例如：" + mode.Example;
        Example.Visibility = Following ? Visibility.Collapsed : Visibility.Visible;
        Run.Content = Following ? "发送追问   ↗" : "提交任务   ↗";
    }

    private void RefreshInput()
    {
        Hint.Visibility = Prompt.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LengthLabel.Text = $"{Prompt.Text.Length} / 8000        按下 Ctrl + Enter 进行{(Following ? "发送" : "提交")}";
        Run.IsEnabled = status?.Configured == true && selectedModel != null &&
            !string.IsNullOrWhiteSpace(Prompt.Text) && Prompt.Text.Length <= 8000 && !FollowingActive;
    }

    private void Shortcut(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (Run.IsEnabled) Submit(sender, e);
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (status?.Configured != true || !Run.IsEnabled || selectedModel is not { } model) return;
        if (mode.Code == "tutor" && Selected is { IsConversation: true, Active: true }) return;
        var effort = selectedEffort;
        var promptText = Prompt.Text.Trim();
        var followUp = mode.Code == "tutor" && Selected is { IsConversation: true, Active: false };
        if (entries.Count(x => x.Active) >= MaxActiveTasks) { MessageBox.Show(this, "队列已满，请稍后再提交。"); return; }

        ChatTurn[] history = followUp ? BuildHistory(Selected!) : [];
        Entry entry;
        if (followUp)
        {
            entry = Selected!;
        }
        else
        {
            entry = new Entry(mode, promptText);
            entries.Insert(0, entry);
            if (entries.Count > MaxEntries) entries.Remove(entries.Last(x => !x.Active));
            NoHistory.Visibility = Visibility.Collapsed;
            History.SelectedItem = entry;
            History.ScrollIntoView(entry);
        }

        if (entry.IsConversation)
        {
            if (followUp) entry.BeginTurn();
            var userMessage = followUp || entry.Messages.Count == 0
                ? new ChatMessage("user", promptText)
                : entry.Messages[0];
            if (!entry.Messages.Contains(userMessage)) entry.Messages.Add(userMessage);
            var pending = new ChatMessage("assistant", "正在思考…", "pending");
            entry.Messages.Add(pending);
            entry.Pending = pending;
            entry.PendingUser = userMessage;
            Prompt.Clear();
            Render();
            ScrollConversationToEnd();
        }

        var ct = lifetime.Token;
        try
        {
            ApplyUpdate(entry, await service.Submit(entry.Mode.Code, promptText, model.Id, effort, ct, history));
            var failures = 0;
            while (entry.Active && !entry.Dropped)
            {
                await Task.Delay(750, ct);
                if (!entry.Active || entry.Dropped) break;
                try
                {
                    ApplyUpdate(entry, await service.Poll(entry.Info.Id, ct));
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && entry.Active)
                {
                    if (++failures < 3) continue;
                    // Stop polling a job we can no longer observe; tell the backend to free its slot.
                    try { await service.Cancel(entry.Info.Id, ct); } catch { }
                    ApplyUpdate(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法获取本地任务状态，请检查服务。"));
                    break;
                }
            }
            if (entry.Dropped && entry.Active)
            {
                try { await service.Cancel(entry.Info.Id, ct); } catch { }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && entry.Active)
                ApplyUpdate(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法提交任务，请检查本地服务。"));
        }
    }

    /// <summary>
    /// Applies a job snapshot to an entry. Tutor conversations finalize their pending bubble on a
    /// terminal state (answer, error or cancellation); one-shot tasks keep the old single result.
    /// </summary>
    private void ApplyUpdate(Entry entry, JobInfo info)
    {
        entry.Update(info);
        if (entry.Dropped) return;
        if (entry.IsConversation && entry.Pending is { } pending && !entry.Active)
        {
            var state = entry.Info.State;
            if (state == "completed")
            {
                pending.Text = entry.Info.Answer;
                pending.State = "normal";
            }
            else if (state == "cancelled")
            {
                pending.Text = "已取消生成。";
                pending.State = "error";
                if (entry.PendingUser is { } cancelledUser) cancelledUser.Failed = true;
            }
            else
            {
                pending.Text = entry.Info.Error.Length > 0 ? entry.Info.Error : "生成失败，请重试。";
                pending.State = "error";
                if (entry.PendingUser is { } failedUser) failedUser.Failed = true;
            }
            entry.Pending = null;
            entry.PendingUser = null;
            if (ReferenceEquals(Selected, entry)) ScrollConversationToEnd();
        }
        Render();
    }

    private void SelectJob(object sender, SelectionChangedEventArgs e)
    {
        if (Selected is { } item)
        {
            ((RadioButton)Modes.Children[Array.IndexOf(Options, item.Mode)]).IsChecked = true;
            // Single-task entries load their prompt for editing; a conversation's composer is
            // always a fresh follow-up, so clear any stale draft carried over from another entry.
            if (!item.IsConversation) Prompt.Text = item.Prompt;
            else if (Prompt.Text.Length > 0) Prompt.Clear();
        }
        if (Selected is { IsConversation: true })
            ScrollConversationToEnd();
        else
            Answer.ScrollToHome();
        UpdateComposer();
        Render();
        RefreshInput();
    }

    private void ScrollConversationToEnd()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ConversationScroll.UpdateLayout();
            ConversationScroll.ScrollToEnd();
        }), DispatcherPriority.Background);
    }

    private void Render()
    {
        var item = Selected;
        var count = entries.Count(x => x.Active);
        Counter.Text = count == 0 ? "" : $"{count} 个进行中";
        var conversation = item is { IsConversation: true };
        var tutorIdle = item == null && mode.Code == "tutor";
        ResultTitle.Text = conversation || tutorIdle ? "对话" : "生成结果";
        ResultStatus.Text = item?.Label ?? "";
        Stop.Visibility = item?.Info.State is "queued" or "running" ? Visibility.Visible : Visibility.Collapsed;
        Copy.Content = conversation ? "复制对话" : "复制结果";
        ConversationScroll.Visibility = conversation ? Visibility.Visible : Visibility.Collapsed;
        var source = conversation ? item!.Messages : null;
        if (!ReferenceEquals(ConversationList.ItemsSource, source)) ConversationList.ItemsSource = source;
        Answer.Visibility = conversation ? Visibility.Collapsed : Visibility.Visible;
        if (conversation)
        {
            Copy.IsEnabled = item!.Messages.Any(x => x.Role == "assistant" && x.State == "normal" && x.Text.Length > 0);
            Empty.Visibility = Visibility.Collapsed;
            return;
        }
        Copy.IsEnabled = item?.Info.State == "completed";
        var isFailed = item?.Info.State == "failed";
        var text = item == null ? "" : isFailed ? item.Info.Error : item.Info.Answer;
        Answer.IsError = isFailed;
        Answer.PlainMode = isFailed;
        if (Answer.Text != text) Answer.Text = text;
        Empty.Visibility = text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = item == null
            ? (mode.Code == "tutor" ? "输入问题，开始一段对话" : "输入问题，或从示例开始")
            : item.Active ? $"{item.Label}，可以继续新建任务" : "已取消，可编辑后重新提交";
    }

    private async void StopJob(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Active: true } item) return;
        try { ApplyUpdate(item, await service.Cancel(item.Info.Id, lifetime.Token)); }
        catch (Exception) { if (!lifetime.IsCancellationRequested) MessageBox.Show(this, "未能确认取消，请重试。"); }
    }

    private void CopyAnswer(object sender, RoutedEventArgs e)
    {
        var text = Selected is { IsConversation: true } entry ? BuildTranscript(entry) : Answer.Text;
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); ResultStatus.Text = "已复制"; }
        catch (COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    // =====================================================================
    // Session management: right-click menu on history rows.
    // =====================================================================

    private Entry? menuEntry;

    private void HistoryItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: Entry entry }) menuEntry = entry;
    }

    private void HistoryContextOpening(object sender, ContextMenuEventArgs e)
    {
        // Show the menu only when the right-click actually lands on a history row; a right-click
        // on the empty list area must not act on whichever entry happens to be selected.
        var container = ItemsControl.ContainerFromElement(History, e.OriginalSource as DependencyObject) as ListBoxItem;
        if (container?.DataContext is Entry entry)
        {
            menuEntry = entry;
            return;
        }
        if (e.CursorLeft < 0 && Selected is { } selected)
        {
            // Keyboard-invoked menu (Shift+F10 / Apps key) has no cursor position; target the selection.
            menuEntry = selected;
            return;
        }
        menuEntry = null;
        e.Handled = true;
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private void MenuRename(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry) return;
        menuEntry = null;
        var dialog = new RenameWindow(Shorten(entry.Title, 80)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        entry.Rename(dialog.NewTitle);
        Render();
    }

    private void MenuCopy(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry) return;
        menuEntry = null;
        var text = entry.IsConversation ? BuildTranscript(entry) : BuildSingleTranscript(entry);
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); ResultStatus.Text = "已复制"; }
        catch (COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    private async void MenuDelete(object sender, RoutedEventArgs e)
    {
        if ((menuEntry ?? Selected) is not { } entry) return;
        menuEntry = null;
        var question = entry.Active
            ? $"「{Shorten(entry.Title, 24)}」仍在进行中，删除将取消它。\n\n确定删除吗？"
            : $"确定删除「{Shorten(entry.Title, 24)}」吗？";
        if (MessageBox.Show(this, question, "确认删除", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await DropEntryAsync(entry);
    }

    private async void MenuClearAll(object sender, RoutedEventArgs e)
    {
        menuEntry = null;
        if (entries.Count == 0) return;
        var question = entries.Any(x => x.Active)
            ? "清空全部会话与任务记录？进行中的任务将被取消。"
            : "清空全部会话与任务记录？";
        if (MessageBox.Show(this, question, "确认清空", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        foreach (var entry in entries.ToList())
        {
            entry.Dropped = true;
            if (entry.Active)
            {
                try { entry.Update(await service.Cancel(entry.Info.Id, lifetime.Token)); } catch { }
            }
        }
        entries.Clear();
        History.SelectedItem = null;
        NoHistory.Visibility = Visibility.Visible;
        UpdateComposer();
        Render();
    }

    private async Task DropEntryAsync(Entry entry)
    {
        entry.Dropped = true;
        if (entry.Active)
        {
            try { entry.Update(await service.Cancel(entry.Info.Id, lifetime.Token)); } catch { }
        }
        var index = entries.IndexOf(entry);
        if (index < 0) return;
        entries.RemoveAt(index);
        NoHistory.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ReferenceEquals(History.SelectedItem, entry) || History.SelectedItem == null)
            History.SelectedItem = entries.Count == 0 ? null : entries[Math.Min(index, entries.Count - 1)];
        UpdateComposer();
        Render();
    }

    // =====================================================================
    // Conversation helpers.
    // =====================================================================

    /// <summary>
    /// Completed turns of a tutor conversation, oldest first, trimmed to the backend budget:
    /// at most 24 messages, 8000 chars each and 20000 chars in total. Failed/cancelled questions,
    /// error bubbles and the in-flight pending bubble are never sent back as history.
    /// </summary>
    private static ChatTurn[] BuildHistory(Entry entry)
    {
        var picked = new List<ChatTurn>();
        var total = 0;
        for (int i = entry.Messages.Count - 1; i >= 0; i--)
        {
            var message = entry.Messages[i];
            if (message.State != "normal" || message.Failed || message.Text.Length == 0) continue;
            if (message.Role is not ("user" or "assistant")) continue;
            var text = message.Text;
            if (text.Length > MaxHistoryMessageChars)
            {
                var cut = MaxHistoryMessageChars - 6;
                if (char.IsHighSurrogate(text[cut - 1])) cut--; // never split a surrogate pair
                text = text[..cut] + "…（已截断）";
            }
            if (picked.Count >= MaxHistoryMessages || total + text.Length > MaxHistoryChars) break;
            picked.Add(new ChatTurn(message.Role, text));
            total += text.Length;
        }
        picked.Reverse();
        return picked.ToArray();
    }

    private static string BuildTranscript(Entry entry)
    {
        var builder = new StringBuilder();
        foreach (var message in entry.Messages)
        {
            if (message.State != "normal" || message.Failed || message.Text.Length == 0) continue;
            if (builder.Length > 0) builder.Append("\n\n");
            builder.Append(message.Role == "user" ? "你：" : "AI：").Append(message.Text);
        }
        return builder.ToString();
    }

    private static string BuildSingleTranscript(Entry entry)
    {
        var answer = entry.Info.State switch
        {
            "completed" => entry.Info.Answer,
            "failed" => entry.Info.Error,
            _ => ""
        };
        return answer.Length == 0 ? "" : $"问题：{entry.Prompt}\n\n回答：{answer}";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        lifetime.Cancel();
        service.Dispose();
        lifetime.Dispose();
    }
}
