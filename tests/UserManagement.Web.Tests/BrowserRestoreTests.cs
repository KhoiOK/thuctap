using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Browser-level tests for the soft-delete and the RESTORE (Phase 7).
///
/// <para>
/// Phase 2 made the soft-delete reversible: the identity documents of a deleted
/// person are quarantined instead of being destroyed, and the restore puts them
/// back. A reversible action that nobody can reach is not really reversible, so
/// Phase 7 added the page that lists the deleted records and the button that
/// restores them.
/// </para>
/// </summary>
[Collection(nameof(BrowserTestCollection))]
public class BrowserRestoreTests : IAsyncLifetime
{
    private readonly BrowserTestHarness _harness = new();
    private IBrowserContext _context = null!;
    private IPage _page = null!;

    private readonly List<string> _httpErrors = new();

    public async Task InitializeAsync()
    {
        await _harness.InitializeAsync();
        (_context, _page) = await _harness.NewSignedInPageAsync();

        _page.Response += (_, res) =>
        {
            if (res.Status >= 400 && !res.Url.Contains("fonts.g"))
                _httpErrors.Add($"{res.Status} {res.Url}");
        };
    }

    public async Task DisposeAsync()
    {
        await _context.CloseAsync();
        await _harness.DisposeAsync();
    }

    private Task GoToAsync(string path)
        => _page.GotoAsync(_harness.Url(path), new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

    private async Task<Guid> SeedUserAsync(string fullName, string email, string phone)
    {
        using var scope = _harness.ApiServices.CreateScope();
        var user = await MongoTestData.SeedUserAsync(scope.ServiceProvider, fullName, email, phone);
        return user.Id;
    }

    /// <summary>Soft-deletes a user through the real UI (the details page + the modal).</summary>
    private async Task SoftDeleteThroughTheUiAsync(Guid id)
    {
        await GoToAsync($"/Users/Details/{id}");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Xóa", Exact = true }).ClickAsync();
        await _page.Locator("#confirmDeleteModal [data-submit]").ClickAsync();
        await Assertions.Expect(_page.Locator("#toast-container .toast-success")).ToBeVisibleAsync();
        await _page.WaitForLoadStateAsync(LoadState.NetworkIdle);
    }

    [Fact]
    public async Task The_Deleted_Page_Lists_The_Deleted_User()
    {
        var id = await SeedUserAsync("Người Đã Xóa Mềm", "restore-listed@example.com", "0912345689");

        await SoftDeleteThroughTheUiAsync(id);

        await GoToAsync("/Users/Deleted");

        await Assertions.Expect(_page.Locator("h1")).ToContainTextAsync("đã xóa");
        await Assertions.Expect(_page.Locator("table")).ToContainTextAsync("restore-listed@example.com");
    }

    [Fact]
    public async Task The_Deleted_Page_Shows_The_Empty_State_When_Nothing_Was_Deleted()
    {
        await GoToAsync("/Users/Deleted");

        await Assertions.Expect(_page.Locator(".empty-state-title"))
            .ToContainTextAsync("Không có người dùng nào đã xóa");
    }

    [Fact]
    public async Task The_Restore_Button_Puts_The_User_Back_Into_The_List()
    {
        var id = await SeedUserAsync("Người Sẽ Khôi Phục", "restore-me@example.com", "0912345690");

        await SoftDeleteThroughTheUiAsync(id);

        // The user is gone from the active list.
        await GoToAsync("/Users");
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Người Sẽ Khôi Phục", Exact = true }))
            .Not.ToBeVisibleAsync();

        // The restore brings it back.
        await GoToAsync("/Users/Deleted");
        await _page.Locator("[data-testid='restore-user']").First.ClickAsync();
        await _page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        // The flag is cleared in the database.
        using (var scope = _harness.ApiServices.CreateScope())
        {
            var restored = await MongoTestData.FindUserByIdAsync(scope.ServiceProvider, id);
            restored.Should().NotBeNull();
            restored!.IsDeleted.Should().BeFalse();
            restored.DeletedAt.Should().BeNull();
        }

        // And the user is visible in the list again.
        await GoToAsync("/Users");
        await Assertions.Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Người Sẽ Khôi Phục", Exact = true }))
            .ToBeVisibleAsync();
    }

    [Fact]
    public async Task The_Restored_User_Is_Reachable_Again_On_Its_Details_Page()
    {
        var id = await SeedUserAsync("Người Khôi Phục Chi Tiết", "restore-details@example.com", "0912345691");

        await SoftDeleteThroughTheUiAsync(id);

        // While deleted, the details page says the record is not there.
        await GoToAsync($"/Users/Details/{id}");
        await Assertions.Expect(_page.Locator(".empty-text"))
            .ToContainTextAsync("Bắt đầu bằng cách thêm người dùng đầu tiên");

        // After the restore, it is back.
        await GoToAsync("/Users/Deleted");
        await _page.Locator("[data-testid='restore-user']").First.ClickAsync();
        await _page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await GoToAsync($"/Users/Details/{id}");
        await Assertions.Expect(_page.Locator("h1")).ToContainTextAsync("Người Khôi Phục Chi Tiết");
    }

    [Fact]
    public async Task The_Sidebar_Links_To_The_Deleted_Page()
    {
        await GoToAsync("/Users");

        var link = _page.Locator("a[href*='Deleted']");
        await Assertions.Expect(link).ToHaveCountAsync(1);

        await link.ClickAsync();
        await _page.WaitForURLAsync(url => url.Contains("/Users/Deleted"),
            new PageWaitForURLOptions { Timeout = 15_000 });

        await Assertions.Expect(_page.Locator("h1")).ToContainTextAsync("đã xóa");
    }

    [Fact]
    public async Task The_Restore_Page_Reports_No_Error()
    {
        await GoToAsync("/Users/Deleted");

        _httpErrors.Should().BeEmpty("no request may return an error status");
    }
}
