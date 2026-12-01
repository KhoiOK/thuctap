using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace UserManagement.Api.Middleware;

/// <summary>
/// Turns a failed authorization into a proper RFC 7807 answer.
///
/// <para>
/// Without this middleware ASP.NET Core answers a bare 401 with an empty body (and a
/// 403 for the authorization failures). The frontend could not tell "you are not logged
/// in" from "you are not allowed to do this", so it could not redirect the user to the
/// login page. Now both answers carry a ProblemDetails body with a stable
/// <c>type</c>, and the answer says which of the two happened.
/// </para>
/// </summary>
public sealed class AuthorizationFailureHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly ProblemDetailsFactory _problemDetailsFactory;
    private readonly ILogger<AuthorizationFailureHandler> _logger;

    public AuthorizationFailureHandler(
        ProblemDetailsFactory problemDetailsFactory,
        ILogger<AuthorizationFailureHandler> logger)
    {
        _problemDetailsFactory = problemDetailsFactory;
        _logger = logger;
    }

    public async Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Succeeded)
        {
            await next(context);
            return;
        }

        var forbidden = authorizeResult.Challenged == false && authorizeResult.Forbidden == true;

        var statusCode = forbidden
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status401Unauthorized;

        var title = forbidden
            ? "Bạn không có quyền thực hiện thao tác này."
            : "Bạn chưa đăng nhập hoặc phiên đăng nhập đã hết hạn.";

        // The WWW-Authenticate header is what a client uses to detect that it must
        // (re-)authenticate.
        if (!forbidden)
        {
            context.Response.Headers["WWW-Authenticate"] = "Bearer";
        }

        _logger.LogInformation(
            "An authorization check failed: {Status} ({Method} {Path}).",
            statusCode, context.Request.Method, context.Request.Path);

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";

        var problem = _problemDetailsFactory.CreateProblemDetails(
            context,
            statusCode: statusCode,
            title: title,
            type: statusCode == StatusCodes.Status401Unauthorized
                ? "https://tools.ietf.org/html/rfc9110#section-15.5.2"
                : "https://tools.ietf.org/html/rfc9110#section-15.5.4");

        problem.Extensions["traceId"] = context.TraceIdentifier;

        await context.Response.WriteAsJsonAsync(
            problem,
            options: null,
            contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }
}
