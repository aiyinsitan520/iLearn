using System.Net;
using System.Net.Http;
using iLearn.Helpers.Extensions;
using Xunit;

namespace iLearn.Tests.Services;

public sealed class HttpClientRetryExtensionsTests
{
    [Fact]
    public async Task GetWithRetryAsync_DoesNotRetryClientErrors()
    {
        var handler = new CountingHandler(HttpStatusCode.Unauthorized);
        using var client = new HttpClient(handler);

        using var response = await client.GetWithRetryAsync(
            "https://example.test/login",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetWithRetryAsync_RetriesServerErrors()
    {
        var handler = new CountingHandler(HttpStatusCode.BadGateway);
        using var client = new HttpClient(handler);

        using var response = await client.GetWithRetryAsync(
            "https://example.test/login",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(6, handler.CallCount);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        public CountingHandler(HttpStatusCode statusCode)
        {
            _statusCode = statusCode;
        }

        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                RequestMessage = request
            });
        }
    }
}
