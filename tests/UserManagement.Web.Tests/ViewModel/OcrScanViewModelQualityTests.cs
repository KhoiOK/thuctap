using System.Text.Json;
using FluentAssertions;
using UserManagement.Web.Services;
using UserManagement.Web.ViewModels.Users;
using Xunit;

namespace UserManagement.Web.Tests.ViewModel;

/// <summary>
/// Tests for the quality badge of the OCR panel (Phase 9, F-02).
///
/// The quality is ADVISORY: it never blocks the scan. The frontend only has to
/// do two things with it - show a badge that says how good the photo was, and
/// translate the issue codes into sentences a user can act on.
/// </summary>
public class OcrScanViewModelQualityTests
{
    private static OcrQualityDto Quality(string level = "good", params string[] issues)
        => new(0.85, level, issues, 0.9, 0.7, 0.8, 0.85);

    // ---------- the badge ----------

    /// <summary>
    /// A scan without a quality shows no badge: an older engine simply has none.
    /// </summary>
    [Fact]
    public void No_Quality_Means_No_Badge()
    {
        var vm = new OcrScanViewModel { Quality = null };

        vm.HasPoorQuality.Should().BeFalse();
        vm.QualityMessages.Should().BeEmpty();
    }

    /// <summary>
    /// A good photo is NOT poor: there is nothing to tell the user.
    /// </summary>
    [Fact]
    public void A_Good_Photo_Is_Not_Poor()
    {
        var vm = new OcrScanViewModel { Quality = Quality(level: "good") };

        vm.HasPoorQuality.Should().BeFalse();
    }

    /// <summary>
    /// The "acceptable" level is NOT poor.
    /// </summary>
    /// <remarks>
    /// A photo that is merely acceptable produced a result that can be reviewed.
    /// Telling the user to retake it would be noise.
    /// </remarks>
    [Fact]
    public void An_Acceptable_Photo_Is_Not_Poor()
    {
        var vm = new OcrScanViewModel { Quality = Quality(level: "acceptable") };

        vm.HasPoorQuality.Should().BeFalse();
    }

    /// <summary>
    /// The "poor" and "unusable" levels deserve the hint.
    /// </summary>
    [Theory]
    [InlineData("poor")]
    [InlineData("unusable")]
    public void A_Poor_Photo_Deserves_The_Hint(string level)
    {
        var vm = new OcrScanViewModel { Quality = Quality(level: level) };

        vm.HasPoorQuality.Should().BeTrue();
    }

    // ---------- the messages ----------

    /// <summary>
    /// Every known issue code becomes a sentence the user can act on.
    /// </summary>
    [Theory]
    [InlineData("blurry")]
    [InlineData("too-dark")]
    [InlineData("overexposed")]
    [InlineData("low-contrast")]
    [InlineData("card-too-small")]
    public void Every_Known_Issue_Code_Becomes_A_Message(string code)
    {
        var vm = new OcrScanViewModel { Quality = Quality(level: "poor", code) };

        vm.QualityMessages.Should().HaveCount(1);
        vm.QualityMessages[0].Should().NotBeEmpty();
        vm.QualityMessages[0].Should().NotContain(code, "the user must read a sentence, not a machine code.");
    }

    /// <summary>
    /// An unknown code is ignored rather than shown raw.
    /// </summary>
    /// <remarks>
    /// The codes come from the API as a closed enumeration, but the frontend must
    /// not show a machine identifier to a user if an engine ever invents a new one.
    /// </remarks>
    [Fact]
    public void An_Unknown_Issue_Code_Is_Ignored()
    {
        var vm = new OcrScanViewModel { Quality = Quality(level: "poor", "some-future-code") };

        vm.QualityMessages.Should().BeEmpty();
    }

    /// <summary>
    /// Several issues produce several messages, in the order of the API.
    /// </summary>
    [Fact]
    public void Several_Issues_Produce_Several_Messages()
    {
        var vm = new OcrScanViewModel
        {
            Quality = Quality(level: "poor", "blurry", "too-dark")
        };

        vm.QualityMessages.Should().HaveCount(2);
        vm.QualityMessages[0].Should().NotBe(vm.QualityMessages[1]);
    }

    // ---------- the wire format ----------

    /// <summary>
    /// The quality must survive the JSON round trip with the API.
    /// </summary>
    /// <remarks>
    /// The API sends the quality in camel case. A mismatch of the case would
    /// silently produce a null quality - the badge would simply never appear,
    /// and nobody would notice.
    /// </remarks>
    [Fact]
    public void The_Quality_Survives_The_Json_Round_Trip()
    {
        const string json = """
        {
          "scanId": "11111111-1111-1111-1111-111111111111",
          "documentType": "CCCD",
          "fields": {},
          "warnings": [],
          "processingTimeMs": 120,
          "quality": {
            "score": 0.31,
            "level": "poor",
            "issues": [ "blurry", "card-too-small" ],
            "sharpness": 0.04,
            "brightness": 0.15,
            "contrast": 0.22,
            "coverage": 0.19
          }
        }
        """;

        var dto = JsonSerializer.Deserialize<OcrScanResponseDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        dto.Should().NotBeNull();
        dto!.Quality.Should().NotBeNull();
        dto.Quality!.Level.Should().Be("poor");
        dto.Quality.Score.Should().BeApproximately(0.31, 0.001);
        dto.Quality.Issues.Should().BeEquivalentTo(new[] { "blurry", "card-too-small" });
        dto.Quality.Sharpness.Should().BeApproximately(0.04, 0.001);
        dto.Quality.Brightness.Should().BeApproximately(0.15, 0.001);
        dto.Quality.Contrast.Should().BeApproximately(0.22, 0.001);
        dto.Quality.Coverage.Should().BeApproximately(0.19, 0.001);
    }

    /// <summary>
    /// A response without a quality must still deserialize.
    /// </summary>
    /// <remarks>
    /// That is the contract with an older engine: the quality is an addition,
    /// never a requirement.
    /// </remarks>
    [Fact]
    public void A_Response_Without_A_Quality_Still_Deserializes()
    {
        const string json = """
        {
          "scanId": "11111111-1111-1111-1111-111111111111",
          "documentType": "CCCD",
          "fields": {},
          "warnings": [],
          "processingTimeMs": 120
        }
        """;

        var dto = JsonSerializer.Deserialize<OcrScanResponseDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        dto.Should().NotBeNull();
        dto!.Quality.Should().BeNull();
    }
}
