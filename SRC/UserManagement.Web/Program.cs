using Microsoft.AspNetCore.Authentication.Cookies;
using UserManagement.Web.Http;
using UserManagement.Web.Middleware;
using UserManagement.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// The structured logging (Phase 8).
//
// In production the log goes to STDOUT as JSON, one object per line, so a log
// collector can parse it without a regex. On a developer's machine the
// human-readable format is kept.
//
// The default host already registered a console provider. A second one would
// write every line twice, so the providers are cleared first.
// ---------------------------------------------------------------------------
builder.Logging.ClearProviders();
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));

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

builder.Services.AddControllersWithViews();

// Anti-forgery for POST/DELETE controllers (UI-Spec §1.4 + §7.2 require it for delete actions).
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.Name = "UserManagement.Antiforgery";
});

// ---------------------------------------------------------------------------
// Cookie authentication (Phase 1).
//
// The browser proves its identity with an encrypted, HTTP-only cookie. The tokens
// that the API issued are kept in separate HTTP-only cookies and are attached to
// every API call by the API client, so the browser's JavaScript never touches a
// credential.
//
// The key management of the ASP.NET Core Data Protection is used for the cookie
// ticket, so the cookie survives a restart of the process.
// ---------------------------------------------------------------------------
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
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

        // The ticket is encrypted with the ASP.NET Core Data Protection. The keys are
        // persisted by the framework (the user profile / the container's data folder),
        // so the cookie survives a restart of the process. A tampered cookie is
        // rejected by the protection.
        //
        // The `Auth:JwtSigningKey` is therefore only needed by the API - the web
        // application authenticates AGAINST the API and never signs a token itself.
    });

builder.Services.AddAuthorization();

// The session of the signed-in operator (claims + token cookies).
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IWebSession, CookieWebSession>();

// Typed HttpClient for the Backend API. Base URL comes from configuration (Api:BaseUrl).
var apiBaseUrl = builder.Configuration["Api:BaseUrl"]
    ?? throw new InvalidOperationException("Api:BaseUrl must be configured.");
var apiTimeoutSeconds = builder.Configuration.GetValue<int?>("Api:TimeoutSeconds") ?? 30;

// The correlation id of the current request is forwarded, so the trace of the
// Web call and the trace of the API call can be joined afterwards.
//
// The handler itself has to be registered as a TRANSIENT service: the
// `AddHttpMessageHandler<T>` overload resolves it from the DI container, and
// a handler that is only used as a type argument is never registered by
// itself. Without this registration the first call to the API fails with
// "No service for type 'CorrelationIdPropagationHandler' has been registered".
builder.Services.AddTransient<CorrelationIdPropagationHandler>();

builder.Services.AddHttpClient<IApiClient, ApiClient>(client =>
{
    client.BaseAddress = new Uri(apiBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(apiTimeoutSeconds);
    client.DefaultRequestHeaders.Accept.Clear();
    client.DefaultRequestHeaders.Accept.Add(
        new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
})
.AddHttpMessageHandler<CorrelationIdPropagationHandler>();

builder.Services.AddScoped<IUsersApiClient, UsersApiClient>();
builder.Services.AddScoped<IAuthApiClient, AuthApiClient>();

// Time zone configuration for display layer (Vietnam).
builder.Services.Configure<DisplayOptions>(builder.Configuration.GetSection("Display"));

// =================== Pipeline ===================

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

var enableHttpsRedirect = !string.Equals(
    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
    "Testing",
    StringComparison.OrdinalIgnoreCase)
    && !string.Equals(
        Environment.GetEnvironmentVariable("DISABLE_HTTPS_REDIRECT"),
        "true",
        StringComparison.OrdinalIgnoreCase);

if (enableHttpsRedirect)
{
    app.UseHttpsRedirection();
}
app.UseStaticFiles();

// The correlation id middleware is the OUTERMOST one of the pipeline, so that
// every request - including one that is rejected by the authorization or that
// throws - carries a traceable id, and so that the id reaches the API call
// that the request makes.
app.UseMiddleware<CorrelationIdMiddleware>();

app.UseRouting();

// PHASE 1: the authentication and the authorization must run before the endpoints.
app.UseAuthentication();
app.UseAuthorization();

// Auto-redirect "/" -> "/Users" per UI-Spec §2.
app.MapGet("/", context =>
{
    context.Response.Redirect("/Users");
    return Task.CompletedTask;
});

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Users}/{action=Index}/{id?}");

// The controllers that carry an explicit [Route] attribute (the file-storage
// administration page of Phase 6) are reachable only through the attribute
// routing, so the endpoint map has to know about them too.
app.MapControllers();

// ---------------------------------------------------------------------------
// The health endpoints (Phase 8).
//
//   /health/live  - liveness: the process is up and can answer.
//   /health/ready - readiness: the Web tier can serve a page.
//
// The two are different on purpose. The Web tier is STATELESS: it holds no
// session state of its own (the API holds the data, the cookie holds the
// token). So the liveness probe answers as soon as the process answers, and
// the readiness probe checks the one thing that can really block a page: the
// reachability of the API.
//
// A failure of the API is a DEGRADED tier, not a dead one: the pages still
// render and show the error to the user. So the readiness probe answers 503
// (the platform stops routing new traffic to it) but the liveness probe keeps
// answering 200 (the platform does NOT restart the container, because a
// restart would not fix an API that is down).
//
// Both are anonymous: a probe has no session, and a health check is not a
// secret - it exposes nothing but the up/down state.
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }))
   .AllowAnonymous()
   .ExcludeFromDescription();

app.MapGet("/health/ready", async (IUsersApiClient usersApiClient, CancellationToken ct) =>
{
    try
    {
        // A cheap authenticated call: it proves that the API answers AND that
        // the credentials work. A plain "can I reach the socket" check would
        // report ready for an API that answers 401 on everything.
        var result = await usersApiClient.ListAsync(
            keyword: null, page: 1, pageSize: 1, sortBy: "createdAt", sortOrder: "desc", ct);

        if (!result.IsSuccess)
        {
            return Results.Json(
                new { status = "not-ready", api = "error", statusCode = result.StatusCode },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Ok(new { status = "ready", api = "ok" });
    }
    catch (Exception ex)
    {
        return Results.Json(
            new { status = "not-ready", api = "unreachable", error = ex.GetType().Name },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
})
.AllowAnonymous()
.ExcludeFromDescription();

app.Run();

namespace UserManagement.Web
{
    public partial class Program { }
}
