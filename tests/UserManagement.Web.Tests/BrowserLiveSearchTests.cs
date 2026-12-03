using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Browser-level tests of the live search of the user list (Phase 5).
///
/// <para>
/// The live search is the behaviour of the browser, not of the server: the
/// request must go out only after the user stopped typing (debounce), an
/// outdated request must be cancelled, and the rows of the table must be
/// replaced without a reload of the page. These tests drive a REAL Chromium
/// browser, so they see what the user sees.
/// </para>
/// </summary>
[Collection(nameof(BrowserTestCollection))]
public class BrowserLiveSearchTests : IAsyncLifetime
{
    private readonly BrowserTestHarness _harness = new();
    private IBrowserContext _context = null!;
    private IPage _page = null!;

    private readonly List<string> _consoleErrors = new();
    private readonly List<string> _failedRequests = new();

    public async Task InitializeAsync()
    {
        await _harness.InitializeAsync();
        (_context, _page) = await _harness.NewSignedInPageAsync();

        _page.Console += (_, msg) =>
        {
            if (msg.Type == "error") _consoleErrors.Add(msg.Text);
        };
        _page.RequestFailed += (_, req) =>
        {
            // Google Fonts is blocked in the sandbox; that is a third-party asset,
            // not an application request, so it is not counted as a failure.
            //
            // An ABORTED search request is not a failure either: it is the live
            // search cancelling the request of an outdated query on purpose.
            if (req.Url.Contains("fonts.googleapis.com") || req.Url.Contains("fonts.gstatic.com"))
                return;
            if (req.Failure == "net::ERR_ABORTED" && req.Url.Contains("/Users/Search"))
                return;
            _failedRequests.Add($"{req.Method} {req.Url} :: {req.Failure}");
        };
    }

    public async Task DisposeAsync()
    {
        await _context.CloseAsync();
        await _harness.DisposeAsync();
    }

    private async Task SeedUserAsync(string fullName, string email, string phone)
    {
        using var scope = _harness.ApiServices.CreateScope();
        await MongoTestData.SeedUserAsync(scope.ServiceProvider, fullName, email, phone);
    }

