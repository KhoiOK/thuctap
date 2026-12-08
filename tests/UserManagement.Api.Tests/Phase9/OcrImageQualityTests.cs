using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.DTOs.Users.IdentityDocuments;
using UserManagement.Api.Entities;
using UserManagement.Api.Exceptions;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;
using ApiIntegrationCollection = UserManagement.Api.Tests.Controllers.ApiIntegrationCollection;

namespace UserManagement.Api.Tests.Phase9;

/// <summary>
/// Tests for the image quality warning (Phase 9, F-02).
///
/// The quality is ADVISORY: it never blocks a scan. Its whole purpose is to explain
/// an empty result - "the photo is blurry" instead of a form with no values and no
/// explanation. These tests therefore check three things:
///
/// 1. the quality of the engine reaches the caller,
/// 2. a missing quality (an older engine) is NOT an error,
/// 3. a poor quality never prevents the fields from being returned.
/// </summary>
[Collection(nameof(ApiIntegrationCollection))]
public class OcrImageQualityTests : MongoTestBase
{
    // ---------- test doubles ----------

    /// <summary>
    /// A Cloudinary double that records the uploads and never fails.
    /// </summary>
    private sealed class RecordingCloudinary : ICloudinaryStorage
    {
        public bool IsConfigured => true;

        public List<string> Uploads { get; } = new();

        public Task<CloudinaryUploadResult> UploadAsync(
            string folder, string fileNamePrefix, Stream source, string contentType,
            CancellationToken cancellationToken)
        {
            Uploads.Add($"{folder}/{fileNamePrefix}");
            return Task.FromResult(new CloudinaryUploadResult($"{folder}/{fileNamePrefix}", 1, contentType, 3, 640, 480));
        }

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
    /// An OCR engine double that reports a quality (or none at all).
    /// </summary>
    private sealed class StubOcrClient : IPaddleOcrClient
    {
        private readonly PaddleOcrQuality? _quality;

        public StubOcrClient(PaddleOcrQuality? quality = null)
        {
            _quality = quality;
        }

        public Task<PaddleOcrResponse> RecognizeAsync(
            Stream frontImage, Stream backImage, string documentType, CancellationToken cancellationToken)
        {
            return Task.FromResult(new PaddleOcrResponse
            {
                Success = true,
                Engine = "stub",
                DocumentType = documentType,
                ProcessingTimeMs = 42,
                RawText = new Dictionary<string, string>
                {
                    ["front"] = "SỐ: 079095001234\nHỌ VÀ TÊN: NGUYỄN VĂN A"
                },
                Fields = new Dictionary<string, PaddleOcrField>
                {
                    ["documentNumber"] = new PaddleOcrField { Value = "079095001234", Confidence = 0.98, Source = "front" },
                    ["fullName"] = new PaddleOcrField { Value = "NGUYỄN VĂN A", Confidence = 0.95, Source = "front" }
                },
                Warnings = new List<string>(),
                Quality = _quality
            });
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<OcrServiceHealth> GetHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new OcrServiceHealth(true, "ready", null));
    }

    private OcrService CreateService(ICloudinaryStorage cloudinary, IPaddleOcrClient ocrClient)
    {
        var ocrOptions = Options.Create(new OcrOptions { Enabled = true, MinConfidence = 0.6 });
        var transactions = new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance);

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

    private static FormFile CreateImageFile(string name = "front.png", int width = 100, int height = 100)
    {
        var bytes = TestImageFactory.CreatePng(width, height, 0, 0, 255);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "image", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/png"
        };
    }

    private static PaddleOcrQuality PoorQuality() => new()
    {
        Score = 0.22,
        Level = "poor",
        Issues = new List<string> { "blurry", "too-dark" },
        Sharpness = 0.05,
        Brightness = 0.12,
        Contrast = 0.18,
        Coverage = 0.30
    };

    // ---------- tests ----------

