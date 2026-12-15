using System.ComponentModel;
using System.Windows;

namespace FinEduApp;

public partial class KeyWindow : Window
{
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    internal Status Current { get; private set; }

    internal KeyWindow(Backend service, Status status, CancellationToken lifetime)
    {
        InitializeComponent();
        this.service = service;
        this.lifetime = lifetime;
        Current = status;
        Remember.IsChecked = status.Remembered;
        Delete.IsEnabled = status.Configured || status.LoadError;
        State.Text = status.LoadError ? "本地密钥无法解密，请重新输入或移除。" : status.Configured
            ? "已设置密钥，输入新密钥即可替换。" : "尚未设置。密钥仅交由本地后端管理。";
        Loaded += (_, _) => Secret.Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!IsEnabled) e.Cancel = true;
        else Secret.Clear();
        base.OnClosing(e);
    }

    private async void SaveKey(object sender, RoutedEventArgs e)
    {
        using var value = Secret.SecurePassword;
        Secret.Clear();
        if (value.Length < 8) { Error.Text = "请填写完整的 Secret Key。"; return; }
        await Change(() => service.Configure(value, Remember.IsChecked == true, lifetime));
    }

    private async void RemoveKey(object sender, RoutedEventArgs e)
    {
        Secret.Clear();
        if (MessageBox.Show(this, "移除密钥并取消未完成的任务？", "确认移除", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            await Change(() => service.Forget(lifetime));
    }

    private async Task Change(Func<Task<Status>> action)
    {
        IsEnabled = false;
        try { Current = await action(); }
        catch (Exception ex)
        {
            Error.Text = ex is ServiceError ? ex.Message : "无法确认设置结果，请检查本地服务。";
            return;
        }
        finally { IsEnabled = true; }
        DialogResult = true;
    }
}
