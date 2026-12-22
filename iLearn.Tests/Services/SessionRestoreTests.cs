using System.Net;
using iLearn.Services;
using Xunit;

namespace iLearn.Tests.Services;

public sealed class SessionRestoreTests
{
    private const string Session = """[{"Name":"sid","Value":"old","Domain":"ilearntec.jlu.edu.cn","Path":"/studycenter"}]""";

    [Theory]
    [InlineData(null, ILearnApiService.WechatCodeRequestResult.Failed)]
    [InlineData("img_code_error", ILearnApiService.WechatCodeRequestResult.CaptchaError)]
    [InlineData("get_times_more", ILearnApiService.WechatCodeRequestResult.TooFrequent)]
    [InlineData("success", ILearnApiService.WechatCodeRequestResult.Success)]
    public async Task Resend_OnlyUsesThisRequestsResultCookie(
        string? nextResult, ILearnApiService.WechatCodeRequestResult expected)
    {
        var sends = 0;
        using var api = new ILearnApiService((jar, _) => new Handler(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/tpass/login")
            {
                jar.SetCookies(url, "session=keep; Path=/tpass");
                return Ok(request.Method == HttpMethod.Get
                    ? """<input name="lt" value="token"><input name="execution" value="form">"""
                    : """<input name="WxCode">""");
            }

            Assert.Equal("/tpass/recheckcode", url.AbsolutePath);
            Assert.Equal("keep", jar.GetCookies(url)["session"]?.Value);
            Assert.NotNull(jar.GetCookies(url)["recheck_djsendtime"]);
            var result = ++sends == 1 ? "success" : nextResult;
            if (result is not null)
                jar.SetCookies(url, $"recheck_mobile_error_info={result}; Path=/tpass");
            return Ok("");
        }));

