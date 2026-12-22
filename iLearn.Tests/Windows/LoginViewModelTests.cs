using iLearn.Models;
using iLearn.Notifications;
using iLearn.Platform;
using iLearn.Security;
using iLearn.Services;
using iLearn.ViewModels.Windows;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace iLearn.Tests.Windows;

public sealed class LoginViewModelTests
{
    [Fact]
    public async Task SubmitCommand_UsesPasswordLogin_WhenOnPasswordStep()
    {
        var api = new FakeILearnApiService { Step1Result = LoginStepResult.WrongPassword };
        var viewModel = CreateViewModel(api);
        viewModel.UserName = "student";
        viewModel.UserPassword = "password";

        await viewModel.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(1, api.Step1Calls);
        Assert.Equal(0, api.Step2Calls);
        Assert.Equal(LoginStep.Password, viewModel.CurrentStep);
        Assert.Equal("验证并登录", viewModel.SubmitButtonText);
        Assert.True(viewModel.IsPasswordStep);
    }

    [Fact]
    public async Task SubmitCommand_UsesWechatVerification_WhenOnWechatStep()
    {
        var api = new FakeILearnApiService
        {
            Step1Result = LoginStepResult.NeedWechatCode,
            Step2Result = LoginStepResult.WrongPassword
        };
        var viewModel = CreateViewModel(api);
        viewModel.UserName = "student";
        viewModel.UserPassword = "password";

        await viewModel.SubmitCommand.ExecuteAsync(null);
        viewModel.ImageCaptchaCode = "abcd";
        viewModel.WechatCode = "123456";
        await viewModel.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(1, api.Step1Calls);
        Assert.Equal(1, api.Step2Calls);
        Assert.Equal("提交微信验证码", viewModel.SubmitButtonText);
    }

    [Fact]
    public async Task FailedHandoff_ClearsOneTimeCodesAndKeepsStageVisibleWithoutResubmitting()
    {
        const string error = "教务系统跳转被拒绝（403），请稍后重新登录。";
        var api = new FakeILearnApiService
        {
            Step1Result = LoginStepResult.NeedWechatCode,
            Step2Error = new HttpRequestException(error, null, System.Net.HttpStatusCode.Forbidden)
        };
        using var vm = CreateViewModel(api);
        vm.UserName = "student";
        vm.UserPassword = "example";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.ImageCaptchaCode = "image";
        vm.WechatCode = "wechat";
        await vm.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(error, vm.StatusText);
        Assert.True(vm.IsPasswordStep);
        Assert.Empty(vm.ImageCaptchaCode);
        Assert.Empty(vm.WechatCode);
        Assert.False(vm.VerifyWechatCommand.CanExecute(null));
        Assert.True(vm.SubmitCommand.CanExecute(null));
        Assert.Equal(1, api.Step1Calls);
        Assert.Equal(1, api.Step2Calls);
        Assert.Equal(0, api.SendCalls);
    }

    [Fact]
    public async Task SubmitButtonText_Changes_WhenWechatVerificationIsRequired()
    {
        var api = new FakeILearnApiService { Step1Result = LoginStepResult.NeedWechatCode };
        var viewModel = CreateViewModel(api);
        viewModel.UserName = "student";
        viewModel.UserPassword = "password";

        await viewModel.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(LoginStep.WechatVerify, viewModel.CurrentStep);
        Assert.Equal("提交微信验证码", viewModel.SubmitButtonText);
        Assert.True(viewModel.IsWechatVerifyStep);
        Assert.False(viewModel.IsPasswordStep);
    }

