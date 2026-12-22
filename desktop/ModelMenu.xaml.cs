using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FinEduApp;

public partial class ModelMenu : UserControl
{
    private const double MenuSurfaceWidth = 360;
    private const double EffortSurfaceWidth = 316;

    internal event Action<ModelInfo>? ModelPicked;
    internal event Action<string>? EffortPicked;
    internal event Action? ResetRequested;
    internal event Action? RefreshRequested;
    internal event Action<bool>? DelegationChanged;
    internal event Action? WorkflowRequested;
    internal bool Delegating => AutoDelegate.IsChecked == true;

    private bool restoringDelegation;
    internal void SetDelegation(bool enabled)
    {
        restoringDelegation = true;
        try { AutoDelegate.IsChecked = enabled; }
        finally { restoringDelegation = false; }
    }

    internal void ShowDelegation(bool available, bool lesson, bool executing, int running, bool hasSteps)
    {
        WorkflowSettings.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        AutoDelegate.IsEnabled = !executing;
        WorkflowLink.Visibility = hasSteps ? Visibility.Visible : Visibility.Collapsed;
        PillWorkflow.Visibility = available && Delegating ? Visibility.Visible : Visibility.Collapsed;
        PillWorkflow.Text = running > 1 ? $"{running} 个并行中" : "子代理";
        WorkflowCost.ToolTip = lesson ? "只发送本次备课要求，不携带历史对话或学生档案。"
            : "子代理接收当前问题和对话上下文，不直接读写学习档案或记忆。";
    }

    private void ToggleDelegation(object sender, RoutedEventArgs e)
    {
        if (!restoringDelegation) DelegationChanged?.Invoke(Delegating);
    }

    private void ShowWorkflow(object sender, RoutedEventArgs e)
    {
        Close();
        WorkflowRequested?.Invoke();
    }

    private ModelInfo[] models = [];
    private ModelInfo? selected;
    private string effort = "none";
    private string notice = "";
    private bool noticeIsError;
    private bool busy;
    private bool canRefresh;
    private Window? owner;
    private bool closing;
    private int menuMotionVersion;

    public ModelMenu()
    {
        InitializeComponent();
        Menu.PlacementTarget = Pill;
        Menu.CustomPopupPlacementCallback = PlaceMenu;
        EffortControl.EffortChosen += key => EffortPicked?.Invoke(key);
        Loaded += (_, _) =>
        {
            HookWindow();
            Motion.AnimationSettingChanged -= OnMotionSettingChanged;
            Motion.AnimationSettingChanged += OnMotionSettingChanged;
        };
        Unloaded += (_, _) => Motion.AnimationSettingChanged -= OnMotionSettingChanged;
    }