    /// <summary>
    /// The quality of the engine must reach the caller of the preview.
    /// </summary>
    [Fact]
    public async Task Preview_Carries_The_Quality_Of_The_Photo()
    {
        var sut = CreateService(new RecordingCloudinary(), new StubOcrClient(PoorQuality()));

        var result = await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        result.Quality.Should().NotBeNull();
        result.Quality!.Level.Should().Be("poor");
        result.Quality.Score.Should().BeApproximately(0.22, 0.001);
        result.Quality.Issues.Should().Contain("blurry");
        result.Quality.Sharpness.Should().BeApproximately(0.05, 0.001);
        result.Quality.Brightness.Should().BeApproximately(0.12, 0.001);
        result.Quality.Contrast.Should().BeApproximately(0.18, 0.001);
        result.Quality.Coverage.Should().BeApproximately(0.30, 0.001);
    }

    /// <summary>
    /// An older engine that does not report a quality must NOT fail the scan.
    /// </summary>
    /// <remarks>
    /// This is the compatibility contract of F-02: the quality is an addition to
    /// the response, not a new requirement of the engine.
    /// </remarks>
    [Fact]
    public async Task Preview_Succeeds_When_The_Engine_Reports_No_Quality()
    {
        var sut = CreateService(new RecordingCloudinary(), new StubOcrClient());

        var result = await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        result.Quality.Should().BeNull("an engine without a quality is not an error.");
        result.Fields.Should().NotBeEmpty("the scan must still produce its fields.");
    }

    /// <summary>
    /// A poor quality must NEVER block the scan: the fields are still returned.
    /// </summary>
    /// <remarks>
    /// This is the whole point of the feature. The quality explains an empty
    /// result; it does not cause one. An administrator who can read a blurry
    /// card must still be allowed to save what they read.
    /// </remarks>
    [Fact]
    public async Task Preview_Still_Returns_The_Fields_When_The_Quality_Is_Poor()
    {
        var sut = CreateService(new RecordingCloudinary(), new StubOcrClient(PoorQuality()));

        var result = await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        result.Fields.Should().ContainKey("documentNumber");
        result.Fields.Should().ContainKey("fullName");
        result.Quality!.Level.Should().Be("poor");
    }

    // ---------- the mapping of the raw engine payload ----------

    /// <summary>
    /// A level the application does not know must be clamped, not trusted.
    /// </summary>
    /// <remarks>
    /// An unknown level would otherwise produce a badge class that does not exist
    /// in the CSS and a label that does not exist in the metrics. The application
    /// prefers to be pessimistic: an unknown level is treated as unusable.
    /// </remarks>
    [Fact]
    public void FromEngine_Clamps_An_Unknown_Level()
    {
        var raw = new PaddleOcrQuality
        {
            Score = 0.5,
            Level = "excellent",
            Issues = new List<string>()
        };

        var mapped = OcrImageQuality.FromEngine(raw);

        mapped.Should().NotBeNull();
        mapped!.Level.Should().Be(OcrImageQuality.LevelUnusable);
    }

    /// <summary>
    /// A missing quality maps to null - it is not an error.
    /// </summary>
    [Fact]
    public void FromEngine_Maps_A_Missing_Quality_To_Null()
    {
        OcrImageQuality.FromEngine(null).Should().BeNull();
    }

    /// <summary>
    /// A null issue list must not blow up the mapping.
    /// </summary>
    [Fact]
    public void FromEngine_Tolerates_A_Null_Issue_List()
    {
        var raw = new PaddleOcrQuality
        {
            Score = 0.9,
            Level = OcrImageQuality.LevelGood,
            Issues = null
        };

        var mapped = OcrImageQuality.FromEngine(raw);

        mapped.Should().NotBeNull();
        mapped!.Issues.Should().BeEmpty();
    }

    /// <summary>
    /// Only the "poor" and "unusable" levels deserve the "take the photo again" hint.
    /// </summary>
    /// <remarks>
    /// The "acceptable" level is NOT poor: a photo that is merely acceptable
    /// produced a result that can be reviewed, and telling the user to retake it
    /// would be noise.
    /// </remarks>
    [Theory]
    [InlineData(OcrImageQuality.LevelGood, false)]
    [InlineData(OcrImageQuality.LevelAcceptable, false)]
    [InlineData(OcrImageQuality.LevelPoor, true)]
    [InlineData(OcrImageQuality.LevelUnusable, true)]
    public void IsPoor_Marks_Only_The_Poor_Levels(string level, bool expected)
    {
        OcrImageQuality.IsPoor(level).Should().Be(expected);
    }
}
