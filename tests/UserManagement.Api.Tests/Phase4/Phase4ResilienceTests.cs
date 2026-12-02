using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Http;
using UserManagement.Api.Middleware;
using Xunit;

namespace UserManagement.Api.Tests.Phase4;

/// <summary>
/// Unit tests for the Phase 4 building blocks:
/// the correlation id middleware, the transient retry handler and the
/// correlation id propagation.
/// </summary>
public class Phase4ResilienceTests
{
    // =================== the correlation id middleware ===================

    /// <summary>
    /// A request without the header gets a generated correlation id.
    /// </summary>
    [Fact]
    public async Task CorrelationId_IsGenerated_WhenTheHeaderIsMissing()
    {
        var (context, captured) = await RunMiddlewareAsync(new Dictionary<string, string>());

        captured.Should().NotBeNullOrWhiteSpace();
        context.TraceIdentifier.Should().Be(captured);
    }

    /// <summary>
    /// A request that carries a valid correlation id keeps it, so a caller that
    /// already has a trace id can trace its own request through the system.
    /// </summary>
    [Fact]
    public async Task CorrelationId_IsKept_WhenTheHeaderIsValid()
    {
        var (context, captured) = await RunMiddlewareAsync(
            new Dictionary<string, string> { [CorrelationIdMiddleware.HeaderName] = "abc-123_XYZ" });

        captured.Should().Be("abc-123_XYZ");
        context.TraceIdentifier.Should().Be("abc-123_XYZ");
    }

    /// <summary>
    /// A malicious header is REPLACED, not echoed. The value ends up in a
    /// response header and in a log line, so a caller must not be able to inject
    /// a newline (a log forging) or a space (a header injection).
    /// </summary>
    [Theory]
    [InlineData("bad value")]
    [InlineData("bad\r\nvalue")]
    [InlineData("bad\nvalue")]
    [InlineData("bad;value")]
    [InlineData("")]
    public async Task CorrelationId_IsReplaced_WhenTheHeaderIsNotSafe(string header)
    {
        var (context, captured) = await RunMiddlewareAsync(
            new Dictionary<string, string> { [CorrelationIdMiddleware.HeaderName] = header });

        captured.Should().NotBe(header);
        captured.Should().NotBeNullOrWhiteSpace();
        context.TraceIdentifier.Should().Be(captured);
    }

    /// <summary>
    /// A header that is too long is replaced - an unbounded id would bloat every
    /// log line that carries it.
    /// </summary>
    [Fact]
    public async Task CorrelationId_IsReplaced_WhenTheHeaderIsTooLong()
    {
        var longValue = new string('a', 500);
        var (context, captured) = await RunMiddlewareAsync(
            new Dictionary<string, string> { [CorrelationIdMiddleware.HeaderName] = longValue });

        captured.Should().NotBe(longValue);
        captured!.Length.Should().BeLessThanOrEqualTo(128);
    }

    // =================== the transient retry handler ===================

    /// <summary>
    /// A GET that answers 503 is retried and the SECOND answer is returned.
    /// </summary>
    [Fact]
    public async Task RetryHandler_Retries_AGet_On503()
    {
        var handler = new CountingHandler(
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));

        var client = CreateClient(handler);

