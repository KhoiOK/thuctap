using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Text.Json;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Web.Services;
using Xunit;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Web.Tests.Infrastructure;

/// <summary>
/// End-to-end test harness that wires the Web MVC project to a Backend API instance
/// with a per-test MongoDB database and per-test file storage directory. The API
/// is launched as a real Kestrel host on a random localhost port; the Web host is
/// then pointed at that address via <c>Api:BaseUrl</c>.
///
/// <para>
/// Since Phase 1 the API requires a bearer token and the Web application requires a
/// signed-in operator, so the harness creates an administrator account and signs in
/// before the tests run.
/// </para>
/// </summary>
public class IntegrationTestHarness : IAsyncLifetime, IDisposable
{
    public string DatabaseName { get; } = $"UserManagementDb_It_{Guid.NewGuid():N}";
    public string FileStorageRoot { get; } = Path.Combine(Path.GetTempPath(), $"UserManagement_It_{Guid.NewGuid():N}");

    private IHost? _apiHost;
    private int _apiPort;
    public Uri ApiBaseAddress => new($"http://localhost:{_apiPort}");

    /// <summary>
    /// Service provider of the Backend API host. Tests that need to inspect the
    /// database or the Cloudinary double resolve their services from here.
    /// </summary>
    public IServiceProvider ApiServices => _apiHost?.Services
        ?? throw new InvalidOperationException("The API host has not been started yet.");

    public WebApplicationFactory<Program> Web { get; private set; } = null!;
    public HttpClient WebClient { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(FileStorageRoot);

        // Find a free TCP port to host the API.
        _apiPort = FindFreePort();

        // ---------- Boot the API as a real Kestrel host ----------
        var apiConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(TestApiHostBuilder.BaseConfiguration(
                MongoTestData.ConnectionString,
                DatabaseName,
                FileStorageRoot,
                "http://localhost:0"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = $"http://localhost:{_apiPort}"
            })
            .Build();

        _apiHost = TestApiHostBuilder.Build(apiConfig);
        await _apiHost.StartAsync();

        // Create the indexes of the application (the uniqueness rules live there).
        using (var scope = _apiHost.Services.CreateScope())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<MongoIndexInitializer>();
            await initializer.InitializeAsync();
        }

        // The bootstrap administrator is created by the API itself on the first start.
        await EnsureAdminAccountAsync();

