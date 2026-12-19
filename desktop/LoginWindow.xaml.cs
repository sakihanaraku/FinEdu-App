using System.ComponentModel;
using System.Diagnostics;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using System.Windows;

namespace FinEduApp;

/// <summary>Account sign-in and account switching.</summary>
public partial class LoginWindow : Window
{
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private bool retryStartup;
    private bool registering;
    private string loginName = "";
    internal Status? SignedInStatus { get; private set; }
    private static readonly Regex UsernamePattern = new("^[\\p{L}\\p{N}_-]{1,32}$", RegexOptions.CultureInvariant);
    internal bool LogoutRequested { get; private set; }

    internal LoginWindow(Backend service, CancellationToken lifetime, MainWindow? owner = null, string? current = null)
    {
        InitializeComponent();
        this.service = service;
        this.lifetime = lifetime;
        AccountBox.Text = current ?? "";
        if (owner == null)
        {
            var meta = AppMeta.Load();
            Brand.Text = meta.Name;
            Description.Text = meta.Description;
            LoginButton.IsEnabled = ToggleRegistration.IsEnabled = false;
        }
        else
        {
            Owner = owner;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            if (current != null)
            {
                Headline.Text = "切换账户";
                LogoutButton.Visibility = Visibility.Visible;
            }
        }
        UpdateRegistrationUi();
        if (service.Offline) ToggleRegistration.Visibility = Visibility.Collapsed;
        var area = SystemParameters.WorkArea;
        if (owner != null || area.Width < Width || area.Height < Height)
        {
            BrandPanel.Visibility = Visibility.Collapsed;
            Width = Math.Min(420, area.Width);
            Height = Math.Min(Height, area.Height);
        }
        Loaded += async (_, _) =>
        {
            if (AccountBox.Text.Length == 0) AccountBox.Focus();
            else Password.Focus();
            if (Owner == null) await StartServiceAsync();
        };
    }

