using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

public partial class SettingsWindow : Window
{
    internal sealed record NavPage(string Title, string Icon, string Key)
    {
        public override string ToString() => Title;
    }

    private static readonly NavPage[] Pages = [
        new("密钥设置", "\uE72E", "keys"),
        new("智能输入建议", "\uE945", "suggestion"),
        new("关于 FinEdu", "\uE946", "about")
    ];

    private readonly Status initial;
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private KeySettings? keyPage;
    private FrameworkElement? aboutPage;
    private FrameworkElement? suggestionPage;
    private CheckBox? suggestionToggle;
    private bool initialized;
    internal Status Current { get; private set; }
    internal bool Changed => Current != initial;
    internal event Action<bool>? SuggestionChanged;

    internal SettingsWindow(Backend service, Status status, CancellationToken lifetime)
    {
        InitializeComponent();
        this.service = service;
        this.lifetime = lifetime;
        initial = status;
        Current = status;
        Nav.ItemsSource = Pages;
        Nav.SelectedIndex = 0;
        initialized = true;
        Select(Pages[0]);
    }

    private void NavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initialized && Nav.SelectedItem is NavPage page) Select(page);
    }

    private void Select(NavPage page)
    {
        PageTitle.Text = page.Title;
        Page.Content = page.Key switch
        {
            "keys" => keyPage ??= CreateKeyPage(),
            "suggestion" => suggestionPage ??= CreateSuggestionPage(),
            _ => aboutPage ??= CreateAboutPage()
        };
    }

    private FrameworkElement CreateSuggestionPage()
    {
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var line = (Brush)FindResource("Line");
        var panel = new StackPanel { MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var title = new TextBlock { Text = "智能输入建议", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = ink };
        AutomationProperties.SetAutomationId(title, "SuggestionPageTitle");
        panel.Children.Add(title);
        panel.Children.Add(new TextBlock
        {
            Text = "根据当前对话内容，推荐下一步可能想输入的消息。按 Tab 即可填入。",
            Margin = new Thickness(0, 8, 0, 14), Foreground = muted, FontSize = 13, TextWrapping = TextWrapping.Wrap
        });

        var toggle = new CheckBox
        {
            IsChecked = SuggestionSettings.Load().Enabled,
            Style = (Style)FindResource("Switch"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(toggle, "SuggestionToggle");
        AutomationProperties.SetName(toggle, "启用智能输入建议");
        AutomationProperties.SetHelpText(toggle, "开启后，在输入框为空且当前对话有可用建议时显示；关闭后完全停用。");
        toggle.Checked += SuggestionToggled;
        toggle.Unchecked += SuggestionToggled;
        suggestionToggle = toggle;

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new StackPanel();
        label.Children.Add(new TextBlock { Text = "启用智能输入建议", FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink });
        label.Children.Add(new TextBlock
        {
            Text = "关闭后不显示建议，也不响应 Tab 或点击填入。仅保存在本机。",
            Margin = new Thickness(0, 5, 16, 0), FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap
        });
        row.Children.Add(label);
        row.Children.Add(toggle);
        Grid.SetColumn(toggle, 1);

        panel.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF6, 0xF6)),
            BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12), Child = row
        });
        return panel;
    }

    private void SuggestionToggled(object sender, RoutedEventArgs e)
    {
        if (suggestionToggle == null) return;
        var enabled = suggestionToggle.IsChecked == true;
        try { new SuggestionSettings(enabled).Save(); }
        catch (Exception)
        {
            MessageBox.Show(this, "无法保存智能输入建议设置，请检查本机数据目录。", "设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        SuggestionChanged?.Invoke(enabled);
    }

    private KeySettings CreateKeyPage()
    {
        var view = new KeySettings(service, Current, lifetime);
        view.StatusChanged += status => Current = status;
        return view;
    }

    private FrameworkElement CreateAboutPage()
    {
        var meta = AppMeta.Load();
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var teal = (Brush)FindResource("Teal");
        var line = (Brush)FindResource("Line");
        var panel = new StackPanel { MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(new TextBlock { Text = $"{meta.Name} AI 教育工作台", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = ink });
        var version = meta.Version.Length > 0
            ? $"版本 {meta.Version}" + (meta.Codename.Length > 0 ? $"（{meta.Codename}）" : "")
            : "版本未知";
        var versionText = new TextBlock { Text = version, Margin = new Thickness(0, 8, 0, 14), Foreground = teal, FontSize = 13 };
        AutomationProperties.SetAutomationId(versionText, "AboutVersion");
        panel.Children.Add(versionText);
        panel.Children.Add(new TextBlock { Text = meta.Description, TextWrapping = TextWrapping.Wrap, Foreground = muted });

        panel.Children.Add(AboutCard(ink, muted, line, "本机数据", [
            $"当前账户数据目录：{service.AccountRoot}",
            $"账户数据库：{Path.Combine(Backend.DataRoot, "account.sqlite3")}。保存用户名、注册邮箱和加盐口令哈希，不含明文口令。",
            "DeepSeek 密钥：在「密钥设置」中保存，经当前 Windows 账户的 DPAPI 与登录口令派生的熵加密后保存在本机；界面只显示前 6 位，不显示也不复制完整密钥。",
            "对话与任务记录只保存在内存中，关闭应用后即清空。"
        ]));
        panel.Children.Add(AboutCard(ink, muted, line, "第三方许可", [
            "Markdown 与 LaTeX 渲染使用 Markdig、WpfMath 等开源组件，许可与来源说明见仓库 THIRD_PARTY_NOTICES.md。",
            "思考档位滑块为项目自有 WPF 自绘设计，仅风格参考 Codex，不参考或移植其他开源项目。"
        ]));
        return panel;
    }

    private static Border AboutCard(Brush ink, Brush muted, Brush line, string title, string[] lines)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink });
        foreach (var text in lines)
            stack.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 6, 0, 0), FontSize = 13, Foreground = muted, TextWrapping = TextWrapping.Wrap });
        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF6, 0xF6)),
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 16, 0, 0),
            Child = stack
        };
    }
}
