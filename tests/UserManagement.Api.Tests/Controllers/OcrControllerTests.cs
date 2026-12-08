using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using UserManagement.Api.DTOs.Users;
using UserManagement.Api.Entities;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Controllers;

/// <summary>
/// Tests for the OCR endpoints (API-12 and API-13) driven through the real HTTP
/// pipeline.
/// </summary>
[Collection(nameof(ApiIntegrationCollection))]
public class OcrControllerTests : IAsyncLifetime
{
    private TestApiFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _factory = new TestApiFactory();
        await _factory.InitializeAsync();
        _client = _factory.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private static byte[] CreateJpeg(int width = 640, int height = 480)
        => TestImageFactory.CreateJpeg(width, height);

    private async Task<UserDetailDto> CreateUserAsync()
    {
        var req = new UserUpsertRequest
        {
            FullName = "Test User",
            Email = $"user-{Guid.NewGuid():N}@example.com",
            PhoneNumber = "09" + DateTime.UtcNow.Ticks.ToString()[^8..],
            DateOfBirth = new DateOnly(1990, 1, 1),
            Gender = UserManagement.Api.Entities.Gender.Male,
        };
        var response = await _client.PostAsync(
            "/api/v1/users",
            new StringContent(JsonSerializer.Serialize(req, JsonOpts), Encoding.UTF8, "application/json"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts))!;
    }

    /// <summary>
    /// The confirm endpoint must answer 201 with a Location header pointing at the
    /// newly created document (API-13).
    /// </summary>
    [Fact]
    public async Task Confirm_Returns_201_With_A_Location_Header()
    {
        var user = await CreateUserAsync();

        // Seed a scan record and its temporary assets through the service, then call
        // the confirm endpoint over HTTP.
        Guid scanId;
        string frontPublicId;
        string backPublicId;
        using (var scope = _factory.Services.CreateScope())
        {
            var scans = scope.ServiceProvider.GetRequiredService<UserManagement.Api.Data.Mongo.Repositories.IOcrExtractionResultRepository>();
            var cloudinary = scope.ServiceProvider.GetRequiredService<ICloudinaryStorage>();

            scanId = Guid.NewGuid();

            // Put the assets into the test storage so the existence check passes.
            // The test storage generates the public id, so it must be used as-is.
            var frontUpload = await cloudinary.UploadAsync($"tmp/{scanId:D}", "front", new MemoryStream(CreateJpeg()), "image/jpeg", CancellationToken.None);
            var backUpload = await cloudinary.UploadAsync($"tmp/{scanId:D}", "back", new MemoryStream(CreateJpeg()), "image/jpeg", CancellationToken.None);
            frontPublicId = frontUpload.PublicId;
            backPublicId = backUpload.PublicId;

            await scans.InsertAsync(new OcrExtractionResult
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ScanId = scanId,
                DocumentType = DocumentType.CCCD,
                Status = OcrScanStatus.Completed,
                FrontImagePublicId = frontPublicId,
                BackImagePublicId = backPublicId,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
        }

        var body = new { scanId, documentType = "CCCD", documentNumber = "001098123456" };
        var response = await _client.PostAsync(
            $"/api/v1/users/{user.Id}/identity-documents/ocr/confirm",
            new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json"));

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, $"body: {text}");
        response.Headers.Location.Should().NotBeNull("the 201 must point at the created document");
        response.Headers.Location!.ToString().Should().Contain($"/api/v1/users/{user.Id}/identity-documents/");
    }

    // ---------- the history (Phase 9, F-03) ----------

    /// <summary>
    /// The history endpoint must answer with the events of the scans of a user.
    /// </summary>
    [Fact]
    public async Task The_History_Endpoint_Returns_The_Events()
    {
        var user = await CreateUserAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var scans = scope.ServiceProvider.GetRequiredService<UserManagement.Api.Data.Mongo.Repositories.IOcrExtractionResultRepository>();

            await scans.InsertAsync(new OcrExtractionResult
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ScanId = Guid.NewGuid(),
                DocumentType = DocumentType.CCCD,
                Status = OcrScanStatus.Failed,
                Outcome = OcrScanOutcome.Unreadable,
                QualityLevel = "poor",
                ErrorMessage = "Không đọc được vùng chữ.",
                CreatedAt = DateTime.UtcNow.AddMinutes(-5),
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
        }

        var response = await _client.GetAsync(
            $"/api/v1/users/{user.Id}/identity-documents/ocr/history");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"body: {text}");

        var items = JsonSerializer.Deserialize<List<OcrHistoryItem>>(text, JsonOpts);
        items.Should().ContainSingle();
        items![0].Outcome.Should().Be("unreadable");
        items[0].QualityLevel.Should().Be("poor");
        items[0].DocumentType.Should().Be("cccd");
    }

    /// <summary>
    /// The history endpoint must never leak the personal data of the scans.
    /// </summary>
    /// <remarks>
    /// This is the privacy contract of F-03: the history is a list of events, not
    /// a second copy of the recognised text and the extracted values.
    /// </remarks>
    [Fact]
    public async Task The_History_Endpoint_Never_Leaks_The_Personal_Data()
    {
        var user = await CreateUserAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var scans = scope.ServiceProvider.GetRequiredService<UserManagement.Api.Data.Mongo.Repositories.IOcrExtractionResultRepository>();

            await scans.InsertAsync(new OcrExtractionResult
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                ScanId = Guid.NewGuid(),
                DocumentType = DocumentType.CCCD,
                Status = OcrScanStatus.Completed,
                Outcome = OcrScanOutcome.Success,
                RawResult = "{\"rawText\":\"SỐ: 079095001234 HỌ: NGUYỄN VĂN A\"}",
                ExtractedFields = "{\"documentNumber\":\"079095001234\"}",
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
        }

        var response = await _client.GetAsync(
            $"/api/v1/users/{user.Id}/identity-documents/ocr/history");

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        text.Should().NotContain("079095001234");
        text.Should().NotContain("NGUYỄN VĂN A");
        text.Should().NotContain("rawText");
        text.Should().NotContain("extractedFields");
    }

    /// <summary>
    /// The history of a user who does not exist must be a 404.
    /// </summary>
    [Fact]
    public async Task The_History_Of_An_Unknown_User_Is_Not_Found()
    {
        var response = await _client.GetAsync(
            $"/api/v1/users/{Guid.NewGuid()}/identity-documents/ocr/history");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The history must require authentication.
    /// </summary>
    [Fact]
    public async Task The_History_Requires_Authentication()
    {
        using var anonymous = _factory.CreateClient();

        var response = await anonymous.GetAsync(
            $"/api/v1/users/{Guid.NewGuid()}/identity-documents/ocr/history");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>
    /// The shape of one entry of the history, as the Web client reads it.
    /// </summary>
    private sealed class OcrHistoryItem
    {
        public Guid ScanId { get; set; }
        public DateTime ScannedAtUtc { get; set; }
        public string Outcome { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int? ProcessingTimeMs { get; set; }
        public string DocumentType { get; set; } = string.Empty;
        public string? QualityLevel { get; set; }
        public Guid? DocumentId { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
