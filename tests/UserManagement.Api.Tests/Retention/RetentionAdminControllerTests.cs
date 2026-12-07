using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Documents;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Entities;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Retention;

/// <summary>
/// Tests of the retention administration endpoints (F-07).
///
/// <para>
/// The endpoints are the operator's lever over a legal obligation, so two things
/// matter above all: only an administrator may reach them, and the preview must
/// really delete nothing.
/// </para>
/// </summary>
public class RetentionAdminControllerTests : IAsyncLifetime
{
    private TestApiFactory _factory = null!;
    private HttpClient _client = null!;
    private IMongoDbContext _context = null!;

    public async Task InitializeAsync()
    {
        _factory = new TestApiFactory();
        await _factory.InitializeAsync();

        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        _context = scope.ServiceProvider.GetRequiredService<IMongoDbContext>();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    private HttpClient CreateAdminClient()
    {
        var token = TestAuth.IssueToken(_factory.Services, AppRoles.Admin);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task The_Preview_Requires_An_Administrator()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/admin/retention/preview");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the retention policy is an administrative lever");
    }

    [Fact]
    public async Task A_Regular_User_Cannot_Preview_The_Purge()
    {
        var token = TestAuth.IssueToken(_factory.Services, AppRoles.User);
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/v1/admin/retention/preview");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a regular user must not be able to run the purge");
    }

    [Fact]
    public async Task An_Administrator_Can_Preview_The_Purge()
    {
        using var client = CreateAdminClient();

        var response = await client.GetAsync("/api/v1/admin/retention/preview");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("policy").GetProperty("identityDocumentImageDays").GetInt32()
            .Should().BeGreaterThan(0, "the retention period is configured");
        body.GetProperty("preview").GetProperty("candidateCount").GetInt32()
            .Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public async Task The_Purge_Requires_An_Administrator()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsync("/api/v1/admin/retention/purge", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_Dry_Run_Of_The_Purge_Endpoint_Deletes_Nothing()
    {
        // The endpoint's default is a REAL purge, so the dry run has to be asked for
        // explicitly - and it must really change nothing.
        var documents = _context.GetCollection<IdentityDocumentDocument>();
        var users = _context.GetCollection<UserDocument>();

        var user = new UserDocument
        {
            Id = Guid.NewGuid(),
            FullName = "Nguyen Van A",
            FullNameSearch = "nguyen van a",
            Email = $"retain-{Guid.NewGuid():N}@example.com",
            PhoneNumber = "0900000001",
            IsDeleted = false,
            CreatedAt = DateTime.UtcNow
        };
        await users.InsertOneAsync(user);

        var document = new IdentityDocumentDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = 1,
            DocumentNumber = $"001098{Random.Shared.Next(100_000, 999_999)}",
            FrontImagePublicId = "identity-documents/controller-front",
            CreatedAt = DateTime.UtcNow.AddDays(-3000)
        };
        await documents.InsertOneAsync(document);

        using var client = CreateAdminClient();

        var response = await client.PostAsync("/api/v1/admin/retention/purge?dryRun=true", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        body.GetProperty("imagesDeleted").GetInt32().Should().Be(0);

        // The record must be untouched: the image reference is still there.
        var stored = await documents.Find(d => d.Id == document.Id).FirstAsync();
        stored.FrontImagePublicId.Should().Be(document.FrontImagePublicId);
    }

    [Fact]
    public async Task The_Purge_Endpoint_Runs_The_Purge()
    {
        var documents = _context.GetCollection<IdentityDocumentDocument>();
        var users = _context.GetCollection<UserDocument>();

        var user = new UserDocument
        {
            Id = Guid.NewGuid(),
            FullName = "Nguyen Van B",
            FullNameSearch = "nguyen van b",
            Email = $"retain-{Guid.NewGuid():N}@example.com",
            PhoneNumber = "0900000002",
            IsDeleted = false,
            CreatedAt = DateTime.UtcNow
        };
        await users.InsertOneAsync(user);

        var document = new IdentityDocumentDocument
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            DocumentType = 1,
            DocumentNumber = $"001098{Random.Shared.Next(100_000, 999_999)}",
            FrontImagePublicId = "identity-documents/controller-real",
            CreatedAt = DateTime.UtcNow.AddDays(-3000)
        };
        await documents.InsertOneAsync(document);

        using var client = CreateAdminClient();

        var response = await client.PostAsync("/api/v1/admin/retention/purge", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("dryRun").GetBoolean().Should().BeFalse();

        // The image reference is cleared, the metadata is kept.
        var stored = await documents.Find(d => d.Id == document.Id).FirstAsync();
        stored.FrontImagePublicId.Should().BeEmpty();
        stored.DocumentNumber.Should().Be(document.DocumentNumber);
        stored.UserId.Should().Be(user.Id);
    }
}
