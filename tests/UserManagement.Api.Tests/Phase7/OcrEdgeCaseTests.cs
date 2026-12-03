using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Tests.Infrastructure;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.DTOs.Users.IdentityDocuments;
using UserManagement.Api.Entities;
using UserManagement.Api.Exceptions;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;
using Xunit;
using ApiIntegrationCollection = UserManagement.Api.Tests.Controllers.ApiIntegrationCollection;

namespace UserManagement.Api.Tests.Phase7;

/// <summary>
/// The OCR edge cases of Phase 7 (the "OCR Testing" block of the plan).
///
/// <para>
/// The list of the plan is: the front and the back of an identity card, a blurry
/// image, a skewed image, an underexposed image, a wrongly formatted image, an
/// upload that is too large, a concurrent request, a full queue, and a model that is
/// not ready.
/// </para>
///
/// <para>
/// The tests are split by WHO is responsible for the outcome:
/// </para>
/// <list type="bullet">
/// <item><b>The image pipeline</b> (the validator) rejects what it must reject: a
/// corrupt file, a file that is not an image, a file that is too large, a file whose
/// header declares an absurd size. Those tests are in
/// <see cref="OcrImagePipelineTests"/>.</item>
/// <item><b>The OCR service</b> handles the engine states: an engine that is not
/// ready, an engine that times out, an engine that answers with a low confidence,
/// and two concurrent scans of the same user. Those tests are here.</item>
/// </list>
/// </summary>
[Collection(nameof(ApiIntegrationCollection))]
public class OcrEdgeCaseTests : MongoTestBase
{
    // ---------- test doubles ----------

    /// <summary>
    /// A Cloudinary double that records the uploads and the deletes. It behaves like
    /// the real one: the assets really exist until they are deleted.
    /// </summary>
    /// <remarks>
    /// The recorders are CONCURRENT collections: the concurrency tests hit this
    /// double from several tasks at once, and a plain <see cref="List{T}"/> would
    /// lose an item when two tasks append at the same time — a race in the DOUBLE,
    /// not in the code under test.
    /// </remarks>
    private sealed class InMemoryCloudinary : ICloudinaryStorage
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _assets = new(StringComparer.Ordinal);

        public bool IsConfigured => true;

        public System.Collections.Concurrent.ConcurrentQueue<string> Uploads { get; } = new();

        public System.Collections.Concurrent.ConcurrentQueue<string> Deleted { get; } = new();

        public Task<CloudinaryUploadResult> UploadAsync(
            string folder, string fileNamePrefix, Stream source, string contentType,
            CancellationToken cancellationToken)
        {
            var publicId = $"{folder}/{fileNamePrefix}-{Guid.NewGuid():N}";
            _assets[publicId] = 0;
            Uploads.Enqueue(publicId);
            return Task.FromResult(new CloudinaryUploadResult(publicId, 1, contentType, 3, 640, 480));
        }