    private async Task StartServiceAsync()
    {
        Error.Text = "";
        LoginButton.IsEnabled = false;
        LoginButton.Content = "正在连接本地服务…";
        try
        {
            var auth = await service.StartAsync(lifetime);
            if (auth.LoadError) throw new ServiceError("账户数据不可用，请检查本地账户数据库。");
            retryStartup = false;
            ToggleRegistration.IsEnabled = true;
            LoginButton.Content = "登录";
        }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested) return;
            OfferRetry(ex is ServiceError ? ex.Message : "本地服务启动失败，请检查依赖后重试。");
        }
        LoginButton.IsEnabled = true;
    }

    private void OfferRetry(string message)
    {
        service.Stop();
        Password.Clear();
        Error.Text = message;
        retryStartup = true;
        ToggleRegistration.IsEnabled = false;
        LoginButton.Content = "重新连接";
    }

    private void ToggleRegistrationClick(object sender, RoutedEventArgs e)
    {
        if (!LoginButton.IsEnabled || retryStartup) return;
        if (!registering) loginName = AccountBox.Text;
        Password.Clear();
        ConfirmPassword.Clear();
        EmailBox.Clear();
        RegistrationKeyBox.Clear();
        registering = !registering;
        AccountBox.Text = registering ? "" : loginName;
        Error.Text = "";
        RegistrationSuccess.Text = "";
        UpdateRegistrationUi();
        if (AccountBox.Text.Length == 0) AccountBox.Focus(); else Password.Focus();
    }

    private void UpdateRegistrationUi()
    {
        EmailPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        KeyPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        Headline.Text = registering ? "注册学生账户" : (Owner == null ? "账户登录" : "切换账户");
        Hint.Text = registering ? "账户仅保存在本机，注册后用用户名登录。"
            : "自动检测服务连接；服务未响应时切换离线模式。";
        AccountLabel.Text = registering ? "用户名" : "账户名";
        LoginButton.Content = registering ? "注册" : (retryStartup ? "重新连接" : "登录");
        ToggleRegistration.Content = registering ? "已有账户？返回登录" : "还没有账户？注册学生账户";
        var area = SystemParameters.WorkArea;
        var height = Math.Min(registering ? 690 : 468, area.Height);
        if (IsLoaded) Top = Math.Clamp(Top + (Height - height) / 2, area.Top, area.Bottom - height);
        Height = height;
        ContentScrollViewer.ScrollToTop();
    }

    private void OpenKeyConsole(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://platform.deepseek.com/") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Error.Text = "无法打开浏览器，请手动访问 platform.deepseek.com 获取密钥。";
        }
    }

    private static bool ValidUsername(string value) => UsernamePattern.IsMatch(value);
    private static bool ValidPassword(SecureString value)
    {
        if (value.Length is < 1 or > 128) return false;
        var ptr = Marshal.SecureStringToBSTR(value);
        try
        {
            for (var i = 0; i < value.Length; i++)
                if (!char.IsWhiteSpace((char)Marshal.ReadInt16(ptr, i * 2))) return true;
            return false;
        }
        finally { Marshal.ZeroFreeBSTR(ptr); }
    }
    private static bool LooksLikeEmail(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 254) return false;
        try { return new MailAddress(value).Address == value && value.Contains('@'); }
        catch (FormatException) { return false; }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!IsEnabled) e.Cancel = true;
        else { Password.Clear(); ConfirmPassword.Clear(); RegistrationKeyBox.Clear(); }
        base.OnClosing(e);
    }

    private void Logout(object sender, RoutedEventArgs e)
    {
        LogoutRequested = true;
        DialogResult = false;
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (retryStartup)
        {
            await StartServiceAsync();
            return;
        }
        Error.Text = "";
        RegistrationSuccess.Text = "";
        var username = AccountBox.Text.Trim();
        if (username.Length == 0) { Error.Text = "请输入账户名。"; AccountBox.Focus(); return; }
        if (!ValidUsername(username)) { Error.Text = registering ? "账户名需为 1–32 位字母、汉字、数字、下划线或短横线。" : "请输入有效账户名。"; AccountBox.Focus(); return; }
        if (registering && !LooksLikeEmail(EmailBox.Text.Trim())) { Error.Text = "请输入有效邮箱。"; EmailBox.Focus(); return; }
        using var password = Password.SecurePassword;
        if (password.Length == 0) { Error.Text = "请输入密码。"; Password.Focus(); return; }
        if (registering)
        {
            using var confirm = ConfirmPassword.SecurePassword;
            if (!ValidPassword(password)) { Error.Text = "密码长度需为 1–128 位且不能全为空白。"; Password.Focus(); return; }
            if (confirm.Length == 0) { Error.Text = "请再次输入密码。"; ConfirmPassword.Focus(); return; }
            if (!Backend.PasswordsMatch(password, confirm)) { Error.Text = "两次输入的密码不一致。"; ConfirmPassword.Focus(); return; }
            Password.Clear();
            ConfirmPassword.Clear();
            IsEnabled = false;
            LoginButton.Content = "正在注册…";
            try
            {
                using var key = RegistrationKeyBox.Value;
                await service.Register(username, EmailBox.Text.Trim(), password, key.Length > 0 ? key : null, lifetime);
                registering = false;
                EmailBox.Clear();
                RegistrationKeyBox.Clear();
                AccountBox.Text = username;
                UpdateRegistrationUi();
                RegistrationSuccess.Text = "注册成功，请输入密码登录。";
                Password.Focus();
            }
            catch (Exception ex) { Error.Text = ex is ServiceError ? ex.Message : "注册失败，请稍后重试。"; }
            finally
            {
                IsEnabled = true;
                if (registering) LoginButton.Content = "注册";
                Password.Focus();
            }
            return;
        }
        Password.Clear();
        IsEnabled = false;
        LoginButton.Content = "正在登录…";
        try
        {
            await service.LoginAuto(username, password, lifetime);
            if (Owner == null) SignedInStatus = await service.Status(lifetime);
        }
        catch (Exception ex)
        {
            if (Owner == null && (ex is not ServiceError || service.Username != null))
                OfferRetry("无法确认登录结果，请重新连接本地服务。");
            else
                Error.Text = ex is ServiceError ? ex.Message : "无法确认登录结果，请检查本地服务。";
            return;
        }
        finally
        {
            IsEnabled = true;
            if (!retryStartup) LoginButton.Content = "登录";
            if (Error.Text.Length > 0) Password.Focus();
        }
        DialogResult = true;
    }
}
