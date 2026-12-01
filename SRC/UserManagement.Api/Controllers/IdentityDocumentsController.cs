using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using UserManagement.Api.Auth;
using UserManagement.Api.DTOs.Users.IdentityDocuments;
using UserManagement.Api.Exceptions;
using UserManagement.Api.Services;

namespace UserManagement.Api.Controllers;

/// <summary>
/// Identity documents management for a user (API-06 to API-11). All endpoints are nested
/// under <c>/api/v1/users/{userId}/identity-documents</c> per API-Spec §3.
///
/// <para>
/// <b>Authorization (Phase 1).</b> Every route carries a <c>userId</c>, and the
/// ownership is checked on EVERY action through
/// <see cref="AppControllerBase.EnsureCallerOwns(Guid)"/>. The id in the URL is never
/// trusted on its own - without this check the endpoint URL was a capability: knowing
/// a user id + a document id was enough to read somebody else's identity scan.
/// </para>
/// </summary>
[ApiController]
[Route("api/v1/users/{userId:guid}/identity-documents")]
[Consumes("application/json")]
[Authorize(Policy = AppPolicies.Authenticated)]
[EnableRateLimiting(RateLimitPolicies.Api)]
public class IdentityDocumentsController : AppControllerBase
{
    private readonly IIdentityDocumentService _service;
    private readonly ILogger<IdentityDocumentsController> _logger;

    public IdentityDocumentsController(IIdentityDocumentService service, ILogger<IdentityDocumentsController> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>API-06: list all identity documents for a user.</summary>
    [HttpGet(Name = "ListIdentityDocuments")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(
        [FromRoute] Guid userId,
        CancellationToken cancellationToken)
    {
        EnsureCallerOwns(userId);
        var docs = await _service.ListAsync(userId, cancellationToken);
        return Ok(docs);
    }

    /// <summary>API-11: get a single identity document.</summary>
    [HttpGet("{documentId:guid}", Name = "GetIdentityDocument")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(
        [FromRoute] Guid userId,
        [FromRoute] Guid documentId,
        CancellationToken cancellationToken)
    {
        EnsureCallerOwns(userId);
        var doc = await _service.GetByIdAsync(userId, documentId, cancellationToken);
        return Ok(doc);
    }

    /// <summary>API-07: create an identity document with multipart upload.</summary>
    [HttpPost(Name = "CreateIdentityDocument")]
    [Consumes("multipart/form-data")]
    [EnableRateLimiting(RateLimitPolicies.Upload)]
    [RequestSizeLimit(15_000_000)] // 2x 5MB images + form fields
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create(
        [FromRoute] Guid userId,
        [FromForm] CreateIdentityDocumentRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCallerOwns(userId);
        var created = await _service.CreateAsync(userId, request, cancellationToken);
        return CreatedAtAction(
            nameof(GetById),
            new { userId, documentId = created.Id },
            created);
    }

    /// <summary>API-08: replace an identity document's metadata and optionally its images.</summary>
    [HttpPut("{documentId:guid}", Name = "UpdateIdentityDocument")]
    [Consumes("multipart/form-data")]
    [EnableRateLimiting(RateLimitPolicies.Upload)]
    [RequestSizeLimit(15_000_000)] // 2x 5MB images + form fields
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Update(
        [FromRoute] Guid userId,
        [FromRoute] Guid documentId,
        [FromForm] UpdateIdentityDocumentRequest request,
        CancellationToken cancellationToken)
    {
        EnsureCallerOwns(userId);
        var updated = await _service.UpdateAsync(userId, documentId, request, cancellationToken);
        return Ok(updated);
    }

    /// <summary>API-09: delete an identity document and its files.</summary>
    [HttpDelete("{documentId:guid}", Name = "DeleteIdentityDocument")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(
        [FromRoute] Guid userId,
        [FromRoute] Guid documentId,
        CancellationToken cancellationToken)
    {
        EnsureCallerOwns(userId);
        await _service.DeleteAsync(userId, documentId, cancellationToken);
        return NoContent();
    }

    /// <summary>API-10: stream a document image, with ETag/If-None-Match support (304 Not Modified).</summary>
    ///
    /// <para>
    /// <b>This is the most sensitive endpoint of the API</b> - it serves the identity
    /// scan itself. The ownership is checked before the image is opened, so knowing the
    /// URL is not enough.
    /// </para>
    [HttpGet("{documentId:guid}/images/{side}", Name = "GetIdentityDocumentImage")]
    [Produces("image/jpeg", "image/png")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetImage(
        [FromRoute] Guid userId,
        [FromRoute] Guid documentId,
        [FromRoute] string side,
        CancellationToken cancellationToken)
    {
        if (side is not ("front" or "back"))
        {
            return NotFound();
        }

        // The ownership check comes FIRST - before the document is even looked up.
        EnsureCallerOwns(userId);

        var result = await _service.OpenImageAsync(userId, documentId, side, cancellationToken);
        if (result is null)
        {
            return NotFound();
        }

        // SRS v2.0 §6.1: every image view MUST be logged (timestamp, source address,
        // userId, documentId, side). The document number is never written to the log.
        LogImageAccess(userId, documentId, side, result.ETag);

        Response.Headers[HeaderNames.ETag] = result.ETag;
        Response.Headers[HeaderNames.LastModified] = result.LastModifiedUtc.ToString("R");
        // SRS v2.0 §4.3 #10 - the image must always be the newest version.
        Response.Headers[HeaderNames.CacheControl] = "private, no-cache";

        var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
        if (!string.IsNullOrEmpty(ifNoneMatch))
        {
            var clientTag = ifNoneMatch.Trim();
            if (string.Equals(clientTag, result.ETag, StringComparison.Ordinal)
                || clientTag == "*")
            {
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        return File(result.Stream, result.ContentType);
    }

    /// <summary>
    /// Writes the mandatory image-access audit entry. The client IP is taken from
    /// <c>X-Forwarded-For</c> when a reverse proxy is in front of the API.
    /// </summary>
    private void LogImageAccess(Guid userId, Guid documentId, string side, string etag)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var forwarded = Request.Headers["X-Forwarded-For"].ToString();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            remoteIp = forwarded.Split(',')[0].Trim();
        }

        _logger.LogInformation(
            "Image access: userId={UserId} documentId={DocumentId} side={Side} ip={RemoteIp} etag={ETag} account={AccountId} role={Role}",
            userId, documentId, side, remoteIp, etag,
            User.GetAccountId(), CallerIsAdmin ? AppRoles.Admin : AppRoles.User);
    }
}
