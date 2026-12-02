using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using System.Net.Http.Headers;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.FileStorage;
using Xunit;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Api.Tests.Infrastructure;

/// <summary>
/// A <see cref="WebApplicationFactory{TEntryPoint}"/> that swaps the production
/// MongoDB database for a per-test database created on the fly. Each instance is
/// isolated so tests can run in parallel without interfering with one another.
///
/// The MongoDB server itself is NOT started by the tests: the connection string comes
/// from the <c>MONGODB_TEST_URI</c> environment variable (fallback:
/// <c>mongodb://127.0.0.1:27017</c>). See <c>docs/MongoDB-Migration.md</c>.
///
/// <para>
/// Since Phase 1 the API refuses to start without a JWT signing key, so the factory
/// injects a throw-away test key. It is a compile-time constant of the test project
/// and is never used outside the test host.
/// </para>
/// </summary>
public class TestApiFactory : WebApplicationFactory<ApiProgram>, IAsyncLifetime
{
    /// <summary>The MongoDB server used by the tests. Override with MONGODB_TEST_URI.</summary>
    public static string MongoConnectionString =>
        Environment.GetEnvironmentVariable("MONGODB_TEST_URI")
        ?? "mongodb://127.0.0.1:27017";

    public string DatabaseName { get; } = $"UserManagementDb_Test_{Guid.NewGuid():N}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:MongoDb"] = MongoConnectionString,
                ["MongoDb:DatabaseName"] = DatabaseName,
                ["MongoDb:EnsureIndexesOnStartup"] = "true",
                ["Auth:Issuer"] = TestAuth.Issuer,
                ["Auth:Audience"] = TestAuth.Audience,
                ["Auth:JwtSigningKey"] = TestAuth.SigningKey,
                ["Auth:AccessTokenMinutes"] = "60",
                ["Auth:RefreshTokenDays"] = "7",
                // No bootstrap administrator in the tests: the tests create the
                // accounts they need explicitly.
                ["Auth:BootstrapAdminPassword"] = string.Empty
            });
        });

        builder.ConfigureServices(services =>
        {
            // Swap the real Cloudinary client for the in-memory double so the tests
            // never need Cloudinary credentials or network access.
            var cloudinaryDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(ICloudinaryStorage));
            if (cloudinaryDescriptor is not null)
            {
                services.Remove(cloudinaryDescriptor);
            }
            services.AddSingleton<ICloudinaryStorage, TestCloudinaryStorage>();
        });
    }

    public async Task InitializeAsync()
    {
        // Force the host to build so the index initializer runs and the indexes exist.
        using var scope = Services.CreateScope();
        var initializer = scope.ServiceProvider.GetRequiredService<MongoIndexInitializer>();
        await initializer.InitializeAsync();
    }

    /// <summary>
    /// Creates a client whose requests carry a bearer token of the given role. The
    /// client is the in-memory test-server client, so the requests go through the
    /// whole ASP.NET Core pipeline.
    /// </summary>
    public HttpClient CreateAuthenticatedClient(string role, Guid? userId = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", TestAuth.IssueToken(Services, role, userId));
        return client;
    }

    /// <summary>
    /// Creates an administrator client that owns the given user record. The tests use
    /// it to exercise the "admin manages everybody" path.
    /// </summary>
    public HttpClient CreateAdminClient(Guid? userId = null)
        => CreateAuthenticatedClient(AppRoles.Admin, userId);

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();

        try
        {
            var client = new MongoClient(MongoConnectionString);
            await client.DropDatabaseAsync(DatabaseName);
        }
        catch
        {
            // The database was never created - nothing to clean up.
        }
    }
}