    private void OnMotionSettingChanged(object? sender, EventArgs e)
    {
        if (Motion.Enabled || !Menu.IsOpen) return;
        // Turning Windows animations off while the menu is closing must finish the close now;
        // while it is open, settle the surface back to its resting opacity and scale.
        if (closing)
        {
            FinishClose();
            return;
        }
        menuMotionVersion++;
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
        }
    }

    internal void SetState(ModelInfo[] newModels, ModelInfo? newSelected, string newEffort,
        string newNotice, bool newNoticeIsError, bool newBusy, bool newCanRefresh)
    {
        models = newModels;
        selected = newSelected;
        effort = newEffort;
        notice = newNotice;
        noticeIsError = newNoticeIsError;
        busy = newBusy;
        canRefresh = newCanRefresh;
        Render();
    }

    private void Render()
    {
        var effectiveEffort = selected?.ResolveEffort(effort) ?? "none";
        var muted = (Brush)FindResource("Muted");
        var teal = (Brush)FindResource("Teal");
        var ink = (Brush)FindResource("Ink");

        if (selected != null)
        {
            PillModel.Text = selected.Name;
            if (selected.Levels.Length > 0)
            {
                PillEffort.Text = EffortText(effectiveEffort);
                PillEffort.Visibility = Visibility.Visible;
            }
            else PillEffort.Visibility = Visibility.Collapsed;
            Pill.ToolTip = $"{selected.Name}（{selected.Id}）\n{ModelFacts(selected)}";
            AutomationProperties.SetName(Pill, selected.Levels.Length > 0
                ? $"模型与思考设置：{selected.Name}，思考 {EffortText(effectiveEffort)}"
                : $"模型与思考设置：{selected.Name}");
        }
        else
        {
            PillModel.Text = busy ? "读取模型列表中…"
                : noticeIsError || notice.StartsWith("本地服务已断开") ? "模型列表不可用" : "选择模型";
            PillEffort.Visibility = Visibility.Collapsed;
            Pill.ToolTip = notice.Length > 0 ? notice : "模型与思考设置";
            AutomationProperties.SetName(Pill, "模型与思考设置：" + PillModel.Text);
        }

        ModelValue.Text = selected?.Name ?? (busy ? "读取中…" : "未选择");
        EffortValue.Text = selected == null ? "—" : selected.Levels.Length == 0 ? "无档位" : EffortText(effectiveEffort);
        EffortRow.IsEnabled = selected != null && selected.Levels.Length > 1;
        ResetRow.IsEnabled = selected != null && models.Length > 0;
        AutomationProperties.SetName(ModelRow, $"选择模型，当前：{ModelValue.Text}");
        AutomationProperties.SetName(EffortRow, $"选择思考等级，当前：{EffortValue.Text}");
        NoticeText.Text = notice;
        NoticeText.Foreground = noticeIsError ? (Brush)FindResource("NoticeError") : muted;
        NoticeText.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RetryButton.Visibility = noticeIsError && canRefresh ? Visibility.Visible : Visibility.Collapsed;
        ModelsNotice.Text = notice;
        ModelsNotice.Foreground = noticeIsError ? (Brush)FindResource("NoticeError") : muted;
        ModelsNotice.Visibility = notice.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshModels.IsEnabled = canRefresh && !busy;
        BuildModelList();
        EffortControl.SetState(BuildEffortOptions(selected), effectiveEffort, !busy);
        EffortHint.Text = selected != null && selected.Levels.Length == 0 ? "该模型没有可选的思考档位，将使用「关闭」。" : "";
        EffortHint.Visibility = EffortHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildModelList()
    {
        ModelList.Children.Clear();
        var muted = (Brush)FindResource("Muted");
        var teal = (Brush)FindResource("Teal");
        var ink = (Brush)FindResource("Ink");
        foreach (var model in models)
        {
            var isSelected = selected != null && selected.Id == model.Id;
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = model.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected ? teal : ink
            });
            stack.Children.Add(new TextBlock
            {
                Text = ModelSummary(model), FontSize = 11, Foreground = muted,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0)
            });
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.Children.Add(stack);
            var check = new TextBlock
            {
                Text = "\uE73E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = teal,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0),
                Visibility = isSelected ? Visibility.Visible : Visibility.Hidden
            };
            Grid.SetColumn(check, 1);
            content.Children.Add(check);
            var row = RowButton(content, $"ModelOption_{model.Id}", $"模型：{model.Name}", isSelected);
            row.ToolTip = $"{model.Name}（{model.Id}）\n{ModelFacts(model)}";
            var picked = model;
            row.Click += (_, _) => ChooseModel(picked);
            ModelList.Children.Add(row);
        }
    }

    private static List<EffortOption> BuildEffortOptions(ModelInfo? model)
    {
        var options = new List<EffortOption>();
        if (model == null || model.Levels.Length == 0) return options;
        foreach (var level in model.Levels) options.Add(new EffortOption(level, EffortText(level)));
        return options;
    }

    private Button RowButton(UIElement content, string automationId, string automationName, bool selectedRow)
    {
        var button = new Button
        {
            Style = (Style)FindResource("MenuRow"), Content = content,
            Margin = new Thickness(0, 1, 0, 1), HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, automationName);
        if (selectedRow) AutomationProperties.SetHelpText(button, "已选中");
        return button;
    }

    private void PillClick(object sender, RoutedEventArgs e)
    {
        if (Menu.IsOpen)
        {
            if (closing) Reopen();
            else Close();
            return;
        }
        closing = false;
        menuMotionVersion++;
        ShowView(MainView);
        Menu.IsOpen = true;
    }

    private void HookWindow()
    {
        if (owner != null || Window.GetWindow(this) is not { } window) return;
        owner = window;
        window.PreviewMouseDown += WindowPreviewMouseDown;
        window.Deactivated += WindowDeactivated;
        window.LocationChanged += WindowMoved;
        window.SizeChanged += WindowMoved;
    }

    private void WindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Let PillClick toggle the menu itself when the press lands on the pill.
        if (!Menu.IsOpen || Pill.IsMouseOver) return;
        // Mouse presses inside the popup are tunneled through the owner window as well; keep
        // the popup open so its rows and buttons can handle the click.
        if (IsWithinMenu(e.OriginalSource as DependencyObject)) return;
        Close();
    }

    private bool IsWithinMenu(DependencyObject? source)
    {
        for (var node = source; node != null; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, Menu.Child)) return true;
        }
        return false;
    }

    private void WindowDeactivated(object? sender, EventArgs e)
    {
        if (Menu.IsOpen) Close(animate: false);
    }

    private void WindowMoved(object? sender, EventArgs e)
    {
        if (Menu.IsOpen) Close(animate: false);
    }

    private void OpenModels(object sender, RoutedEventArgs e)
    {
        ShowView(ModelsView);
        ModelsScroll.ScrollToTop();
        FocusFirst(ModelList, ModelsBack);
    }

    private void OpenEffort(object sender, RoutedEventArgs e)
    {
        if (!EffortRow.IsEnabled) return;
        ShowView(EffortView);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (EffortControl.IsEnabled) EffortControl.Focus();
            else EffortBack.Focus();
        }));
    }

    private void BackToMain(object sender, RoutedEventArgs e)
    {
        var fromEffort = EffortView.Visibility == Visibility.Visible;
        ShowView(MainView);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (fromEffort && EffortRow.IsEnabled) EffortRow.Focus();
            else if (ModelRow.IsEnabled) ModelRow.Focus();
        }));
    }

    private void ResetPicked(object sender, RoutedEventArgs e)
    {
        if (!ResetRow.IsEnabled) return;
        Close();
        ResetRequested?.Invoke();
    }

    private void RefreshPicked(object sender, RoutedEventArgs e)
    {
        if (!canRefresh || busy) return;
        RefreshRequested?.Invoke();
    }

    private void ChooseModel(ModelInfo model)
    {
        Close();
        ModelPicked?.Invoke(model);
    }

    private void MenuOpened(object? sender, EventArgs e)
    {
        closing = false;
        var version = ++menuMotionVersion;
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        var scale = new ScaleTransform(1, 1);
        Surface.RenderTransformOrigin = new Point(.85, 1);
        Surface.RenderTransform = scale;
        if (Motion.Enabled)
        {
            Surface.BeginAnimation(OpacityProperty, Motion.Tween(0, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Motion.Tween(.965, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Tween(.965, 1, Motion.Menu));
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (MainView.Visibility == Visibility.Visible && ModelRow.IsEnabled) ModelRow.Focus();
        }));
    }

    private void MenuPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (MainView.Visibility == Visibility.Visible) Close();
        else BackToMain(sender, e);
    }

    private CustomPopupPlacement[] PlaceMenu(Size popup, Size target, Point offset)
    {
        // Custom placement uses device pixels and the child's RenderSize (excluding its
        // shadow margin). Position the popup origin one margin above/left of the surface.
        var dpi = VisualTreeHelper.GetDpi(Pill);
        var margin = Surface.Margin;
        var x = target.Width - popup.Width - margin.Left * dpi.DpiScaleX;
        if (Window.GetWindow(Pill) is { } window)
        {
            var left = Pill.TranslatePoint(new Point(), window).X;
            x = Math.Max(x, (8 - left - margin.Left) * dpi.DpiScaleX);
        }
        const double gap = 14;
        return [
            new(new Point(x, -popup.Height - (margin.Top + gap) * dpi.DpiScaleY), PopupPrimaryAxis.Horizontal),
            new(new Point(x, target.Height + (gap - margin.Top) * dpi.DpiScaleY), PopupPrimaryAxis.Horizontal)
        ];
    }

    private void ShowView(FrameworkElement view)
    {
        MainView.Visibility = ReferenceEquals(view, MainView) ? Visibility.Visible : Visibility.Collapsed;
        ModelsView.Visibility = ReferenceEquals(view, ModelsView) ? Visibility.Visible : Visibility.Collapsed;
        EffortView.Visibility = ReferenceEquals(view, EffortView) ? Visibility.Visible : Visibility.Collapsed;
        if (Menu.IsOpen) Motion.Enter(view, 4);
        // The effort view is a compact panel (smaller slider), so the popup narrows while it is shown
        // and keeps its right edge aligned with the pill.
        Surface.Width = ReferenceEquals(view, EffortView) ? EffortSurfaceWidth : MenuSurfaceWidth;
    }

    private void FocusFirst(Panel panel, Button fallback)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            var first = panel.Children.OfType<Button>().FirstOrDefault(x => x.IsEnabled);
            (first ?? fallback).Focus();
        }));
    }

    private void Reopen()
    {
        if (!Menu.IsOpen) return;
        closing = false;
        menuMotionVersion++;
        if (!Motion.Enabled)
        {
            Surface.BeginAnimation(OpacityProperty, null);
            Surface.Opacity = 1;
            if (Surface.RenderTransform is ScaleTransform resting)
            {
                resting.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                resting.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                resting.ScaleX = resting.ScaleY = 1;
            }
            return;
        }
        var fade = Motion.Tween(Surface.Opacity, 1, Motion.Menu);
        fade.Completed += (_, _) =>
        {
            if (Surface.RenderTransform is ScaleTransform done)
            {
                done.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                done.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                done.ScaleX = done.ScaleY = 1;
            }
        };
        Surface.BeginAnimation(OpacityProperty, fade);
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, Motion.Tween(scale.ScaleX, 1, Motion.Menu));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Tween(scale.ScaleY, 1, Motion.Menu));
        }
    }

    private void Close(bool animate = true)
    {
        if (!Menu.IsOpen || closing) return;
        if (!animate || !Motion.Enabled || !Surface.IsLoaded)
        {
            FinishClose();
            return;
        }
        closing = true;
        var version = ++menuMotionVersion;
        var fade = Motion.Tween(Surface.Opacity, 0, Motion.Menu);
        fade.FillBehavior = FillBehavior.HoldEnd;
        fade.Completed += (_, _) =>
        {
            if (version == menuMotionVersion) FinishClose();
        };
        Surface.BeginAnimation(OpacityProperty, fade);
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            var sx = Motion.Tween(scale.ScaleX, .985, Motion.Menu);
            var sy = Motion.Tween(scale.ScaleY, .985, Motion.Menu);
            sx.FillBehavior = FillBehavior.HoldEnd;
            sy.FillBehavior = FillBehavior.HoldEnd;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
        }
    }

    private void FinishClose()
    {
        closing = false;
        menuMotionVersion++;
        Menu.IsOpen = false;
        Surface.BeginAnimation(OpacityProperty, null);
        Surface.Opacity = 1;
        if (Surface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scale.ScaleY = 1;
        }
    }

    private static string EffortText(string? value) => value switch
    {
        null or "" or "none" => "关闭",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "max" => "最高",
        _ => value
    };

    private static string ModelFacts(ModelInfo model)
    {
        var context = model.ContextWindow is { } c ? $"上下文 {c:N0}" : "上下文由远端决定";
        var output = model.Limit is { } l ? $"单次输出上限 {l:N0} tokens" : "单次输出上限由远端决定";
        var capabilities = CapabilityText(model);
        return capabilities.Length > 0 ? $"{context} · {output} · {capabilities}" : $"{context} · {output}";
    }

    private static string ModelSummary(ModelInfo model)
    {
        var parts = new List<string> { model.Id };
        if (model.ContextWindow is { } c) parts.Add($"上下文 {CompactTokens(c)}");
        if (model.Limit is { } l) parts.Add($"输出 {CompactTokens(l)}");
        var capabilities = CapabilityText(model);
        if (capabilities.Length > 0) parts.Add(capabilities);
        return string.Join(" · ", parts);
    }

    private static string CapabilityText(ModelInfo model)
    {
        var parts = new List<string>();
        if (model.Capabilities?.Images == true) parts.Add("图片输入");
        if (model.Capabilities?.Files == true) parts.Add("文件上传");
        return string.Join("/", parts);
    }

    private static string CompactTokens(int value)
    {
        if (value >= 1_048_576) return $"{value / 1_048_576.0:0.##}M";
        if (value >= 1024) return $"{value / 1024.0:0.##}K";
        return value.ToString();
    }
}
