using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using MongoDB.Driver;
using System.Threading.RateLimiting;
using UserManagement.Api.Auth;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Data.Retention;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Http;
using UserManagement.Api.Middleware;
using UserManagement.Api.Observability;
using UserManagement.Api.Ocr;
using UserManagement.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Local development secrets: "appsettings.Development.local.json".
//
// The default host builder only loads "appsettings.json" and
// "appsettings.{Environment}.json". A file named "*.local.json" is never picked
// up, so the Cloudinary credentials in it were silently ignored and every
// identity-document upload failed with "Cloudinary chưa được cấu hình" (HTTP
// 500). The file is git-ignored and must stay untracked.
// ---------------------------------------------------------------------------
builder.Configuration.AddJsonFile(
    $"appsettings.{builder.Environment.EnvironmentName}.local.json",
    optional: true,
    reloadOnChange: true);

// ---------------------------------------------------------------------------
// The structured logging (Phase 8).
//
// In production the log goes to STDOUT as JSON, one object per line, which is
// what a log collector (Loki, the Elastic agent, CloudWatch, a Docker log
// driver) can parse without a regex. On a developer's machine a human-readable
// line is nicer, so the two formats are chosen by the environment.
//
// The JSON formatter carries the structured fields (the correlation id, the
// elapsed time, the status code) as FIELDS, not as a formatted sentence, so
// they can be queried and graphed.
//
// The scope of the correlation id is included by the JsonConsoleFormatter
// (IncludeScopes = true), so every line of a request carries the same trace
// id. That is what joins a log line with a metric with an audit record.
// ---------------------------------------------------------------------------
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));

// The default host already registered a console provider. A second one would
// write every line twice, so the providers are cleared first.
builder.Logging.ClearProviders();

if (builder.Environment.IsDevelopment())
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
        options.UseUtcTimestamp = true;
    });
}
else
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        options.UseUtcTimestamp = true;
        options.JsonWriterOptions = new System.Text.Json.JsonWriterOptions { Indented = false };
    });
}

// =================== Services ===================

builder.Services.AddControllers(options =>
    {
        // Convert ModelState errors to a single ValidationException with camelCase keys.
        options.Filters.AddService<ModelStateValidationFilter>();
    })
    .AddJsonOptions(options =>
    {
        // Force camelCase property names (per API-Spec §1.1) so error keys line up with
        // JSON property names. Also accept enum values as their string name (e.g. "Male").
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DictionaryKeyPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter(
                System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false));
    })
    .ConfigureApiBehaviorOptions(options =>
    {
        // Use our own validation pipeline so we can produce camelCase field names and
        // a single, consistent error format.
        options.SuppressModelStateInvalidFilter = true;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "User Management API",
        Version = "v1",
        Description = "REST API for User Management (CRUD Users, Identity Documents, Image storage)."
    });
});

// ProblemDetails (RFC 7807 / 9457). Customize to include traceId.
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = context =>
    {
        var http = context.HttpContext;
        var traceId = http.TraceIdentifier;
        if (!string.IsNullOrEmpty(traceId))
        {
            context.ProblemDetails.Extensions["traceId"] = traceId;
        }
    };
});

// CORS - chỉ cho phép origin Frontend
var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? Array.Empty<string>();

// `AllowCredentials` may NOT be combined with a wildcard origin: the browser rejects
// such a policy and the API would silently stop accepting the frontend's requests. The
// application refuses to start instead of failing later at runtime.
if (allowedOrigins.Any(origin => origin is "*" or "null" or ""))
{
    throw new InvalidOperationException(
        "Cors:AllowedOrigins must contain explicit origins. A wildcard ('*') cannot be " +
        "combined with AllowCredentials(). Set the real frontend origin, e.g. " +
        "https://your-domain.com");
}

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// FileStorage options (kept for the image validation limits: max size, max pixels).
builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection("FileStorage"));
builder.Services.AddSingleton<IFileStorage, LocalFileStorage>();

