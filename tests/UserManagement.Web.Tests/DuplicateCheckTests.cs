using System.Net;
using System.Text.Json;
using FluentAssertions;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Phase 5 — the duplicate check of the create / edit form.
///
/// <para>
/// The form asks the server whether an e-mail or a phone number is already
/// taken, so the operator learns about a duplicate before the form is sent.
/// The endpoint is <c>GET /Users/CheckDuplicate</c>.
/// </para>
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class DuplicateCheckTests : IAsyncLifetime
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

    private async Task<(string Email, string Phone, Guid Id)> CreateUserAsync(string fullName, string email)
    {
        var formGet = await _harness.WebClient.GetAsync("/Users/Create");
        var html = await formGet.Content.ReadAsStringAsync();
        var token = IntegrationTestHarness.ExtractAntiforgeryToken(html);

        var phone = "09" + DateTime.UtcNow.Ticks.ToString()[^8..];
        var response = await _harness.WebClient.PostAsync("/Users/Create", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["FullName"] = fullName,
                ["Email"] = email,
                ["PhoneNumber"] = phone,
                ["__RequestVerificationToken"] = token
            }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The create redirects to the details page; the id is in the URL.
        var location = response.RequestMessage?.RequestUri?.ToString() ?? string.Empty;
        var id = Guid.Parse(location[(location.LastIndexOf('/') + 1)..]);

        return (email, phone, id);
    }

    private async Task<JsonElement> CheckAsync(string query)
    {
        var response = await _harness.WebClient.GetAsync("/Users/CheckDuplicate?" + query);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue(
            "the duplicate check must not be cached");

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    // ============== Tests ==============

    [Fact]
    public async Task Check_Reports_A_Duplicate_Email()
    {
        var email = $"trung-{Guid.NewGuid():N}@example.com";
        await CreateUserAsync("Nguyen Van Trung", email);

        var payload = await CheckAsync("email=" + Uri.EscapeDataString(email));

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("duplicate").GetBoolean().Should().BeTrue();
        payload.GetProperty("field").GetString().Should().Be("email");
        payload.GetProperty("message").GetString().Should().Contain("đã được dùng");
    }

    [Fact]
    public async Task Check_Reports_A_Duplicate_PhoneNumber()
    {
        var email = $"sdt-{Guid.NewGuid():N}@example.com";
        var (_, phone, _) = await CreateUserAsync("Nguyen Van Sdt", email);

        var payload = await CheckAsync("phoneNumber=" + Uri.EscapeDataString(phone));

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("duplicate").GetBoolean().Should().BeTrue();
        payload.GetProperty("field").GetString().Should().Be("phoneNumber");
    }

    [Fact]
    public async Task Check_Reports_No_Duplicate_For_A_Free_Email()
    {
        var email = $"tu-do-{Guid.NewGuid():N}@example.com";

        var payload = await CheckAsync("email=" + Uri.EscapeDataString(email));

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("duplicate").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Check_Ignores_The_Record_That_Is_Being_Edited()
    {
        var email = $"edit-{Guid.NewGuid():N}@example.com";
        var (_, _, id) = await CreateUserAsync("Nguyen Van Edit", email);

        // Without the exclusion the record is a duplicate of itself.
        var withoutExclude = await CheckAsync("email=" + Uri.EscapeDataString(email));
        withoutExclude.GetProperty("duplicate").GetBoolean().Should().BeTrue();

        // With the exclusion it is not: the record may keep its own e-mail.
        var withExclude = await CheckAsync(
            "email=" + Uri.EscapeDataString(email) + "&excludeId=" + id.ToString());
        withExclude.GetProperty("duplicate").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Check_WithoutAnyValue_Reports_No_Duplicate()
    {
        var payload = await CheckAsync(string.Empty);

        payload.GetProperty("ok").GetBoolean().Should().BeTrue();
        payload.GetProperty("duplicate").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Check_RequiresASignedInOperator()
    {
        var anonymous = _harness.Web.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        var response = await anonymous.GetAsync("/Users/CheckDuplicate?email=someone@example.com");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CreateForm_CarriesTheHooksTheDuplicateCheckNeeds()
    {
        var response = await _harness.WebClient.GetAsync("/Users/Create");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();

        html.Should().Contain("data-duplicate-check");
        html.Should().Contain("data-duplicate-message=\"email\"");
        html.Should().Contain("data-duplicate-message=\"phoneNumber\"");
        html.Should().Contain("duplicate-check.js");
    }
}
