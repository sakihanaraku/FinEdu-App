using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FinEduApp;

/// <summary>Account sign-in and account switching.</summary>
public partial class LoginWindow : Window
{
    private readonly Backend service;
    private readonly CancellationToken lifetime;
    private readonly LoginSettings loginSettings;
    private readonly LoginHistory loginHistory;
    private bool retryStartup;
    private bool registering;
    private bool autoLoginPending;
    private bool updatingAccount;
    private bool selectingHistoryAccount;
    private string loginName = "";
    internal Status? SignedInStatus { get; private set; }
    private static readonly Regex UsernamePattern = new("^[\\p{L}\\p{N}_-]{1,32}$", RegexOptions.CultureInvariant);
    internal bool LogoutRequested { get; private set; }

    // ---- Motion: only opacity and translate transforms move, so no frame triggers layout. -----
    private const double NudgeDistance = 3, CopyDip = .74;
    private readonly TranslateTransform formOffset = new();
    private readonly TranslateTransform errorOffset = new();
    private readonly BrandAmbient ambient;
    private bool entrancePlayed;
    private int nudgeVersion, copyVersion;

    internal LoginWindow(Backend service, CancellationToken lifetime, MainWindow? owner = null, string? current = null)
    {
        InitializeComponent();
        Error.RenderTransform = errorOffset;
        FormPanel.RenderTransform = formOffset;
        Motion.OnShow(EmailPanel, ConfirmPasswordPanel, KeyPanel);
        ambient = new BrandAmbient(AmbientLayer,
            new FrameworkElement[] { StarMain, StarLeft, StarRight },
            new FrameworkElement[] { RingOuter, RingInner },
            BookArt);
        // Registration mode makes the panel taller; the glyph origins follow it.
        BrandPanel.SizeChanged += (_, _) => ambient.Relayout();
        Motion.AnimationSettingChanged += OnMotionSettingChanged;
        // The existing busy copy on the primary button is the only status indicator here. Settle
        // it when it changes; the button's own disabled surface is eased by the shared Motion hook.
        var loginCopy = DependencyPropertyDescriptor.FromProperty(ContentControl.ContentProperty, typeof(ContentControl));
        void OnLoginCopyChanged(object? sender, EventArgs e) => SettleLoginCopy();
        loginCopy.AddValueChanged(LoginButton, OnLoginCopyChanged);
        Closed += (_, _) =>
        {
            Motion.AnimationSettingChanged -= OnMotionSettingChanged;
            loginCopy.RemoveValueChanged(LoginButton, OnLoginCopyChanged);
            StopMotion();
        };
        Loaded += (_, _) =>
        {
            ambient.Sync();
            // Once per window instance: re-activating the dialog never replays the entrance.
            if (entrancePlayed) return;
            entrancePlayed = true;
            PlayEntrance();
        };
        this.service = service;
        this.lifetime = lifetime;
        loginSettings = LoginSettings.Load();
        loginHistory = LoginHistory.Load();
        AccountBox.Text = current ?? "";
        if (owner == null && loginSettings.HasSavedLogin)
        {
            using var savedPassword = loginSettings.ReadPassword();
            if (savedPassword is { Length: > 0 })
            {
                AccountBox.Text = loginSettings.Username;
                Password.Password = ToPlainText(savedPassword);
                RememberCheck.IsChecked = true;
                AutoLoginCheck.IsChecked = loginSettings.AutoLogin;
                autoLoginPending = loginSettings.AutoLogin;
            }
            else
            {
                try { loginSettings.Clear(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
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

    /// <summary>
    /// Stagger three logical layers: brand, then form fields, then footer actions. The last layer
    /// ends at 112 + 205 = 317 ms. Only opacity and small vertical offsets move, never layout.
    /// Motion.Enter starts from the on-screen value, so a repeat call resumes without jumping.
    /// </summary>
    private void PlayEntrance()
    {
        // Brand layer.
        Motion.Enter(Brand, 9, Motion.Page);
        Motion.Enter(Description, 7, Motion.Page, 28);
        // Form layer: heading, hint, then each sign-in field in turn.
        Motion.Enter(Headline, 8, 220, 52);
        Motion.Enter(Hint, 6, 220, 64);
        Motion.Enter(AccountLabel, 5, 210, 76);
        Motion.Enter(AccountField, 6, 210, 88);
        Motion.Enter(PasswordLabel, 5, 205, 100);
        Motion.Enter(PasswordField, 6, 205, 112);
        Motion.Enter(LoginOptionsPanel, 6, 205, 112);
        // Footer layer: actions rise, registration link fades in last (ends at 317 ms).
        Motion.Enter(Actions, 7, 215, 100);
        Motion.Enter(ToggleRegistration, 0, 205, 112);
    }

    private void OnMotionSettingChanged(object? sender, EventArgs e)
    {
        if (!Motion.Enabled) StopMotion();
        else ambient.Sync();
    }

    /// <summary>Detach every local clock and put the dialog back in its resting visual state.</summary>
    private void StopMotion()
    {
        foreach (var element in new FrameworkElement[]
                 {
                     Brand, Description, Headline, Hint, AccountLabel, AccountField, PasswordLabel, PasswordField,
                     LoginOptionsPanel, Actions, ToggleRegistration, EmailPanel, ConfirmPasswordPanel, KeyPanel, Error,
                     RegistrationSuccess, LoginButton
                 })
            Settle(element);
        StopNudge();
        ambient.Stop();
        copyVersion++;
        LoginButton.BeginAnimation(UIElement.OpacityProperty, null);
        LoginButton.Opacity = 1;
    }

    private static void Settle(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TranslateTransform { IsFrozen: false } offset)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
        }
    }

    /// <summary>
    /// Show a failure. Every caller is a submit or a service/operation failure, never a field's
    /// text change, so typing cannot replay the feedback. A fresh message is revealed from empty
    /// and the form receives a short damped nudge; when motion is off both simply snap in.
    /// </summary>
    private void SetError(string message)
    {
        if (message.Length == 0) { ClearError(); return; }
        var fresh = Error.Text.Length == 0;
        Error.Text = message;
        if (!Motion.Enabled || !IsLoaded)
        {
            StopErrorReveal();
            StopNudge();
            return;
        }
        if (fresh) Motion.Enter(Error, 4, Motion.Reveal);
        NudgeForm();
    }

    /// <summary>
    /// Clear the message and stop its reveal. A running nudge is left to finish its 260 ms tail so
    /// a quick re-submit continues the motion from wherever the form is, and no new shake starts.
    /// </summary>
    private void ClearError()
    {
        Error.Text = "";
        StopErrorReveal();
    }

    private void ClearRegistrationSuccess()
    {
        RegistrationSuccess.BeginAnimation(UIElement.OpacityProperty, null);
        RegistrationSuccess.Opacity = 1;
        if (RegistrationSuccess.RenderTransform is TranslateTransform { IsFrozen: false } offset)
        {
            offset.BeginAnimation(TranslateTransform.YProperty, null);
            offset.Y = 0;
        }
        RegistrationSuccess.Text = "";
    }

    private void ShowRegistrationSuccess(string message)
    {
        RegistrationSuccess.Text = message;
        if (Motion.Enabled && IsLoaded) Motion.Enter(RegistrationSuccess, 3, Motion.Reveal);
    }

    private void StopErrorReveal()
    {
        Error.BeginAnimation(UIElement.OpacityProperty, null);
        Error.Opacity = 1;
        errorOffset.BeginAnimation(TranslateTransform.YProperty, null);
        errorOffset.Y = 0;
    }

    private void StopNudge()
    {
        nudgeVersion++;
        formOffset.BeginAnimation(TranslateTransform.XProperty, null);
        formOffset.X = 0;
    }

    /// <summary>A damped horizontal nudge (3 DIP, 260 ms) of the form only; the brand stays still.</summary>
    private void NudgeForm()
    {
        if (!Motion.Enabled || !IsLoaded) return;
        var version = ++nudgeVersion;
        // Re-entrant: the first frame is wherever the form is now, so a failure arriving mid-nudge
        // continues from the current offset instead of jumping back to the origin.
        var from = formOffset.X;
        var nudge = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            FillBehavior = FillBehavior.Stop
        };
        nudge.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        nudge.KeyFrames.Add(NudgeFrame(-NudgeDistance, 60, EasingMode.EaseInOut));
        nudge.KeyFrames.Add(NudgeFrame(NudgeDistance * .68, 120, EasingMode.EaseInOut));
        nudge.KeyFrames.Add(NudgeFrame(-NudgeDistance * .36, 180, EasingMode.EaseInOut));
        nudge.KeyFrames.Add(NudgeFrame(NudgeDistance * .14, 225, EasingMode.EaseInOut));
        nudge.KeyFrames.Add(NudgeFrame(0, 260, EasingMode.EaseOut));
        nudge.Completed += (_, _) =>
        {
            if (version != nudgeVersion) return;
            formOffset.BeginAnimation(TranslateTransform.XProperty, null);
            formOffset.X = 0;
        };
        formOffset.BeginAnimation(TranslateTransform.XProperty, nudge);
    }

    private static EasingDoubleKeyFrame NudgeFrame(double value, int ms, EasingMode mode) =>
        new(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)))
        {
            EasingFunction = new CubicEase { EasingMode = mode }
        };

