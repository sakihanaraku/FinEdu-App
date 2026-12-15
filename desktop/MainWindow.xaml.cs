using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FinEduApp;

internal record Mode(string Code, string Name, string Question, string Example);

internal sealed class Entry(Mode mode, string prompt) : INotifyPropertyChanged
{
    public Mode Mode { get; } = mode;
    public string Prompt { get; } = prompt;
    public string Title => Prompt.ReplaceLineEndings(" ");
    public string Caption { get; } = $"{mode.Name} · {DateTime.Now:HH:mm}";
    public JobInfo Info { get; private set; } = new("", "sending", "", "");
    public bool Active => Info.State is "sending" or "queued" or "running";
    public string Label => Info.State switch
    {
        "sending" => "提交中", "queued" => "排队中", "running" => "生成中",
        "completed" => "已完成", "cancelled" => "已取消", _ => "失败"
    };
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Update(JobInfo info)
    {
        if (!Active) return; // An older poll must not undo a cancellation.
        Info = info;
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
}

public partial class MainWindow : Window
{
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
            EmptyText.Text = "本地服务不可用，点击左下角「密钥设置」重试";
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
            ClearModels("本地服务已断开，点击「密钥设置」重试或重启应用。");
            Settings.IsEnabled = true;
            KeyState.Text = "本地服务已断开，点击「密钥设置」重试或重启应用。";
            foreach (var entry in entries.Where(x => x.Active).ToList())
                Update(entry, new("", "failed", "", "本地服务已断开，请重启应用。"));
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
            SetModelState("本地服务已断开，点击「密钥设置」重试或重启应用。", false, false, false);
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
        var dialog = new KeyWindow(service, status, lifetime.Token) { Owner = this };
        if (dialog.ShowDialog() == true) { status = dialog.Current; await ShowStatusAsync(); }
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        var previous = Array.IndexOf(Options, mode);
        var index = Modes.Children.IndexOf((RadioButton)sender);
        mode = Options[index];
        Question.Text = mode.Question;
        Hint.Text = "例如：" + mode.Example;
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
        ClearInput(sender, e);
    }
    private void ClearInput(object sender, RoutedEventArgs e) { Prompt.Clear(); Prompt.Focus(); }
    private void UseExample(object sender, RoutedEventArgs e) { Prompt.Text = mode.Example; Prompt.Focus(); Prompt.CaretIndex = Prompt.Text.Length; }
    private void PromptChanged(object sender, TextChangedEventArgs e) => RefreshInput();
    private void RefreshInput()
    {
        Hint.Visibility = Prompt.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LengthLabel.Text = $"{Prompt.Text.Length} / 8000        按下 Ctrl + Enter 进行提交";
        Run.IsEnabled = status?.Configured == true && selectedModel != null &&
            !string.IsNullOrWhiteSpace(Prompt.Text) && Prompt.Text.Length <= 8000;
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
        var effort = selectedEffort;
        if (entries.Count(x => x.Active) >= 15) { MessageBox.Show(this, "队列已满，请稍后再提交。"); return; }
        var entry = new Entry(mode, Prompt.Text.Trim());
        entries.Insert(0, entry);
        if (entries.Count > 100) entries.Remove(entries.Last(x => !x.Active));
        NoHistory.Visibility = Visibility.Collapsed;
        History.SelectedItem = entry;
        History.ScrollIntoView(entry);
        var ct = lifetime.Token;
        try
        {
            Update(entry, await service.Submit(entry.Mode.Code, entry.Prompt, model.Id, effort, ct));
            var failures = 0;
            while (entry.Active)
            {
                await Task.Delay(750, ct);
                if (!entry.Active) break;
                try
                {
                    Update(entry, await service.Poll(entry.Info.Id, ct));
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && entry.Active)
                {
                    if (++failures < 3) continue;
                    // Stop polling a job we can no longer observe; tell the backend to free its slot.
                    try { await service.Cancel(entry.Info.Id, ct); } catch { }
                    Update(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法获取本地任务状态，请检查服务。"));
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && entry.Active)
                Update(entry, new("", "failed", "", ex is ServiceError ? ex.Message : "无法提交任务，请检查本地服务。"));
        }
    }

    private void Update(Entry entry, JobInfo info)
    {
        entry.Update(info);
        Render();
    }

    private void SelectJob(object sender, SelectionChangedEventArgs e)
    {
        if (Selected is { } item)
        {
            ((RadioButton)Modes.Children[Array.IndexOf(Options, item.Mode)]).IsChecked = true;
            Prompt.Text = item.Prompt;
        }
        Answer.ScrollToHome();
        Render();
    }

    private void Render()
    {
        var item = Selected;
        var count = entries.Count(x => x.Active);
        Counter.Text = count == 0 ? "" : $"{count} 个进行中";
        ResultStatus.Text = item?.Label ?? "";
        Stop.Visibility = item?.Info.State is "queued" or "running" ? Visibility.Visible : Visibility.Collapsed;
        Copy.IsEnabled = item?.Info.State == "completed";
        var text = item == null ? "" : item.Info.State == "failed" ? item.Info.Error : item.Info.Answer;
        if (Answer.Text != text) Answer.Text = text;
        Empty.Visibility = text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = item == null ? "输入问题，或从示例开始" : item.Active ? $"{item.Label}，可以继续新建任务" : "已取消，可编辑后重新提交";
    }

    private async void StopJob(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Active: true } item) return;
        try { Update(item, await service.Cancel(item.Info.Id, lifetime.Token)); }
        catch (Exception) { if (!lifetime.IsCancellationRequested) MessageBox.Show(this, "未能确认取消，请重试。"); }
    }

    private void CopyAnswer(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Answer.Text); ResultStatus.Text = "已复制"; }
        catch (System.Runtime.InteropServices.COMException) { ResultStatus.Text = "剪贴板忙，请重试"; }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        lifetime.Cancel();
        service.Dispose();
        lifetime.Dispose();
    }
}
