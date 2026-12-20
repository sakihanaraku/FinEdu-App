using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace FinEduApp;

/// <summary>DeepSeek key management: status summary plus save / change / remove / connection test.</summary>
public partial class KeySettings : UserControl
{
    private enum EditMode { None, Save, Change, Remove }

    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private EditMode mode = EditMode.None;
    private bool busy;
    internal Status Current { get; private set; }
    internal event Action<Status>? StatusChanged;

    internal KeySettings(Backend service, Status status, CancellationToken lifetime)
    {
        InitializeComponent();
        Motion.ObserveText(Error, _ => Acknowledge(Error));
        Motion.ObserveText(Message, _ => Acknowledge(Message));
        Motion.OnShow(Editor);
        this.service = service;
        this.lifetime = lifetime;
        Current = status;
        ApplyStatus(status);
        if (NeedsSave(status)) BeginEdit(EditMode.Save);
    }

    /// <summary>Reveal fresh save/test/error copy in place; clearing text never starts a clock.</summary>
    private void Acknowledge(TextBlock text)
    {
        if (text.Text.Length == 0 || !IsLoaded || !Motion.Enabled) return;
        Motion.Enter(text, 3, Motion.Reveal);
    }

    private static bool NeedsSave(Status status) => !status.Configured || status.LoadError;

    private static string SourceLabel(string? source) => source switch
    {
        "database" => "数据库",
        "environment" => "环境变量",
        "migrated" => "已从环境变量迁移到数据库",
        null or "" or "none" => "未保存",
        _ => source
    };

