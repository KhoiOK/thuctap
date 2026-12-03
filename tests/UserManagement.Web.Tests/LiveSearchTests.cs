using System.Net;
using System.Text.Json;
using FluentAssertions;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Phase 5 — the live search of the user list.
///
/// <para>
/// The list asks the server as the user types (see
/// <c>wwwroot/js/live-search.js</c>). The endpoint behind it is
/// <c>GET /Users/Search</c>, which answers with JSON instead of a whole page.
/// </para>
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class LiveSearchTests : IAsyncLifetime
{
    private IntegrationTestHarness _harness = null!;

    public async Task InitializeAsync()
    {
        _harness = new IntegrationTestHarness();
        await _harness.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    // ============== Helpers ==============

    /// <summary>
    /// A valid Vietnamese phone number: 10 digits, starting with 09. The business
    /// rule rejects anything else, so the tests must use a real-looking number.
    /// The suffix is built from digits only - a GUID would bring letters along.
    /// </summary>
    private static string NewPhoneNumber()
    {
        var digits = DateTime.UtcNow.Ticks.ToString()[^8..];
        return "09" + digits;
    }

    private async Task<string> CreateUserAsync(string fullName, string email)
    {
        var formGet = await _harness.WebClient.GetAsync("/Users/Create");
        var html = await formGet.Content.ReadAsStringAsync();
        var token = IntegrationTestHarness.ExtractAntiforgeryToken(html);

        var response = await _harness.WebClient.PostAsync("/Users/Create", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["FullName"] = fullName,
                ["Email"] = email,
                ["PhoneNumber"] = NewPhoneNumber(),
                ["__RequestVerificationToken"] = token
            }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return email;
    }

    private async Task<JsonElement> SearchAsync(string query)
    {
        var url = "/Users/Search?keyword=" + Uri.EscapeDataString(query);
        var response = await _harness.WebClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue(
            "the live search must not be cached by the browser or a proxy");

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    // ============== Tests ==============

    [Fact]
    public async Task Search_WithoutKeyword_ReturnsTheWholeList()
    {
        await CreateUserAsync("Nguyễn Văn Alpha", $"alpha-{Guid.NewGuid():N}@example.com");

        var payload = await SearchAsync(string.Empty);

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("totalItems").GetInt32().Should().BeGreaterThan(0);
        payload.GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Search_WithKeyword_FiltersTheList()
    {
        var email = $"needle-{Guid.NewGuid():N}@example.com";
        await CreateUserAsync("Pham Thi Needle", email);

        var payload = await SearchAsync("Needle");

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();

        var items = payload.GetProperty("items").EnumerateArray().ToList();
        items.Should().NotBeEmpty("the user that was just created must be found");
        items.Should().OnlyContain(i =>
            i.GetProperty("fullName").GetString()!.Contains("Needle", StringComparison.OrdinalIgnoreCase)
            || i.GetProperty("email").GetString()!.Contains("Needle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Search_WithKeywordThatMatchesNothing_ReturnsAnEmptyListAndNotAnError()
    {
        var payload = await SearchAsync("khong-ton-tai-abcxyz-" + Guid.NewGuid().ToString("N"));

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("totalItems").GetInt32().Should().Be(0);
        payload.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Search_AnswerCarriesTheShapeTheBrowserExpects()
    {
        await CreateUserAsync("Nguyen Van Shape", $"shape-{Guid.NewGuid():N}@example.com");

        var payload = await SearchAsync("Shape");

        // The browser reads these fields by name - a rename would break the live
        // search silently, so the shape is asserted here.
        payload.TryGetProperty("ok", out _).Should().BeTrue();
        payload.TryGetProperty("totalItems", out _).Should().BeTrue();
        payload.TryGetProperty("totalPages", out _).Should().BeTrue();
        payload.TryGetProperty("page", out _).Should().BeTrue();
        payload.TryGetProperty("pageSize", out _).Should().BeTrue();
        payload.TryGetProperty("items", out _).Should().BeTrue();

        var item = payload.GetProperty("items").EnumerateArray().First();
        item.TryGetProperty("id", out _).Should().BeTrue();
        item.TryGetProperty("fullName", out _).Should().BeTrue();
        item.TryGetProperty("email", out _).Should().BeTrue();
        item.TryGetProperty("phoneNumber", out _).Should().BeTrue();
        item.TryGetProperty("gender", out _).Should().BeTrue();
        item.TryGetProperty("identityDocumentCount", out _).Should().BeTrue();
        item.TryGetProperty("createdAt", out _).Should().BeTrue();
    }

    [Fact]
    public async Task Search_TruncatesAnOverlongKeyword()
    {
        var longKeyword = new string('a', 500);
        var payload = await SearchAsync(longKeyword);

        // The endpoint must not fail on a keyword that is too long - it
        // truncates it and answers normally.
        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Search_ClampsThePageSizeToTheAllowedRange()
    {
        var url = "/Users/Search?keyword=&page=0&pageSize=9999";
        var response = await _harness.WebClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        root.GetProperty("page").GetInt32().Should().Be(1);
        root.GetProperty("pageSize").GetInt32().Should().BeLessThanOrEqualTo(100);
    }

    [Fact]
    public async Task Search_IgnoresAnUnknownSortColumn()
    {
        var url = "/Users/Search?keyword=&sortBy=DROP+TABLE&sortOrder=sideways";
        var response = await _harness.WebClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Search_RequiresASignedInOperator()
    {
        // A client that does not carry the session cookie must not be able to
        // read the list of users. The MVC app answers with a redirect to the
        // login page; the important part is that no user data is returned.
        //
        // A separate client of the same factory is used so the session cookie
        // of the signed-in operator is NOT sent along with the request.
        var anonymous = _harness.Web.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        var response = await anonymous.GetAsync("/Users/Search?keyword=");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden);

        // A redirect to the login page must not carry any user data.
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var location = response.Headers.Location?.ToString() ?? string.Empty;
            location.Should().Contain("Login");
        }

        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("\"ok\":true",
            "the anonymous client must not receive the list of users");
    }

    [Fact]
    public async Task ListPage_CarriesTheHooksTheLiveSearchNeeds()
    {
        // At least one user, so the table (and not the empty state) is rendered.
        await CreateUserAsync("Nguyen Van Hooks", $"hooks-{Guid.NewGuid():N}@example.com");

        var response = await _harness.WebClient.GetAsync("/Users");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();

        // The form carries the URL of the JSON endpoint.
        html.Should().Contain("data-search-form");
        html.Should().Contain("data-search-url");
        // The table and its body carry the hooks the script replaces.
        html.Should().Contain("data-users-tbody");
        html.Should().Contain("data-users-table");
        // The script itself is loaded.
        html.Should().Contain("live-search.js");
    }
}
