using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.DTOs.Users.IdentityDocuments;
using UserManagement.Api.Entities;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;
using ApiIntegrationCollection = UserManagement.Api.Tests.Controllers.ApiIntegrationCollection;

namespace UserManagement.Api.Tests.Phase9;

/// <summary>
/// Tests for the OCR processing history (Phase 9, F-03).
///
/// The history answers one question: <b>what happened to each scan attempt?</b>
/// Its whole value is the OUTCOME - without it, every failure would read the
/// same ("it failed"), and the operator could not tell a bad photo from a
/// saturated engine from a network problem.
///
/// These tests therefore check three things:
///
/// 1. the outcome and the quality level are persisted on the scan record,
/// 2. the history returns the events and NEVER the personal data,
/// 3. the enumeration stays closed - a typo must not become a new bucket.
/// </summary>
[Collection(nameof(ApiIntegrationCollection))]
public class OcrScanHistoryTests : MongoTestBase
{
    // ---------- test doubles ----------

    private sealed class RecordingCloudinary : ICloudinaryStorage
    {
        public bool IsConfigured => true;

        public Task<CloudinaryUploadResult> UploadAsync(
            string folder, string fileNamePrefix, Stream source, string contentType,
            CancellationToken cancellationToken)
            => Task.FromResult(new CloudinaryUploadResult($"{folder}/{fileNamePrefix}", 1, contentType, 3, 640, 480));

        public Task<CloudinaryUploadResult> MoveAsync(
            string sourcePublicId, string targetFolder, CancellationToken cancellationToken)
            => Task.FromResult(new CloudinaryUploadResult($"{targetFolder}/moved", 1, "image/jpeg", 3, 640, 480));

        public Task<IReadOnlyList<string>> DeleteAsync(IEnumerable<string> publicIds, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public string BuildDeliveryUrl(string publicId) => $"https://res.cloudinary.com/test/{publicId}";

        public Task<CloudinaryDownloadResult?> DownloadAsync(string publicId, CancellationToken cancellationToken)
            => Task.FromResult<CloudinaryDownloadResult?>(null);

        public Task<IReadOnlyList<CloudinaryAssetInfo>> ListAssetsAsync(
            string folder, int maxResults = 200, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CloudinaryAssetInfo>>(Array.Empty<CloudinaryAssetInfo>());
    }

    /// <summary>
    /// An OCR engine double that succeeds, or fails with a given outcome.
    /// </summary>
    private sealed class StubOcrClient : IPaddleOcrClient
    {
        private readonly Exception? _failure;

        public StubOcrClient(Exception? failure = null)
        {
            _failure = failure;
        }

        public Task<PaddleOcrResponse> RecognizeAsync(
            Stream frontImage, Stream backImage, string documentType, CancellationToken cancellationToken)
        {
            if (_failure is not null)
            {
                throw _failure;
            }

            return Task.FromResult(new PaddleOcrResponse
            {
                Success = true,
                Engine = "stub",
                DocumentType = documentType,
                ProcessingTimeMs = 42,
                RawText = new Dictionary<string, string> { ["front"] = "SỐ: 079095001234" },
                Fields = new Dictionary<string, PaddleOcrField>
                {
                    ["documentNumber"] = new PaddleOcrField { Value = "079095001234", Confidence = 0.98, Source = "front" }
                },
                Warnings = new List<string>()
            });
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<OcrServiceHealth> GetHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new OcrServiceHealth(true, "ready", null));
    }

    private OcrService CreateService(IPaddleOcrClient ocrClient)
    {
        var ocrOptions = Options.Create(new OcrOptions { Enabled = true, MinConfidence = 0.6 });
        var transactions = new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance);
        var cloudinary = new RecordingCloudinary();

        return new OcrService(
            Users,
            Documents,
            Scans,
            transactions,
            ocrClient,
            cloudinary,
            new TestFileDeletionService(cloudinary),
            new OcrNormalizer(ocrOptions, TimeProvider.System),
            new ImageValidator(
                Options.Create(new FileStorageOptions
                {
                    RootPath = Path.GetTempPath(),
                    MaxFileSizeBytes = 5_000_000,
                    MaxPixelSize = 8000
                }),
                NullLogger<ImageValidator>.Instance),
            ocrOptions,
            Options.Create(new CloudinaryOptions { TemporaryImageLifetime = TimeSpan.FromHours(24) }),
            NullLogger<OcrService>.Instance,
            TimeProvider.System);
    }