    /// <summary>
    /// The primary button's disabled surface (shared Motion hook) plus its existing busy copy are
    /// the whole loading language of this dialog: no percentages, spinners or timers. When the
    /// copy changes, acknowledge it with a short, shallow dip that starts from the current opacity
    /// and eases back to rest, so entering and leaving a busy state never hard-cuts the label.
    /// </summary>
    private void SettleLoginCopy()
    {
        if (LoginButton.Content is not string { Length: > 0 } || !IsLoaded) return;
        var version = ++copyVersion;
        if (!Motion.Enabled)
        {
            LoginButton.BeginAnimation(UIElement.OpacityProperty, null);
            LoginButton.Opacity = 1;
            return;
        }
        var from = LoginButton.Opacity;
        var dip = Math.Min(from, CopyDip);
        var settle = new DoubleAnimationUsingKeyFrames
        {
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            FillBehavior = FillBehavior.Stop
        };
        settle.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        settle.KeyFrames.Add(new EasingDoubleKeyFrame(dip, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });
        settle.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        settle.Completed += (_, _) =>
        {
            if (version != copyVersion) return;
            LoginButton.BeginAnimation(UIElement.OpacityProperty, null);
        };
        LoginButton.BeginAnimation(UIElement.OpacityProperty, settle);
    }

