using System.Text.Json;
using FluentAssertions;
using UserManagement.Web.Services;
using UserManagement.Web.ViewModels.Users;
using Xunit;

namespace UserManagement.Web.Tests.ViewModel;

/// <summary>
/// Tests for the OCR processing history panel (Phase 9, F-03).
///
/// The history is a list of EVENTS. The frontend has three jobs: count the
/// successes and the failures, compute the average duration, and turn the
/// outcome codes into sentences an operator can act on.
/// </summary>
public class OcrHistoryViewModelTests
{
    private static OcrScanHistoryItemDto Item(
        string outcome,
        int? processingTimeMs = null,
        string? qualityLevel = null,
        DateTime? scannedAtUtc = null)
        => new(
            Guid.NewGuid(),
            scannedAtUtc ?? DateTime.UtcNow,
            outcome,
            "Completed",
            processingTimeMs,
            "CCCD",
            qualityLevel,
            null,
            null);

    // ---------- the counters ----------

    /// <summary>
    /// An empty history is empty, and it does not crash the counters.
    /// </summary>
    [Fact]
    public void An_Empty_History_Is_Empty()
    {
        var vm = new OcrHistoryViewModel();

        vm.IsEmpty.Should().BeTrue();
        vm.SuccessCount.Should().Be(0);
        vm.FailureCount.Should().Be(0);
        vm.AverageDurationMs.Should().BeNull();
    }

    /// <summary>
    /// The successes and the failures are counted apart.
    /// </summary>
    [Fact]
    public void The_Successes_And_The_Failures_Are_Counted_Apart()
    {
        var vm = new OcrHistoryViewModel
        {
            Items = new[]
            {
                Item(OcrHistoryOutcomes.Success),
                Item(OcrHistoryOutcomes.Success),
                Item(OcrHistoryOutcomes.Unreadable),
                Item(OcrHistoryOutcomes.Busy)
            }
        };

        vm.SuccessCount.Should().Be(2);
        vm.FailureCount.Should().Be(2);
    }

    // ---------- the average duration ----------

    /// <summary>
    /// The average duration is computed over the scans that reached the engine.
    /// </summary>
    [Fact]
    public void The_Average_Duration_Is_Computed_Over_The_Scans_That_Ran()
    {
        var vm = new OcrHistoryViewModel
        {
            Items = new[]
            {
                Item(OcrHistoryOutcomes.Success, 100),
                Item(OcrHistoryOutcomes.Success, 300)
            }
        };

        vm.AverageDurationMs.Should().Be(200);
    }

    /// <summary>
    /// A scan that never reached the engine has no meaningful duration.
    /// </summary>
    /// <remarks>
    /// A scan that was refused because the engine was busy was rejected BEFORE
    /// the inference. Including it would drag the average down and make a
    /// healthy engine look slow.
    /// </remarks>
    [Fact]
    public void A_Scan_Without_A_Duration_Does_Not_Drag_The_Average_Down()
    {
        var vm = new OcrHistoryViewModel
        {
            Items = new[]
            {
                Item(OcrHistoryOutcomes.Success, 200),
                Item(OcrHistoryOutcomes.Busy, null)
            }
        };

        vm.AverageDurationMs.Should().Be(200);
    }

    /// <summary>
    /// A history of scans that never ran has no average at all.
    /// </summary>
    [Fact]
    public void A_History_Without_Any_Duration_Has_No_Average()
    {
        var vm = new OcrHistoryViewModel
        {
            Items = new[] { Item(OcrHistoryOutcomes.Busy, null) }
        };

        vm.AverageDurationMs.Should().BeNull();
    }

    // ---------- the labels ----------

    /// <summary>
    /// Every outcome of the enumeration becomes a sentence, not a machine code.
    /// </summary>
    [Theory]
    [InlineData(OcrHistoryOutcomes.Success)]
    [InlineData(OcrHistoryOutcomes.Unreadable)]
    [InlineData(OcrHistoryOutcomes.TooLarge)]
    [InlineData(OcrHistoryOutcomes.Busy)]
    [InlineData(OcrHistoryOutcomes.Timeout)]
    [InlineData(OcrHistoryOutcomes.Unreachable)]
    [InlineData(OcrHistoryOutcomes.UnsupportedMedia)]
    [InlineData(OcrHistoryOutcomes.Error)]
    public void Every_Outcome_Becomes_A_Sentence(string outcome)
    {
        var label = OcrHistoryViewModel.OutcomeLabel(outcome);

        label.Should().NotBeEmpty();
        label.Should().NotBe(outcome, "the operator must read a sentence, not a machine code.");
    }

    /// <summary>
    /// An outcome the frontend does not know is shown as-is, not hidden.
    /// </summary>
    /// <remarks>
    /// The outcome is a closed enumeration on the API, but the frontend must not
    /// hide a value it does not recognize: a new outcome must be visible, so the
    /// operator sees that something happened.
    /// </remarks>
    [Fact]
    public void An_Unknown_Outcome_Is_Shown_As_Is()
    {
        OcrHistoryViewModel.OutcomeLabel("some-future-outcome").Should().Be("some-future-outcome");
        OcrHistoryViewModel.OutcomeLabel(null).Should().Be("—");
    }

