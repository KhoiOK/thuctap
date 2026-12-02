using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using System.Net;
using System.Net.Http.Json;
using UserManagement.Api.Tests.Infrastructure;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Api.Tests;

/// <summary>
/// Smoke tests that verify the API project compiles, starts, and exposes its
/// configuration endpoints. They do not touch a real database - that's covered
/// in Phase 7 (integration tests).
///
/// <para>
/// Since Phase 1 the application refuses to start without a JWT signing key, so the
/// factory injects the throw-away test key.
/// </para>
/// </summary>
public class HealthEndpointTests : IClassFixture<WebApplicationFactory<ApiProgram>>
{
    private readonly WebApplicationFactory<ApiProgram> _factory;

    public HealthEndpointTests(WebApplicationFactory<ApiProgram> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Auth:JwtSigningKey"] = TestAuth.SigningKey,
                    ["Auth:Issuer"] = TestAuth.Issuer,
                    ["Auth:Audience"] = TestAuth.Audience
                });
            });
        });
    }

    [Fact]
    public async Task Health_Endpoint_Returns_Ok()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Health_Controller_Returns_Ok()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/v1/health");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();
        body.Should().NotBeNull();
        body!.Status.Should().Be("ok");
        body.Service.Should().Be("UserManagement.Api");
    }

    [Fact]
    public async Task Swagger_Is_Available_In_Development()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Liveness_Endpoint_Is_Anonymous()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health/live");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Readiness_Endpoint_Answers_With_A_Status()
    {
        // The readiness probe may answer 503 when MongoDB is unreachable or when a
        // required index is missing - but it must always answer (never 401).
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health/ready");
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
    }

    private sealed record HealthResponse(string Status, string Service, string Version, DateTime UtcNow);
}