// ---------------------------------------------------------------------------
// The outbound HTTP resilience (Phase 4).
//
// Every call to an external service that is NOT idempotent goes through
// `HttpClientFactory`, so the handler pool is managed and the DNS is refreshed.
// On top of that the `TransientHttpRetryHandler` retries the requests that
// failed for a transient reason (a timeout, a 429, a 502/503/504) with an
// exponential backoff.
//
// The safety rule: a retry only happens for an idempotent request (GET, HEAD,
// PUT, DELETE) or for a POST that carries an `Idempotency-Key`. The OCR scan
// is a POST that costs several seconds of CPU, so it is NEVER retried
// automatically - a repeated scan would double the load on the very service
// that is the bottleneck.
// ---------------------------------------------------------------------------
builder.Services.Configure<HttpResilienceOptions>(builder.Configuration.GetSection(HttpResilienceOptions.SectionName));
builder.Services.AddTransient<TransientHttpRetryHandler>();
builder.Services.AddTransient<CorrelationIdPropagationHandler>();

// Cloudinary storage - replaces the local file storage for identity document images.
builder.Services.Configure<CloudinaryOptions>(builder.Configuration.GetSection(CloudinaryOptions.SectionName));
builder.Services.AddHttpClient<ICloudinaryStorage, CloudinaryStorage>((sp, client) =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CloudinaryOptions>>().Value;
    client.Timeout = options.Timeout;
    client.BaseAddress = new Uri("https://api.cloudinary.com");
})
// The upload and the delete are NOT idempotent - a retried upload would create
// a second asset, a retried delete would delete a newer version. The handler
// only retries them when the caller supplies an idempotency key.
.AddHttpMessageHandler<TransientHttpRetryHandler>()
// The correlation id of the current request is forwarded, so the trace of the
// API call and the trace of the Cloudinary call can be joined.
.AddHttpMessageHandler<CorrelationIdPropagationHandler>();

// OCR options + PaddleOCR HTTP client.
builder.Services.Configure<OcrOptions>(builder.Configuration.GetSection(OcrOptions.SectionName));
builder.Services.AddHttpClient<IPaddleOcrClient, PaddleOcrClient>((sp, client) =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OcrOptions>>().Value;
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds <= 0 ? 30 : options.TimeoutSeconds);
})
// The OCR scan is a POST that occupies a CPU-bound worker for seconds: it is
// never retried automatically.
.AddHttpMessageHandler<TransientHttpRetryHandler>()
// The correlation id of the current request is forwarded, so the trace of the
// API call and the trace of the OCR service call can be joined.
.AddHttpMessageHandler<CorrelationIdPropagationHandler>();

// ---------------------------------------------------------------------------
// MongoDB
//
// The connection string is NEVER committed. It is read from
//   - the environment variable "MONGODB_URI" (highest priority), or
//   - "ConnectionStrings:MongoDb" in the configuration (which can itself be fed by
//     user-secrets, an env var, or a deployment secret store).
//
// PHASE 8 CHANGE: the value is read INSIDE the registration lambda, not here.
//
// The reason is a bug that was found while writing the observability tests: the
// configuration of the test host is added by the host builder, and the host
// builder only runs at `builder.Build()` — which is LATER than this line. So a
// value that was read here would miss every configuration source that the host
// builder adds, and an EMPTY value in appsettings.json (which is the committed
// default, because the real value is a secret) would win over the real one and
// crash the application with a driver error instead of a clear message.
//
// Reading it inside the lambda means:
//   - the value is resolved when the client is first used, i.e. after the whole
//     configuration is in place;
//   - an empty value is treated as "not configured" and produces the
//     actionable message below instead of a driver exception.
// ---------------------------------------------------------------------------
builder.Services.Configure<MongoDbOptions>(builder.Configuration.GetSection(MongoDbOptions.SectionName));