    private Task GoToAsync(string path)
        => _page.GotoAsync(_harness.Url(path), new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

    private void AssertNoBrowserErrors()
    {
        _consoleErrors.Should().BeEmpty("the page must not log any error");
        _failedRequests.Should().BeEmpty("no request of the page may fail");
    }

    // ============== Tests ==============

    [Fact]
    public async Task Live_Search_Filters_The_Rows_Without_Reloading_The_Page()
    {
        await SeedUserAsync("Nguyễn Văn Tìm Kiếm", $"timkiem-{Guid.NewGuid():N}@example.com", "0912345671");
        await SeedUserAsync("Trần Thị Khác", $"khac-{Guid.NewGuid():N}@example.com", "0912345672");

        await GoToAsync("/Users");

        // A marker on the window: if the page reloads, the marker is gone.
        await _page.EvaluateAsync("() => { window.__umPageMarker = 'kept'; }");

        await _page.GetByRole(AriaRole.Searchbox).FillAsync("Tìm Kiếm");

        // The row of the matching user appears...
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Nguyễn Văn Tìm Kiếm", Exact = true }))
            .ToBeVisibleAsync();

        // ...and the row of the other user is gone.
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Trần Thị Khác", Exact = true }))
            .Not.ToBeVisibleAsync();

        // The page was never reloaded: the marker is still there.
        var marker = await _page.EvaluateAsync<string?>("() => window.__umPageMarker ?? null");
        marker.Should().Be("kept", "the live search must replace the rows, not reload the page");

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Debounces_The_Request()
    {
        await SeedUserAsync("Nguyễn Văn Debounce", $"debounce-{Guid.NewGuid():N}@example.com", "0912345671");

        await GoToAsync("/Users");

        var searchRequests = new List<string>();
        _page.Request += (_, req) =>
        {
            if (req.Url.Contains("/Users/Search")) searchRequests.Add(req.Url);
        };

        // Type the query character by character - a fast typist.
        var box = _page.GetByRole(AriaRole.Searchbox);
        await box.ClickAsync();
        await box.PressSequentiallyAsync("Nguyen Van Debounce", new() { Delay = 30 });

        // Wait for the answer to arrive.
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Nguyễn Văn Debounce", Exact = true }))
            .ToBeVisibleAsync();

        // The debounce must have collapsed the whole word into ONE request.
        // Without it, every keystroke would have produced a request.
        searchRequests.Should().HaveCountLessThan(5,
            "the debounce must collapse the keystrokes into a single request, but these were sent: "
            + string.Join(" | ", searchRequests));
    }

    [Fact]
    public async Task Live_Search_Cancels_The_Request_Of_A_Previous_Query()
    {
        await SeedUserAsync("Nguyễn Văn Hủy", $"huy-{Guid.NewGuid():N}@example.com", "0912345671");
        await SeedUserAsync("Phan Thi Bbbb", $"bbbb-{Guid.NewGuid():N}@example.com", "0912345672");

        await GoToAsync("/Users");

        // The browser reports an aborted request as a failed request.
        var aborted = new List<string>();
        _page.RequestFailed += (_, req) =>
        {
            if (req.Url.Contains("/Users/Search"))
            {
                aborted.Add(req.Url);
            }
        };

        var box = _page.GetByRole(AriaRole.Searchbox);

        // The first query is typed and the request is held back by the route
        // interceptor, so it is still on its way when the second query starts.
        await _page.RouteAsync("**/Users/Search**", async route =>
        {
            if (route.Request.Url.Contains("keyword=aaaa"))
            {
                // The answer is late: the user has already typed something else.
                await Task.Delay(3000);
            }
            await route.ContinueAsync();
        });

        await box.FillAsync("aaaa");
        // The request is on its way (the interceptor holds the answer back).
        await _page.WaitForRequestAsync(r => r.Url.Contains("/Users/Search"), new() { Timeout = 10_000 });

        // Now the second query starts while the first one is still waiting.
        await box.FillAsync("bbbb");

        // The answer of the SECOND query is on screen: the row that matches it
        // is rendered. The answer of the first query ("aaaa" - no match) never
        // overwrites it, even when it arrives later.
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Phan Thi Bbbb", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 15_000 });

        // The field holds the second query.
        await Assertions.Expect(box).ToHaveValueAsync("bbbb");

        // The request of the outdated query was cancelled: the browser aborted
        // it instead of waiting for an answer nobody wants any more. The abort
        // happens when the browser gives up on the held-back request, so the
        // assertion polls until it shows up.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !aborted.Any(u => u.Contains("keyword=aaaa")))
        {
            await Task.Delay(250);
        }

        aborted.Should().Contain(url => url.Contains("keyword=aaaa"),
            "the request of the outdated query must be aborted, not left running");

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Shows_The_Empty_Message_When_Nothing_Matches()
    {
        await SeedUserAsync("Nguyễn Văn Có Tên", $"coten-{Guid.NewGuid():N}@example.com", "0912345671");

        await GoToAsync("/Users");

        await _page.GetByRole(AriaRole.Searchbox).FillAsync("khong-ton-tai-abcxyz");

        await Assertions.Expect(_page.GetByText("Không có kết quả nào khớp với từ khóa."))
            .ToBeVisibleAsync();

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Clears_With_The_Escape_Key()
    {
        await SeedUserAsync("Nguyễn Văn Xóa", $"xoa-{Guid.NewGuid():N}@example.com", "0912345671");

        await GoToAsync("/Users");

        var box = _page.GetByRole(AriaRole.Searchbox);
        await box.FillAsync("khong-ton-tai");
        await Assertions.Expect(_page.GetByText("Không có kết quả nào khớp với từ khóa."))
            .ToBeVisibleAsync();

        await box.PressAsync("Escape");

        // The field is empty again and the list is back to everything.
        await Assertions.Expect(box).ToHaveValueAsync(string.Empty);
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Nguyễn Văn Xóa", Exact = true }))
            .ToBeVisibleAsync();

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Updates_The_Url_Without_Reloading()
    {
        await SeedUserAsync("Nguyễn Văn Url", $"url-{Guid.NewGuid():N}@example.com", "0912345671");

        await GoToAsync("/Users");

        await _page.GetByRole(AriaRole.Searchbox).FillAsync("Url");

        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Nguyễn Văn Url", Exact = true }))
            .ToBeVisibleAsync();

        // The URL carries the query, so the page can be shared or reloaded.
        // The update happens when the answer arrives, so the assertion waits.
        await Assertions.Expect(_page).ToHaveURLAsync(new Regex(@"[?&]keyword=Url(&|$)"),
            new() { Timeout = 10_000 });

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Rewrites_The_Pager_Of_The_List()
    {
        // The pager is rendered by the server with the keyword of the page that
        // was loaded. After a live search the links must carry the NEW keyword,
        // otherwise "page 2" would show the page 2 of the previous query.
        //
        // Twelve users, so the list has more than one page and the pager has
        // links to rewrite. The phone numbers must be unique - the database
        // has a unique index on them. The names are the SAME, so the link of
        // the first page always shows one of the users that is on it.
        var baseDigits = Random.Shared.Next(10000000, 99999999).ToString();
        for (var i = 0; i < 12; i++)
        {
            await SeedUserAsync("Nguyen Van Pager", $"pager{i}-{Guid.NewGuid():N}@example.com",
                "09" + baseDigits[..6] + (i % 10).ToString() + (i / 10).ToString());
        }

        await GoToAsync("/Users");

        var pager = _page.Locator("[data-pagination]");
        await Assertions.Expect(pager).ToBeVisibleAsync();

        await _page.GetByRole(AriaRole.Searchbox).FillAsync("Pager");

        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Nguyen Van Pager", Exact = true }).First)
            .ToBeVisibleAsync(new() { Timeout = 10_000 });

        // The pager is rewritten when the answer arrives, so the assertion
        // waits until the links carry the new keyword.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        var links = Array.Empty<string>();
        while (DateTime.UtcNow < deadline)
        {
            links = await _page.Locator("[data-pagination] a[href]").EvaluateAllAsync<string[]>(
                "els => els.map(e => e.href)");
            if (links.Length > 0 && links.All(url => url.Contains("keyword=Pager"))) break;
            await Task.Delay(250);
        }

        links.Should().NotBeEmpty("the pager must have links");
        links.Should().OnlyContain(url => url.Contains("keyword=Pager"),
            "the links of the pager must carry the keyword of the live search");

        AssertNoBrowserErrors();
    }

    [Fact]
    public async Task Live_Search_Without_JavaScript_Falls_Back_To_The_Normal_Form()
    {
        await SeedUserAsync("Nguyễn Văn Không JS", $"khongjs-{Guid.NewGuid():N}@example.com", "0912345671");

        // A context with JavaScript switched off: the form must still work.
        var context = await _harness.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            JavaScriptEnabled = false
        });
        var page = await context.NewPageAsync();

        // The context starts with a clean cookie jar, so the operator has to
        // sign in again - the login page works without JavaScript too.
        await _harness.SignInAsync(page);

        await page.GotoAsync(_harness.Url("/Users"), new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        await page.GetByRole(AriaRole.Searchbox).FillAsync("Không JS");
        await page.GetByRole(AriaRole.Button, new() { Name = "Tìm kiếm" }).ClickAsync();
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // The page reloaded and shows the result of the normal GET form.
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Nguyễn Văn Không JS", Exact = true }))
            .ToBeVisibleAsync();

        await context.CloseAsync();
    }
}