        // ---------- Boot the Web host pointed at the API ----------
        // Set env vars BEFORE the Web host is built. `WebApplication.CreateBuilder` in the
        // Web's Program.cs loads env vars AFTER appsettings.json, so they take precedence.
        Environment.SetEnvironmentVariable("Api__BaseUrl", ApiBaseAddress.ToString().TrimEnd('/'));
        Environment.SetEnvironmentVariable("Api__TimeoutSeconds", "30");
        Environment.SetEnvironmentVariable("Display__TimeZoneId", "SE Asia Standard Time");
        // Disable HTTPS redirection in the test Web host.
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTPS_PORT", "");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://localhost:0");
        Environment.SetEnvironmentVariable("DISABLE_HTTPS_REDIRECT", "true");

        Web = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
        });
        WebClient = Web.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = true,
            HandleCookies = true
        });

        await SignInAsync();
    }

    /// <summary>
    /// Signs the test client in as the bootstrap administrator. The Web application
    /// keeps the tokens in HTTP-only cookies, and the WebApplicationFactory client
    /// has "HandleCookies" enabled, so every later request is authenticated.
    /// </summary>
    public async Task SignInAsync(string username = TestApiHostBuilder.AdminUsername,
                                  string password = TestApiHostBuilder.AdminPassword)
    {
        var login = await WebClient.GetAsync("/Account/Login");
        var html = await login.Content.ReadAsStringAsync();
        var token = ExtractAntiforgeryToken(html);

        var response = await WebClient.PostAsync("/Account/Login", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["Username"] = username,
                ["Password"] = password,
                ["ReturnUrl"] = "/Users",
                ["__RequestVerificationToken"] = token
            }));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            $"the login failed. Body: {body[..Math.Min(500, body.Length)]}");
        body.Should().NotContain("Tên đăng nhập hoặc mật khẩu không đúng",
            "the test administrator could not sign in");
    }

    /// <summary>
    /// Creates the administrator account directly in the database. It is a direct
    /// insert (not the bootstrap of the API) so the test does not depend on the order
    /// in which the API host and the indexes come up.
    /// </summary>
    private async Task EnsureAdminAccountAsync()
    {
        using var scope = _apiHost!.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        var passwords = scope.ServiceProvider.GetRequiredService<UserManagement.Api.Auth.IPasswordService>();

        var normalized = TestApiHostBuilder.AdminUsername.ToLowerInvariant();
        if (await accounts.ExistsByUsernameAsync(normalized))
        {
            return;
        }

        await accounts.InsertAsync(new UserManagement.Api.Auth.Account
        {
            Id = Guid.NewGuid(),
            Username = TestApiHostBuilder.AdminUsername,
            UsernameNormalized = normalized,
            PasswordHash = passwords.Hash(TestApiHostBuilder.AdminPassword),
            Role = UserManagement.Api.Auth.AppRoles.Admin,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
    }

    /// <summary>
    /// Issues an access token for the test administrator. The tests that talk to the
    /// API DIRECTLY (bypassing the web host) need it, because the API is protected
    /// since Phase 1.
    /// </summary>
    public string IssueAdminToken()
    {
        using var scope = _apiHost!.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<UserManagement.Api.Auth.ITokenService>();

        var account = new UserManagement.Api.Auth.Account
        {
            Id = Guid.NewGuid(),
            Username = TestApiHostBuilder.AdminUsername,
            UsernameNormalized = TestApiHostBuilder.AdminUsername.ToLowerInvariant(),
            PasswordHash = string.Empty,
            Role = UserManagement.Api.Auth.AppRoles.Admin,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        return tokens.IssueTokens(account, "test-refresh-token", DateTime.UtcNow.AddDays(1)).AccessToken;
    }

    /// <summary>
    /// Extracts the anti-forgery token from a rendered form.
    /// </summary>
    public static string ExtractAntiforgeryToken(string html)
    {
        var marker = "name=\"__RequestVerificationToken\"";
        var idx = html.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
        {
            throw new InvalidOperationException("No antiforgery token in form HTML.");
        }

        var valueStart = html.IndexOf("value=\"", idx, StringComparison.Ordinal) + "value=\"".Length;
        var valueEnd = html.IndexOf('"', valueStart);
        return html.Substring(valueStart, valueEnd - valueStart);
    }

    public async Task DisposeAsync()
    {
        WebClient?.Dispose();
        if (Web is not null) await Web.DisposeAsync();
        if (_apiHost is not null) await _apiHost.StopAsync();
        _apiHost?.Dispose();
        await DropDatabaseAsync();
        try
        {
            if (Directory.Exists(FileStorageRoot))
            {
                Directory.Delete(FileStorageRoot, recursive: true);
            }
        }
        catch { /* ignore */ }
    }

    public void Dispose()
    {
        WebClient?.Dispose();
        Web?.Dispose();
        _apiHost?.Dispose();

        // Clear env vars we set so they don't leak across tests.
        Environment.SetEnvironmentVariable("Api__BaseUrl", null);
        Environment.SetEnvironmentVariable("Api__TimeoutSeconds", null);
        Environment.SetEnvironmentVariable("Display__TimeZoneId", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTPS_PORT", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
        Environment.SetEnvironmentVariable("DISABLE_HTTPS_REDIRECT", null);
    }

    private async Task DropDatabaseAsync()
    {
        await MongoTestData.DropDatabaseAsync(DatabaseName);
    }

    private static int FindFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