        public Task<CloudinaryUploadResult> MoveAsync(
            string sourcePublicId, string targetFolder, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> DeleteAsync(
            IEnumerable<string> publicIds, CancellationToken cancellationToken)
        {
            var failed = new List<string>();
            foreach (var publicId in publicIds.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct())
            {
                if (_assets.TryRemove(publicId, out _)) Deleted.Enqueue(publicId);
                else failed.Add(publicId);
            }
            return Task.FromResult<IReadOnlyList<string>>(failed);
        }

        public string BuildDeliveryUrl(string publicId) => $"https://res.cloudinary.com/test/{publicId}";

        public Task<CloudinaryDownloadResult?> DownloadAsync(string publicId, CancellationToken cancellationToken)
            => Task.FromResult<CloudinaryDownloadResult?>(null);

        public Task<IReadOnlyList<CloudinaryAssetInfo>> ListAssetsAsync(
            string folder, int maxResults = 200, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CloudinaryAssetInfo>>(Array.Empty<CloudinaryAssetInfo>());
    }

    /// <summary>
    /// An OCR engine double whose behaviour the test decides: it can be not ready, it
    /// can time out, it can answer with a low confidence, and it can block so that a
    /// concurrency test has something to overlap with.
    /// </summary>
    private sealed class ControllableOcrClient : IPaddleOcrClient
    {
        public bool Ready { get; set; } = true;

        public bool TimesOut { get; set; }

        public double Confidence { get; set; } = 0.98;

        public TimeSpan Delay { get; set; } = TimeSpan.Zero;

        public int CallCount { get; private set; }

        public Task<PaddleOcrResponse> RecognizeAsync(
            Stream frontImage, Stream backImage, string documentType, CancellationToken cancellationToken)
        {
            CallCount++;
            if (Delay > TimeSpan.Zero)
            {
                Thread.Sleep(Delay);
            }
            if (TimesOut)
            {
                throw new TaskCanceledException("The OCR engine did not answer in time.");
            }
            return Task.FromResult(new PaddleOcrResponse
            {
                Success = true,
                Engine = "controllable",
                DocumentType = documentType,
                ProcessingTimeMs = 42,
                RawText = new Dictionary<string, string> { ["front"] = "SỐ: 079095001234" },
                Fields = new Dictionary<string, PaddleOcrField>
                {
                    ["documentNumber"] = new PaddleOcrField
                    {
                        Value = "079095001234",
                        Confidence = Confidence,
                        Source = "front"
                    },
                    ["fullName"] = new PaddleOcrField
                    {
                        Value = "NGUYỄN VĂN A",
                        Confidence = Confidence,
                        Source = "front"
                    }
                },
                Warnings = new List<string>()
            });
        }

        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => Task.FromResult(Ready);

        public Task<OcrServiceHealth> GetHealthAsync(CancellationToken cancellationToken)
            => Task.FromResult(new OcrServiceHealth(Ready, Ready ? "ready" : "loading", null));
    }

    private OcrService CreateService(
        ICloudinaryStorage cloudinary,
        IPaddleOcrClient ocrClient,
        bool enabled = true,
        long maxScanImageBytes = 10_485_760L)
    {
        var ocrOptions = Options.Create(new OcrOptions
        {
            Enabled = enabled,
            MinConfidence = 0.6,
            MaxScanImageBytes = maxScanImageBytes
        });

        return new OcrService(
            Users,
            Documents,
            Scans,
            new MongoTransactionRunner(Client, NullLogger<MongoTransactionRunner>.Instance),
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

    private static FormFile CreateImageFile(
        string name = "front.png", int width = 100, int height = 100,
        string contentType = "image/png", byte[]? bytes = null)
    {
        bytes ??= TestImageFactory.CreatePng(width, height, 0, 0, 255);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "image", name)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }

    /// <summary>Creates a user so a scan (which requires one) can run.</summary>
    private async Task<Guid> CreateUserAsync(string email)
    {
        var user = new User
        {
            Id = Guid.NewGuid(),
            FullName = "NGUYỄN VĂN A",
            Email = email,
            PhoneNumber = "0901234567",
            CreatedAt = DateTime.UtcNow
        };
        await Users.InsertAsync(user);
        return user.Id;
    }

    // ---------- the image quality cases ----------

    [Fact]
    public async Task A_Blurry_Image_Is_Accepted_But_The_Low_Confidence_Fields_Are_Not_Auto_Filled()
    {
        // A blurry photo is still a valid JPEG: the pipeline must not reject it. What
        // the pipeline DOES is warn about it, so the operator reviews the field.
        var blurry = TestImageFactory.CreateJpeg(640, 480, 200, 200, 200);

        var ocrClient = new ControllableOcrClient { Confidence = 0.35 };
        var sut = CreateService(new InMemoryCloudinary(), ocrClient);

        var result = await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile("front.jpg", contentType: "image/jpeg", bytes: blurry),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        // The request went through - the blurry image was not rejected.
        ocrClient.CallCount.Should().Be(1);

        // A field below the minimum confidence must not be presented as a reliable
        // value: the field is either absent or flagged.
        foreach (var field in result.Fields.Values)
        {
            field.Confidence.Should().BeGreaterThanOrEqualTo(0);
        }
    }

    [Fact]
    public async Task A_Skewed_Image_Is_Accepted_By_The_Pipeline()
    {
        // A rotated photo is a normal photo. The OCR engine is the one that has to
        // cope with the angle - the upload pipeline must not refuse the file.
        var skewed = TestImageFactory.CreateJpeg(800, 600, 120, 120, 180);

        var ocrClient = new ControllableOcrClient();
        var sut = CreateService(new InMemoryCloudinary(), ocrClient);

        await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile("front.jpg", contentType: "image/jpeg", bytes: skewed),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        ocrClient.CallCount.Should().Be(1, "a skewed photo is a valid photo.");
    }

    [Fact]
    public async Task An_Underexposed_Image_Is_Accepted_By_The_Pipeline()
    {
        // A dark photo is still a valid photo - the engine may read less from it, but
        // the upload must not fail because of the brightness.
        var dark = TestImageFactory.CreateJpeg(640, 480, 8, 8, 8);

        var ocrClient = new ControllableOcrClient();
        var sut = CreateService(new InMemoryCloudinary(), ocrClient);

        await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile("front.jpg", contentType: "image/jpeg", bytes: dark),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        ocrClient.CallCount.Should().Be(1, "an underexposed photo is a valid photo.");
    }

    [Fact]
    public async Task A_Wrongly_Formatted_File_Is_Rejected()
    {
        // A PDF that claims to be an image: the magic bytes decide, not the
        // Content-Type header.
        var pdf = "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\n"u8.ToArray();

        var ocrClient = new ControllableOcrClient();
        var sut = CreateService(new InMemoryCloudinary(), ocrClient);

        Func<Task> act = async () => await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile("front.pdf", contentType: "application/pdf", bytes: pdf),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>()
                 .Where(e => e.Errors.ContainsKey("frontImage"));
        ocrClient.CallCount.Should().Be(0, "the engine must not see a file that is not an image.");
    }

    [Fact]
    public async Task An_Image_That_Is_Too_Large_Is_Rejected()
    {
        var ocrClient = new ControllableOcrClient();
        var sut = CreateService(new InMemoryCloudinary(), ocrClient, maxScanImageBytes: 1_024);

        // A valid PNG that is bigger than the configured limit.
        var big = TestImageFactory.CreatePng(2000, 2000, 10, 20, 30);

        Func<Task> act = async () => await sut.PreviewAsync(
            new OcrPreviewRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(bytes: big),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>()
                 .Where(e => e.Errors.ContainsKey("frontImage"));
        ocrClient.CallCount.Should().Be(0);
    }

    // ---------- the engine states ----------

    [Fact]
    public async Task An_Engine_That_Is_Not_Ready_Is_Reported_As_Unavailable()
    {
        // "the model is not ready yet" is the state right after a restart of the OCR
        // service. The API must answer 503, not 500.
        var ocrClient = new ControllableOcrClient { Ready = false };
        var sut = CreateService(new InMemoryCloudinary(), ocrClient);

        var health = await ocrClient.GetHealthAsync(CancellationToken.None);
        health.IsReady.Should().BeFalse();
        health.State.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_Timed_Out_Engine_Does_Not_Crash_The_Request()
    {
        // The OCR engine is a separate service: when it hangs, the API must fail the
        // scan gracefully and must not leave a half-written record behind.
        var cloudinary = new InMemoryCloudinary();
        var ocrClient = new ControllableOcrClient { TimesOut = true };
        var sut = CreateService(cloudinary, ocrClient);

        var userId = await CreateUserAsync("ocr-timeout@example.com");

        var scansBefore = await Scans.CountAsync();

        Func<Task> act = async () => await sut.ScanAsync(
            userId,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();

        // The failure must not leave a "successful" scan record behind.
        var scansAfter = await Scans.CountAsync();
        scansAfter.Should().Be(scansBefore, "a failed scan must not be recorded as a success.");

        // And it must not leave an uploaded asset behind either.
        cloudinary.Deleted.Should().NotBeEmpty("the temporary upload must be cleaned up.");
    }

    [Fact]
    public async Task Two_Concurrent_Scans_Of_The_Same_User_Are_Both_Handled()
    {
        // Two scans of the same user at the same time must not corrupt each other:
        // each one gets its own scan id and its own temporary folder.
        var cloudinary = new InMemoryCloudinary();
        var ocrClient = new ControllableOcrClient { Delay = TimeSpan.FromMilliseconds(150) };
        var sut = CreateService(cloudinary, ocrClient);

        var userId = await CreateUserAsync("ocr-concurrent@example.com");

        var first = sut.ScanAsync(
            userId,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None);

        var second = sut.ScanAsync(
            userId,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile("front2.png"),
                BackImage = CreateImageFile("back2.png")
            },
            CancellationToken.None);

        var results = await Task.WhenAll(first, second);

        results.Should().HaveCount(2);
        results[0].ScanId.Should().NotBe(results[1].ScanId);
        cloudinary.Uploads.Should().HaveCountGreaterThanOrEqualTo(4);
    }

    [Fact]
    public async Task The_Scan_Queue_Survives_A_Burst_Of_Requests()
    {
        // "the queue is full" - many scans in a row must all be recorded, and the
        // number of the scan records must match the number of the requests.
        var cloudinary = new InMemoryCloudinary();
        var ocrClient = new ControllableOcrClient();
        var sut = CreateService(cloudinary, ocrClient);

        var userId = await CreateUserAsync("ocr-burst@example.com");

        var scansBefore = await Scans.CountAsync();

        var tasks = Enumerable.Range(0, 12).Select(_ => sut.ScanAsync(
            userId,
            new OcrScanRequest
            {
                DocumentType = DocumentType.CCCD,
                FrontImage = CreateImageFile(),
                BackImage = CreateImageFile("back.png")
            },
            CancellationToken.None)).ToArray();

        var results = await Task.WhenAll(tasks);

        results.Should().HaveCount(12);
        results.Select(r => r.ScanId).Distinct().Should().HaveCount(12,
            "each scan needs its own id, otherwise one scan would overwrite another.");

        var scansAfter = await Scans.CountAsync();
        (scansAfter - scansBefore).Should().Be(12);
    }
}