    private async Task StartServiceAsync()
    {
        ClearError();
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
            LoginButton.IsEnabled = true;
            return;
        }
        LoginButton.IsEnabled = true;
        if (Owner == null && autoLoginPending)
        {
            autoLoginPending = false;
            await TryAutoLoginAsync();
        }
    }

    private async Task TryAutoLoginAsync()
    {
        using var password = loginSettings.ReadPassword();
        if (loginSettings.Username.Length == 0 || password is not { Length: > 0 })
        {
            try { loginSettings.SetAutoLogin(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            AutoLoginCheck.IsChecked = false;
            SetError("无法读取已保存的登录信息，请重新输入密码。");
            Password.Focus();
            return;
        }
        IsEnabled = false;
        LoginButton.Content = "正在自动登录…";
        try
        {
            updatingAccount = true;
            try { AccountBox.Text = loginSettings.Username; }
            finally { updatingAccount = false; }
            await service.LoginAuto(loginSettings.Username, password, lifetime);
            RememberAccount(loginSettings.Username);
            if (Owner == null) SignedInStatus = await service.Status(lifetime);
            IsEnabled = true;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            if (lifetime.IsCancellationRequested) return;
            try { loginSettings.SetAutoLogin(false); }
            catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            AutoLoginCheck.IsChecked = false;
            if (Owner == null && (ex is not ServiceError || service.Username != null))
            {
                autoLoginPending = true;
                OfferRetry("无法确认登录结果，请重新连接本地服务。");
            }
            else
                SetError(ex is ServiceError ? ex.Message : "自动登录失败，请重新输入密码。");
        }
        finally
        {
            IsEnabled = true;
            if (!retryStartup) LoginButton.Content = "登录";
            LoginButton.IsEnabled = true;
            if (Error.Text.Length > 0) Password.Focus();
        }
    }

    private void LoginOptionChanged(object sender, RoutedEventArgs e)
    {
        if (AutoLoginCheck.IsChecked == true && RememberCheck.IsChecked != true)
            RememberCheck.IsChecked = true;
        AutoLoginCheck.IsEnabled = RememberCheck.IsChecked == true;
        if (RememberCheck.IsChecked != true) AutoLoginCheck.IsChecked = false;
    }

    private void RememberAccount(string username)
    {
        try { loginHistory.Add(username); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void AccountTextChanged(object sender, TextChangedEventArgs e)
    {
        if (updatingAccount || !IsLoaded || registering) return;
        if (Password.Password.Length > 0) Password.Clear();
        autoLoginPending = false;
        if (AutoLoginCheck.IsChecked == true) AutoLoginCheck.IsChecked = false;
        if (AccountBox.IsKeyboardFocusWithin) ShowAccountHistory(AccountBox.Text);
    }

    private void AccountBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && AccountHistoryPopup.IsOpen)
        {
            AccountHistoryPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && !registering && loginHistory.HasAccounts)
        {
            e.Handled = true;
            ShowAccountHistory(AccountBox.Text);
            if (AccountHistoryPopup.IsOpen) AccountHistoryList.Focus();
        }
    }

    private void ToggleAccountHistory(object sender, RoutedEventArgs e)
    {
        if (registering || !loginHistory.HasAccounts) return;
        if (AccountHistoryPopup.IsOpen)
        {
            AccountHistoryPopup.IsOpen = false;
            return;
        }
        ShowAccountHistory("");
        if (AccountHistoryPopup.IsOpen) AccountHistoryList.Focus();
    }

    private void ShowAccountHistory(string query)
    {
        if (registering || !loginHistory.HasAccounts)
        {
            AccountHistoryPopup.IsOpen = false;
            return;
        }
        query = query.Trim();
        var matches = loginHistory.Accounts
            .Where(name => query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
        {
            AccountHistoryPopup.IsOpen = false;
            return;
        }
        selectingHistoryAccount = true;
        try
        {
            AccountHistoryList.ItemsSource = matches;
            AccountHistoryList.SelectedItem = null;
        }
        finally
        {
            selectingHistoryAccount = false;
        }
        AccountHistoryPopup.PlacementTarget = AccountField;
        AccountHistoryPopup.Width = AccountField.ActualWidth;
        AccountHistoryPopup.IsOpen = true;
    }

    private void AccountHistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (selectingHistoryAccount || AccountHistoryList.SelectedItem is not string username) return;
        selectingHistoryAccount = true;
        try { AccountHistoryList.SelectedItem = null; }
        finally { selectingHistoryAccount = false; }
        AccountHistoryPopup.IsOpen = false;
        updatingAccount = true;
        try { AccountBox.Text = username; }
        finally { updatingAccount = false; }
        Password.Clear();
        autoLoginPending = false;
        if (AutoLoginCheck.IsChecked == true) AutoLoginCheck.IsChecked = false;
        ClearError();
        ClearRegistrationSuccess();
        Password.Focus();
    }

    private void AccountHistoryListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        AccountHistoryPopup.IsOpen = false;
        AccountBox.Focus();
        e.Handled = true;
    }

    private void OfferRetry(string message)
    {
        service.Stop();
        Password.Clear();
        SetError(message);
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
        AccountHistoryPopup.IsOpen = false;
        registering = !registering;
        updatingAccount = true;
        try { AccountBox.Text = registering ? "" : loginName; }
        finally { updatingAccount = false; }
        ClearError();
        ClearRegistrationSuccess();
        UpdateRegistrationUi();
        if (AccountBox.Text.Length == 0) AccountBox.Focus(); else Password.Focus();
    }

    private void UpdateRegistrationUi()
    {
        EmailPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        KeyPanel.Visibility = registering ? Visibility.Visible : Visibility.Collapsed;
        LoginOptionsPanel.Visibility = Owner == null && !registering ? Visibility.Visible : Visibility.Collapsed;
        AutoLoginCheck.IsEnabled = RememberCheck.IsChecked == true && LoginOptionsPanel.Visibility == Visibility.Visible;
        AccountHistoryButton.Visibility = !registering && loginHistory.HasAccounts ? Visibility.Visible : Visibility.Collapsed;
        if (registering) AccountHistoryPopup.IsOpen = false;
        Headline.Text = registering ? "注册学生账户" : (Owner == null ? "账户登录" : "切换账户");
        Hint.Text = registering ? "账户仅保存在本机，注册后用用户名登录。"
            : "自动检测服务连接；服务未响应时切换离线模式。";
        AccountLabel.Text = registering ? "用户名" : "账户名";
        LoginButton.Content = registering ? "注册" : (retryStartup ? "重新连接" : "登录");
        ToggleRegistration.Content = registering ? "已有账户？返回登录" : "还没有账户？注册学生账户";
        var area = SystemParameters.WorkArea;
        var loginHeight = Owner == null ? 528 : 468;
        var height = Math.Min(registering ? 690 : loginHeight, area.Height);
        if (IsLoaded) Top = Math.Clamp(Top + (Height - height) / 2, area.Top, area.Bottom - height);
        Height = height;
        ContentScrollViewer.ScrollToTop();
    }

    private void OpenKeyConsole(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://platform.deepseek.com/") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetError("无法打开浏览器，请手动访问 platform.deepseek.com 获取密钥。");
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
    private static string ToPlainText(SecureString value)
    {
        var ptr = Marshal.SecureStringToBSTR(value);
        try { return Marshal.PtrToStringUni(ptr) ?? ""; }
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

    private void SaveLoginChoice(string username, SecureString password)
    {
        if (Owner != null) return;
        try
        {
            if (RememberCheck.IsChecked == true)
                loginSettings.Save(username, password, AutoLoginCheck.IsChecked == true);
            else
                loginSettings.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            // A local save failure must not turn a successful sign-in into a failed one.
        }
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (retryStartup)
        {
            await StartServiceAsync();
            return;
        }
        ClearError();
        ClearRegistrationSuccess();
        var username = AccountBox.Text.Trim();
        if (username.Length == 0) { SetError("请输入账户名。"); AccountBox.Focus(); return; }
        if (!ValidUsername(username)) { SetError(registering ? "账户名需为 1–32 位字母、汉字、数字、下划线或短横线。" : "请输入有效账户名。"); AccountBox.Focus(); return; }
        if (registering && !LooksLikeEmail(EmailBox.Text.Trim())) { SetError("请输入有效邮箱。"); EmailBox.Focus(); return; }
        using var password = Password.SecurePassword;
        if (password.Length == 0) { SetError("请输入密码。"); Password.Focus(); return; }
        if (registering)
        {
            using var confirm = ConfirmPassword.SecurePassword;
            if (!ValidPassword(password)) { SetError("密码长度需为 1–128 位且不能全为空白。"); Password.Focus(); return; }
            if (confirm.Length == 0) { SetError("请再次输入密码。"); ConfirmPassword.Focus(); return; }
            if (!Backend.PasswordsMatch(password, confirm)) { SetError("两次输入的密码不一致。"); ConfirmPassword.Focus(); return; }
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
                updatingAccount = true;
                try { AccountBox.Text = username; }
                finally { updatingAccount = false; }
                UpdateRegistrationUi();
                ShowRegistrationSuccess("注册成功，请输入密码登录。");
                Password.Focus();
            }
            catch (Exception ex) { SetError(ex is ServiceError ? ex.Message : "注册失败，请稍后重试。"); }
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
                SetError(ex is ServiceError ? ex.Message : "无法确认登录结果，请检查本地服务。");
            return;
        }
        finally
        {
            IsEnabled = true;
            if (!retryStartup) LoginButton.Content = "登录";
            if (Error.Text.Length > 0) Password.Focus();
        }
        RememberAccount(username);
        SaveLoginChoice(username, password);
        DialogResult = true;
    }
}
