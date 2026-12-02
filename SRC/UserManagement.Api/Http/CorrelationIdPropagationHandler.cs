using System.Net.Http.Headers;

namespace UserManagement.Api.Http;

/// <summary>
/// A delegating handler that forwards the **correlation id** of the current
/// request to the outbound HTTP call.
/// </summary>
/// <remarks>
/// <para>
/// The correlation id is read from <see cref="Middleware.CorrelationIdMiddleware.HeaderName"/>
/// in the current request and copied into the outbound request, so the trace of
/// an API call and the trace of the OCR service call (or the Cloudinary call)
/// can be joined afterwards.
/// </para>
/// <para>
/// The handler is a no-op outside of a request (a background job, a hosted
/// service), where there is no correlation id to forward.
/// </para>
/// </remarks>
public sealed class CorrelationIdPropagationHandler : DelegatingHandler
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CorrelationIdPropagationHandler(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var correlationId = _httpContextAccessor.HttpContext?.TraceIdentifier;

        if (!string.IsNullOrWhiteSpace(correlationId)
            && !request.Headers.Contains(Middleware.CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.TryAddWithoutValidation(
                Middleware.CorrelationIdMiddleware.HeaderName,
                correlationId);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
