using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using UserManagement.Api.DTOs.Users;
using UserManagement.Api.Entities;
using UserManagement.Api.Tests.Controllers;
using UserManagement.Api.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Api.Tests.Phase4;

/// <summary>
/// End-to-end tests for the idempotency of the create endpoint (Phase 4).
/// </summary>
/// <remarks>
/// The scenario is the one the idempotency exists for: a network timeout is
/// ambiguous, so the client retries. With an idempotency key the retry must
/// return the SAME record instead of creating a second one.
/// </remarks>
[Collection(nameof(ApiIntegrationCollection))]
public class IdempotencyIntegrationTests : IAsyncLifetime
{
    private TestApiFactory _factory = null!;
    private HttpClient _client = null!;
    private int _counter;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public async Task InitializeAsync()
    {
        _factory = new TestApiFactory();
        await _factory.InitializeAsync();
        _client = _factory.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    private UserUpsertRequest NewRequest()
    {
        var n = Interlocked.Increment(ref _counter);
        return new UserUpsertRequest
        {
            FullName = "Nguyễn Văn Test",
            Email = $"idem.test.{n}@example.com",
            PhoneNumber = $"090{n:0000000}",
            Gender = Gender.Male
        };
    }

    /// <summary>
    /// The same key twice returns the SAME record: the second request replays
    /// the answer of the first one instead of creating a second person.
    /// </summary>
    [Fact]
    public async Task Create_WithTheSameKey_ReturnsTheSameRecord()
    {
        var request = NewRequest();
        var key = $"key-{Guid.NewGuid():N}";

        var first = await PostUserAsync(request, key);
        var second = await PostUserAsync(request, key);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);

        var firstBody = await first.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);
        var secondBody = await second.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);

        firstBody.Should().NotBeNull();
        secondBody.Should().NotBeNull();
        secondBody!.Id.Should().Be(firstBody!.Id);
    }

    /// <summary>
    /// A DIFFERENT key creates a DIFFERENT record: the key scopes the replay to
    /// one operation, it does not freeze the endpoint.
    /// </summary>
    [Fact]
    public async Task Create_WithADifferentKey_CreatesADifferentRecord()
    {
        var request = NewRequest();

        var first = await PostUserAsync(request, $"key-{Guid.NewGuid():N}");
        var second = await PostUserAsync(request, $"key-{Guid.NewGuid():N}");

        var firstBody = await first.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);
        var secondBody = await second.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);

        secondBody!.Id.Should().NotBe(firstBody!.Id);
    }

    /// <summary>
    /// A request without a key keeps the old behaviour: every call creates a
    /// new record. The idempotency is opt-in.
    /// </summary>
    [Fact]
    public async Task Create_WithoutAKey_CreatesANewRecordEveryTime()
    {
        var request = NewRequest();

        var first = await PostUserAsync(request, key: null);
        var second = await PostUserAsync(request, key: null);

        var firstBody = await first.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);
        var secondBody = await second.Content.ReadFromJsonAsync<UserDetailDto>(JsonOpts);

        secondBody!.Id.Should().NotBe(firstBody!.Id);
    }

    /// <summary>
    /// A key that is not safe is rejected with a 400 and NO record is created.
    /// </summary>
    [Fact]
    public async Task Create_WithAnUnsafeKey_IsRejected()
    {
        var request = NewRequest();

        var response = await PostUserAsync(request, "key with a space");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<HttpResponseMessage> PostUserAsync(UserUpsertRequest request, string? key)
    {
        var httpRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/users")
        {
            Content = JsonContent.Create(request, options: JsonOpts)
        };

        if (key is not null)
        {
            httpRequest.Headers.Add("Idempotency-Key", key);
        }

        return await _client.SendAsync(httpRequest);
    }
}