builder.Services.AddSingleton<IMongoClient>(sp =>
{
    var mongoConnectionString =
        Environment.GetEnvironmentVariable("MONGODB_URI")
        ?? builder.Configuration.GetConnectionString("MongoDb");

    // An empty or blank value means "not configured". The committed
    // appsettings.json carries an empty placeholder on purpose (the real value
    // is a secret), so this is the NORMAL state of a fresh checkout.
    if (string.IsNullOrWhiteSpace(mongoConnectionString))
    {
        throw new InvalidOperationException(
            "The MongoDB connection string must be configured. Set the environment variable " +
            "'MONGODB_URI' or the configuration key 'ConnectionStrings:MongoDb'.");
    }

    var mongoOptions = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MongoDbOptions>>().Value;

    var mongoClientSettings = MongoClientSettings.FromConnectionString(mongoConnectionString);
    mongoClientSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(mongoOptions.ServerSelectionTimeoutSeconds);
    mongoClientSettings.ConnectTimeout = TimeSpan.FromSeconds(mongoOptions.ConnectTimeoutSeconds);
    mongoClientSettings.RetryWrites = true;
    mongoClientSettings.RetryReads = true;

    // Phase 8 - the observability of the database. The driver's command monitor
    // records the duration and the outcome of every command that leaves the
    // process, in one place. The command DOCUMENT is never read: it carries the
    // filter, and a filter on an email or on a document number is personal data.
    MongoCommandMonitor.Attach(mongoClientSettings);

    return new MongoClient(mongoClientSettings);
});

builder.Services.AddSingleton<IMongoDbContext>(sp =>
{
    var client = sp.GetRequiredService<IMongoClient>();
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MongoDbOptions>>().Value;
    return new MongoDbContext(client, options);
});
builder.Services.AddSingleton<IMongoTransactionRunner, MongoTransactionRunner>();
builder.Services.AddSingleton<MongoIndexInitializer>();

// Repositories - the ONLY place where MongoDB queries live.
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IIdentityDocumentRepository, IdentityDocumentRepository>();
builder.Services.AddScoped<IOcrExtractionResultRepository, OcrExtractionResultRepository>();
builder.Services.AddScoped<IAccountRepository, AccountRepository>();

// Phase 2 - the durable audit trail and the quarantine of the soft-deleted dependents.
builder.Services.AddScoped<IAuditLogRepository, AuditLogRepository>();
builder.Services.AddScoped<IDeletedIdentityDocumentRepository, DeletedIdentityDocumentRepository>();

// Phase 2 - the identity of the caller of the current request. The accessor is
// scoped because it reads the claims of the request that is being handled.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentActorAccessor, CurrentActorAccessor>();

// Phase 4 - the idempotency records. The repository is stateless, so a single
// instance is enough.
builder.Services.Configure<IdempotencyOptions>(builder.Configuration.GetSection(IdempotencyOptions.SectionName));
builder.Services.AddScoped<IIdempotencyRepository, IdempotencyRepository>();
builder.Services.AddScoped<IIdempotencyService, IdempotencyService>();

// Phase 6 - the durable queue of the pending asset deletions. A Cloudinary delete
// that fails is recorded here and retried by the background job, so an outage can
// never leave a permanent copy of an identity document on the CDN.
builder.Services.Configure<FileStorageMaintenanceOptions>(builder.Configuration.GetSection(FileStorageMaintenanceOptions.SectionName));
builder.Services.AddScoped<IPendingFileDeletionRepository, PendingFileDeletionRepository>();
builder.Services.AddScoped<IFileDeletionService, FileDeletionService>();
builder.Services.AddScoped<FileReconciliationService>();

// ---------------------------------------------------------------------------
// F-07 - the retention policy of the personal data.
//
// The system stores the images of the national ID cards of real people, and such
// data must be erased when the purpose that required it has expired. The service
// deletes the IMAGE and keeps the METADATA; the background job runs it on a
// schedule and the admin controller can preview and trigger it by hand.
// ---------------------------------------------------------------------------
builder.Services.Configure<DataRetentionOptions>(builder.Configuration.GetSection(DataRetentionOptions.SectionName));
builder.Services.AddScoped<RetentionService>();

// Domain services
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IIdentityDocumentService, IdentityDocumentService>();
builder.Services.AddScoped<IOcrService, OcrService>();
builder.Services.AddSingleton<ImageValidator>();
builder.Services.AddSingleton<OcrNormalizer>();

