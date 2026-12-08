using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Ocr;
using Xunit;

namespace UserManagement.Api.Tests.Phase9;

/// <summary>
/// Tests for the reading of the quality of the photo out of an ERROR body
/// (Phase 9, F-02).
///
/// <para>
/// This is the case that matters most. The OCR engine answers 422 when it could
/// not read the photo - and that answer carries the quality, because it is
/// exactly when the administrator needs to know WHY. Without this, the quality
/// would only ever reach the user in the cases that already worked, and the
/// "unreadable" case would stay a bare "nothing could be read".
/// </para>
/// </summary>
public class PaddleOcrClientQualityTests
{
    /// <summary>
    /// An HTTP handler that answers with a fixed status and body.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StubHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            };

            return Task.FromResult(response);
        }
    }

    private static PaddleOcrClient CreateClient(HttpStatusCode status, string body)
    {
        var http = new HttpClient(new StubHandler(status, body))
        {
            BaseAddress = new Uri("http://ocr.test")
        };

        var options = Options.Create(new OcrOptions { BaseUrl = "http://ocr.test" });

        return new PaddleOcrClient(http, options, NullLogger<PaddleOcrClient>.Instance);
    }

    private static Stream EmptyImage() => new MemoryStream(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

    /// <summary>
    /// The quality of an unreadable photo must survive the 422.
    /// </summary>
    [Fact]
    public async Task The_Quality_Of_An_Unreadable_Photo_Is_Carried_By_The_Exception()
    {
        const string body = """
        {
          "success": false,
          "error": "Không nhận dạng được vùng chữ trên ảnh mặt trước.",
          "quality": {
            "score": 0.19,
            "level": "unusable",
            "issues": [ "blurry", "too-dark" ],
            "sharpness": 0.01,
            "brightness": 0.09,
            "contrast": 0.05,
            "coverage": 0.11
          }
        }
        """;

        var client = CreateClient(HttpStatusCode.UnprocessableEntity, body);

        Func<Task> act = async () => await client.RecognizeAsync(
            EmptyImage(), EmptyImage(), "CCCD", CancellationToken.None);

        var exception = await act.Should().ThrowAsync<OcrUnreadableException>();
        exception.Which.Quality.Should().NotBeNull();
        exception.Which.Quality!.Level.Should().Be("unusable");
        exception.Which.Quality.Score.Should().BeApproximately(0.19, 0.001);
        exception.Which.Quality.Issues.Should().BeEquivalentTo(new[] { "blurry", "too-dark" });
    }

    /// <summary>
    /// An error body without a quality is not an error: the exception simply has
    /// no quality.
    /// </summary>
    /// <remarks>
    /// That is the contract with an older engine: the quality is an addition,
    /// never a requirement.
    /// </remarks>
    [Fact]
    public async Task An_Error_Without_A_Quality_Still_Throws_An_Unreadable()
    {
        const string body = """
        {
          "success": false,
          "error": "Không nhận dạng được vùng chữ trên ảnh mặt trước."
        }
        """;

        var client = CreateClient(HttpStatusCode.UnprocessableEntity, body);

        Func<Task> act = async () => await client.RecognizeAsync(
            EmptyImage(), EmptyImage(), "CCCD", CancellationToken.None);

        var exception = await act.Should().ThrowAsync<OcrUnreadableException>();
        exception.Which.Quality.Should().BeNull();
    }

    /// <summary>
    /// A body that is not JSON at all must not break the error path.
    /// </summary>
    [Fact]
    public async Task A_Body_That_Is_Not_Json_Does_Not_Break_The_Error_Path()
    {
        var client = CreateClient(HttpStatusCode.UnprocessableEntity, "<html>gateway timeout</html>");

        Func<Task> act = async () => await client.RecognizeAsync(
            EmptyImage(), EmptyImage(), "CCCD", CancellationToken.None);

        var exception = await act.Should().ThrowAsync<OcrUnreadableException>();
        exception.Which.Quality.Should().BeNull();
    }

    /// <summary>
    /// The quality of a SUCCESSFUL scan must reach the caller too.
    /// </summary>
    [Fact]
    public async Task The_Quality_Of_A_Successful_Scan_Is_Returned()
    {
        const string body = """
        {
          "success": true,
          "engine": "paddleocr-3.2.0",
          "documentType": "CCCD",
          "processingTimeMs": 900,
          "fields": {},
          "rawText": {},
          "quality": {
            "score": 0.91,
            "level": "good",
            "issues": [],
            "sharpness": 2.4,
            "brightness": 0.7,
            "contrast": 0.85,
            "coverage": 0.8
          }
        }
        """;

        var client = CreateClient(HttpStatusCode.OK, body);

        var result = await client.RecognizeAsync(
            EmptyImage(), EmptyImage(), "CCCD", CancellationToken.None);

        result.Quality.Should().NotBeNull();
        result.Quality!.Level.Should().Be("good");
        result.Quality.Score.Should().BeApproximately(0.91, 0.001);
    }
}
