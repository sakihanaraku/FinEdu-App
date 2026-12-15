using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace FinEduApp;

public partial class ModelMenu : UserControl
{
    internal event Action<ModelInfo>? ModelPicked;
    internal event Action<string>? EffortPicked;
    internal event Action? ResetRequested;
    internal event Action? RefreshRequested;

    private ModelInfo[] models = [];
    private ModelInfo? selected;
    private string effort = "none";
    private string notice = "";
    private bool noticeIsError;
    private bool busy;
    private bool canRefresh;
    private Window? owner;

    public ModelMenu()
    {
        InitializeComponent();
        Menu.PlacementTarget = Pill;
        Loaded += (_, _) => HookWindow();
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
        var effectiveEffort = selected == null || selected.Levels.Length == 0 ? "none"
            : effort == "none" || selected.Levels.Contains(effort) ? effort
            : DefaultEffort(selected);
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
        EffortRow.IsEnabled = selected != null && selected.Levels.Length > 0;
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
        BuildEffortList(selected, effectiveEffort);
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

    private void BuildEffortList(ModelInfo? model, string effectiveEffort)
    {
        EffortList.Children.Clear();
        var options = new List<(string Key, string Text)> { ("none", "关闭") };
        if (model != null) foreach (var level in model.Levels) options.Add((level, EffortText(level)));
        foreach (var (key, text) in options)
        {
            var isSelected = effectiveEffort == key;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(new TextBlock
            {
                Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = (Brush)FindResource(isSelected ? "Teal" : "Ink")
            });
            var check = new TextBlock
            {
                Text = "\uE73E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
                Foreground = (Brush)FindResource("Teal"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0), Visibility = isSelected ? Visibility.Visible : Visibility.Hidden
            };
            Grid.SetColumn(check, 1);
            grid.Children.Add(check);
            var safeKey = string.Concat(key.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
            var row = RowButton(grid, $"EffortOption_{safeKey}", $"思考等级：{text}", isSelected);
            var picked = key;
            row.Click += (_, _) => ChooseEffort(picked);
            EffortList.Children.Add(row);
        }
        EffortHint.Text = model != null && model.Levels.Length == 0 ? "该模型没有可选的思考档位，将使用「关闭」。" : "";
        EffortHint.Visibility = EffortHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        if (Menu.IsOpen) { Menu.IsOpen = false; return; }
        ShowView(MainView);
        PositionMenu();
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
        Menu.IsOpen = false;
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
        if (Menu.IsOpen) Menu.IsOpen = false;
    }

    private void WindowMoved(object? sender, EventArgs e)
    {
        if (Menu.IsOpen) Menu.IsOpen = false;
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
        EffortList.Children.OfType<Button>().FirstOrDefault(x => AutomationProperties.GetHelpText(x) == "已选中")?.Focus();
        FocusFirst(EffortList, EffortBack);
    }

    private void BackToMain(object sender, RoutedEventArgs e)
    {
        ShowView(MainView);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (ModelRow.IsEnabled) ModelRow.Focus();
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

    private void ChooseEffort(string key)
    {
        Close();
        EffortPicked?.Invoke(key);
    }

    private void MenuOpened(object? sender, EventArgs e)
    {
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

    private void PositionMenu()
    {
        var window = Window.GetWindow(this);
        if (window == null) return;
        var pos = Pill.TranslatePoint(new Point(0, 0), window);
        // The popup has a 12px transparent margin for its shadow and a 300px surface; align the
        // surface's right edge with the pill, then keep it inside the window.
        var left = Math.Clamp(pos.X + Pill.ActualWidth - 312, 8, Math.Max(8, window.ActualWidth - 308));
        Menu.HorizontalOffset = left - pos.X;
    }

    private void ShowView(FrameworkElement view)
    {
        MainView.Visibility = ReferenceEquals(view, MainView) ? Visibility.Visible : Visibility.Collapsed;
        ModelsView.Visibility = ReferenceEquals(view, ModelsView) ? Visibility.Visible : Visibility.Collapsed;
        EffortView.Visibility = ReferenceEquals(view, EffortView) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusFirst(Panel panel, Button fallback)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            var first = panel.Children.OfType<Button>().FirstOrDefault(x => x.IsEnabled);
            (first ?? fallback).Focus();
        }));
    }

    private void Close() => Menu.IsOpen = false;

    private static string DefaultEffort(ModelInfo model) =>
        model.DefaultLevel is { Length: > 0 } level && model.Levels.Contains(level) ? level : "none";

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
        return $"{context} · {output}";
    }

    private static string ModelSummary(ModelInfo model)
    {
        var parts = new List<string> { model.Id };
        if (model.ContextWindow is { } c) parts.Add($"上下文 {CompactTokens(c)}");
        if (model.Limit is { } l) parts.Add($"输出 {CompactTokens(l)}");
        return string.Join(" · ", parts);
    }

    private static string CompactTokens(int value)
    {
        if (value >= 1_048_576) return $"{value / 1_048_576.0:0.##}M";
        if (value >= 1024) return $"{value / 1024.0:0.##}K";
        return value.ToString();
    }
}