// ---------------------------------------------------------------------------
// Authentication and authorization (Phase 1).
//
// EVERY endpoint except /health and the login/refresh/logout calls requires a
// bearer token. The token is a JWT signed with HS256; the signing key comes from
// the configuration (environment variable / secret store) and the application
// refuses to start when it is missing or shorter than 256 bit.
//
// The accounts live in their own collection, separate from the `users` collection:
// a login account is a credential, a user record is the managed person.
// ---------------------------------------------------------------------------
// The signing key is validated when the host starts, NOT while this file is being
// evaluated. Reading the value eagerly would break the integration tests: the test
// host injects its throw-away key through a configuration source that is only added
// when the host is built.
//
// A missing or too short key is a FATAL configuration error: with a weak key anybody
// could forge an Admin token, so the application must not accept traffic.
builder.Services
    .AddOptions<AuthOptions>()
    .Bind(builder.Configuration.GetSection(AuthOptions.SectionName))
    .Validate(
        o => !string.IsNullOrWhiteSpace(o.JwtSigningKey),
        "The JWT signing key is not configured. Set the environment variable " +
        "'Auth__JwtSigningKey' (or the configuration key 'Auth:JwtSigningKey') to a random " +
        "value of at least 32 characters. Generate one with: " +
        "dotnet user-secrets set 'Auth:JwtSigningKey' \"<value>\"")
    .Validate(
        o => o.JwtSigningKey.Length >= 32,
        "The JWT signing key is too short. At least 32 characters are required for HS256.")
    .ValidateOnStart();

builder.Services
    .AddAuthentication(JwtBearerOptions.SchemeName)
    .AddScheme<JwtBearerOptions, JwtBearerHandler>(JwtBearerOptions.SchemeName, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AppPolicies.Authenticated, policy =>
        policy.RequireAuthenticatedUser());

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

// A failed authorization must answer with a ProblemDetails body (RFC 7807) instead of
// the bare 401/403 that ASP.NET Core produces by default - the frontend needs to tell
// "not logged in" from "not allowed".
builder.Services.AddSingleton<
    Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler,
    AuthorizationFailureHandler>();

// Background job that removes the temporary OCR images after they expire (BR-15).
builder.Services.AddHostedService<OcrCleanupService>();

// Phase 6 - the background job that drains the durable queue of the pending asset
// deletions (audit finding P1-08). It retries the deletions that could not be
// completed, and it is the safety net behind the two delete paths of the
// application.
builder.Services.AddHostedService<FileDeletionRetryService>();

// F-07 - the background job that enforces the retention policy. It runs the same
// purge as the admin controller, on a configurable schedule, and it honours the
// PurgeEnabled switch: with the switch off it only reports what it would do.
builder.Services.AddHostedService<RetentionPurgeService>();

// Kestrel / form options for large file uploads
var maxRequestBodyBytes = builder.Configuration.GetValue<long?>("FileStorage:MaxRequestBodyBytes") ?? 11_534_336L;
builder.Services.Configure<KestrelServerOptions>(options =>
{
    options.Limits.MaxRequestBodySize = maxRequestBodyBytes;
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxRequestBodyBytes;
    options.ValueLengthLimit = int.MaxValue;
});

builder.Services.AddHttpContextAccessor();

