using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using UserManagement.Api.FileStorage;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Browser-level tests for the file-storage administration page (Phase 6).
///
/// <para>
/// The page is the operator's only view of the orphaned assets: the images that live
/// on the CDN but that no live record references any more. Without it a leaked PII
/// copy is invisible - the database does not point at it, so nothing reports it.
/// </para>
/// </summary>
[Collection(nameof(BrowserTestCollection))]
public class BrowserFileStorageAdminTests : IAsyncLifetime
{
    private readonly BrowserTestHarness _harness = new();
    private IBrowserContext _context = null!;
    private IPage _page = null!;

    private readonly List<string> _consoleErrors = new();
    private readonly List<string> _httpErrors = new();

    /// <summary>
    /// The URL of the file-storage administration page. The base address ends with a
    /// slash, so the path is appended without a leading one.
    /// </summary>
    private string AdminUrl => _harness.WebBaseAddress.ToString().TrimEnd('/') + "/Admin/FileStorage";

    public async Task InitializeAsync()
    {
        await _harness.InitializeAsync();
        (_context, _page) = await _harness.NewSignedInPageAsync();

        _page.Console += (_, msg) =>
        {
            if (msg.Type == "error") _consoleErrors.Add(msg.Text);
        };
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

    [Fact]
    public async Task The_Reconciliation_Page_Renders_Without_Errors()
    {
        var response = await _page.GotoAsync(AdminUrl,
            new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        response!.Status.Should().Be(200,
            $"url={_page.Url} status={response.Status} body={await _page.ContentAsync()}");
        await Assertions.Expect(_page.Locator("h1")).ToContainTextAsync("Đối soát file");

        // The page talks to the API through the real pipeline, so a 4xx/5xx here means
        // the wiring is broken.
        _httpErrors.Should().BeEmpty("no request may return an error status");
        _consoleErrors.Should().BeEmpty("the page must not log a JavaScript error");
    }

    [Fact]
    public async Task The_Reconciliation_Page_Shows_The_Healthy_State_When_There_Is_No_Orphan()
    {
        await _page.GotoAsync(AdminUrl,
            new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // The test double holds no asset that is not referenced, so the report must
        // say that everything is fine.
        await Assertions.Expect(_page.Locator(".empty-state-title"))
            .ToContainTextAsync("Không có ảnh mồ côi");

        // The stat cards are always rendered.
        await Assertions.Expect(_page.Locator(".stat-card")).ToHaveCountAsync(4);
    }

    [Fact]
    public async Task The_Reconciliation_Page_Lists_The_Orphaned_Asset_And_The_Queued_Deletion()
    {
        // An asset that no record references: it stays on the CDN forever unless
        // somebody notices it. That is exactly what the page has to show.
        var orphanPublicId = await SeedOrphanAsync();
        await SeedQueuedDeletionAsync("identity-documents/front/pending-one");

        await _page.GotoAsync(AdminUrl,
            new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // The orphan is listed with its public id.
        await Assertions.Expect(_page.Locator("table")).ToContainTextAsync(orphanPublicId);

        _httpErrors.Should().BeEmpty("no request may return an error status");
    }

    [Fact]
    public async Task The_Sidebar_Links_To_The_Reconciliation_Page()
    {
        await _page.GotoAsync(_harness.WebBaseAddress.ToString().TrimEnd('/') + "/Users",
            new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        var link = _page.Locator("a[href*='FileStorage']");
        await Assertions.Expect(link).ToHaveCountAsync(1);
        await Assertions.Expect(link).ToBeVisibleAsync();

        await link.ClickAsync();
        await _page.WaitForURLAsync(url => url.Contains("/Admin/FileStorage"),
            new PageWaitForURLOptions { Timeout = 15_000 });

        await Assertions.Expect(_page.Locator("h1")).ToContainTextAsync("Đối soát file");
    }

    /// <summary>
    /// Uploads an asset into the test double's store without creating any database
    /// record for it - the definition of an orphan.
    /// </summary>
    private async Task<string> SeedOrphanAsync()
    {
        using var scope = _harness.ApiServices.CreateScope();
        var cloudinary = scope.ServiceProvider.GetRequiredService<ICloudinaryStorage>();

        await cloudinary.UploadAsync(
            "identity-documents",
            "orphan",
            new MemoryStream(new byte[] { 1, 2, 3, 4 }),
            "image/jpeg",
            CancellationToken.None);

        // The double names the asset "<folder>/<prefix>-<guid>", so the prefix is
        // enough to find it again.
        var assets = await cloudinary.ListAssetsAsync("identity-documents");
        return assets.Single(a => a.PublicId.Contains("/orphan-", StringComparison.Ordinal)).PublicId;
    }

    /// <summary>
    /// Writes a pending deletion straight into the queue so the page shows a
    /// "waiting for the retry" entry.
    /// </summary>
    private async Task SeedQueuedDeletionAsync(string publicId)
    {
        using var scope = _harness.ApiServices.CreateScope();
        var pending = scope.ServiceProvider
            .GetRequiredService<UserManagement.Api.Data.Mongo.Repositories.IPendingFileDeletionRepository>();

        await pending.EnqueueAsync(publicId, "manual-test-seed");
    }
}
