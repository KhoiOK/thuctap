using System.Net;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using MongoDB.Driver;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Middleware;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;
using UserManagement.Web.Services;
using Xunit;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Web.Tests.Infrastructure;

/// <summary>
/// Harness for BROWSER-level tests (Playwright).
///
/// Unlike <see cref="IntegrationTestHarness"/>, the Web host here runs on a REAL
/// Kestrel port so a browser can reach it. The Backend API runs on another real port.
/// Both use per-test doubles:
/// - <see cref="TestCloudinaryStorage"/> instead of the real Cloudinary account,
/// - <see cref="FakePaddleOcrClient"/> instead of the PaddleOCR service.
///
/// <para>
/// Since Phase 1 the API requires a bearer token and the Web application requires a
/// signed-in operator, so the harness creates an administrator account and the tests
/// sign in through the real login form.
/// </para>
///
/// Nothing in this harness touches production data, real cloud storage, or any
/// external service.
/// </summary>
public class BrowserTestHarness : IAsyncLifetime, IDisposable
{
    public string DatabaseName { get; } = $"UserManagementDb_Br_{Guid.NewGuid():N}";
    public string FileStorageRoot { get; } = Path.Combine(Path.GetTempPath(), $"UserManagement_Br_{Guid.NewGuid():N}");

    /// <summary>Directory where screenshots and traces are written.</summary>
    public string ArtifactDirectory { get; } = Path.Combine(
        Path.GetTempPath(), "UserManagement_BrowserArtifacts", Guid.NewGuid().ToString("N"));

    private IHost? _apiHost;
    private IHost? _webHost;
    private int _apiPort;
    private int _webPort;
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public Uri WebBaseAddress => new($"http://localhost:{_webPort}");
    public Uri ApiBaseAddress => new($"http://localhost:{_apiPort}");

    /// <summary>Service provider of the Backend API host (for direct DB assertions).</summary>
    public IServiceProvider ApiServices => _apiHost?.Services
        ?? throw new InvalidOperationException("The API host has not been started yet.");

    /// <summary>Shared Playwright instance (browser binaries are installed once per run).</summary>
    public IPlaywright PlaywrightInstance => _playwright
        ?? throw new InvalidOperationException("Playwright has not been started yet.");

    public IBrowser Browser => _browser
        ?? throw new InvalidOperationException("The browser has not been started yet.");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(FileStorageRoot);
        Directory.CreateDirectory(ArtifactDirectory);

        _apiPort = FindFreePort();
        _webPort = FindFreePort();

        // ---------------- Backend API on a real Kestrel port ----------------
        var apiConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(TestApiHostBuilder.BaseConfiguration(
                MongoTestData.ConnectionString,
                DatabaseName,
                FileStorageRoot,
                $"http://localhost:{_webPort}"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["urls"] = $"http://localhost:{_apiPort}"
            })
            .Build();

        _apiHost = TestApiHostBuilder.Build(apiConfig);
        await _apiHost.StartAsync();

        using (var scope = _apiHost.Services.CreateScope())
        {
            var initializer = scope.ServiceProvider.GetRequiredService<MongoIndexInitializer>();
            await initializer.InitializeAsync();
        }

        // The administrator account the browser tests sign in with.
        await EnsureAdminAccountAsync();

        // ---------------- Web MVC on a real Kestrel port ----------------
        // The Web app reads its configuration from appsettings.json + environment
        // variables, so the API base URL is injected through the environment.
        Environment.SetEnvironmentVariable("Api__BaseUrl", ApiBaseAddress.ToString().TrimEnd('/'));
        Environment.SetEnvironmentVariable("Api__TimeoutSeconds", "30");
        Environment.SetEnvironmentVariable("Display__TimeZoneId", "SE Asia Standard Time");
        Environment.SetEnvironmentVariable("DISABLE_HTTPS_REDIRECT", "true");
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTPS_PORT", "");
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://localhost:{_webPort}");

        // The test assembly lives in its own output folder, so the WebRootPath would
        // default to a non-existent "wwwroot" there. Point the host at the real Web
        // project so app.css / site.js / quick-create-user.js are served exactly as
        // they are in development.
        var webRoot = ResolveWebRoot();

