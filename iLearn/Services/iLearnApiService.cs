using HtmlAgilityPack;
using iLearn.Helpers;
using iLearn.Helpers.Extensions;
using iLearn.Models;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace iLearn.Services
{
    public enum LoginStepResult
    {
        Success,
        NeedWechatCode,
        WrongPassword,
        Failed
    }

    public class ILearnApiService : IDisposable
    {
        private HttpClient _httpClient = null!;
        private HttpClient _noRedirectClient = null!;
        private CookieContainer _cookieContainer = null!;
        private readonly Func<CookieContainer, bool, HttpMessageHandler> _createHandler;

        public bool Logined { get; private set; } = false;

        private string? _pendingLt;
        private string? _pendingExecution;
        private string? _pendingEventId;

        private const string CAS_BASE = "https://cas.jlu.edu.cn/tpass";
        private const string CAS_SERVICE = "https://jwcidentity.jlu.edu.cn/iplat-pass-jlu/thirdLogin/jlu/login";
        private const string ILEARN_CAS = "https://ilearn.jlu.edu.cn/cas-server";
        private const string ILEARN_IPLAT = "https://ilearn.jlu.edu.cn/iplat";
        private const string ILEARNTEC = "https://ilearntec.jlu.edu.cn";
        private const string ILEARNTEC_SERVICE = $"{ILEARNTEC}/";

        public ILearnApiService()
            : this((cookies, redirect) => new HttpClientHandler
            {
                CookieContainer = cookies,
                AllowAutoRedirect = redirect,
                MaxAutomaticRedirections = 10,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
        {
        }

        internal ILearnApiService(Func<CookieContainer, bool, HttpMessageHandler> createHandler)
        {
            _createHandler = createHandler;
        }

        // A new sign-in must never inherit the previous account or its pending verification step.
        private void StartSession()
        {
            _cookieContainer = new CookieContainer();
            _httpClient = CreateClient(_createHandler(_cookieContainer, true));
            _noRedirectClient = CreateClient(_createHandler(_cookieContainer, false));
        }

        private void EndSession()
        {
            Logined = false;
            ClearPendingState();
            _httpClient?.Dispose();
            _noRedirectClient?.Dispose();
        }

        private static HttpClient CreateClient(HttpMessageHandler handler)
        {
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("Accept", "*/*");
            client.DefaultRequestHeaders.Add("Accept-Charset", "*");
            client.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            return client;
        }

        // ── Step 1: 提交账号密码 ──

        public virtual async Task<LoginStepResult> LoginStep1Async(string username, string password)
        {
            EndSession();
            StartSession();

            var casLoginUrl = $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}";
            using var casPageResp = await _httpClient.GetWithRetryAsync(casLoginUrl);
            EnsureLoginResponse(casPageResp, "统一认证首页");

            var casDoc = new HtmlDocument();
            casDoc.LoadHtml(await casPageResp.Content.ReadAsStringAsync());

            var lt = GetAttributeValueOrNull(casDoc.DocumentNode.SelectSingleNode("//input[@name='lt']"), "value");
            var execution = GetAttributeValueOrNull(casDoc.DocumentNode.SelectSingleNode("//input[@name='execution']"), "value");

            if (string.IsNullOrEmpty(lt) || string.IsNullOrEmpty(execution))
                return LoginStepResult.Failed;

            var rsa = DesEncryption.StrEnc(username + password + lt, "1", "2", "3");
            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("rsa", rsa),
                new KeyValuePair<string, string>("ul", username.Length.ToString()),
                new KeyValuePair<string, string>("pl", password.Length.ToString()),
                new KeyValuePair<string, string>("sl", "0"),
                new KeyValuePair<string, string>("lt", lt),
                new KeyValuePair<string, string>("execution", execution),
                new KeyValuePair<string, string>("_eventId", "submit")
            });

            using var loginResp = await _httpClient.PostAsync(
                $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}", form);

            EnsureLoginResponse(loginResp, "统一认证登录");
            var responseHtml = await loginResp.Content.ReadAsStringAsync();

            var loginResult = LoginResponseClassifier.Classify(responseHtml);
            if (loginResult == LoginStepResult.Success)
                return await CompleteLoginFromJwcRelayPageAsync(responseHtml)
                    ? LoginStepResult.Success
                    : LoginStepResult.Failed;

            if (loginResult != LoginStepResult.NeedWechatCode)
                return loginResult;

            var recheckDoc = new HtmlDocument();
            recheckDoc.LoadHtml(responseHtml);

            _pendingLt = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='lt']"), "value") ?? lt;
            _pendingExecution = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='execution']"), "value") ?? "e1s2";
            _pendingEventId = GetAttributeValueOrNull(recheckDoc.DocumentNode.SelectSingleNode("//input[@name='_eventId']"), "value") ?? "submit";

            return LoginStepResult.NeedWechatCode;
        }

        public virtual async Task<bool> TryRestoreSessionAsync(
            string? serializedCookies,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EndSession();

            if (string.IsNullOrWhiteSpace(serializedCookies))
                return false;

            List<PersistedCookie>? cookies;
            try
            {
                cookies = JsonSerializer.Deserialize<List<PersistedCookie>>(serializedCookies);
            }
            catch (JsonException)
            {
                return false;
            }

            if (cookies is null || cookies.Count == 0)
                return false;

            StartSession();
            try
            {
                RestoreCookies(cookies);
                if (_cookieContainer.GetCookies(new Uri(UserInfoUrl)).Count == 0)
                    return false;

                Logined = await ValidateSessionAsync(cancellationToken);
                return Logined;
            }
            finally
            {
                if (!Logined)
                    EndSession();
            }
        }

        public virtual string? ExportSession()
        {
            if (!Logined || !_cookieContainer.GetCookies(new Uri(UserInfoUrl)).Cast<Cookie>().Any(CanPersist))
                return null;

            var cookies = CaptureCookies();
            return cookies.Count == 0 ? null : JsonSerializer.Serialize(cookies);
        }

        // ── 获取图形验证码 ──

        public virtual async Task<byte[]> GetCasCaptchaBytesAsync()
        {
            using var resp = await _httpClient.GetAsync(
                $"{CAS_BASE}/code?{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync();
        }

        // ── 请求微信验证码 ──

        internal static readonly TimeSpan WechatResendInterval = TimeSpan.FromMinutes(2);

        public enum WechatCodeRequestResult
        {
            Success,
            CaptchaError,
            TooFrequent,
            SessionExpired,
            Failed
        }

        public virtual async Task<WechatCodeRequestResult> RequestWechatCodeAsync(string imageCaptcha)
        {
            const string resultName = "recheck_mobile_error_info";
            var endpoint = new Uri($"{CAS_BASE}/recheckcode");
            // A response without a result must not inherit a previous send's success.
            foreach (Cookie cookie in _cookieContainer.GetCookies(endpoint))
            {
                if (cookie.Name.Equals(resultName, StringComparison.OrdinalIgnoreCase))
                    cookie.Expired = true;
            }

            var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cookieContainer.Add(
                new Uri($"{CAS_BASE}/"),
                new Cookie("recheck_djsendtime", (time + (long)WechatResendInterval.TotalMilliseconds).ToString()));

            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{endpoint}?code={Uri.EscapeDataString(imageCaptcha)}&t={time}");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer", $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}");

            using var resp = await _httpClient.SendAsync(req);
            resp.EnsureSuccessStatusCode();

            var resultCookie = _cookieContainer.GetCookies(endpoint)[resultName];
            if (resultCookie == null)
                return WechatCodeRequestResult.Failed;

            return resultCookie.Value switch
            {
                "success" => WechatCodeRequestResult.Success,
                "img_code_error" => WechatCodeRequestResult.CaptchaError,
                "get_times_more" => WechatCodeRequestResult.TooFrequent,
                "get_session_error" => WechatCodeRequestResult.SessionExpired,
                _ => WechatCodeRequestResult.Failed
            };
        }

        // ── Step 2: 提交验证码完成二次认证 ──

        public virtual async Task<LoginStepResult> LoginStep2Async(string imageCaptcha, string wechatCode)
        {
            if (_pendingLt == null)
                return LoginStepResult.Failed;

            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("rsa", ""),
                new KeyValuePair<string, string>("ul", ""),
                new KeyValuePair<string, string>("pl", ""),
                new KeyValuePair<string, string>("sl", ""),
                new KeyValuePair<string, string>("lt", _pendingLt),
                new KeyValuePair<string, string>("execution", _pendingExecution ?? "e1s2"),
                new KeyValuePair<string, string>("_eventId", _pendingEventId ?? "submit"),
                new KeyValuePair<string, string>("code", imageCaptcha),
                new KeyValuePair<string, string>("WxCode", wechatCode),
                new KeyValuePair<string, string>("not_exit_number", ""),
                new KeyValuePair<string, string>("service_id", "")
            });

            using var loginResp = await _noRedirectClient.PostAsync(
                $"{CAS_BASE}/login?service={Uri.EscapeDataString(CAS_SERVICE)}", form);
            if (loginResp.StatusCode != HttpStatusCode.Found)
            {
                EnsureLoginResponse(loginResp, "微信验证码提交");
                var html = await loginResp.Content.ReadAsStringAsync();
                return html.Contains("验证码错误") ? LoginStepResult.WrongPassword : LoginStepResult.Failed;
            }

            // The CAS form has already been consumed, even if a later service is unavailable.
            ClearPendingState();
            var redirectUrl = loginResp.Headers.Location?.ToString();
            if (string.IsNullOrEmpty(redirectUrl))
                return LoginStepResult.Failed;

            if (!await FollowJwcAndCompleteLoginAsync(redirectUrl))
                return LoginStepResult.Failed;

            return LoginStepResult.Success;
        }

        public async Task<bool> LoginAsync(string username, string password)
        {
            var result = await LoginStep1Async(username, password);
            return result == LoginStepResult.Success;
        }

        // ── iLearn 登录 (CAS ticket → iLearn session) ──

        private async Task<bool> FollowJwcAndCompleteLoginAsync(string redirectUrl)
        {
            using var jwcResp = await _httpClient.GetWithRetryAsync(redirectUrl);
            EnsureLoginResponse(jwcResp, "教务系统跳转");

            return await CompleteLoginFromJwcRelayPageAsync(await jwcResp.Content.ReadAsStringAsync());
        }

        private async Task<bool> CompleteLoginFromJwcRelayPageAsync(string html)
        {
            var jwcDoc = new HtmlDocument();
            jwcDoc.LoadHtml(html);

            var casUsername = jwcDoc.DocumentNode.SelectSingleNode("//input[@id='username']")?.GetAttributeValue("value", string.Empty);
            var casPassword = jwcDoc.DocumentNode.SelectSingleNode("//input[@id='password']")?.GetAttributeValue("value", string.Empty);

            if (string.IsNullOrEmpty(casUsername) || string.IsNullOrEmpty(casPassword))
                return false;

            return await CompleteILearnLoginAsync(casUsername, casPassword);
        }

        private async Task<bool> CompleteILearnLoginAsync(string username, string password)
        {
            var ts0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var getNonceUrl = $"{ILEARN_CAS}/login?service={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&get-lt=true&callback=jsonpcallback&n={ts0 + 1}&_={ts0}";

            using var nonceResp = await _httpClient.GetWithRetryAsync(getNonceUrl);
            EnsureLoginResponse(nonceResp, "iLearn 登录准备");

            var nonceText = await nonceResp.Content.ReadAsStringAsync();
            using var nonceDoc = ParseJsonpDocument(nonceText);
            if (nonceDoc is null
                || !nonceDoc.RootElement.TryGetProperty("lt", out var nonceLtElement)
                || !nonceDoc.RootElement.TryGetProperty("execution", out var nonceExecutionElement)
                || nonceLtElement.ValueKind != JsonValueKind.String
                || nonceExecutionElement.ValueKind != JsonValueKind.String)
                return false;

            var lt = nonceLtElement.GetString() ?? string.Empty;
            var execution = nonceExecutionElement.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(lt) || string.IsNullOrWhiteSpace(execution))
                return false;

            var passwordBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var loginUrl = $"{ILEARN_CAS}/login?" +
                $"service={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&" +
                $"username={Uri.EscapeDataString(username)}&" +
                $"password={Uri.EscapeDataString(passwordBase64)}&" +
                $"isajax=true&isframe=true&_eventId=submit&" +
                $"lt={Uri.EscapeDataString(lt)}&" +
                $"execution={Uri.EscapeDataString(execution)}&" +
                $"type=pwd&callback=logincallback&n={ts + 1}&_={ts}";

            using var loginResp = await _httpClient.GetWithRetryAsync(loginUrl);
            EnsureLoginResponse(loginResp, "iLearn 登录票据申请");

            var loginText = await loginResp.Content.ReadAsStringAsync();
            using var loginDoc = ParseJsonpDocument(loginText);
            if (loginDoc is null)
                return false;

            if (loginDoc.RootElement.TryGetProperty("login", out var loginStatus) &&
                loginStatus.ToString() == "fails")
                return false;

            if (!loginDoc.RootElement.TryGetProperty("ticket", out var ticketEl) || ticketEl.ValueKind != JsonValueKind.String)
                return false;

            var ticket = ticketEl.GetString();
            if (string.IsNullOrEmpty(ticket))
                return false;

            var ssoUrl = $"{ILEARN_IPLAT}/ssoservice?ssoservice={Uri.EscapeDataString(ILEARNTEC_SERVICE)}&ticket={Uri.EscapeDataString(ticket)}";
            var studyUrl = $"{ILEARN_CAS}/login?service={Uri.EscapeDataString($"{ILEARNTEC}/studycenter/platform/main/index")}";
            string? deniedPage = null;
            foreach (var (url, stage) in new[]
            {
                (ssoUrl, "iLearn 单点登录"),
                ($"{ILEARNTEC}/coursecenter/main/index", "课程中心首页"),
                (studyUrl, "学习中心登录")
            })
            {
                using var response = await _httpClient.GetWithRetryAsync(url);
                // The handler follows redirects. Only a final iLearn landing page may be
                // unavailable independently of the API session, never the ticket issuer.
                if (response.StatusCode == HttpStatusCode.Forbidden
                    && GetLandingPageName(response.RequestMessage?.RequestUri ?? new Uri(url)) is { } page)
                {
                    deniedPage ??= page;
                    continue;
                }

                EnsureLoginResponse(response, stage);
            }

            if (deniedPage is not null
                && (_cookieContainer.GetCookies(new Uri(UserInfoUrl)).Count == 0
                    || !await ValidateSessionAsync(CancellationToken.None)))
            {
                throw new HttpRequestException($"{deniedPage}返回 403，未能确认登录。请重新登录。",
                    null, HttpStatusCode.Forbidden);
            }

            Logined = true;
            return true;
        }

        private static string? GetLandingPageName(Uri target)
        {
            if (target.GetLeftPart(UriPartial.Authority) != ILEARNTEC)
                return null;

            return target.AbsolutePath switch
            {
                "/" => "iLearn 首页",
                "/coursecenter/main/index" => "课程中心首页",
                "/studycenter/platform/main/index" => "学习中心首页",
                "/courselibrary-web/index" => "课程库首页",
                _ => null
            };
        }

        private static void EnsureLoginResponse(HttpResponseMessage response, string stage)
        {
            if (response.IsSuccessStatusCode)
                return;

            // Login URLs and response bodies can contain credentials or one-time tickets.
            var message = response.StatusCode == HttpStatusCode.Forbidden
                ? $"{stage}被拒绝（403），请稍后重新登录。"
                : $"{stage}失败（HTTP {(int)response.StatusCode}），请稍后重试。";
            throw new HttpRequestException(message, null, response.StatusCode);
        }

        private static JsonDocument? ParseJsonpDocument(string response)
        {
            if (string.IsNullOrWhiteSpace(response))
                return null;

            var json = response.Trim();
            var wrapped = !json.StartsWith('{');
            if (wrapped)
            {
                var open = json.IndexOf('(');
                var close = json.LastIndexOf(')');
                if (open < 0 || close <= open)
                    return null;
                json = json[(open + 1)..close].Trim();
            }

            try
            {
                if (json.StartsWith('"'))
                    json = JsonSerializer.Deserialize<string>(json) ?? string.Empty;
                // Read the first callback argument without assuming the length of its suffix.
                var bytes = Encoding.UTF8.GetBytes(json);
                var reader = new Utf8JsonReader(bytes);
                var document = JsonDocument.ParseValue(ref reader);
                var tail = Encoding.UTF8.GetString(bytes.AsSpan((int)reader.BytesConsumed)).Trim();
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && (tail.Length == 0 || (wrapped && tail.StartsWith(','))))
                    return document;

                document.Dispose();
                return null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // ── helpers ──

        private void ClearPendingState()
        {
            _pendingLt = null;
            _pendingExecution = null;
            _pendingEventId = null;
        }

        private const string UserInfoUrl = $"{ILEARNTEC}/studycenter/platform/public/getUserInfo";

        private async Task<bool> ValidateSessionAsync(CancellationToken cancellationToken)
        {
            using var content = new StringContent(string.Empty);
            using var response = await _noRedirectClient.PostAsync(UserInfoUrl, content, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                || (int)response.StatusCode is >= 300 and < 400)
                return false;
            // A timeout or a server outage is not evidence that the session expired.
            EnsureLoginResponse(response, "iLearn 用户信息验证");

            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || (root.TryGetProperty("code", out var code) && code.ToString() is not ("0" or "0000" or "000000" or "200" or "success"))
                    || (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                    || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    return false;

                foreach (var field in data.EnumerateObject())
                {
                    if (field.Name.ToLowerInvariant() is not ("studentid" or "studyno" or "memberid" or "username"))
                        continue;

                    if (field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                        && !string.IsNullOrWhiteSpace(field.Value.ToString()))
                        return true;
                }

                return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // Only retain cookies scoped to iLearn itself. Never persist university-wide SSO.
        private static bool IsApplicationCookie(string? domain, string? name) =>
            domain?.TrimStart('.').ToLowerInvariant() is "ilearntec.jlu.edu.cn" or "ilearnres.jlu.edu.cn"
            && !string.IsNullOrWhiteSpace(name)
            && !name.StartsWith("recheck_", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("captcha", StringComparison.OrdinalIgnoreCase);

        private static bool CanPersist(Cookie cookie) =>
            !cookie.Expired && !cookie.Discard && !string.IsNullOrEmpty(cookie.Value)
            && IsApplicationCookie(cookie.Domain, cookie.Name);

        private List<PersistedCookie> CaptureCookies()
        {
            return _cookieContainer.GetAllCookies().Cast<Cookie>()
                .Where(CanPersist)
                .Select(cookie => new PersistedCookie
                {
                    Name = cookie.Name,
                    Value = cookie.Value,
                    Domain = cookie.Domain,
                    Path = cookie.Path,
                    Expires = cookie.Expires,
                    Secure = cookie.Secure,
                    HttpOnly = cookie.HttpOnly
                })
                .ToList();
        }

        private void RestoreCookies(IEnumerable<PersistedCookie> cookies)
        {
            foreach (var item in cookies)
            {
                if (item is null || !IsApplicationCookie(item.Domain, item.Name)
                    || string.IsNullOrEmpty(item.Path) || !item.Path.StartsWith('/')
                    || string.IsNullOrEmpty(item.Value))
                    continue;

                try
                {
                    var cookie = new Cookie(item.Name, item.Value, item.Path)
                    {
                        Secure = item.Secure,
                        HttpOnly = item.HttpOnly,
                        Expires = item.Expires
                    };
                    if (cookie.Expired)
                        continue;

                    // Supplying a Domain for a host-only cookie would widen it to subdomains.
                    if (item.Domain.StartsWith('.'))
                        cookie.Domain = item.Domain;
                    var origin = new UriBuilder(Uri.UriSchemeHttps, item.Domain.TrimStart('.')) { Path = item.Path };
                    _cookieContainer.Add(origin.Uri, cookie);
                }
                catch (CookieException)
                {
                    // Ignore one malformed cookie and validate the remaining session.
                }
            }
        }

        private static string? GetAttributeValueOrNull(HtmlNode? node, string attributeName)
        {
            return node?.Attributes[attributeName]?.Value;
        }

        // ── API methods ──

        public virtual async Task<List<TermInfo>> GetTermsAsync()
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await _httpClient.PostWithRetryAsync(
                "https://ilearntec.jlu.edu.cn/studycenter/platform/common/termList",
                new StringContent(""));
            response.EnsureSuccessStatusCode();
            return TermInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual async Task<List<ClassInfo>> GetClassesAsync(string year, string term)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await _httpClient.GetWithRetryAsync(
                $"https://ilearntec.jlu.edu.cn/studycenter/platform/classroom/myClassroom?termYear={year}&term={term}");
            response.EnsureSuccessStatusCode();
            return ClassInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual async Task<List<LiveAndRecordInfo>> GetLiveAndRecordInfoAsync(string termId, string classId)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await _httpClient.GetWithRetryAsync(
                $"https://ilearntec.jlu.edu.cn/coursecenter/liveAndRecord/getLiveAndRecordInfoList?" +
                $"memberId=&termId={termId}&roomType=0&identity=2&liveStatus=0&submitStatus=0" +
                $"&weekNum=&dayNum=&timeRange=&teachClassId={classId}");
            response.EnsureSuccessStatusCode();
            return LiveAndRecordInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public virtual async Task<VideoInfo> GetVideoInfoAsync(string resourceId)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var language = await _httpClient.GetWithRetryAsync(
                $"https://ilearnres.jlu.edu.cn/resource-center/zhwk/selectLanguageExists?resourceId={resourceId}");

            using var response = await _httpClient.GetWithRetryAsync(
                $"https://ilearnres.jlu.edu.cn/resource-center/videoclass/videoClassInfo?resourceId={resourceId}");
            response.EnsureSuccessStatusCode();
            return VideoInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public async Task<string> JoinCourse(string courseId)
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await _httpClient.GetWithRetryAsync(
                $"https://ilearntec.jlu.edu.cn/studycenter/platform/classroom/joinClassroom?classroomCode={courseId}");
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
        }

        public async Task<UserInfo> GetUserInfo()
        {
            if (!Logined) throw new InvalidOperationException("Not logged in.");
            using var response = await _httpClient.PostWithRetryAsync(
                UserInfoUrl,
                new StringContent(""));
            response.EnsureSuccessStatusCode();
            return UserInfo.Parse(await response.Content.ReadAsStringAsync());
        }

        public void Dispose() => EndSession();

        private sealed class PersistedCookie
        {
            public string Name { get; set; } = string.Empty;
            public string? Value { get; set; }
            public string Domain { get; set; } = string.Empty;
            public string Path { get; set; } = "/";
            public DateTime Expires { get; set; }
            public bool Secure { get; set; }
            public bool HttpOnly { get; set; }
        }
    }
}