    /// <summary>
    /// The badge groups the outcomes by who has to fix them.
    /// </summary>
    /// <remarks>
    /// Three groups, and the distinction matters: it worked, it was the user's
    /// fault (a bad photo), or it was our fault (the engine was busy or
    /// unreachable). The last two need completely different reactions.
    /// </remarks>
    [Theory]
    [InlineData(OcrHistoryOutcomes.Success, "ocr-outcome-ok")]
    [InlineData(OcrHistoryOutcomes.Unreadable, "ocr-outcome-warn")]
    [InlineData(OcrHistoryOutcomes.TooLarge, "ocr-outcome-warn")]
    [InlineData(OcrHistoryOutcomes.UnsupportedMedia, "ocr-outcome-warn")]
    [InlineData(OcrHistoryOutcomes.Busy, "ocr-outcome-bad")]
    [InlineData(OcrHistoryOutcomes.Timeout, "ocr-outcome-bad")]
    [InlineData(OcrHistoryOutcomes.Unreachable, "ocr-outcome-bad")]
    [InlineData(OcrHistoryOutcomes.Error, "ocr-outcome-bad")]
    public void The_Badge_Groups_The_Outcomes(string outcome, string expected)
    {
        OcrHistoryViewModel.OutcomeBadgeClass(outcome).Should().EndWith(expected);
    }

    /// <summary>
    /// Every outcome must have a badge class that actually exists in the CSS.
    /// </summary>
    /// <remarks>
    /// A badge with a class that does not exist is an invisible badge: the
    /// outcome would silently disappear from the panel.
    /// </remarks>
    [Fact]
    public void Every_Outcome_Has_A_Badge_Class_That_Exists()
    {
        var known = new[]
        {
            OcrHistoryOutcomes.Success, OcrHistoryOutcomes.Unreadable, OcrHistoryOutcomes.TooLarge,
            OcrHistoryOutcomes.Busy, OcrHistoryOutcomes.Timeout, OcrHistoryOutcomes.Unreachable,
            OcrHistoryOutcomes.UnsupportedMedia, OcrHistoryOutcomes.Error
        };

        foreach (var outcome in known)
        {
            var cssClass = OcrHistoryViewModel.OutcomeBadgeClass(outcome);
            cssClass.Should().Contain("ocr-outcome-");
        }
    }

    // ---------- the document type ----------

    /// <summary>
    /// The API sends the name of the enum in lower case; the panel must show the
    /// usual "CCCD" and not "cccd".
    /// </summary>
    [Theory]
    [InlineData("cccd", "CCCD")]
    [InlineData("cmnd", "CMND")]
    [InlineData("passport", "Passport")]
    public void The_Document_Type_Is_Labelled(string raw, string expected)
    {
        OcrHistoryViewModel.DocumentTypeLabel(raw).Should().Be(expected);
    }

    /// <summary>
    /// A document type the frontend does not know is shown as-is.
    /// </summary>
    [Fact]
    public void An_Unknown_Document_Type_Is_Shown_As_Is()
    {
        OcrHistoryViewModel.DocumentTypeLabel("future-type").Should().Be("future-type");
        OcrHistoryViewModel.DocumentTypeLabel(null).Should().Be("—");
    }

    // ---------- the wire format ----------
    /// <summary>
    /// The history must survive the JSON round trip with the API.
    /// </summary>
    /// <remarks>
    /// The API sends camel case. A mismatch of the case would silently produce
    /// empty fields, and the panel would show a history with no outcome and no
    /// date - and nobody would notice.
    /// </remarks>
    [Fact]
    public void The_History_Survives_The_Json_Round_Trip()
    {
        const string json = """
        [
          {
            "scanId": "11111111-1111-1111-1111-111111111111",
            "scannedAtUtc": "2026-12-08T04:00:00Z",
            "outcome": "unreadable",
            "status": "Failed",
            "processingTimeMs": 850,
            "documentType": "CCCD",
            "qualityLevel": "poor",
            "documentId": null,
            "errorMessage": "Không đọc được vùng chữ."
          }
        ]
        """;

        var dto = JsonSerializer.Deserialize<List<OcrScanHistoryItemDto>>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        dto.Should().NotBeNull();
        dto.Should().ContainSingle();
        dto![0].Outcome.Should().Be("unreadable");
        dto[0].Status.Should().Be("Failed");
        dto[0].ProcessingTimeMs.Should().Be(850);
        dto[0].DocumentType.Should().Be("CCCD");
        dto[0].QualityLevel.Should().Be("poor");
        dto[0].ErrorMessage.Should().Be("Không đọc được vùng chữ.");
    }

    /// <summary>
    /// A history entry without a duration or a quality must still deserialize.
    /// </summary>
    /// <remarks>
    /// A failed scan that never reached the engine has no duration, and an older
    /// record has no quality. Neither is an error.
    /// </remarks>
    [Fact]
    public void An_Entry_Without_A_Duration_Or_A_Quality_Still_Deserializes()
    {
        const string json = """
        [
          {
            "scanId": "11111111-1111-1111-1111-111111111111",
            "scannedAtUtc": "2026-12-08T04:00:00Z",
            "outcome": "busy",
            "status": "Failed",
            "documentType": "CCCD"
          }
        ]
        """;

        var dto = JsonSerializer.Deserialize<List<OcrScanHistoryItemDto>>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        dto.Should().NotBeNull();
        dto![0].ProcessingTimeMs.Should().BeNull();
        dto[0].QualityLevel.Should().BeNull();
    }
}