// ---------------------------------------------------------------------------
// Rate limiting (Phase 1).
//
// The OCR endpoints are the expensive ones: a single scan occupies a CPU-bound
// worker for several seconds, so an unbounded number of concurrent scans is a
// denial-of-service amplifier. The limits are per client IP and per policy.
//
// The values are configuration-driven so a deployment can loosen them without a
// rebuild:
//   RateLimiting:LoginPerMinute   - login attempts (default 10)
//   RateLimiting:ApiPerMinute     - the regular API (default 240)
//   RateLimiting:UploadPerMinute  - multipart uploads (default 60)
//   RateLimiting:OcrPerMinute     - OCR scan/preview (default 20)
// ---------------------------------------------------------------------------
var rateLimits = builder.Configuration.GetSection("RateLimiting").Get<RateLimitOptions>() ?? new RateLimitOptions();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // ---- login: strict, and it counts the failed attempts too ----
    options.AddPolicy(RateLimitPolicies.Login, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimits.LoginPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // ---- the regular API ----
    options.AddPolicy(RateLimitPolicies.Api, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimits.ApiPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // ---- multipart uploads (identity documents) ----
    options.AddPolicy(RateLimitPolicies.Upload, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rateLimits.UploadPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // ---- OCR: the most expensive operation ----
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

// Global exception handler (RFC 7807 ProblemDetails, no stack trace leak).
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

// MVC filter: convert ModelState errors to a single ValidationException with camelCase field names.
builder.Services.AddScoped<ModelStateValidationFilter>();

// =================== Pipeline ===================

var app = builder.Build();

// ---------------------------------------------------------------------------
// Create the indexes on startup. The operation is idempotent (createIndex is a
// no-op when the index already exists), so it is safe to run on every boot.
//
// PHASE 2 CHANGE: a REQUIRED index (a unique index that enforces a business rule)
// must exist before the application accepts traffic. When one is missing the
// application still starts - the operators need /health to diagnose it - but the
// readiness probe reports "not ready", so the deployment platform does not route
// traffic to it.
// ---------------------------------------------------------------------------
var indexHealth = new IndexHealthReport();
try
{
    var indexOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MongoDbOptions>>().Value;
    if (indexOptions.EnsureIndexesOnStartup)
    {
        var indexInitializer = app.Services.GetRequiredService<MongoIndexInitializer>();
        indexHealth = await indexInitializer.InitializeAsync();
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Could not create the MongoDB indexes. The application continues, but the uniqueness rules may not be enforced.");
    indexHealth.MarkFailed(ex.Message);
}

// The bootstrap administrator - created only when the account collection is empty.
try
{
    using (var scope = app.Services.CreateScope())
    {
        var authService = scope.ServiceProvider.GetRequiredService<IAuthService>();
        await authService.EnsureBootstrapAdminAsync();
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Could not create the bootstrap administrator account.");
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "User Management API v1");
        c.RoutePrefix = "swagger";
    });
}

// The correlation id middleware is the OUTERMOST one: it must run before the
// exception handler so that the `traceId` of the ProblemDetails body and the
// correlation id of the log lines are the same value, and before everything
// else so that every request - even one that is rejected by the rate limiter
// or by the CORS policy - carries a traceable id.
app.UseMiddleware<CorrelationIdMiddleware>();

// The metrics middleware sits directly after the correlation id, so a metric and
// a log line of the same request carry the same trace id. It is BEFORE the
// exception handler on purpose: the handler turns an exception into a 500, and
// the error rate must count it - a middleware that sat after the handler would
// never see the failures.
app.UseMiddleware<RequestMetricsMiddleware>();

app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseRouting();
app.UseCors();

// The rate limiter must sit BEFORE the authentication so that an unauthenticated
// flood is rejected before any token is parsed.
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// ---------------------------------------------------------------------------
// Health endpoints.
//
//   /health/live  - liveness: the process is up and can answer.
//   /health/ready - readiness: the API is able to serve traffic. It answers 503
//                   when MongoDB is unreachable or when a REQUIRED index is missing.
//   /health       - the legacy combined endpoint (kept for the existing monitoring).
//
// The readiness probe is what the deployment platform must use: it is the one that
// refuses traffic when the uniqueness rules are not enforced.
// ---------------------------------------------------------------------------
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }))
   .AllowAnonymous()
   .ExcludeFromDescription();