    [Fact]
    public async Task Resend_AfterReturningToLogin_UsesElapsedTimeAndRequiresNewCaptcha()
    {
        var clock = new ManualClock();
        var api = new FakeILearnApiService { Step1Result = LoginStepResult.NeedWechatCode };
        using var vm = CreateViewModel(api, clock: clock);
        vm.UserName = "student";
        vm.UserPassword = "password";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.ImageCaptchaCode = "first";
        await vm.SendWechatCodeCommand.ExecuteAsync(null);
        Assert.Equal("重新发送 (120s)", vm.SendWechatButtonText);

        clock.Advance(TimeSpan.FromSeconds(25));
        vm.BackToPasswordCommand.Execute(null);
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("重新发送 (95s)", vm.SendWechatButtonText);
        vm.ImageCaptchaCode = "second";
        Assert.False(vm.SendWechatCodeCommand.CanExecute(null));
        await vm.SendWechatCodeCommand.ExecuteAsync(null);
        Assert.Equal(1, api.SendCalls);

        vm.BackToPasswordCommand.Execute(null);
        clock.Advance(TimeSpan.FromMilliseconds(94_999));
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("重新发送 (1s)", vm.SendWechatButtonText);
        vm.BackToPasswordCommand.Execute(null);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("发送验证码", vm.SendWechatButtonText);
        Assert.True(vm.CanSendWechatCode);
        Assert.False(vm.SendWechatCodeCommand.CanExecute(null));
        vm.ImageCaptchaCode = "third";
        Assert.True(vm.SendWechatCodeCommand.CanExecute(null));
        await vm.SendWechatCodeCommand.ExecuteAsync(null);
        Assert.Equal(2, api.SendCalls);
        Assert.Equal("重新发送 (120s)", vm.SendWechatButtonText);
    }

    [Fact]
    public async Task PendingSend_BlocksOverlappingActions_AndFailureAllowsRetry()
    {
        var pending = new TaskCompletionSource<ILearnApiService.WechatCodeRequestResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeILearnApiService
        {
            Step1Result = LoginStepResult.NeedWechatCode,
            SendResult = pending.Task
        };
        using var vm = CreateViewModel(api);
        vm.UserName = "student";
        vm.UserPassword = "password";
        await vm.SubmitCommand.ExecuteAsync(null);
        vm.ImageCaptchaCode = "first";
        vm.WechatCode = "example";
        var send = vm.SendWechatCodeCommand.ExecuteAsync(null);
        Assert.False(vm.BackToPasswordCommand.CanExecute(null));
        Assert.False(vm.RefreshCasCaptchaCommand.CanExecute(null));
        Assert.False(vm.SubmitCommand.CanExecute(null));
        Assert.False(vm.SendWechatCodeCommand.CanExecute(null));
        pending.SetResult(ILearnApiService.WechatCodeRequestResult.TooFrequent);
        await send;
        Assert.True(vm.IsVerificationIdle);
        Assert.True(vm.SendWechatCodeCommand.CanExecute(null));
        Assert.Equal("发送验证码", vm.SendWechatButtonText);
        await vm.RefreshCasCaptchaCommand.ExecuteAsync(null);
        Assert.Empty(vm.ImageCaptchaCode);
        Assert.False(vm.SendWechatCodeCommand.CanExecute(null));
        Assert.Equal(1, api.SendCalls);
    }

