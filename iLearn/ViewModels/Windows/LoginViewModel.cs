using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Security;
using iLearn.Services;
using iLearn.Views.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace iLearn.ViewModels.Windows;

public enum LoginStep
{
    Password,
    WechatVerify
}

public sealed partial class LoginViewModel : ObservableObject, IDisposable
{
    private readonly ILearnApiService _learnApiService;
    private readonly INotificationService _notifications;
    private readonly ISecretStore _secretStore;
    private readonly AppConfig _appConfig;
    private readonly IServiceProvider _services;
    private readonly IPlatformLauncher _launcher;
    private readonly TimeProvider _clock;
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private long? _wechatSentAt;

    [ObservableProperty]
    private string _userName = string.Empty;

    [ObservableProperty]
    private string _userPassword = string.Empty;

    [ObservableProperty]
    private bool _isRememberMeEnabled;

    [ObservableProperty]
    private bool _isAutoLoginEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerificationIdle))]
    private bool _isAuthenticationInProgress;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerificationIdle))]
    private LoginStep _currentStep = LoginStep.Password;

    [ObservableProperty]
    private Bitmap? _captchaImage;

    [ObservableProperty]
    private string _imageCaptchaCode = string.Empty;

    [ObservableProperty]
    private string _wechatCode = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerificationIdle))]
    private bool _isSendingWechatCode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerificationIdle))]
    private bool _isRefreshingCaptcha;

    [ObservableProperty]
    private string _sendWechatButtonText = "发送验证码";

    [ObservableProperty]
    private bool _canSendWechatCode = true;

    public LoginViewModel(
        ILearnApiService learnApiService,
        INotificationService notifications,
        ISecretStore secretStore,
        AppConfig appConfig,
        IServiceProvider services,
        IPlatformLauncher launcher,
        TimeProvider? clock = null)
    {
        _learnApiService = learnApiService;
        _notifications = notifications;
        _secretStore = secretStore;
        _appConfig = appConfig;
        _services = services;
        _launcher = launcher;
        _clock = clock ?? TimeProvider.System;
        _countdownTimer.Tick += (_, _) => UpdateCountdown();

        IsAutoLoginEnabled = _appConfig.IsAutoLoginEnabled;
        IsRememberMeEnabled = _appConfig.IsRememberMeEnabled;

        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(UserName) or nameof(UserPassword) or nameof(IsAuthenticationInProgress) or nameof(CurrentStep))
            {
                LoginCommand.NotifyCanExecuteChanged();
                SubmitCommand.NotifyCanExecuteChanged();
            }
            if (e.PropertyName == nameof(IsVerificationIdle))
            {
                RefreshCasCaptchaCommand.NotifyCanExecuteChanged();
                BackToPasswordCommand.NotifyCanExecuteChanged();
            }
            if (e.PropertyName is nameof(ImageCaptchaCode) or nameof(WechatCode) or nameof(IsVerificationIdle))
            {
                VerifyWechatCommand.NotifyCanExecuteChanged();
                SubmitCommand.NotifyCanExecuteChanged();
            }
            if (e.PropertyName is nameof(ImageCaptchaCode) or nameof(IsVerificationIdle) or nameof(CanSendWechatCode))
                SendWechatCodeCommand.NotifyCanExecuteChanged();
        };

        _ = InitializeAsync();
    }

    public bool IsWechatVerifyStep => CurrentStep == LoginStep.WechatVerify;

    public bool IsPasswordStep => CurrentStep == LoginStep.Password;

    public bool IsVerificationIdle => IsWechatVerifyStep && !IsAuthenticationInProgress
        && !IsSendingWechatCode && !IsRefreshingCaptcha;

    public string SubmitButtonText => CurrentStep == LoginStep.WechatVerify
        ? "提交微信验证码"
        : "验证并登录";

    partial void OnCurrentStepChanged(LoginStep value)
    {
        UpdateCountdown();
        OnPropertyChanged(nameof(IsWechatVerifyStep));
        OnPropertyChanged(nameof(IsPasswordStep));
        OnPropertyChanged(nameof(SubmitButtonText));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        if (CurrentStep == LoginStep.WechatVerify)
        {
            await VerifyWechatAsync();
            return;
        }

        await LoginAsync();
    }

    private bool CanSubmit()
    {
        return CurrentStep == LoginStep.WechatVerify
            ? CanVerifyWechat()
            : CanLogin();
    }

    [RelayCommand(CanExecute = nameof(CanLogin))]
    private async Task LoginAsync()
    {
        if (IsAuthenticationInProgress)
            return;

        IsAuthenticationInProgress = true;
        StatusText = "正在连接统一认证服务...";
        ShowMessage("正在登录", "正在连接统一认证服务", AppNotificationKind.Info);

        try
        {
            var result = await _learnApiService.LoginStep1Async(UserName, UserPassword);
            switch (result)
            {
                case LoginStepResult.Success:
                    await OnLoginSuccessAsync();
                    break;
                case LoginStepResult.NeedWechatCode:
                    CurrentStep = LoginStep.WechatVerify;
                    await LoadCaptchaAsync();
                    break;
                case LoginStepResult.WrongPassword:
                    ShowMessage("用户名或密码错误", "请检查后重新输入", AppNotificationKind.Error);
                    StatusText = "用户名或密码错误";
                    break;
                default:
                    ShowMessage("登录失败", "请检查网络或稍后重试", AppNotificationKind.Error);
                    StatusText = "登录失败，请稍后重试";
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowLoginError(ex);
        }
        finally
        {
            IsAuthenticationInProgress = false;
        }
    }

    private bool CanLogin()
    {
        return CurrentStep == LoginStep.Password
            && !IsAuthenticationInProgress
            && !string.IsNullOrWhiteSpace(UserName)
            && !string.IsNullOrWhiteSpace(UserPassword);
    }

    [RelayCommand(CanExecute = nameof(IsVerificationIdle))]
    private Task RefreshCasCaptchaAsync() => IsVerificationIdle ? LoadCaptchaAsync() : Task.CompletedTask;

    private async Task LoadCaptchaAsync(string? message = null)
    {
        IsRefreshingCaptcha = true;
        ImageCaptchaCode = string.Empty;
        var previous = CaptchaImage;
        CaptchaImage = null;
        previous?.Dispose();
        StatusText = "正在加载图形验证码…";
        try
        {
            var bytes = await _learnApiService.GetCasCaptchaBytesAsync();
            await using var stream = new MemoryStream(bytes);
            CaptchaImage = new Bitmap(stream);
            StatusText = message ?? "请输入图形验证码";
        }
        catch
        {
            ShowMessage("验证码加载失败", "请检查网络后重试", AppNotificationKind.Warning);
            StatusText = "图形验证码加载失败，请点击刷新";
        }
        finally
        {
            IsRefreshingCaptcha = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanSendWechat))]
    private async Task SendWechatCodeAsync()
    {
        if (!CanSendWechat())
            return;

        IsSendingWechatCode = true;
        StatusText = "正在发送微信验证码...";

        try
        {
            var result = await _learnApiService.RequestWechatCodeAsync(ImageCaptchaCode);
            switch (result)
            {
                case ILearnApiService.WechatCodeRequestResult.Success:
                    _wechatSentAt = _clock.GetTimestamp();
                    UpdateCountdown();
                    WechatCode = string.Empty;
                    ShowMessage("微信验证码已发送", "请在智慧吉大小程序中查收", AppNotificationKind.Success);
                    StatusText = "微信验证码已发送";
                    break;
                case ILearnApiService.WechatCodeRequestResult.CaptchaError:
                    ShowMessage("图形验证码错误", "请刷新后重新输入", AppNotificationKind.Warning);
                    await LoadCaptchaAsync("图形验证码错误，请按新图片重新输入");
                    break;
                case ILearnApiService.WechatCodeRequestResult.TooFrequent:
                    ShowMessage("发送过于频繁", "请稍后再试", AppNotificationKind.Warning);
                    StatusText = "发送过于频繁，请稍后再试";
                    break;
                case ILearnApiService.WechatCodeRequestResult.SessionExpired:
                    ShowMessage("认证会话已过期", "请返回账号密码步骤重新登录", AppNotificationKind.Error);
                    StatusText = "认证已过期，请返回账号密码登录";
                    break;
                default:
                    ShowMessage("发送失败", "请稍后重试", AppNotificationKind.Error);
                    StatusText = "发送失败";
                    break;
            }
        }
        catch
        {
            ShowMessage("网络请求失败", "请检查网络连接后重试", AppNotificationKind.Error);
            await LoadCaptchaAsync("发送失败，请检查网络并输入新图形验证码");
        }
        finally
        {
            IsSendingWechatCode = false;
        }
    }

    private bool CanSendWechat()
    {
        return IsVerificationIdle && CanSendWechatCode
            && !string.IsNullOrWhiteSpace(ImageCaptchaCode);
    }

    [RelayCommand(CanExecute = nameof(CanVerifyWechat))]
    private async Task VerifyWechatAsync()
    {
        if (!CanVerifyWechat())
            return;

        IsAuthenticationInProgress = true;
        StatusText = "正在验证微信验证码...";

        try
        {
            var result = await _learnApiService.LoginStep2Async(ImageCaptchaCode, WechatCode);
            if (result == LoginStepResult.Success)
            {
                await OnLoginSuccessAsync();
            }
            else if (result == LoginStepResult.WrongPassword)
            {
                ShowMessage("验证码错误", "请重新输入微信验证码", AppNotificationKind.Warning);
                WechatCode = string.Empty;
                await LoadCaptchaAsync("验证失败，请重新输入图形和微信验证码");
            }
            else
            {
                ResetVerification();
                StatusText = "未能完成登录，请重新登录。";
            }
        }
        catch (Exception ex)
        {
            // The one-time form may already have been accepted before a later request failed.
            ResetVerification();
            ShowLoginError(ex);
        }
        finally
        {
            IsAuthenticationInProgress = false;
        }
    }

    private bool CanVerifyWechat()
    {
        return IsVerificationIdle
            && !string.IsNullOrWhiteSpace(ImageCaptchaCode)
            && !string.IsNullOrWhiteSpace(WechatCode);
    }

    [RelayCommand(CanExecute = nameof(IsVerificationIdle))]
    private void BackToPassword()
    {
        if (IsVerificationIdle)
            ResetVerification();
    }

    private void ResetVerification()
    {
        CurrentStep = LoginStep.Password;
        ImageCaptchaCode = string.Empty;
        WechatCode = string.Empty;
        StatusText = string.Empty;
    }

    [RelayCommand]
    private void SaveLoginOptions()
    {
        _appConfig.IsRememberMeEnabled = IsRememberMeEnabled;
        _appConfig.IsAutoLoginEnabled = IsAutoLoginEnabled;
        try
        {
            _appConfig.Save();
        }
        catch (Exception ex)
        {
            ShowMessage("Saving login options failed", ex.Message, AppNotificationKind.Error);
        }
    }

    [RelayCommand]
    private async Task OpenOfficialSiteAsync()
    {
        await _launcher.OpenUrlAsync("https://ilearntec.jlu.edu.cn/");
    }

    private async Task InitializeAsync()
    {
        try
        {
            await LoadSavedCredentialsAsync();
        }
        catch (Exception ex)
        {
            ShowLoginError(ex);
        }
    }

    private async Task LoadSavedCredentialsAsync()
    {
        IsRememberMeEnabled = _appConfig.IsRememberMeEnabled;
        IsAutoLoginEnabled = _appConfig.IsAutoLoginEnabled;

        if (IsAutoLoginEnabled)
        {
            try
            {
                var serializedCookies = await _secretStore.ReadSecretAsync("session-cookies");
                if (!string.IsNullOrWhiteSpace(serializedCookies)
                    && await _learnApiService.TryRestoreSessionAsync(serializedCookies))
                {
                    // The first course request may have refreshed the session cookies.
                    await SaveSessionAsync();
                    StatusText = "已恢复登录会话";
                    OpenMainWindow();
                    return;
                }

                if (!string.IsNullOrWhiteSpace(serializedCookies))
                    await _secretStore.DeleteSecretAsync("session-cookies");
            }
            catch (Exception ex)
            {
                ShowLoginError(ex);
                return;
            }
        }

        if (_appConfig.UserName is null || !_appConfig.IsRememberMeEnabled)
            return;

        UserName = _appConfig.UserName;
        UserPassword = await _secretStore.ReadSecretAsync("login-password") ?? string.Empty;

        if (_appConfig.IsAutoLoginEnabled && CanLogin())
            await LoginAsync();
    }

    private async Task OnLoginSuccessAsync()
    {
        if (IsRememberMeEnabled)
        {
            _appConfig.UserName = UserName;
            await _secretStore.SaveSecretAsync("login-password", UserPassword);
        }
        else
        {
            _appConfig.UserName = null;
            await _secretStore.DeleteSecretAsync("login-password");
        }

        await SaveSessionAsync();

        _appConfig.IsRememberMeEnabled = IsRememberMeEnabled;
        _appConfig.IsAutoLoginEnabled = IsAutoLoginEnabled;
        _appConfig.Save();

        ShowMessage("登录成功", "正在打开主界面", AppNotificationKind.Success);

        OpenMainWindow();
        _countdownTimer.Stop();
    }

    private async Task SaveSessionAsync()
    {
        try
        {
            var sessionCookies = IsAutoLoginEnabled ? _learnApiService.ExportSession() : null;
            if (string.IsNullOrWhiteSpace(sessionCookies))
                await _secretStore.DeleteSecretAsync("session-cookies");
            else
                await _secretStore.SaveSecretAsync("session-cookies", sessionCookies);
        }
        catch (Exception ex)
        {
            ShowMessage("会话保存失败", $"本次登录成功，但下次启动可能需要重新验证：{ex.Message}", AppNotificationKind.Warning);
        }
    }

    private void OpenMainWindow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var oldWindow = desktop.MainWindow;
            var mainWindow = _services.GetRequiredService<MainWindow>();
            desktop.MainWindow = mainWindow;
            mainWindow.Show();
            oldWindow?.Close();
        }
    }

    private void UpdateCountdown()
    {
        // The timer only repaints the label. Navigation and delayed ticks must not extend the cooldown.
        var remaining = _wechatSentAt is long sentAt
            ? ILearnApiService.WechatResendInterval - _clock.GetElapsedTime(sentAt)
            : TimeSpan.Zero;
        if (remaining <= TimeSpan.Zero)
        {
            _countdownTimer.Stop();
            _wechatSentAt = null;
            SendWechatButtonText = "发送验证码";
            CanSendWechatCode = true;
            return;
        }

        CanSendWechatCode = false;
        SendWechatButtonText = $"重新发送 ({Math.Ceiling(remaining.TotalSeconds)}s)";
        _countdownTimer.IsEnabled = IsWechatVerifyStep;
    }

    private void ShowLoginError(Exception ex)
    {
        var message = ex is TaskCanceledException
            ? "请求超时，请检查网络连接或稍后重试"
            : ex.Message;

        ShowMessage("登录失败", message, AppNotificationKind.Error);
        StatusText = message;
    }

    private void ShowMessage(string title, string message, AppNotificationKind kind)
    {
        _notifications.Show(title, message, kind);
    }

    public void Dispose()
    {
        _countdownTimer.Stop();
        CaptchaImage?.Dispose();
    }
}