        using var response = await client.GetAsync("https://example.test/probe");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        handler.Calls.Should().Be(2);
    }

    /// <summary>
    /// A POST is NEVER retried: the operation is not idempotent, and a retried
    /// POST would create a second record (or a second scan).
    /// </summary>
    [Fact]
    public async Task RetryHandler_DoesNotRetry_APost()
    {
        var handler = new CountingHandler(
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));

        var client = CreateClient(handler);

        using var response = await client.PostAsync(
            "https://example.test/scan",
            new StringContent("payload"));

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.ServiceUnavailable);
        handler.Calls.Should().Be(1);
    }

    /// <summary>
    /// A POST that carries an idempotency key IS retried: the key is the signal
    /// that the upstream honours it, so the operation is safe to repeat.
    /// </summary>
    [Fact]
    public async Task RetryHandler_Retries_APost_WithAnIdempotencyKey()
    {
        var handler = new CountingHandler(
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));

        var client = CreateClient(handler);

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/scan")
        {
            Content = new StringContent("payload")
        };
        request.Headers.Add("Idempotency-Key", "key-1");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        handler.Calls.Should().Be(2);
    }

    /// <summary>
    /// A 400 is a permanent failure: the request itself is wrong, and repeating
    /// it only wastes the quota of the upstream.
    /// </summary>
    [Fact]
    public async Task RetryHandler_DoesNotRetry_A400()
    {
        var handler = new CountingHandler(
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest));

        var client = CreateClient(handler);

        using var response = await client.GetAsync("https://example.test/probe");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        handler.Calls.Should().Be(1);
    }

    /// <summary>
    /// A 429 is transient: the caller is rate limited and a retry after a short
    /// backoff is the correct behaviour.
    /// </summary>
    [Fact]
    public async Task RetryHandler_Retries_A429()
    {
        var handler = new CountingHandler(
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests),
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));

        var client = CreateClient(handler);

        using var response = await client.GetAsync("https://example.test/probe");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        handler.Calls.Should().Be(2);
    }

    // =================== the correlation id propagation ===================

    /// <summary>
    /// The correlation id of the current request is forwarded to the outbound
    /// call, so the two traces can be joined.
    /// </summary>
    [Fact]
    public async Task Propagation_Forwards_TheCorrelationId()
    {
        var handler = new CountingHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        var client = CreateClient(handler, withPropagation: true);

        var context = new DefaultHttpContext();
        context.TraceIdentifier = "trace-42";
        var accessor = new HttpContextAccessor { HttpContext = context };

        var propagation = new CorrelationIdPropagationHandler(accessor)
        {
            InnerHandler = handler
        };

        using var clientWithPropagation = new HttpClient(propagation);
        using var response = await clientWithPropagation.GetAsync("https://example.test/probe");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        handler.LastRequest.Should().NotBeNull();
        handler.LastRequest!.Headers.Contains(CorrelationIdMiddleware.HeaderName).Should().BeTrue();
    }

    // =================== helpers ===================

    private static HttpClient CreateClient(CountingHandler handler, bool withPropagation = false)
    {
        var retry = new TransientHttpRetryHandler(
            NullLogger<TransientHttpRetryHandler>.Instance,
            Options.Create(new HttpResilienceOptions
            {
                RetryCount = 2,
                RetryBaseDelayMs = 1
            }))
        {
            InnerHandler = handler
        };

        return new HttpClient(retry);
    }

    private static async Task<(DefaultHttpContext Context, string? CorrelationId)> RunMiddlewareAsync(
        Dictionary<string, string> headers)
    {
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;

        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }

        string? captured = null;

        var middleware = new CorrelationIdMiddleware(
            async _ =>
            {
                // The `OnStarting` callback runs when the response starts, which
                // happens at the first flush. The header must be read AFTER it.
                await context.Response.StartAsync();
                captured = context.Response.Headers[CorrelationIdMiddleware.HeaderName].ToString();
            },
            NullLogger<CorrelationIdMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        return (context, captured);
    }

    /// <summary>
    /// A handler that answers with the prepared responses, one per call.
    /// </summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly Queue<Func<int, HttpResponseMessage>> _responses;

        public CountingHandler(params Func<int, HttpResponseMessage>[] responses)
        {
            _responses = new Queue<Func<int, HttpResponseMessage>>(responses);
        }

        public int Calls { get; private set; }

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;

            if (_responses.Count > 0)
            {
                // The factory receives the 1-based number of the attempt, so a
                // test can answer differently on the first and the second call.
                return Task.FromResult(_responses.Dequeue()(Calls));
            }

            // The queue is empty: keep answering with a success.
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