    [Fact]
    public async Task Startup_RestoresSessionBeforeSubmittingCredentials()
    {
        var api = new FakeILearnApiService { RestoreSessionResult = true, ExportedSession = "renewed" };
        var config = new AppConfig
        {
            IsRememberMeEnabled = true,
            IsAutoLoginEnabled = true,
            UserName = "student"
        };
        var secrets = new InMemorySecretStore();
        await secrets.SaveSecretAsync("login-password", "password", TestContext.Current.CancellationToken);
        await secrets.SaveSecretAsync("session-cookies", "[]", TestContext.Current.CancellationToken);

        _ = CreateViewModel(api, config, secrets);
        await WaitUntilAsync(() => api.RestoreSessionCalls == 1);

        Assert.Equal(0, api.Step1Calls);
        Assert.Equal(1, api.RestoreSessionCalls);
        Assert.Equal("renewed", await secrets.ReadSecretAsync("session-cookies", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, "current")]
    [InlineData(false, null)]
    public async Task SignIn_PersistsSessionOnlyWithAutoLogin(bool enabled, string? expected)
    {
        var secrets = new InMemorySecretStore();
        var ct = TestContext.Current.CancellationToken;
        await secrets.SaveSecretAsync("session-cookies", "old", ct);
        var api = new FakeILearnApiService { ExportedSession = "current" };
        using var vm = CreateViewModel(api, new AppConfig(), secrets);
        vm.IsAutoLoginEnabled = enabled;
        vm.UserName = "student";
        vm.UserPassword = "example";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Equal(1, api.Step1Calls);
        Assert.Equal(expected, await secrets.ReadSecretAsync("session-cookies", ct));
    }

    [Fact]
    public async Task Startup_FallsBackToCredentials_WhenSessionIsInvalid()
    {
        var api = new FakeILearnApiService { RestoreSessionResult = false };
        var config = new AppConfig
        {
            IsRememberMeEnabled = true,
            IsAutoLoginEnabled = true,
            UserName = "student"
        };
        var secrets = new InMemorySecretStore();
        await secrets.SaveSecretAsync("login-password", "password", TestContext.Current.CancellationToken);
        await secrets.SaveSecretAsync("session-cookies", "[]", TestContext.Current.CancellationToken);

        _ = CreateViewModel(api, config, secrets);
        await WaitUntilAsync(() => api.Step1Calls == 1);

        Assert.Equal(1, api.RestoreSessionCalls);
        Assert.Equal(1, api.Step1Calls);
    }

    private static LoginViewModel CreateViewModel(
        FakeILearnApiService api,
        AppConfig? config = null,
        InMemorySecretStore? secrets = null,
        TimeProvider? clock = null)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new LoginViewModel(
            api,
            new NotificationService(),
            secrets ?? new InMemorySecretStore(),
            config ?? new AppConfig(),
            services,
            new NoopLauncher(),
            clock);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private sealed class FakeILearnApiService : ILearnApiService
    {
        public int Step1Calls { get; private set; }
        public int Step2Calls { get; private set; }
        public int SendCalls { get; private set; }
        public Task<WechatCodeRequestResult> SendResult { get; init; } =
            Task.FromResult(WechatCodeRequestResult.Success);
        public int RestoreSessionCalls { get; private set; }
        public bool RestoreSessionResult { get; set; }
        public string? ExportedSession { get; init; }
        public LoginStepResult Step1Result { get; set; } = LoginStepResult.Success;
        public LoginStepResult Step2Result { get; set; } = LoginStepResult.Success;
        public Exception? Step2Error { get; init; }

        public override Task<bool> TryRestoreSessionAsync(
            string? serializedCookies,
            CancellationToken cancellationToken = default)
        {
            RestoreSessionCalls++;
            return Task.FromResult(RestoreSessionResult);
        }

        public override string? ExportSession()
        {
            return ExportedSession;
        }

        public override Task<LoginStepResult> LoginStep1Async(string username, string password)
        {
            Step1Calls++;
            return Task.FromResult(Step1Result);
        }

        public override Task<LoginStepResult> LoginStep2Async(string imageCaptcha, string wechatCode)
        {
            Step2Calls++;
            if (Step2Error is not null)
                throw Step2Error;
            return Task.FromResult(Step2Result);
        }

        public override Task<byte[]> GetCasCaptchaBytesAsync()
        {
            return Task.FromResult(Array.Empty<byte>());
        }

        public override Task<WechatCodeRequestResult> RequestWechatCodeAsync(string imageCaptcha)
        {
            SendCalls++;
            return SendResult;
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _secrets = [];

        public Task<string?> ReadSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_secrets.GetValueOrDefault(key));
        }

        public Task SaveSecretAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            _secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
        {
            _secrets.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class NoopLauncher : IPlatformLauncher
    {
        public Task OpenFileAsync(string path, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task OpenFolderAsync(string path, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task OpenUrlAsync(string url, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            timeout.Token,
            TestContext.Current.CancellationToken);
        while (!condition())
            await Task.Delay(10, cancellation.Token);
    }
}