        Assert.Equal(LoginStepResult.NeedWechatCode, await api.LoginStep1Async("student", "example"));
        Assert.Equal(ILearnApiService.WechatCodeRequestResult.Success, await api.RequestWechatCodeAsync("first"));
        Assert.Equal(expected, await api.RequestWechatCodeAsync("second"));
        Assert.Equal(2, sends);
    }

    [Theory]
    [InlineData(");")]
    [InlineData(");\r\n")]
    [InlineData(",1);")]
    public async Task SignInThenRestart_PreservesAppCookiePathsAndFlagsOnly(string suffix)
    {
        var ct = TestContext.Current.CancellationToken;
        string? session;
        var expiry = DateTime.UtcNow.AddHours(1);
        var replies = new Queue<string>([
            """<input name="lt" value="token"><input name="execution" value="form">""",
            """<input id="username" value="relay"><input id="password" value="value">""",
            """jsonpcallback( {"lt":"token","execution":"form"} );""",
            """logincallback({"ticket":"test"}""" + suffix,
            "OK", "OK", "OK", """{"data":{"dataList":[{"year":"2025"}]}}"""
        ]);
        using (var original = new ILearnApiService((jar, _) => new Handler(request =>
        {
            if (replies.Count == 2)
            {
                jar.Add(new Uri("https://ilearntec.jlu.edu.cn/studycenter/"),
                    new Cookie("sid", "study", "/studycenter") { Secure = true, HttpOnly = true, Expires = expiry });
                jar.Add(new Cookie("sid", "course", "/coursecenter", "ilearntec.jlu.edu.cn"));
                jar.Add(new Cookie("media", "video", "/resource-center", "ilearnres.jlu.edu.cn"));
                jar.Add(new Cookie("ticket", "private", "/", "cas.jlu.edu.cn"));
                jar.Add(new Cookie("ticket", "private", "/", ".jlu.edu.cn"));
                jar.Add(new Cookie("recheck_code", "private", "/", "ilearntec.jlu.edu.cn"));
                jar.Add(new Cookie("captcha", "private", "/", "ilearntec.jlu.edu.cn"));
            }
            return Ok(replies.Dequeue());
        })))
        {
            Assert.Equal(LoginStepResult.Success, await original.LoginStep1Async("student", "example"));
            Assert.Equal("2025", Assert.Single(await original.GetTermsAsync()).Year);
            Assert.Empty(replies);
            session = original.ExportSession();
        }

        Assert.NotNull(session);
        Assert.DoesNotContain("private", session);
        var calls = 0;
        using var next = new ILearnApiService((jar, redirects) => new Handler(request =>
        {
            calls++;
            Assert.False(redirects);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(0L, request.Content?.Headers.ContentLength);
            Assert.Equal("https://ilearntec.jlu.edu.cn/studycenter/platform/common/termList", request.RequestUri!.AbsoluteUri);
            var sid = jar.GetCookies(request.RequestUri)["sid"];
            Assert.NotNull(sid);
            Assert.Equal("study", sid.Value);
            Assert.True(sid.Secure && sid.HttpOnly);
            Assert.Equal(expiry, sid.Expires.ToUniversalTime());
            Assert.Empty(jar.GetCookieHeader(new Uri("https://other.ilearntec.jlu.edu.cn/studycenter/")));
            Assert.Equal("sid=course", jar.GetCookieHeader(new Uri("https://ilearntec.jlu.edu.cn/coursecenter/")));
            Assert.Equal("media=video", jar.GetCookieHeader(new Uri("https://ilearnres.jlu.edu.cn/resource-center/")));
            return Ok("""{"data":{"dataList":[]}}""");
        }));
        Assert.True(await next.TryRestoreSessionAsync(session, ct));
        Assert.True(next.Logined);
        Assert.Empty(await next.GetTermsAsync());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(401, "")]
    [InlineData(403, "")]
    [InlineData(302, "")]
    [InlineData(200, "<html>login</html>")]
    [InlineData(200, """{"code":"5101","data":null,"location":"/cas-server/login"}""")]
    [InlineData(200, """{"code":401,"data":{"dataList":[]}}""")]
    [InlineData(200, """{"location":"/login","data":{"dataList":[]}}""")]
    [InlineData(200, """{"success":false,"data":{"dataList":[]}}""")]
    [InlineData(200, """{"data":{}}""")]
    [InlineData(200, """{"data":{"dataList":{}}}""")]
    public async Task InvalidSession_DoesNotCarryOverToNewLogin(int status, string body)
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using var api = new ILearnApiService((jar, _) => new Handler(request =>
        {
            if (++calls == 1)
                return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
            Assert.Equal(0, jar.Count);
            return Ok("<html>unavailable</html>");
        }));
        Assert.False(await api.TryRestoreSessionAsync(Session, ct));
        Assert.False(api.Logined);
        Assert.Equal(LoginStepResult.Failed, await api.LoginStep1Async("other", "example"));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("[null]")]
    [InlineData("""[{"Name":"sid","Value":"old","Domain":"ilearntec.jlu.edu.cn","Expires":"2000-01-01T00:00:00Z"}]""")]
    [InlineData("""[{"Name":"sid","Value":"old","Domain":".jlu.edu.cn"}]""")]
    public async Task UnusableCookieData_DoesNotSendRequests(string? value)
    {
        using var api = new ILearnApiService((_, _) => new Handler(_ => throw new InvalidOperationException()));
        Assert.False(await api.TryRestoreSessionAsync(value, TestContext.Current.CancellationToken));
        Assert.Null(api.ExportSession());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NetworkFailure_PropagatesWithoutAuthenticating(bool offline)
    {
        using var api = new ILearnApiService((_, _) => new Handler(_ => offline
            ? throw new HttpRequestException("offline")
            : new HttpResponseMessage(HttpStatusCode.BadGateway)));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            api.TryRestoreSessionAsync(Session, TestContext.Current.CancellationToken));
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
    }

    [Fact]
    public async Task CancelledProbe_DoesNotExportUnvalidatedCookies()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var api = new ILearnApiService((_, _) => new Handler(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            api.TryRestoreSessionAsync(Session, cancellation.Token));
        Assert.False(api.Logined);
        Assert.Null(api.ExportSession());
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
