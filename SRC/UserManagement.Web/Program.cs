using Microsoft.AspNetCore.Authentication.Cookies;
using UserManagement.Web.Services;

var builder = WebApplication.CreateBuilder(args);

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

builder.Services.AddHttpClient<IApiClient, ApiClient>(client =>
{
    client.BaseAddress = new Uri(apiBaseUrl);
    client.Timeout = TimeSpan.FromSeconds(apiTimeoutSeconds);
    client.DefaultRequestHeaders.Accept.Clear();
    client.DefaultRequestHeaders.Accept.Add(
        new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
});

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

app.Run();

namespace UserManagement.Web
{
    public partial class Program { }
}
