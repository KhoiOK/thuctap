using System.Net.Http.Headers;
using UserManagement.Web.Middleware;

namespace UserManagement.Web.Http;

/// <summary>
/// Forwards the **correlation id** of the current request to the API.
/// </summary>
/// <remarks>
/// <para>
/// The Web tier is the entry point of a user action. Without this handler, the
/// log of the Web and the log of the API describe the same action with two
/// different identifiers, and joining them means guessing from the timestamps.
/// With it, one id follows the action from the browser to the API, and from
/// the API to the OCR service and to Cloudinary.
/// </para>
/// <para>
/// The handler is a no-op outside of a request (a hosted service), where there
/// is no correlation id to forward.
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
            && !request.Headers.Contains(CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, correlationId);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
