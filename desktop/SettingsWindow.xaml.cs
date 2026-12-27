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
        new("推理设置", "\uE950", "inference"),
        new("通用设置", "\uE713", "general"),
        new("关于 FinEdu", "\uE946", "about")
    ];

    private readonly Status initial;
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private KeySettings? keyPage;
    private FrameworkElement? aboutPage;
    private FrameworkElement? generalPage;
    private FrameworkElement? suggestionPage;
    private CheckBox? suggestionToggle;
    private TextBlock? suggestionSaved;
    private Brush? suggestionOkBrush;
    private Brush? suggestionErrorBrush;
    private bool initialized;
    internal Status Current { get; private set; }
    internal bool Changed => Current != initial;
    internal event Action<bool>? SuggestionChanged;
    internal event Action<bool>? PomodoroChanged;

    internal SettingsWindow(Backend service, Status status, CancellationToken lifetime)
    {
        InitializeComponent();
        Motion.RevealWindow(this);
        this.service = service;
        this.lifetime = lifetime;
        initial = status;
        Current = status;
        Nav.ItemsSource = service.Offline ? Pages.Where(p => p.Key is "inference" or "general").ToArray() : Pages;
        Nav.SelectedIndex = 0;
        initialized = true;
        Select((NavPage)Nav.SelectedItem);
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
            "inference" => CreateInferencePage(),
            "general" => generalPage ??= CreateGeneralPage(),
            _ => aboutPage ??= CreateAboutPage()
        };
        PageScroll.ScrollToTop();
        if (IsLoaded) Motion.Enter(Page, 8, Motion.Page);
    }

    private FrameworkElement CreateInferencePage()
    {
        var panel = new StackPanel { MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left };
        var owner = service.Username;
        TextBlock Note(string text) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"),
            FontSize = 13, Margin = new Thickness(0, 8, 0, 16)
        };
        panel.Children.Add(new TextBlock { Text = "离线问答引擎", FontSize = 18, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(Note("只影响本账户在这台电脑上的离线问答。选择后自动保存，下次提问生效。"));
        var options = new[] { "auto", "cuda", "vulkan", "cpu" };
        var picker = new ComboBox
        {
            ItemsSource = new[] { "自动（推荐）", "CUDA · NVIDIA 显卡", "Vulkan · 兼容显卡", "CPU · 处理器" },
            SelectedIndex = Array.IndexOf(options, service.Engine),
            Style = (Style)FindResource("EnginePicker"),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(picker, "InferenceEngine");
        AutomationProperties.SetName(picker, "离线问答引擎");
        panel.Children.Add(picker);
        var description = Note("");
        panel.Children.Add(description);
        void Explain() => description.Text = service.Engine switch
        {
            "auto" => "优先使用 CUDA，其次尝试 Vulkan，显卡不可用时使用 CPU。",
            "cpu" => "仅使用处理器推理，为其他应用保留显存。",
            _ => "仅使用所选显卡引擎。如果组件缺失、驱动不兼容或显存不足，将提示错误。"
        };
        Explain();
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || service.Engine == options[picker.SelectedIndex]) return;
            try
            {
                if (owner != service.Username) throw new InvalidOperationException();
                service.SaveEngine(options[picker.SelectedIndex]);
                Explain();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                picker.SelectedIndex = Array.IndexOf(options, service.Engine);
                description.Text = "保存失败，已保留原设置。请检查登录状态和账户目录权限。";
            }
        };
        panel.Children.Add(new TextBlock { Text = "本次登录 · 最近一次推理", FontWeight = FontWeights.SemiBold });
        var actual = Note(service.LastInference is { } info
            ? $"{info.Backend.ToUpperInvariant()}  ·  GPU 卸载 {info.GpuLayers} 层  ·  {info.Threads} 线程\n上下文 {info.Context:N0}  ·  最大输出 {info.MaxOutput:N0} tokens"
            : "尚无运行记录。离线提问后，可在这里查看实际使用的引擎。");
        AutomationProperties.SetAutomationId(actual, "InferenceProfile");
        panel.Children.Add(actual);
        return panel;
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

        suggestionOkBrush = (Brush)FindResource("Teal");
        suggestionErrorBrush = new SolidColorBrush(Color.FromRgb(0xAB, 0x39, 0x1F));
        suggestionSaved = new TextBlock
        {
            Text = "", MinHeight = 17, Margin = new Thickness(2, 8, 0, 0), FontSize = 12, Foreground = suggestionOkBrush
        };
        AutomationProperties.SetAutomationId(suggestionSaved, "SuggestionSaved");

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
        panel.Children.Add(suggestionSaved);
        return panel;
    }

    private void SuggestionToggled(object sender, RoutedEventArgs e)
    {
        if (suggestionToggle == null) return;
        var enabled = suggestionToggle.IsChecked == true;
        try
        {
            new SuggestionSettings(enabled).Save();
            if (suggestionSaved != null)
            {
                suggestionSaved.Foreground = suggestionOkBrush!;
                suggestionSaved.Text = enabled ? "已开启并保存。" : "已关闭并保存。";
                Motion.Appear(suggestionSaved, Motion.Feedback);
            }
        }
        catch (Exception)
        {
            if (suggestionSaved != null)
            {
                suggestionSaved.Foreground = suggestionErrorBrush!;
                suggestionSaved.Text = "保存失败，未更改设置。";
                Motion.Appear(suggestionSaved, Motion.Feedback);
            }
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

    private FrameworkElement CreateGeneralPage()
    {
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var teal = (Brush)FindResource("Teal");
        var line = (Brush)FindResource("Line");
        var errorBrush = new SolidColorBrush(Color.FromRgb(0xAB, 0x39, 0x1F));
        var panel = new StackPanel { MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var title = new TextBlock { Text = "通用设置", FontSize = 19, FontWeight = FontWeights.Bold, Foreground = ink };
        AutomationProperties.SetAutomationId(title, "GeneralPageTitle");
        panel.Children.Add(title);
        panel.Children.Add(new TextBlock
        {
            Text = "管理登录、启动选项与学习工具。设置只保存在本机。",
            Margin = new Thickness(0, 8, 0, 14), Foreground = muted, FontSize = 13, TextWrapping = TextWrapping.Wrap
        });

        var settings = LoginSettings.Load();
        var hasSavedLogin = settings.HasSavedLogin;
        if (hasSavedLogin)
        {
            using var savedPassword = settings.ReadPassword();
            hasSavedLogin = savedPassword is { Length: > 0 };
        }
        var info = new TextBlock
        {
            Text = hasSavedLogin
                ? $"已记住的账号：{settings.Username}。密码使用当前 Windows 账户加密保存在本机。"
                : "尚未记住登录信息。请先在登录页勾选「记住登录信息」并登录。",
            Margin = new Thickness(0, 0, 0, 14), Foreground = muted, FontSize = 13, TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(info, "RememberedLoginInfo");
        panel.Children.Add(info);

        var toggle = new CheckBox
        {
            IsChecked = hasSavedLogin && settings.AutoLogin,
            IsEnabled = hasSavedLogin,
            Style = (Style)FindResource("Switch"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(toggle, "GeneralAutoLogin");
        AutomationProperties.SetName(toggle, "自动登录");
        AutomationProperties.SetHelpText(toggle, "下次打开 FinEdu 时自动使用已记住的账号和密码登录。");
        var status = new TextBlock
        {
            Text = hasSavedLogin ? (settings.AutoLogin ? "下次启动将自动登录。" : "下次启动不会自动登录。") : "",
            MinHeight = 17, Margin = new Thickness(2, 8, 0, 0), FontSize = 12, Foreground = teal
        };
        AutomationProperties.SetAutomationId(status, "GeneralAutoLoginStatus");

        var updating = false;
        void Toggled(object? sender, RoutedEventArgs e)
        {
            if (updating) return;
            var enabled = toggle.IsChecked == true;
            try
            {
                settings.SetAutoLogin(enabled);
                status.Foreground = teal;
                status.Text = enabled ? "已开启自动登录。" : "已关闭自动登录。";
                Motion.Appear(status, Motion.Feedback);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                updating = true;
                toggle.IsChecked = !enabled;
                updating = false;
                status.Foreground = errorBrush;
                status.Text = "保存失败，已保留原设置。";
                Motion.Appear(status, Motion.Feedback);
            }
        }
        toggle.Checked += Toggled;
        toggle.Unchecked += Toggled;

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new StackPanel();
        label.Children.Add(new TextBlock { Text = "自动登录", FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink });
        label.Children.Add(new TextBlock
        {
            Text = "下次打开 FinEdu 时自动使用已记住的账号和密码登录。关闭后仍会保留已记住的登录信息。",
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
        panel.Children.Add(status);

        var pomodoroSettings = PomodoroSettings.Load();
        var pomodoroToggle = new CheckBox
        {
            IsChecked = pomodoroSettings.Enabled,
            Style = (Style)FindResource("Switch"),
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetAutomationId(pomodoroToggle, "PomodoroToggle");
        AutomationProperties.SetName(pomodoroToggle, "番茄时钟悬浮窗");
        AutomationProperties.SetHelpText(pomodoroToggle, "开启后在主窗口内显示可拖动的番茄时钟悬浮窗；关闭后立即隐藏。");
        var pomodoroStatus = new TextBlock
        {
            Text = pomodoroSettings.Enabled ? "番茄时钟悬浮窗已开启。" : "番茄时钟悬浮窗已关闭。",
            MinHeight = 17, Margin = new Thickness(2, 8, 0, 0), FontSize = 12, Foreground = teal
        };
        AutomationProperties.SetAutomationId(pomodoroStatus, "PomodoroToggleStatus");

        var pomodoroUpdating = false;
        void PomodoroToggled(object? sender, RoutedEventArgs e)
        {
            if (pomodoroUpdating) return;
            var enabled = pomodoroToggle.IsChecked == true;
            try
            {
                (PomodoroSettings.Load() with { Enabled = enabled }).Save();
                pomodoroStatus.Foreground = teal;
                pomodoroStatus.Text = enabled ? "已开启番茄时钟悬浮窗。" : "已关闭番茄时钟悬浮窗。";
                Motion.Appear(pomodoroStatus, Motion.Feedback);
                PomodoroChanged?.Invoke(enabled);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                pomodoroUpdating = true;
                pomodoroToggle.IsChecked = !enabled;
                pomodoroUpdating = false;
                pomodoroStatus.Foreground = errorBrush;
                pomodoroStatus.Text = "保存失败，已保留原设置。";
                Motion.Appear(pomodoroStatus, Motion.Feedback);
            }
        }
        pomodoroToggle.Checked += PomodoroToggled;
        pomodoroToggle.Unchecked += PomodoroToggled;

        var pomodoroRow = new Grid();
        pomodoroRow.ColumnDefinitions.Add(new ColumnDefinition());
        pomodoroRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pomodoroLabel = new StackPanel();
        pomodoroLabel.Children.Add(new TextBlock { Text = "番茄时钟悬浮窗", FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink });
        pomodoroLabel.Children.Add(new TextBlock
        {
            Text = "在主窗口内显示可拖动的番茄时钟，支持调整专注与休息时长。关闭后也可通过顶部「应用」菜单重新开启。",
            Margin = new Thickness(0, 5, 16, 0), FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap
        });
        pomodoroRow.Children.Add(pomodoroLabel);
        pomodoroRow.Children.Add(pomodoroToggle);
        Grid.SetColumn(pomodoroToggle, 1);
        panel.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF6, 0xF6)),
            BorderBrush = line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 16, 0, 0), Child = pomodoroRow
        });
        panel.Children.Add(pomodoroStatus);
        return panel;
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
            "本地离线问答基于 llama.cpp（上游标签 b6500，MIT License，Copyright (c) 2023-2024 The ggml authors）。FinEdu 的离线问答 worker（server/local-ai/main.c）为项目自研代码，通过私有管道调用并静态链接随仓的 llama.cpp / ggml 源码（server/third_party/llama.cpp）。",
            "离线模型权重（GGUF）与推理引擎资产（CUDA、Vulkan 运行库等）由各自提供方另行许可，不适用 FinEdu 的 MIT 许可。",
            "Markdown 与 LaTeX 渲染使用 Markdig、WpfMath / XamlMath.Shared 等开源组件；.NET 8 与 WPF 运行时由 .NET Foundation 以 MIT 许可发布。",
            "思考档位滑块为项目自有 WPF 自绘设计，仅风格参考 Codex，不参考或移植其他开源项目。"
        ]));
        panel.Children.Add(new TextBlock
        {
            Text = "许可证全文", Margin = new Thickness(0, 20, 0, 4),
            FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink
        });
        panel.Children.Add(new TextBlock
        {
            Text = "以下为本程序与各依赖程序的许可证原文，点击标题展开，可选中复制。来源与版本说明见仓库 THIRD_PARTY_NOTICES.md。",
            Margin = new Thickness(0, 0, 0, 8), FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap
        });
        for (var i = 0; i < Licenses.All.Length; i++)
            panel.Children.Add(LicenseCard(Licenses.All[i], i, ink, muted));
        return panel;
    }

    private Expander LicenseCard(LicenseDocument doc, int index, Brush ink, Brush muted)
    {
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = doc.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = ink });
        header.Children.Add(new TextBlock { Text = doc.License, Margin = new Thickness(0, 3, 0, 0), FontSize = 11.5, Foreground = muted });
        var body = new TextBox
        {
            Text = doc.Body,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            AcceptsReturn = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3F, 0x59, 0x5E)),
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null
        };
        AutomationProperties.SetAutomationId(body, $"LicenseText{index}");
        AutomationProperties.SetName(body, $"{doc.Title} 许可证全文");
        var expander = new Expander
        {
            Style = (Style)FindResource("LicenseExpander"),
            Header = header,
            Content = body,
            IsExpanded = false
        };
        AutomationProperties.SetAutomationId(expander, $"License{index}");
        AutomationProperties.SetName(expander, $"{doc.Title}，{doc.License}");
        return expander;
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