    private static FormFile CreateImageFile(string name = "front.png")
    {
        var bytes = TestImageFactory.CreatePng(100, 100, 0, 0, 255);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "image", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        };
    }

    private async Task<User> SeedUserAsync()
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = "Nguyễn Văn Lịch Sử",
            FullNameSearch = "nguyen van lich su",
            Email = $"history_{Guid.NewGuid():N}@example.com",
            PhoneNumber = "0900000000",
            Gender = Entities.Gender.Male,
            CreatedAt = DateTime.UtcNow
        };
        await Users.InsertAsync(user);
        return user;
    }

    // ---------- the enumeration is closed ----------

    /// <summary>
    /// The set of outcomes must not grow by accident.
    /// </summary>
    /// <remarks>
    /// Every value of the enumeration is also a label of the metric
    /// <c>api_ocr_scans_total</c>. If a value were added here and not there, the
    /// metric and the history would disagree - and the dashboard of F-04 reads
    /// the history while the operator reads the metric.
    /// </remarks>
    [Fact]
    public void The_Outcome_Enumeration_Is_Closed()
    {
        OcrScanOutcome.All.Should().BeEquivalentTo(new[]
        {
            "success", "unreadable", "too_large", "busy", "timeout",
            "unreachable", "unsupported_media", "error"
        });
    }

    /// <summary>
    /// A value that is not part of the enumeration must not be accepted.
    /// </summary>
    /// <remarks>
    /// This guards the boundary of the history: a value that comes from the
    /// database, or from a future version of the engine, must not silently
    /// become a new bucket of the dashboard.
    /// </remarks>
    [Theory]
    [InlineData("success", true)]
    [InlineData("unreadable", true)]
    [InlineData("too_large", true)]
    [InlineData("busy", true)]
    [InlineData("timeout", true)]
    [InlineData("unreachable", true)]
    [InlineData("unsupported_media", true)]
    [InlineData("error", true)]
    [InlineData("SUCCESS", false)]
    [InlineData("unknown", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsKnown_Accepts_Only_The_Enumeration(string? outcome, bool expected)
    {
        OcrScanOutcome.IsKnown(outcome).Should().Be(expected);
    }

    // ---------- the outcome is persisted ----------

    /// <summary>
    /// A successful scan must be persisted with the outcome "success".
    /// </summary>
    [Fact]
    public async Task A_Successful_Scan_Is_Persisted_With_The_Success_Outcome()
    {
        var user = await SeedUserAsync();
        var sut = CreateService(new StubOcrClient());

        await sut.ScanAsync(
            user.Id,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        var scans = await Scans.GetByUserAsync(user.Id, 10, CancellationToken.None);
        scans.Should().ContainSingle();
        scans[0].Outcome.Should().Be(OcrScanOutcome.Success);
        scans[0].Status.Should().Be(OcrScanStatus.Completed);
    }

    /// <summary>
    /// A failed scan must be persisted with the outcome that says WHY it failed.
    /// </summary>
    /// <remarks>
    /// This is the whole point of the feature. Without the outcome, the history
    /// would only say "it failed", and the operator would have no way to tell a
    /// bad photo from a saturated engine.
    /// </remarks>
    [Fact]
    public async Task A_Failed_Scan_Is_Persisted_With_Its_Outcome()
    {
        var user = await SeedUserAsync();
        var sut = CreateService(new StubOcrClient(
            new OcrUnavailableException("Dịch vụ quá tải.") { Outcome = OcrScanOutcome.Busy }));

        await Assert.ThrowsAsync<OcrUnavailableException>(() => sut.ScanAsync(
            user.Id,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None));

        var scans = await Scans.GetByUserAsync(user.Id, 10, CancellationToken.None);
        scans.Should().ContainSingle();
        scans[0].Outcome.Should().Be(OcrScanOutcome.Busy);
        scans[0].Status.Should().Be(OcrScanStatus.Failed);
    }

    /// <summary>
    /// An unreadable scan must carry the quality level of the photo.
    /// </summary>
    /// <remarks>
    /// The quality is what turns "the scan failed" into "the scan failed because
    /// the photo was blurry". It is the reason the history and the quality
    /// warning of F-02 belong together.
    /// </remarks>
    [Fact]
    public async Task An_Unreadable_Scan_Is_Persisted_With_The_Quality_Level()
    {
        var user = await SeedUserAsync();
        var sut = CreateService(new StubOcrClient(
            new OcrUnreadableException("Không đọc được.", new PaddleOcrQuality
            {
                Score = 0.21,
                Level = "poor",
                Issues = new List<string> { "blurry" }
            })
            {
                Outcome = OcrScanOutcome.Unreadable
            }));

        await Assert.ThrowsAsync<OcrUnreadableException>(() => sut.ScanAsync(
            user.Id,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None));

        var scans = await Scans.GetByUserAsync(user.Id, 10, CancellationToken.None);
        scans.Should().ContainSingle();
        scans[0].Outcome.Should().Be(OcrScanOutcome.Unreadable);
        scans[0].QualityLevel.Should().Be("poor");
    }

    // ---------- the history ----------

    /// <summary>
    /// The history must return the events, most recent first.
    /// </summary>
    [Fact]
    public async Task The_History_Returns_The_Events_Most_Recent_First()
    {
        var user = await SeedUserAsync();
        await Scans.InsertAsync(new OcrExtractionResult
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            ScanId = Guid.NewGuid(),
            DocumentType = DocumentType.CCCD,
            Status = OcrScanStatus.Completed,
            Outcome = OcrScanOutcome.Success,
            ProcessingTimeMs = 100,
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            ExpiresAt = DateTime.UtcNow.AddHours(-1)
        });
        await Scans.InsertAsync(new OcrExtractionResult
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            ScanId = Guid.NewGuid(),
            DocumentType = DocumentType.Passport,
            Status = OcrScanStatus.Failed,
            Outcome = OcrScanOutcome.Unreadable,
            QualityLevel = "poor",
            ErrorMessage = "Không đọc được vùng chữ.",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow
        });

        var sut = CreateService(new StubOcrClient());
        var history = await sut.GetHistoryAsync(user.Id, 50, CancellationToken.None);

        history.Should().HaveCount(2);
        history[0].Outcome.Should().Be(OcrScanOutcome.Unreadable);
        history[0].QualityLevel.Should().Be("poor");
        history[0].ErrorMessage.Should().Be("Không đọc được vùng chữ.");
        history[1].Outcome.Should().Be(OcrScanOutcome.Success);
        history[1].ProcessingTimeMs.Should().Be(100);
    }

    /// <summary>
    /// The history must NEVER carry the personal data of the scan.
    /// </summary>
    /// <remarks>
    /// This is the privacy contract of F-03: the history is a list of events, not
    /// a second copy of the recognised text and the extracted values. Those live
    /// in the user's record, where they belong.
    /// </remarks>
    [Fact]
    public async Task The_History_Never_Carries_The_Personal_Data()
    {
        var user = await SeedUserAsync();
        await Scans.InsertAsync(new OcrExtractionResult
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            ScanId = Guid.NewGuid(),
            DocumentType = DocumentType.CCCD,
            Status = OcrScanStatus.Completed,
            Outcome = OcrScanOutcome.Success,
            RawResult = "{\"rawText\":\"SỐ: 079095001234 HỌ: NGUYỄN VĂN A\"}",
            ExtractedFields = "{\"documentNumber\":\"079095001234\"}",
            FrontImagePublicId = "identity-documents/front-secret",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(24)
        });

        var sut = CreateService(new StubOcrClient());
        var history = await sut.GetHistoryAsync(user.Id, 50, CancellationToken.None);

        history.Should().ContainSingle();

        // The DTO has no field that could hold the text or the values at all.
        var serialized = System.Text.Json.JsonSerializer.Serialize(history);
        serialized.Should().NotContain("079095001234");
        serialized.Should().NotContain("NGUYỄN VĂN A");
        serialized.Should().NotContain("front-secret");
        serialized.Should().NotContain("rawText");
        serialized.Should().NotContain("extractedFields");
    }

    /// <summary>
    /// The limit of the history must be respected.
    /// </summary>
    [Fact]
    public async Task The_History_Respects_Its_Limit()
    {
        var user = await SeedUserAsync();
        for (var i = 0; i < 5; i++)
        {
            await Scans.InsertAsync(new OcrExtractionResult
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ScanId = Guid.NewGuid(),
                DocumentType = DocumentType.CCCD,
                Status = OcrScanStatus.Completed,
                Outcome = OcrScanOutcome.Success,
                CreatedAt = DateTime.UtcNow.AddMinutes(-i),
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
        }

        var sut = CreateService(new StubOcrClient());
        var history = await sut.GetHistoryAsync(user.Id, 2, CancellationToken.None);

        history.Should().HaveCount(2);
    }

    /// <summary>
    /// An absurd limit must be clamped, not honoured.
    /// </summary>
    /// <remarks>
    /// The history is a screen, not an export. A caller must not be able to make
    /// the API build a response with thousands of entries.
    /// </remarks>
    [Fact]
    public async Task An_Absurd_Limit_Is_Clamped()
    {
        var user = await SeedUserAsync();
        var sut = CreateService(new StubOcrClient());

        var history = await sut.GetHistoryAsync(user.Id, 100_000, CancellationToken.None);

        history.Should().BeEmpty();
        history.Should().HaveCountLessThanOrEqualTo(200);
    }

    /// <summary>
    /// The history of a user who does not exist must be a 404, not an empty list.
    /// </summary>
    /// <remarks>
    /// An empty list would be ambiguous: it would say "this user has never
    /// scanned anything" when the truth is "this user does not exist". The
    /// caller must be able to tell the two apart.
    /// </remarks>
    [Fact]
    public async Task The_History_Of_An_Unknown_User_Is_Not_Found()
    {
        var sut = CreateService(new StubOcrClient());

        await Assert.ThrowsAsync<Exceptions.NotFoundException>(() =>
            sut.GetHistoryAsync(Guid.NewGuid(), 50, CancellationToken.None));
    }

    /// <summary>
    /// A record written before the outcome existed must still be readable.
    /// </summary>
    /// <remarks>
    /// The outcome was added to the schema in F-03, so the records that were
    /// written before it have no outcome. They must not break the history: the
    /// outcome is derived from the status as a fallback. The fallback cannot
    /// tell "unreadable" from "busy", but it can still tell a success from a
    /// failure.
    /// </remarks>
    [Fact]
    public async Task An_Old_Record_Without_An_Outcome_Still_Reads()
    {
        var user = await SeedUserAsync();
        await Scans.InsertAsync(new OcrExtractionResult
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            ScanId = Guid.NewGuid(),
            DocumentType = DocumentType.CCCD,
            Status = OcrScanStatus.Completed,
            Outcome = null,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddHours(24)
        });

        var sut = CreateService(new StubOcrClient());
        var history = await sut.GetHistoryAsync(user.Id, 50, CancellationToken.None);

        history.Should().ContainSingle();
        history[0].Outcome.Should().Be(OcrScanOutcome.Success);
    }
}
