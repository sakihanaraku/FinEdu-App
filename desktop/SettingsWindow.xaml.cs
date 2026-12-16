using System.Windows;
using System.Windows.Controls;

namespace FinEduApp;

public partial class SettingsWindow : Window
{
    internal sealed record NavPage(string Title, string Icon, bool HasContent)
    {
        public override string ToString() => Title;
    }

    private static readonly NavPage[] Pages = [
        new("密钥设置", "\uE72E", true),
        new("关于 FinEdu", "\uE946", false)
    ];

    private readonly Status initial;
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private KeySettings? keyPage;
    private bool initialized;
    internal Status Current { get; private set; }
    internal bool Changed => Current != initial;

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
        if (!page.HasContent) { Page.Content = null; return; }
        keyPage ??= CreateKeyPage();
        Page.Content = keyPage;
    }

    private KeySettings CreateKeyPage()
    {
        var view = new KeySettings(service, Current, lifetime);
        view.StatusChanged += status => Current = status;
        return view;
    }
}
