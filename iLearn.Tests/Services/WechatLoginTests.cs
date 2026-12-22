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
    [InlineData(7, "学习中心票据验证")]
    [InlineData(8, "iLearn 用户信息验证")]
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
    [InlineData(0)]
    [InlineData(9)]
    public async Task StudySession_IsVerifiedBeforeOpeningCourseCenter(int deniedStep)
    {
        var flow = new LoginFlow(deniedStep);
        using var api = flow.CreateService();
        Assert.Equal(LoginStepResult.NeedWechatCode, await api.LoginStep1Async("student", "example"));
        Assert.Equal(LoginStepResult.Success, await api.LoginStep2Async("image", "wechat"));
        Assert.True(api.Logined);
        Assert.NotNull(api.ExportSession());
        Assert.Equal(9, flow.Requests);
    }

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"location":"/login","data":{"memberId":"stale"}}""")]
    [InlineData("""{"code":403,"data":{"memberId":"stale"}}""")]
    public async Task UnconfirmedSession_RejectsLoginAndDoesNotReuseCode(string body)
    {
        var flow = new LoginFlow(0) { UserInfo = body };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            api.LoginStep2Async("image", "wechat"));
        Assert.Contains("用户信息", error.Message);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
        Assert.Equal(LoginStepResult.Failed, await api.LoginStep2Async("image", "wechat"));
        Assert.Equal(8, flow.Requests);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task SingleUseCredentials_AreNotReplayedAfterServiceError(int step)
    {
        var flow = new LoginFlow(step) { FailureStatus = HttpStatusCode.BadGateway };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.LoginStep2Async("image", "wechat"));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.Equal(step, flow.Requests);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
    }

    [Fact]
    public async Task SignInFormWithoutSessionCookie_DoesNotCountAsSuccess()
    {
        var flow = new LoginFlow(0) { SetStudyCookie = false };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.LoginStep2Async("image", "wechat"));
        Assert.Contains("未建立登录会话", error.Message);
        Assert.Equal(7, flow.Requests);
        Assert.False(api.Logined);
    }

    [Fact]
    public async Task UnrelatedRedirectDenied_DoesNotAttemptToContinue()
    {
        var flow = new LoginFlow(9) { FinalUrl = "https://other.example/coursecenter/main/index" };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        await Assert.ThrowsAsync<HttpRequestException>(() => api.LoginStep2Async("image", "wechat"));
        Assert.False(api.Logined);
        Assert.Equal(9, flow.Requests);
    }

    private sealed class LoginFlow(int deniedStep)
    {
        public int Requests { get; private set; }
        public string? FinalUrl { get; init; }
        public bool SetStudyCookie { get; init; } = true;
        public HttpStatusCode FailureStatus { get; init; } = HttpStatusCode.Forbidden;
        public string UserInfo { get; init; } = """{"code":200,"data":{"memberId":"student"}}""";

        public ILearnApiService CreateService() => new((jar, followRedirects) =>
            new Handler(request =>
            {
                var url = request.RequestUri!;
                Requests++;
                const string study = "https://ilearntec.jlu.edu.cn/studycenter/platform/main/index";
                if (Requests is 5 or 6)
                {
                    Assert.Equal("https://ilearn.jlu.edu.cn/cas-server/login", url.GetLeftPart(UriPartial.Path));
                    Assert.Equal(study, System.Web.HttpUtility.ParseQueryString(url.Query)["service"]);
                }
                if (Requests == 7)
                {
                    Assert.Equal(study + "?ticket=private%2B%2F%3D%26", url.AbsoluteUri);
                    if (SetStudyCookie)
                        jar.Add(new Cookie("sid", "session", "/studycenter", "ilearntec.jlu.edu.cn"));
                }
                if (Requests == 9)
                {
                    Assert.True(followRedirects);
                    Assert.Equal("https://ilearntec.jlu.edu.cn/coursecenter/main/index", url.AbsoluteUri);
                }
                if (Requests == deniedStep)
                {
                    return new HttpResponseMessage(FailureStatus)
                    {
                        RequestMessage = FinalUrl is null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUrl),
                        Content = new StringContent("private response")
                    };
                }

                if (Requests == 8)
                {
                    Assert.False(followRedirects);
                    Assert.Equal(HttpMethod.Post, request.Method);
                    Assert.Equal("web", Assert.Single(request.Headers.GetValues("Visit-Type")));
                    Assert.Equal("/studycenter/platform/public/getUserInfo", url.AbsolutePath);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(UserInfo) };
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
                    6 => """logincallback({"ticket":"private+/=&"});""",
                    7 => SetStudyCookie ? "OK" : "<html>login</html>",
                    9 => "OK",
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
