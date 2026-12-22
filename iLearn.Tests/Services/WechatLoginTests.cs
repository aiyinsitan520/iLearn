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
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task OriginalHandoff_UsesCourseDataEvenWhenLandingPageIsDenied(int deniedStep)
    {
        var flow = new LoginFlow(deniedStep);
        using var api = flow.CreateService();
        Assert.Equal(LoginStepResult.NeedWechatCode, await api.LoginStep1Async("student", "example"));
        Assert.Equal(LoginStepResult.Success, await api.LoginStep2Async("image", "wechat"));
        Assert.True(api.Logined);
        Assert.NotNull(api.ExportSession());
        Assert.Equal("2026", Assert.Single(await api.GetTermsAsync()).Year);
        Assert.Equal(10, flow.Requests);
        Assert.Equal("2027", Assert.Single(await api.GetTermsAsync()).Year);
        Assert.Equal(11, flow.Requests);
    }

    [Theory]
    [InlineData("<html>login</html>")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"code":"5101","location":"/login","data":null}""")]
    [InlineData("""{"code":403,"data":{"dataList":[]}}""")]
    public async Task UnconfirmedSession_RejectsLoginAndDoesNotReuseCode(string body)
    {
        var flow = new LoginFlow(7) { Terms = body };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            api.LoginStep2Async("image", "wechat"));
        Assert.Contains("学期列表", error.Message);
        Assert.Contains("403", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
        Assert.Equal(LoginStepResult.Failed, await api.LoginStep2Async("image", "wechat"));
        Assert.Equal(10, flow.Requests);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(10)]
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

    [Theory]
    [InlineData("""logincallback({"login":"fails","ticket":"private"});""")]
    [InlineData("""logincallback({"ticket":""});""")]
    [InlineData("""logincallback({});""")]
    public async Task RejectedOrMissingTicket_NeverStartsHandoff(string jsonp)
    {
        var flow = new LoginFlow(0) { Login = jsonp };
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        Assert.Equal(LoginStepResult.Failed, await api.LoginStep2Async("image", "wechat"));
        Assert.Equal(6, flow.Requests);
        Assert.False(api.Logined);
    }

    [Fact]
    public async Task TermListForbidden_DoesNotSaveTheSession()
    {
        var flow = new LoginFlow(10);
        using var api = flow.CreateService();
        await api.LoginStep1Async("student", "example");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => api.LoginStep2Async("image", "wechat"));
        Assert.Contains("学期列表请求失败（HTTP 403）", error.Message);
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
        Assert.Equal(10, flow.Requests);
    }

    private sealed class LoginFlow(int deniedStep)
    {
        public int Requests { get; private set; }
        public HttpStatusCode FailureStatus { get; init; } = HttpStatusCode.Forbidden;
        public string Login { get; init; } = """logincallback({"ticket":"private+/=&"});""";
        public string Terms { get; init; } = """{"data":{"dataList":[{"year":"2026"}]}}""";

        public ILearnApiService CreateService() => new((jar, followRedirects) =>
            new Handler(request =>
            {
                var url = request.RequestUri!;
                Requests++;
                const string home = "https://ilearntec.jlu.edu.cn/";
                if (Requests >= 5)
                {
                    Assert.True(followRedirects);
                    Assert.Equal(Requests < 10 ? HttpMethod.Get : HttpMethod.Post, request.Method);
                }
                if (Requests is 5 or 6)
                {
                    Assert.Equal("https://ilearn.jlu.edu.cn/cas-server/login", url.GetLeftPart(UriPartial.Path));
                    var query = System.Web.HttpUtility.ParseQueryString(url.Query);
                    Assert.Equal(home, query["service"]);
                    Assert.Equal(Requests == 5 ? "jsonpcallback" : "logincallback", query["callback"]);
                }
                if (Requests == 7)
                {
                    Assert.Equal("https://ilearn.jlu.edu.cn/iplat/ssoservice?ssoservice=" +
                        Uri.EscapeDataString(home) + "&ticket=private%2B%2F%3D%26", url.AbsoluteUri);
                }
                if (Requests == 8)
                    Assert.Equal(home + "coursecenter/main/index", url.AbsoluteUri);
                if (Requests == 9)
                {
                    Assert.Equal("https://ilearn.jlu.edu.cn/cas-server/login?service=" +
                        Uri.EscapeDataString(home + "studycenter/platform/main/index"), url.AbsoluteUri);
                    jar.Add(new Cookie("sid", "session", "/studycenter", "ilearntec.jlu.edu.cn"));
                }
                if (Requests >= 10)
                {
                    Assert.Equal(home + "studycenter/platform/common/termList", url.AbsoluteUri);
                    Assert.Equal("session", jar.GetCookies(url)["sid"]?.Value);
                    Assert.Equal(0L, request.Content?.Headers.ContentLength);
                }
                if (Requests == deniedStep)
                {
                    return new HttpResponseMessage(FailureStatus)
                    {
                        RequestMessage = request,
                        Content = new StringContent("private response")
                    };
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
                    6 => Login,
                    7 or 8 or 9 => "OK",
                    10 => Terms,
                    11 => """{"data":{"dataList":[{"year":"2027"}]}}""",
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
