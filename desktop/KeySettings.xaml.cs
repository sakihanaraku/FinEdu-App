using System.Windows;
using System.Windows.Controls;

namespace FinEduApp;

public partial class KeySettings : UserControl
{
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    internal Status Current { get; private set; }
    internal event Action<Status>? StatusChanged;

    internal KeySettings(Backend service, Status status, CancellationToken lifetime)
    {
        InitializeComponent();
        this.service = service;
        this.lifetime = lifetime;
        Current = status;
        RenderState();
        Loaded += (_, _) => Secret.Focus();
        Unloaded += (_, _) => Secret.Clear();
    }

    private void RenderState(string? prefix = null)
    {
        var status = Current;
        var state = status.LoadError ? "本地密钥无法解密，请重新输入或移除。" : status.Configured
            ? "已设置密钥，输入新密钥即可替换。密钥仅交由本地后端管理。" : "尚未设置。密钥仅交由本地后端管理。";
        State.Text = prefix == null ? state : $"{prefix}{state}";
        Remember.IsChecked = status.Remembered;
        Delete.IsEnabled = status.Configured || status.LoadError;
    }

    private async void SaveKey(object sender, RoutedEventArgs e)
    {
        using var value = Secret.SecurePassword;
        Secret.Clear();
        if (value.Length < 8) { Error.Text = "请填写完整的 Secret Key。"; return; }
        await Change(() => service.Configure(value, Remember.IsChecked == true, lifetime), "已应用密钥。");
    }

    private async void RemoveKey(object sender, RoutedEventArgs e)
    {
        Secret.Clear();
        if (MessageBox.Show(Window.GetWindow(this), "移除密钥并取消未完成的任务？", "确认移除", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            await Change(() => service.Forget(lifetime), "已移除密钥。");
    }

    private async Task Change(Func<Task<Status>> action, string prefix)
    {
        IsEnabled = false;
        try { Current = await action(); }
        catch (Exception ex)
        {
            Error.Text = ex is ServiceError ? ex.Message : "无法确认设置结果，请检查本地服务。";
            return;
        }
        finally { IsEnabled = true; }
        Error.Text = "";
        RenderState(prefix);
        StatusChanged?.Invoke(Current);
    }
}
