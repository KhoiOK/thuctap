using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.FileStorage;
using Xunit;

namespace UserManagement.Api.Tests.FileStorage;

/// <summary>
/// Tests of the Cloudinary asset listing (Phase 6).
///
/// <para>
/// The listing is what makes an orphaned PII copy visible: without it the database
/// does not point at the asset, so nothing reports it.
/// </para>
/// </summary>
public class CloudinaryAssetListingTests
{
    private const string CloudName = "demo-cloud";
    private const string ApiKey = "1234567890";
    private const string ApiSecret = "s3cr3t";

    private static CloudinaryStorage Create(HttpMessageHandler handler)
    {
        var options = new CloudinaryOptions
        {
            CloudName = CloudName,
            ApiKey = ApiKey,
            ApiSecret = ApiSecret,
            Folder = "user-management",
            UseSecureDelivery = true
        };

        return new CloudinaryStorage(
            new HttpClient(handler),
            Options.Create(options),
            NullLogger<CloudinaryStorage>.Instance);
    }

    [Fact]
    public async Task List_Uses_The_Authenticated_Resource_Type()
    {
        // The assets were uploaded with type `authenticated`. Listing the `upload`
        // type would show nothing, so the secure delivery MUST be reflected in the
        // listing.
        var handler = new StubHandler(_ => Ok("""{"resources":[]}"""));
        var storage = Create(handler);

        await storage.ListAssetsAsync("identity-documents", 50, default);

        handler.LastRequestUri!.ToString().Should().Contain("/resources/image/authenticated/");
        handler.LastRequestUri!.ToString().Should().Contain("max_results=50");
        handler.LastRequestUri!.ToString().Should().Contain("signature=");
        handler.LastRequestUri!.ToString().Should().Contain($"api_key={ApiKey}");
    }

    [Fact]
    public async Task List_Uses_The_Upload_Resource_Type_When_The_Secure_Delivery_Is_Disabled()
    {
        var handler = new StubHandler(_ => Ok("""{"resources":[]}"""));
        var storage = Create(handler);

        var options = new CloudinaryOptions
        {
            CloudName = CloudName,
            ApiKey = ApiKey,
            ApiSecret = ApiSecret,
            Folder = "user-management",
            UseSecureDelivery = false
        };

        storage = new CloudinaryStorage(
            new HttpClient(handler),
            Options.Create(options),
            NullLogger<CloudinaryStorage>.Instance);

        await storage.ListAssetsAsync("identity-documents", 50, default);

        handler.LastRequestUri!.ToString().Should().Contain("/resources/image/upload/");
    }

    [Fact]
    public async Task List_Returns_The_Assets_Of_The_Payload()
    {
        var handler = new StubHandler(_ => Ok("""
            {"resources":[
              {"public_id":"user-management/identity-documents/a/front-1","format":"jpg","bytes":900,"created_at":"2026-01-02T03:04:05Z"},
              {"public_id":"user-management/identity-documents/a/back-1","format":"png","bytes":1200}
            ]}
            """));

        var storage = Create(handler);

        var assets = await storage.ListAssetsAsync("identity-documents", 50, default);

        assets.Should().HaveCount(2);
        assets[0].PublicId.Should().Be("user-management/identity-documents/a/front-1");
        assets[0].Format.Should().Be("jpg");
        assets[0].Bytes.Should().Be(900);
        assets[0].CreatedAt.Should().NotBeNull();
        assets[1].PublicId.Should().Be("user-management/identity-documents/a/back-1");
        assets[1].Bytes.Should().Be(1200);
        assets[1].CreatedAt.Should().BeNull("a missing created_at must not be faked");
    }

    [Fact]
    public async Task List_Returns_An_Empty_List_When_The_Listing_Fails()
    {
        // The reconciliation is a diagnostic. A broken listing must not break the
        // application.
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"message":"forbidden"}}""")
        });

        var storage = Create(handler);

        var assets = await storage.ListAssetsAsync("identity-documents", 50, default);

        assets.Should().BeEmpty();
    }

    [Fact]
    public async Task List_Returns_An_Empty_List_When_The_Storage_Is_Not_Configured()
    {
        var handler = new StubHandler(_ => Ok("""{"resources":[]}"""));
        var storage = new CloudinaryStorage(
            new HttpClient(handler),
            Options.Create(new CloudinaryOptions { CloudName = CloudName, ApiKey = ApiKey }),
            NullLogger<CloudinaryStorage>.Instance);

        var assets = await storage.ListAssetsAsync("identity-documents", 50, default);

        assets.Should().BeEmpty();
        handler.RequestCount.Should().Be(0, "an unconfigured storage must not call the API");
    }

    [Theory]
    [InlineData("""{"resources":[]}""", 0)]
    [InlineData("""{"resources":[{"public_id":"a/b"}]}""", 1)]
    [InlineData("""{"resources":[{"format":"jpg"}]}""", 0)]
    [InlineData("""{"resources":"not-an-array"}""", 0)]
    [InlineData("not json", 0)]
    [InlineData("", 0)]
    public void ParseAssetList_Handles_Every_Shape(string body, int expected)
    {
        CloudinaryStorage.ParseAssetList(body).Should().HaveCount(expected);
    }

    // ---------- Stub handler ----------

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public Uri? LastRequestUri { get; private set; }
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            LastRequestUri = request.RequestUri;
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