    private static string FormatTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : value;
    }

    private void ApplyStatus(Status status, string? notice = null)
    {
        Current = status;
        var loadError = status.LoadError;
        var configured = status.Configured && !loadError;
        State.Text = loadError ? "密钥无法解密：请重新保存密钥，或移除后重试。"
            : configured
                ? (status.Stored ? "已配置" : "已配置（未加密保存，仅本次运行有效）")
                : "尚未配置";
        AutomationProperties.SetHelpText(State, loadError ? "load_error" : configured ? "configured" : "unconfigured");
        MaskedRow.Visibility = status.Masked is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        Masked.Text = status.Masked ?? "";
        var source = SourceLabel(status.Source);
        var updated = FormatTime(status.UpdatedAt);
        SourceMeta.Text = status.Configured || loadError
            ? (updated.Length > 0 ? $"来源：{source} · 更新于 {updated}" : $"来源：{source}")
            : "尚未保存密钥";
        AutomationProperties.SetHelpText(SourceMeta, string.IsNullOrEmpty(status.Source) ? "none" : status.Source);
        AccountInfo.Text = $"当前账户：{service.Username ?? "未登录"}";
        DemoWarning.Visibility = status.Demo ? Visibility.Visible : Visibility.Collapsed;
        ConfiguredActions.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        if (NeedsSave(status) && mode != EditMode.Save) BeginEditCore(EditMode.Save);
        else if (!NeedsSave(status) && mode == EditMode.Save) EndEdit();
        Error.Text = "";
        Message.Text = notice ?? "";
    }

    private void BeginEditCore(EditMode next)
    {
        mode = next;
        Error.Text = "";
        Message.Text = "";
        NewKey.Clear();
        CurrentPassword.Clear();
        Editor.Visibility = Visibility.Visible;
        ConfiguredActions.Visibility = Visibility.Collapsed;
        NewKeyPanel.Visibility = next == EditMode.Remove ? Visibility.Collapsed : Visibility.Visible;
        PasswordPanel.Visibility = Visibility.Visible;
        CancelEdit.Visibility = next == EditMode.Save ? Visibility.Collapsed : Visibility.Visible;
        switch (next)
        {
            case EditMode.Save:
                EditorTitle.Text = "保存密钥";
                NewKeyLabel.Text = "DeepSeek API Key";
                ConfirmAction.Content = "保存密钥";
                AutomationProperties.SetAutomationId(ConfirmAction, "SaveKeyButton");
                break;
            case EditMode.Change:
                EditorTitle.Text = "更换密钥";
                NewKeyLabel.Text = "新密钥";
                ConfirmAction.Content = "确认更换";
                AutomationProperties.SetAutomationId(ConfirmAction, "ConfirmChangeButton");
                break;
            case EditMode.Remove:
                EditorTitle.Text = "移除密钥";
                NewKeyLabel.Text = "新密钥";
                ConfirmAction.Content = "确认移除";
                AutomationProperties.SetAutomationId(ConfirmAction, "ConfirmRemoveButton");
                break;
        }
    }

    private void BeginEdit(EditMode next) => BeginEditCore(next);

    private void EndEdit()
    {
        mode = EditMode.None;
        NewKey.Clear();
        CurrentPassword.Clear();
        Editor.Visibility = Visibility.Collapsed;
        ConfiguredActions.Visibility = Current.Configured && !Current.LoadError && !NeedsSave(Current)
            ? Visibility.Visible : Visibility.Collapsed;
        Error.Text = "";
    }

    private void BeginChange(object sender, RoutedEventArgs e)
    {
        if (!busy && !NeedsSave(Current)) BeginEdit(EditMode.Change);
    }

    private void BeginRemove(object sender, RoutedEventArgs e)
    {
        if (!busy && !NeedsSave(Current)) BeginEdit(EditMode.Remove);
    }

    private void CancelEditClick(object sender, RoutedEventArgs e)
    {
        if (busy || mode == EditMode.Save) return;
        EndEdit();
        Message.Text = "";
    }

    private async void ConfirmEdit(object sender, RoutedEventArgs e)
    {
        if (busy || mode == EditMode.None) return;
        Error.Text = "";
        Message.Text = "";
        var active = mode;
        using var key = NewKey.Value;
        using var password = CurrentPassword.SecurePassword;
        if (active is EditMode.Save or EditMode.Change && key.Length == 0)
        {
            Error.Text = "请输入 DeepSeek API Key。";
            return;
        }
        if (password.Length == 0)
        {
            Error.Text = "请输入当前登录密码。";
            CurrentPassword.Focus();
            return;
        }
        busy = true;
        IsEnabled = false;
        try
        {
            var next = active == EditMode.Remove
                ? await service.RemoveKey(password, lifetime)
                : await service.SaveKey(password, key, lifetime);
            CurrentPassword.Clear();
            NewKey.Clear();
            EndEdit();
            ApplyStatus(next, active == EditMode.Remove ? "已移除密钥。" : active == EditMode.Change ? "已更换密钥。" : "已保存密钥。");
            StatusChanged?.Invoke(Current);
        }
        catch (Exception ex)
        {
            Message.Text = "";
            Error.Text = ex is ServiceError ? ex.Message : "无法确认设置结果，请检查本地服务。";
            CurrentPassword.Clear();
        }
        finally
        {
            IsEnabled = true;
            busy = false;
        }
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        Error.Text = "";
        Message.Text = "正在测试连接…";
        busy = true;
        IsEnabled = false;
        try
        {
            var result = await service.TestKey(null, lifetime);
            var text = string.IsNullOrWhiteSpace(result.Message)
                ? (result.Ok ? "连接成功。" : "连接失败。")
                : result.Message;
            if (result.Ok)
            {
                Message.Text = text;
                Error.Text = "";
            }
            else
            {
                Message.Text = "";
                Error.Text = text;
            }
        }
        catch (Exception ex)
        {
            Message.Text = "";
            Error.Text = ex is ServiceError ? ex.Message : "无法完成连接测试，请检查本地服务。";
        }
        finally
        {
            IsEnabled = true;
            busy = false;
        }
    }

    private async void ReloadState(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        busy = true;
        IsEnabled = false;
        try
        {
            var next = await service.Status(lifetime);
            EndEdit();
            ApplyStatus(next);
            StatusChanged?.Invoke(Current);
        }
        catch (Exception ex)
        {
            Error.Text = ex is ServiceError ? ex.Message : "无法确认设置结果，请检查本地服务。";
        }
        finally
        {
            IsEnabled = true;
            busy = false;
        }
    }
}
