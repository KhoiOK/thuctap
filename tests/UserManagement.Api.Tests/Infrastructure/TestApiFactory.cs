using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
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
                ["MongoDb:EnsureIndexesOnStartup"] = "true"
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
