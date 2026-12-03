using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using System.Threading.RateLimiting;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Http;
using UserManagement.Api.Middleware;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;
using ApiProgram = UserManagement.Api.Program;

namespace UserManagement.Web.Tests.Infrastructure;

/// <summary>
/// Builds the Backend API host for the Web test harnesses.
///
/// <para>
/// Since Phase 1 the API is protected, so the host needs the whole authentication
/// stack: the JWT bearer scheme, the accounts repository, the token service and the
/// password hasher. The harness therefore shares ONE implementation instead of
/// duplicating it in every harness - a divergence between the harnesses would let the
/// integration tests pass while the browser tests fail (or the other way round).
/// </para>
/// </summary>
internal static class TestApiHostBuilder
{
    /// <summary>
    /// The throw-away signing key of the test API. It is a constant of the test
    /// assembly: the tests never talk to a production instance.
    /// </summary>
    public const string SigningKey = "TEST-ONLY-signing-key-do-not-use-in-production-0123456789";

    public const string Issuer = "user-management-api";
    public const string Audience = "user-management-web";

    /// <summary>The username of the administrator the tests sign in with.</summary>
    public const string AdminUsername = "test-admin";

    /// <summary>The password of the administrator. It meets the password policy.</summary>
    public const string AdminPassword = "TestAdmin123!";

    /// <summary>
    /// Builds the API host. The caller provides the configuration (database name,
    /// ports, ...) and the doubles it wants (Cloudinary, OCR).
    /// </summary>
    public static WebApplication Build(IConfiguration config)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddConfiguration(config);

        var maxRequestBodyBytes = builder.Configuration.GetValue<long?>("FileStorage:MaxRequestBodyBytes") ?? 11_534_336L;

        builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection("FileStorage"));
        builder.Services.AddSingleton<IFileStorage, LocalFileStorage>();
        builder.Services.Configure<CloudinaryOptions>(builder.Configuration.GetSection(CloudinaryOptions.SectionName));
        builder.Services.AddSingleton<ICloudinaryStorage, TestCloudinaryStorage>();

        builder.Services.Configure<OcrOptions>(builder.Configuration.GetSection(OcrOptions.SectionName));
        builder.Services.AddSingleton<IPaddleOcrClient, FakePaddleOcrClient>();

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ImageValidator>();
        builder.Services.AddSingleton<OcrNormalizer>();

        var connectionString = builder.Configuration.GetConnectionString("MongoDb")
            ?? throw new InvalidOperationException("ConnectionStrings:MongoDb must be configured.");
        builder.Services.Configure<MongoDbOptions>(builder.Configuration.GetSection(MongoDbOptions.SectionName));

        var mongoClientSettings = MongoClientSettings.FromConnectionString(connectionString);
        mongoClientSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(10);
        mongoClientSettings.ConnectTimeout = TimeSpan.FromSeconds(10);

        builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoClientSettings));
        builder.Services.AddSingleton<IMongoDbContext>(sp =>
        {
            var client = sp.GetRequiredService<IMongoClient>();
            var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MongoDbOptions>>().Value;
            return new MongoDbContext(client, options);
        });
        builder.Services.AddSingleton<IMongoTransactionRunner, MongoTransactionRunner>();
        builder.Services.AddSingleton<MongoIndexInitializer>();
        builder.Services.AddScoped<IUserRepository, UserRepository>();
        builder.Services.AddScoped<IIdentityDocumentRepository, IdentityDocumentRepository>();
        builder.Services.AddScoped<IOcrExtractionResultRepository, OcrExtractionResultRepository>();
        builder.Services.AddScoped<IAccountRepository, AccountRepository>();

        // Phase 2 - the durable audit trail and the quarantine of the soft-deleted
        // dependents. They are part of UserService's constructor, so they must be
        // registered here as well.
        builder.Services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        builder.Services.AddScoped<IDeletedIdentityDocumentRepository, DeletedIdentityDocumentRepository>();

        builder.Services.AddScoped<IUserService, UserService>();
        builder.Services.AddScoped<IIdentityDocumentService, IdentityDocumentService>();
        builder.Services.AddScoped<IOcrService, OcrService>();
        builder.Services.AddHttpContextAccessor();
        // Phase 2 - the identity of the caller of the current request.
        builder.Services.AddScoped<ICurrentActorAccessor, CurrentActorAccessor>();

        // Phase 4 - the idempotency records and the HTTP resilience. They are
        // part of the controllers and of the HTTP clients, so the test host has
        // to register them exactly like `Program.cs` does.
        builder.Services.Configure<HttpResilienceOptions>(builder.Configuration.GetSection(HttpResilienceOptions.SectionName));
        builder.Services.AddTransient<TransientHttpRetryHandler>();
        builder.Services.AddTransient<CorrelationIdPropagationHandler>();
        builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection(IdempotencyOptions.SectionName));
        builder.Services.AddScoped<IIdempotencyRepository, IdempotencyRepository>();
        builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();

        // Phase 6 - the durable queue of the pending asset deletions. They are part of
        // UserService's / IdentityDocumentService's / OcrService's constructor, so
        // the test host has to register them exactly like `Program.cs` does.
        builder.Services.Configure<FileStorageMaintenanceOptions>(builder.Configuration.GetSection(FileStorageMaintenanceOptions.SectionName));
        builder.Services.AddScoped<IPendingFileDeletionRepository, PendingFileDeletionRepository>();
        builder.Services.AddScoped<IFileDeletionService, FileDeletionService>();
        builder.Services.AddScoped<FileReconciliationService>();

        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
        builder.Services.AddProblemDetails();
        builder.Services.AddScoped<ModelStateValidationFilter>();

        // ---------------- Authentication (Phase 1) ----------------
        builder.Services
            .AddOptions<AuthOptions>()
            .Bind(builder.Configuration.GetSection(AuthOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.JwtSigningKey), "Auth:JwtSigningKey is required.")
            .Validate(o => o.JwtSigningKey.Length >= 32, "Auth:JwtSigningKey must be at least 32 characters.")
            .ValidateOnStart();

        builder.Services
            .AddAuthentication(JwtBearerOptions.SchemeName)
            .AddScheme<JwtBearerOptions, JwtBearerHandler>(JwtBearerOptions.SchemeName, _ => { });

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AppPolicies.Authenticated, policy => policy.RequireAuthenticatedUser());
            options.AddPolicy(AppPolicies.AdminOnly, policy =>
                policy.RequireAuthenticatedUser().RequireRole(AppRoles.Admin));
            options.AddPolicy(AppPolicies.OwnResource, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.AddRequirements(new OwnershipRequirement());
            });
        });

        builder.Services.AddSingleton<IAuthorizationHandler, OwnershipAuthorizationHandler>();
        builder.Services.AddSingleton<IPasswordService, PasswordServiceAdapter>();
        builder.Services.AddSingleton<ITokenService, TokenService>();
        builder.Services.AddScoped<IAuthService, AuthService>();
        builder.Services.AddSingleton<
            Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler,
            AuthorizationFailureHandler>();

        // ---------------- Rate limiting (Phase 1) ----------------
        var rateLimits = builder.Configuration.GetSection("RateLimiting").Get<RateLimitOptions>() ?? new RateLimitOptions();

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status429TooManyRequests;

            options.AddPolicy(RateLimitPolicies.Login, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimits.LoginPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));

            options.AddPolicy(RateLimitPolicies.Api, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimits.ApiPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));

            options.AddPolicy(RateLimitPolicies.Upload, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimits.UploadPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));

            options.AddPolicy(RateLimitPolicies.Ocr, httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rateLimits.OcrPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });

        var apiAssembly = typeof(ApiProgram).Assembly;
        builder.Services.AddControllers(options =>
            {
                options.Filters.AddService<ModelStateValidationFilter>();
            })
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(
                    System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false));
            })
            .ConfigureApiBehaviorOptions(options =>
            {
                options.SuppressModelStateInvalidFilter = true;
            })
            .AddApplicationPart(apiAssembly);

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
            {
                Title = "UserManagement.Api",
                Version = "v1"
            });
        });
        builder.WebHost.ConfigureKestrel(opts => { opts.Limits.MaxRequestBodySize = maxRequestBodyBytes; });

        var app = builder.Build();

        if (app.Environment.EnvironmentName == "Development")
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }
        // The correlation id middleware is the outermost one, exactly like in
        // `Program.cs`: it must wrap the exception handler so the `traceId` of
        // the ProblemDetails body is the correlation id.
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRouting();
        app.UseCors(cors =>
        {
            var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
            if (allowedOrigins.Length > 0)
            {
                cors.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
            }
        });

        // The rate limiter sits BEFORE the authentication so an unauthenticated flood
        // is rejected before any token is parsed.
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapControllers();
        app.MapGet("/health", () => Microsoft.AspNetCore.Http.Results.Ok(new { status = "ok" }));

        return app;
    }

    /// <summary>
    /// The configuration keys the API host needs. The signing key is a test constant.
    /// </summary>
    public static Dictionary<string, string?> BaseConfiguration(
        string connectionString,
        string databaseName,
        string fileStorageRoot,
        string allowedOrigin)
        => new()
        {
            ["ConnectionStrings:MongoDb"] = connectionString,
            ["MongoDb:DatabaseName"] = databaseName,
            ["FileStorage:RootPath"] = fileStorageRoot,
            ["FileStorage:MaxFileSizeBytes"] = "5242880",
            ["FileStorage:MaxRequestBodyBytes"] = "11534336",
            ["FileStorage:MaxPixelSize"] = "8000",
            ["AllowedOrigins:0"] = allowedOrigin,
            ["Ocr:Enabled"] = "true",
            ["Ocr:BaseUrl"] = "http://localhost:8100",
            ["Ocr:MinConfidence"] = "0.60",
            ["Ocr:HighConfidence"] = "0.85",
            ["Logging:LogLevel:Default"] = "Warning",

            // ---- Authentication (Phase 1) ----
            ["Auth:Issuer"] = Issuer,
            ["Auth:Audience"] = Audience,
            ["Auth:JwtSigningKey"] = SigningKey,
            ["Auth:AccessTokenMinutes"] = "60",
            ["Auth:RefreshTokenDays"] = "7",
            ["Auth:BootstrapAdminUsername"] = AdminUsername,
            ["Auth:BootstrapAdminPassword"] = AdminPassword,
            ["Auth:MaxFailedLoginAttempts"] = "10",
            ["Auth:LockoutMinutes"] = "15"
        };
}
