using Microsoft.AspNetCore.Mvc;
using UserManagement.Api.Ocr;

namespace UserManagement.Api.Controllers;

/// <summary>
/// Builds the Problem Details response of an OCR failure, with the quality of the
/// photo when the engine reported one (Phase 9, F-02).
/// </summary>
/// <remarks>
/// <para>
/// The quality is attached as an <b>extension</b> of the Problem Details, not as a
/// replacement of it. The RFC 7807 shape stays intact - the client can still read
/// the title and the detail - and the quality travels next to it.
/// </para>
/// <para>
/// This matters most for the "unreadable" case: that is exactly the moment the
/// administrator needs to know WHY. Without the quality, the answer would be
/// "nothing could be read", and the user would have to guess whether the photo
/// was blurry, dark or cut off. With it, the answer is "the photo is blurry".
/// </para>
/// <para>
/// Nothing here holds personal data: the quality is a score, a level and a list
/// of issue codes.
/// </para>
/// </remarks>
internal static class OcrProblem
{
    /// <summary>
    /// The name of the extension that carries the quality of the photo.
    /// </summary>
    public const string QualityExtension = "quality";

    /// <summary>
    /// Builds the 400 answer of an unreadable photo.
    /// </summary>
    public static ObjectResult Unreadable(OcrUnreadableException exception)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "Không đọc được thông tin giấy tờ.",
            Detail = exception.Message,
            Type = "https://tools.ietf.org/html/rfc9110#section-15.5.1"
        };

        var quality = OcrImageQuality.FromEngine(exception.Quality);

        if (quality is not null)
        {
            problem.Extensions[QualityExtension] = quality;
        }

        return new ObjectResult(problem) { StatusCode = problem.Status };
    }
}