// ---------------------------------------------------------------------------
// The metrics endpoint.
//
// It exposes the operational state of the API in the Prometheus text exposition
// format: the request count, the request duration, the error rate, the OCR
// duration and queue length, the RAM and the CPU of the process, and the
// connectivity of MongoDB.
//
// It is ANONYMOUS on purpose: a Prometheus scraper has no session, and putting
// it behind the JWT would mean the monitoring system needs a login. What it
// exposes is the SHAPE of the traffic (a method, a status class, a route
// template) and never its CONTENT: no document number, no name, no file path
// and no user id ever enters a metric. If the deployment needs the endpoint to
// be private, it is a network-level concern (a private subnet or a reverse
// proxy), not something a token in the scrape config would solve.
// ---------------------------------------------------------------------------
app.MapGet("/metrics", async (
    IMongoDbContext mongo,
    IPendingFileDeletionRepository pending,
    CancellationToken ct) =>
{
    // The MongoDB connectivity is refreshed at scrape time: the gauge reports
    // the state of the LAST ping, so a scrape is also a heartbeat.
    try
    {
        await mongo.Database.RunCommandAsync<MongoDB.Bson.BsonDocument>(
            new MongoDB.Bson.BsonDocument("ping", 1), cancellationToken: ct);
        ApiMetrics.MongoUp.Set(1);
    }
    catch (Exception)
    {
        ApiMetrics.MongoUp.Set(0);
    }

    // The depth of the durable deletion queue is refreshed at scrape time as well.
    // The background job publishes it too, but a scrape must not depend on the job
    // having run recently: the alert on the stalled pipeline reads this value.
    try
    {
        ApiMetrics.PendingFileDeletions.Set(await pending.CountPendingAsync(ct));
        ApiMetrics.AbandonedFileDeletions.Set(await pending.CountAbandonedAsync(ct));
    }
    catch (Exception)
    {
        // A queue that cannot be counted is a missing value, not a broken scrape.
    }

    return Results.Text(
        MetricsRegistry.Instance.Render(),
        "text/plain; version=0.0.4; charset=utf-8");
})
.AllowAnonymous()
.ExcludeFromDescription();

app.MapGet("/health/ready", async (
    IMongoDbContext mongo,
    IPaddleOcrClient ocrClient,
    CancellationToken ct) =>
{
    var databaseOk = true;
    string? databaseError = null;

    try
    {
        await mongo.Database.RunCommandAsync<MongoDB.Bson.BsonDocument>(
            new MongoDB.Bson.BsonDocument("ping", 1), cancellationToken: ct);
        ApiMetrics.MongoUp.Set(1);
    }
    catch (Exception ex)
    {
        databaseOk = false;
        databaseError = ex.GetType().Name;
        ApiMetrics.MongoUp.Set(0);
    }

    var indexesOk = indexHealth.IsReady;

    // The OCR service is OPTIONAL: the user can always enter the data by hand, so
    // a broken OCR engine must NOT refuse the traffic of the whole API. Its state
    // is reported so an operator can see it, but it does not gate the readiness.
    var ocr = await ReadOcrHealthAsync(ocrClient, ct);

    if (!databaseOk || !indexesOk)
    {
        return Results.Json(
            new
            {
                status = "not-ready",
                database = databaseOk ? "ok" : "unreachable",
                databaseError,
                indexes = indexHealth.Summary,
                ocr
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    return Results.Ok(new
    {
        status = "ready",
        database = "ok",
        indexes = indexHealth.Summary,
        ocr
    });
})
.AllowAnonymous()
.ExcludeFromDescription();

// Reads the readiness of the OCR service. It never throws: a broken OCR service
// is a degraded feature, not a broken API.
static async Task<object> ReadOcrHealthAsync(IPaddleOcrClient ocrClient, CancellationToken ct)
{
    try
    {
        var health = await ocrClient.GetHealthAsync(ct);
        return new
        {
            status = health.IsReady ? "ready" : "not-ready",
            state = health.State,
            reason = health.Reason
        };
    }
    catch (Exception ex)
    {
        return new { status = "unknown", state = "unknown", reason = ex.GetType().Name };
    }
}

app.MapGet("/health", async (IMongoDbContext mongo, CancellationToken ct) =>
{
    try
    {
        await mongo.Database.RunCommandAsync<MongoDB.Bson.BsonDocument>(
            new MongoDB.Bson.BsonDocument("ping", 1), cancellationToken: ct);
        return Results.Ok(new { status = "ok", database = "ok" });
    }
    catch (Exception ex)
    {
        return Results.Json(
            new { status = "degraded", database = "unreachable", error = ex.GetType().Name },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
   .AllowAnonymous();

app.Run();

// Make Program visible to integration tests.
namespace UserManagement.Api
{
    public partial class Program { }
}
