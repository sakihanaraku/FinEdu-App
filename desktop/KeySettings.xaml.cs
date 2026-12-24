using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace FinEduApp;

/// <summary>Provider selection plus the credential management of the selected provider.</summary>
public partial class KeySettings : UserControl
{
    private enum EditMode { None, Save, Change, Remove, CustomRemove }

    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private EditMode mode = EditMode.None;
    private bool busy;
    private string panel = "deepseek";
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
        ApplyDeepSeek(status);
        ApplyCustom(status);
        ApplyActions();
        UpdatePanels();
        // The DeepSeek editor belongs to the DeepSeek panel; opening it while the custom panel
        // is shown would hide the custom actions the user is looking at. It must still open while
        // the custom provider is active: switching back to DeepSeek needs a key, and without the
        // editor that key could never be saved.
        var deepSeekFirst = panel == "deepseek" && NeedsSave(status);
        if (deepSeekFirst && mode != EditMode.Save) BeginEditCore(EditMode.Save);
        else if (!deepSeekFirst && mode == EditMode.Save) EndEdit();
        Error.Text = "";
        Message.Text = notice ?? "";
    }

    private void ApplyDeepSeek(Status status)
    {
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
        DeepSeekActive.Visibility = status.Provider == "deepseek" && configured ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyCustom(Status status)
    {
        var custom = status.Custom;
        var configured = custom is { Configured: true };
        var loadError = custom is { LoadError: true };
        var models = custom?.Models ?? [];
        CustomState.Text = loadError ? "配置无法解密：请重新配置，或移除后重试。"
            : configured ? (custom!.Stored ? "已配置" : "已配置（未加密保存，仅本次运行有效）") : "尚未配置";
        AutomationProperties.SetHelpText(CustomState, loadError ? "load_error" : configured ? "configured" : "unconfigured");
        CustomSummary.Text = configured
            ? $"{custom!.Name} · {custom.BaseUrl} · 已启用 {models.Length} 个模型"
            : "点击「配置」填写接口地址与密钥，从服务获取模型列表后勾选要启用的模型。";
        var source = SourceLabel(custom?.Source);
        var updated = FormatTime(custom?.UpdatedAt);
        var masked = custom?.Masked is { Length: > 0 } value ? $"密钥摘要：{value} · " : "";
        CustomMeta.Text = configured || loadError
            ? masked + (updated.Length > 0 ? $"来源：{source} · 更新于 {updated}" : $"来源：{source}")
            : "尚未保存配置";
        CustomActive.Visibility = status.Provider == "custom" && configured ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyActions()
    {
        // The editor hides both action rows while it is open; leaving one of them collapsed
        // would strand the custom panel without any button after a DeepSeek edit.
        CustomActions.Visibility = mode == EditMode.None ? Visibility.Visible : Visibility.Collapsed;
        var deepSeekReady = Current.Configured && !Current.LoadError;
        ConfiguredActions.Visibility = deepSeekReady ? Visibility.Visible : Visibility.Collapsed;
        UseDeepSeek.Visibility = deepSeekReady && Current.Provider != "deepseek" ? Visibility.Visible : Visibility.Collapsed;
        var custom = Current.Custom;
        var customReady = custom is { Configured: true, LoadError: false };
        TestCustom.Visibility = customReady ? Visibility.Visible : Visibility.Collapsed;
        RemoveCustom.Visibility = custom is { Configured: true } || custom is { LoadError: true }
            ? Visibility.Visible : Visibility.Collapsed;
        UseCustom.Visibility = customReady && Current.Provider != "custom" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePanels()
    {
        var deepSeek = panel == "deepseek";
        DeepSeekPanel.Visibility = deepSeek ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = deepSeek ? Visibility.Collapsed : Visibility.Visible;
        DeepSeekTab.Style = (Style)FindResource(deepSeek ? "Primary" : "SecondaryCompact");
        CustomTab.Style = (Style)FindResource(deepSeek ? "SecondaryCompact" : "Primary");
        AutomationProperties.SetHelpText(DeepSeekTab, deepSeek ? "selected" : "unselected");
        AutomationProperties.SetHelpText(CustomTab, deepSeek ? "unselected" : "selected");
    }

    private void ShowPanel(string next)
    {
        if (busy || panel == next) return;
        panel = next;
        if (mode != EditMode.None) EndEdit();
        Error.Text = "";
        Message.Text = "";
        UpdatePanels();
        // An account without a usable DeepSeek key needs its save editor back when the panel returns,
        // including while the custom provider is the active one.
        if (panel == "deepseek" && NeedsSave(Current)) BeginEditCore(EditMode.Save);
    }

    private void ShowDeepSeek(object sender, RoutedEventArgs e) => ShowPanel("deepseek");

    private void ShowCustom(object sender, RoutedEventArgs e) => ShowPanel("custom");

    private void BeginEditCore(EditMode next)
    {
        mode = next;
        Error.Text = "";
        Message.Text = "";
        NewKey.Clear();
        CurrentPassword.Clear();
        Editor.Visibility = Visibility.Visible;
        ConfiguredActions.Visibility = Visibility.Collapsed;
        CustomActions.Visibility = Visibility.Collapsed;
        NewKeyPanel.Visibility = next is EditMode.Remove or EditMode.CustomRemove ? Visibility.Collapsed : Visibility.Visible;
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
            case EditMode.CustomRemove:
                EditorTitle.Text = "移除自定义提供商";
                ConfirmAction.Content = "确认移除";
                AutomationProperties.SetAutomationId(ConfirmAction, "ConfirmRemoveCustomButton");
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
        ApplyActions();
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

    private void BeginRemoveCustom(object sender, RoutedEventArgs e)
    {
        if (!busy) BeginEdit(EditMode.CustomRemove);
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
            var next = active switch
            {
                EditMode.Remove => await service.RemoveKey(password, lifetime),
                EditMode.CustomRemove => await service.RemoveCustomProvider(password, lifetime),
                _ => await service.SaveKey(password, key, lifetime)
            };
            CurrentPassword.Clear();
            NewKey.Clear();
            EndEdit();
            ApplyStatus(next, active switch
            {
                EditMode.Remove => "已移除密钥。",
                EditMode.Change => "已更换密钥。",
                EditMode.CustomRemove => "已移除自定义提供商。",
                _ => "已保存密钥。"
            });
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

    private async void OpenCustomDialog(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var dialog = new ProviderDialog(service, Current.Custom, lifetime) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Result is not { } result) return;
        busy = true;
        IsEnabled = false;
        try
        {
            using var password = result.Password;
            using var key = result.Key;
            var next = await service.SaveCustomProvider(password, result.Name, result.BaseUrl, key, result.Models, lifetime);
            ApplyStatus(next, "已保存自定义提供商。");
            StatusChanged?.Invoke(Current);
        }
        catch (Exception ex)
        {
            Message.Text = "";
            Error.Text = ex is ServiceError ? ex.Message : "无法确认设置结果，请检查本地服务。";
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
            ShowTest(result);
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

    private async void TestCustomConnection(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        Error.Text = "";
        Message.Text = "正在测试连接…";
        busy = true;
        IsEnabled = false;
        try
        {
            ShowTest(await service.TestCustomProvider(lifetime));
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

    private void ShowTest(KeyTestResult result)
    {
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

    private async void UseDeepSeekProvider(object sender, RoutedEventArgs e) => await SwitchProvider("deepseek");

    private async void UseCustomProvider(object sender, RoutedEventArgs e) => await SwitchProvider("custom");

    private async Task SwitchProvider(string provider)
    {
        if (busy) return;
        busy = true;
        IsEnabled = false;
        try
        {
            var next = await service.SelectProvider(provider, lifetime);
            ApplyStatus(next, provider == "custom" ? "已切换到自定义提供商。" : "已切换到 DeepSeek。");
            StatusChanged?.Invoke(Current);
        }
        catch (Exception ex)
        {
            Message.Text = "";
            Error.Text = ex is ServiceError ? ex.Message : "无法切换提供商，请检查本地服务。";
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
