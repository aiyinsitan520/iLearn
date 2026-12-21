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
    public async Task Startup_RestoresSessionBeforeSubmittingCredentials()
    {
        var api = new FakeILearnApiService { RestoreSessionResult = true };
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
        InMemorySecretStore? secrets = null)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new LoginViewModel(
            api,
            new NotificationService(),
            secrets ?? new InMemorySecretStore(),
            config ?? new AppConfig(),
            services,
            new NoopLauncher());
    }

    private sealed class FakeILearnApiService : ILearnApiService
    {
        public int Step1Calls { get; private set; }
        public int Step2Calls { get; private set; }
        public int RestoreSessionCalls { get; private set; }
        public bool RestoreSessionResult { get; set; }
        public LoginStepResult Step1Result { get; set; } = LoginStepResult.Success;
        public LoginStepResult Step2Result { get; set; } = LoginStepResult.Success;

        public override Task<bool> TryRestoreSessionAsync(
            string? serializedCookies,
            CancellationToken cancellationToken = default)
        {
            RestoreSessionCalls++;
            return Task.FromResult(RestoreSessionResult);
        }

        public override string? ExportSession()
        {
            return null;
        }

        public override Task<LoginStepResult> LoginStep1Async(string username, string password)
        {
            Step1Calls++;
            return Task.FromResult(Step1Result);
        }

        public override Task<LoginStepResult> LoginStep2Async(string imageCaptcha, string wechatCode)
        {
            Step2Calls++;
            return Task.FromResult(Step2Result);
        }

        public override Task<byte[]> GetCasCaptchaBytesAsync()
        {
            return Task.FromResult(Array.Empty<byte>());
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
