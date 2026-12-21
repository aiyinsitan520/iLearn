using System.Net;
using iLearn.Services;
using Xunit;

namespace iLearn.Tests.Services;

public sealed class WechatLoginTests
{
    [Theory]
    [InlineData(3, "微信验证码提交")]
    [InlineData(4, "教务系统跳转")]
    [InlineData(5, "iLearn 登录准备")]
    [InlineData(6, "iLearn 登录票据申请")]
    [InlineData(7, "iLearn 单点登录")]
    [InlineData(9, "学习中心登录")]
    public async Task RequiredRequestDenied_ReportsStageAndStops(int deniedStep, string stage)
    {
        var flow = new LoginFlow(deniedStep);
        using var api = flow.CreateService();
        Assert.Equal(LoginStepResult.NeedWechatCode, await api.LoginStep1Async("student", "example"));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.LoginStep2Async("image", "wechat"));

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Contains(stage, error.Message);
        Assert.Contains("403", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.DoesNotContain("https://", error.Message);
        Assert.Equal(deniedStep, flow.Requests);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
    }

    [Theory]
    [InlineData(7, "https://ilearntec.jlu.edu.cn/")]
    [InlineData(8, null)]
    [InlineData(9, "https://ilearntec.jlu.edu.cn/studycenter/platform/main/index")]
    public async Task DeniedLandingPage_RequiresConfirmedAccount(int deniedStep, string? finalUrl)
    {
        var flow = new LoginFlow(deniedStep) { FinalUrl = finalUrl };
        using var api = flow.CreateService();
        Assert.Equal(LoginStepResult.NeedWechatCode, await api.LoginStep1Async("student", "example"));
        Assert.Equal(LoginStepResult.Success, await api.LoginStep2Async("image", "wechat"));
        Assert.True(api.Logined);
        Assert.NotNull(api.ExportSession());
        Assert.Equal(10, flow.Requests);
    }

    [Theory]
    [InlineData(403, "")]
    [InlineData(200, "<html>login</html>")]
    [InlineData(200, """{"data":{}}""")]
    [InlineData(200, """{"code":403,"data":{"memberId":"stale"}}""")]
    public async Task UnconfirmedSession_RejectsLoginAndDoesNotReuseCode(int status, string body)
    {
        var flow = new LoginFlow(8) { UserStatus = (HttpStatusCode)status, UserInfo = body };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.LoginStep2Async("image", "wechat"));
        Assert.Contains("课程中心首页", error.Message);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
        Assert.Equal(LoginStepResult.Failed, await api.LoginStep2Async("image", "wechat"));
        Assert.Equal(10, flow.Requests);
    }

    [Fact]
    public async Task UnrelatedRedirectDenied_DoesNotAttemptToContinue()
    {
        var flow = new LoginFlow(8) { FinalUrl = "https://other.example/coursecenter/main/index" };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        await Assert.ThrowsAsync<HttpRequestException>(() => api.LoginStep2Async("image", "wechat"));
        Assert.False(api.Logined);
        Assert.Equal(8, flow.Requests);
    }

    private sealed class LoginFlow(int deniedStep)
    {
        public int Requests { get; private set; }
        public string? FinalUrl { get; init; }
        public HttpStatusCode UserStatus { get; init; } = HttpStatusCode.OK;
        public string UserInfo { get; init; } = """{"code":200,"data":{"memberId":"student"}}""";

        public ILearnApiService CreateService() => new((jar, followRedirects) =>
            new Handler(request =>
            {
                var url = request.RequestUri!;
                Requests++;
                if (Requests == 9)
                {
                    Assert.Contains("studycenter", url.Query);
                    jar.Add(new Cookie("sid", "session", "/studycenter", "ilearntec.jlu.edu.cn"));
                }
                if (Requests == deniedStep)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        RequestMessage = FinalUrl is null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUrl),
                        Content = new StringContent("private response")
                    };
                }

                if (Requests == 10)
                {
                    Assert.False(followRedirects);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("/studycenter/platform/public/getUserInfo", url.AbsolutePath);
                    return new HttpResponseMessage(UserStatus) { Content = new StringContent(UserInfo) };
                }

                if (Requests == 3)
                {
                    Assert.False(followRedirects);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    return new HttpResponseMessage(HttpStatusCode.Found)
                    {
                        Headers = { Location = new Uri("https://jwcidentity.jlu.edu.cn/login?ticket=private") }
                    };
                }

                var body = Requests switch
                {
                    1 => """<input name="lt" value="token"><input name="execution" value="form">""",
                    2 => """<input name="WxCode">""",
                    4 => """<input id="username" value="relay"><input id="password" value="private">""",
                    5 => """jsonpcallback({"lt":"token","execution":"form"});""",
                    6 => """logincallback({"ticket":"private"});""",
                    7 or 8 or 9 => "OK",
                    _ => throw new InvalidOperationException("Unexpected request")
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request));
    }
}
