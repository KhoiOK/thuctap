using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using MongoDB.Driver;
using UserManagement.Api.Data.Mongo;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.FileStorage;
using UserManagement.Api.Middleware;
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

// Cloudinary storage - replaces the local file storage for identity document images.
builder.Services.Configure<CloudinaryOptions>(builder.Configuration.GetSection(CloudinaryOptions.SectionName));
builder.Services.AddHttpClient<ICloudinaryStorage, CloudinaryStorage>((sp, client) =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CloudinaryOptions>>().Value;
    client.Timeout = options.Timeout;
    client.BaseAddress = new Uri("https://api.cloudinary.com");
});

// OCR options + PaddleOCR HTTP client.
builder.Services.Configure<OcrOptions>(builder.Configuration.GetSection(OcrOptions.SectionName));
builder.Services.AddHttpClient<IPaddleOcrClient, PaddleOcrClient>((sp, client) =>
{
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OcrOptions>>().Value;
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds <= 0 ? 30 : options.TimeoutSeconds);
});

// ---------------------------------------------------------------------------
// MongoDB
//
// The connection string is NEVER committed. It is read from
//   - the environment variable "MONGODB_URI" (highest priority), or
//   - "ConnectionStrings:MongoDb" in the configuration (which can itself be fed by
//     user-secrets, an env var, or a deployment secret store).
// ---------------------------------------------------------------------------
builder.Services.Configure<MongoDbOptions>(builder.Configuration.GetSection(MongoDbOptions.SectionName));

var mongoConnectionString =
    Environment.GetEnvironmentVariable("MONGODB_URI")
    ?? builder.Configuration.GetConnectionString("MongoDb")
    ?? throw new InvalidOperationException(
        "The MongoDB connection string must be configured. Set the environment variable " +
        "'MONGODB_URI' or the configuration key 'ConnectionStrings:MongoDb'.");

var mongoOptions = builder.Configuration.GetSection(MongoDbOptions.SectionName).Get<MongoDbOptions>()
                   ?? new MongoDbOptions();

var mongoClientSettings = MongoClientSettings.FromConnectionString(mongoConnectionString);
mongoClientSettings.ServerSelectionTimeout = TimeSpan.FromSeconds(mongoOptions.ServerSelectionTimeoutSeconds);
mongoClientSettings.ConnectTimeout = TimeSpan.FromSeconds(mongoOptions.ConnectTimeoutSeconds);
mongoClientSettings.RetryWrites = true;
mongoClientSettings.RetryReads = true;

builder.Services.AddSingleton<IMongoClient>(_ => new MongoClient(mongoClientSettings));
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

// Domain services
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IIdentityDocumentService, IdentityDocumentService>();
builder.Services.AddScoped<IOcrService, OcrService>();
builder.Services.AddSingleton<ImageValidator>();
builder.Services.AddSingleton<OcrNormalizer>();

// Background job that removes the temporary OCR images after they expire (BR-15).
builder.Services.AddHostedService<OcrCleanupService>();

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
// A failure is logged but does NOT stop the application: the API must still start
// so the operators can connect to the server and fix the problem.
// ---------------------------------------------------------------------------
try
{
    var indexOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<MongoDbOptions>>().Value;
    if (indexOptions.EnsureIndexesOnStartup)
    {
        var indexInitializer = app.Services.GetRequiredService<MongoIndexInitializer>();
        await indexInitializer.InitializeAsync();
    }
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Could not create the MongoDB indexes. The application continues, but the uniqueness rules may not be enforced.");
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

app.UseExceptionHandler();
app.UseHttpsRedirection();
app.UseRouting();
app.UseCors();
app.UseAuthorization();

app.MapControllers();

// Health endpoint for liveness checks. It also reports the MongoDB connectivity so
// a failing database is visible in the deployment monitoring.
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