        var webBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = webRoot,
            WebRootPath = Path.Combine(webRoot, "wwwroot")
        });
        webBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Api:BaseUrl"] = ApiBaseAddress.ToString().TrimEnd('/'),
            ["Api:TimeoutSeconds"] = "30",
            ["Display:TimeZoneId"] = "SE Asia Standard Time"
        });
        webBuilder.Environment.EnvironmentName = "Development";
        webBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
        webBuilder.WebHost.UseUrls($"http://localhost:{_webPort}");

        // The views live in the UserManagement.Web assembly (compiled Razor views) and
        // the static assets live in that project's wwwroot folder. The test assembly
        // must therefore register the Web assembly as an application part, otherwise
        // no controller or view can be found.
        webBuilder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(Program).Assembly);

        webBuilder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = "RequestVerificationToken";
            options.Cookie.Name = "UserManagement.Antiforgery";
        });

        // Cookie authentication (Phase 1) - the same scheme the Web project uses.
        webBuilder.Services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.LoginPath = "/Account/Login";
                options.LogoutPath = "/Account/Logout";
                options.AccessDeniedPath = "/Account/Login";
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.Cookie.Name = "UserManagement.Session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.Cookie.IsEssential = true;
            });

        webBuilder.Services.AddAuthorization();
        webBuilder.Services.AddHttpContextAccessor();
        webBuilder.Services.AddScoped<IWebSession, CookieWebSession>();

        webBuilder.Services.AddHttpClient<IApiClient, ApiClient>(client =>
        {
            client.BaseAddress = new Uri(ApiBaseAddress.ToString().TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Accept.Add(
                new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        });
        webBuilder.Services.AddScoped<IUsersApiClient, UsersApiClient>();
        webBuilder.Services.AddScoped<IAuthApiClient, AuthApiClient>();
        webBuilder.Services.Configure<DisplayOptions>(webBuilder.Configuration.GetSection("Display"));

        var webApp = webBuilder.Build();
        webApp.UseStaticFiles();
        webApp.UseRouting();

        // PHASE 1: the authentication and the authorization must run before the endpoints.
        webApp.UseAuthentication();
        webApp.UseAuthorization();

        webApp.MapGet("/", context =>
        {
            context.Response.Redirect("/Users");
            return Task.CompletedTask;
        });
        webApp.MapControllerRoute(
            name: "default",
            pattern: "{controller=Users}/{action=Index}/{id?}");

        // The controllers that carry an explicit [Route] attribute (the file-storage
        // administration page of Phase 6) are reachable only through the attribute
        // routing, so the endpoint map has to know about them too.
        webApp.MapControllers();

        _webHost = webApp;
        await webApp.StartAsync();

        // ---------------- Playwright ----------------
        _playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true
        });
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
    /// Creates an isolated browser context (fresh cookies + storage) and a page.
    /// Every test gets its own context so sessions never leak between tests.
    /// </summary>
    public async Task<(IBrowserContext Context, IPage Page)> NewPageAsync(
        int width = 1440, int height = 900)
    {
        var context = await Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
            Locale = "vi-VN"
        });
        var page = await context.NewPageAsync();
        return (context, page);
    }

    /// <summary>
    /// Creates a browser context and signs it in through the real login form.
    ///
    /// <para>
    /// Since Phase 1 every screen of the web application requires a signed-in
    /// operator, so a browser test that navigates to /Users would only see the login
    /// page. The sign-in goes through the real form, so the session cookie is issued
    /// by the server exactly as it is in production.
    /// </para>
    /// </summary>
    public async Task<(IBrowserContext Context, IPage Page)> NewSignedInPageAsync(
        int width = 1440, int height = 900)
    {
        var (context, page) = await NewPageAsync(width, height);
        await SignInAsync(page);
        return (context, page);
    }

    /// <summary>
    /// Signs the browser in through the real login form. The test then behaves exactly
    /// like an operator in a browser: the session cookie is set by the server and the
    /// access token never reaches the page's JavaScript.
    /// </summary>
    public async Task SignInAsync(
        IPage page,
        string username = TestApiHostBuilder.AdminUsername,
        string password = TestApiHostBuilder.AdminPassword)
    {
        await page.GotoAsync(Url("/Account/Login"), new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle
        });

        await page.FillAsync("input[name='Username']", username);
        await page.FillAsync("input[name='Password']", password);
        await page.ClickAsync("[data-testid='login-submit']");

        // The login redirects to /Users when it succeeds.
        await page.WaitForURLAsync(url => url.Contains("/Users"), new PageWaitForURLOptions
        {
            Timeout = 15_000
        });
    }

    /// <summary>
    /// Locates the Web project's content root (the folder that holds "Views" and
    /// "wwwroot"). The test assembly runs from its own output folder, so the default
    /// content root would not contain the views or the static assets.
    /// </summary>
    /// <remarks>
    /// The lookup accepts BOTH "SRC" and "src". The folder on disk is "SRC", but a
    /// case-insensitive lookup would find "src" as well, and a hard-coded "SRC"
    /// alone would break on a checkout where the folder was renamed. Both spellings
    /// are tried, so the harness works on Windows AND on the case-sensitive Linux
    /// CI runner.
    /// </remarks>
    private static string ResolveWebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        // The candidate spellings of the source folder, in priority order.
        string[] sourceFolderNames = { "SRC", "src" };

        DirectoryInfo? repoRoot = null;
        while (dir is not null)
        {
            if (sourceFolderNames.Any(name => Directory.Exists(Path.Combine(dir.FullName, name))))
            {
                repoRoot = dir;
                break;
            }

            dir = dir.Parent;
        }

        string? webProject = null;
        if (repoRoot is not null)
        {
            foreach (var name in sourceFolderNames)
            {
                var candidate = Path.Combine(repoRoot.FullName, name, "UserManagement.Web");
                if (Directory.Exists(candidate))
                {
                    webProject = candidate;
                    break;
                }
            }
        }

        if (webProject is null)
        {
            throw new InvalidOperationException(
                "Could not locate the UserManagement.Web project folder " +
                "(expected <repo>/SRC/UserManagement.Web or <repo>/src/UserManagement.Web).");
        }

        return webProject;
    }

    /// <summary>Saves a screenshot into the artifact directory and returns its path.</summary>
    public async Task<string> ScreenshotAsync(IPage page, string name)
    {
        var path = Path.Combine(ArtifactDirectory, $"{name}.png");
        await page.ScreenshotAsync(new PageScreenshotOptions { Path = path, FullPage = true });
        return path;
    }

    /// <summary>
    /// Builds an absolute URL for the Web app. Playwright requires absolute URLs.
    /// </summary>
    public string Url(string relativePath)
        => relativePath.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? relativePath
            : WebBaseAddress.ToString().TrimEnd('/') + relativePath;

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _browser = null;
        _playwright?.Dispose();
        _playwright = null;

        if (_webHost is not null)
        {
            await _webHost.StopAsync();
            _webHost.Dispose();
        }

        if (_apiHost is not null)
        {
            await _apiHost.StopAsync();
            _apiHost.Dispose();
        }

        await DropDatabaseAsync();

        try
        {
            if (Directory.Exists(FileStorageRoot)) Directory.Delete(FileStorageRoot, recursive: true);
        }
        catch { /* ignore */ }

        Environment.SetEnvironmentVariable("Api__BaseUrl", null);
        Environment.SetEnvironmentVariable("Api__TimeoutSeconds", null);
        Environment.SetEnvironmentVariable("Display__TimeZoneId", null);
        Environment.SetEnvironmentVariable("DISABLE_HTTPS_REDIRECT", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTPS_PORT", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("Api__BaseUrl", null);
        Environment.SetEnvironmentVariable("Api__TimeoutSeconds", null);
        Environment.SetEnvironmentVariable("Display__TimeZoneId", null);
        Environment.SetEnvironmentVariable("DISABLE_HTTPS_REDIRECT", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTPS_PORT", null);
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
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
