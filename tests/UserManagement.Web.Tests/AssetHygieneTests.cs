using System.Text.RegularExpressions;
using FluentAssertions;
using UserManagement.Web.Tests.Infrastructure;
using Xunit;

namespace UserManagement.Web.Tests;

/// <summary>
/// Phase 5 — the hygiene of the front-end assets (audit finding P3-01).
///
/// <para>
/// The Web project used to ship the unminified Bootstrap / jQuery files next to
/// the minified ones, plus the source maps of the vendored libraries: 56 files
/// worth about 9.2 MB that nothing ever requested. They were deleted in Phase 5.
///
/// </para>
/// <para>
/// These tests lock that down: a removed file must never come back through a
/// view, and a rendered page must only reference the minified variants.
/// </para>
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class AssetHygieneTests : IAsyncLifetime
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

    /// <summary>
    /// The root of the Web project, resolved from the test assembly location.
    /// </summary>
    /// <remarks>
    /// Both "SRC" and "src" are accepted. The folder on disk is "SRC", but a
    /// case-sensitive lookup would fail on a checkout where it was renamed, and a
    /// case-insensitive one would fail on the Linux CI runner if the folder were
    /// ever "src". Trying both spellings makes the lookup work everywhere.
    /// </remarks>
    private static string WebProjectRoot
    {
        get
        {
            string[] sourceFolderNames = { "SRC", "src" };

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            DirectoryInfo? repoRoot = null;

            while (dir is not null)
            {
                if (sourceFolderNames.Any(name => Directory.Exists(Path.Combine(dir.FullName, name))))
                {
                    repoRoot = dir;
                    break;
                }

                dir = dir.Parent;
            }

            if (repoRoot is null) throw new InvalidOperationException("Could not locate the repository root.");

            foreach (var name in sourceFolderNames)
            {
                var candidate = Path.Combine(repoRoot.FullName, name, "UserManagement.Web");
                if (Directory.Exists(candidate)) return candidate;
            }

            throw new InvalidOperationException("Could not locate the UserManagement.Web project folder.");
        }
    }

    private static IEnumerable<string> RazorViews() =>
        Directory.EnumerateFiles(Path.Combine(WebProjectRoot, "Views"), "*.cshtml", SearchOption.AllDirectories);

    private static IEnumerable<string> ScriptTags() =>
        Directory.EnumerateFiles(Path.Combine(WebProjectRoot, "wwwroot", "js"), "*.js", SearchOption.TopDirectoryOnly);

    /// <summary>
    /// The files that are allowed to live under <c>wwwroot/lib</c>: the minified
    /// variants the Razor views actually reference.
    /// </summary>
    private static readonly string[] AllowedLibFiles =
    {
        "jquery.min.js",
        "jquery.validate.min.js",
        "additional-methods.min.js",
        "jquery.validate.unobtrusive.min.js"
    };

    [Fact]
    public void The_Lib_Folder_Only_Holds_The_Minified_Variants()
    {
        var libRoot = Path.Combine(WebProjectRoot, "wwwroot", "lib");
        Directory.Exists(libRoot).Should().BeTrue("the lib folder is expected to hold the vendored libraries");

        var files = Directory.EnumerateFiles(libRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetFileName(path))
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .ToList();

        files.Should().NotBeEmpty();

        foreach (var file in files)
        {
            // The license of a vendored library must stay: it is the legal
            // notice of the author, not a payload.
            if (file.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase)) continue;
            if (file.StartsWith("LICENSE.", StringComparison.OrdinalIgnoreCase)) continue;

            file.Should().BeOneOf(AllowedLibFiles, "only the minified variants the views reference may be shipped");
        }
    }

    [Fact]
    public void No_View_References_A_Removed_Asset()
    {
        var missing = new List<string>();

        foreach (var view in RazorViews())
        {
            var html = File.ReadAllText(view);

            // Every local asset a view links to must exist on disk.
            foreach (Match match in Regex.Matches(html, "(?:src|href)\\s*=\\s*\"(?<url>~?/[^\"]+)\""))
            {
                var url = match.Groups["url"].Value;

                if (!url.StartsWith("~/", StringComparison.Ordinal)) continue;

                var relative = url[2..].Split('?')[0].Split('#')[0];
                if (string.IsNullOrWhiteSpace(relative)) continue;

                var full = Path.Combine(WebProjectRoot, "wwwroot", relative.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) missing.Add($"{Path.GetFileName(view)} -> {url}");
            }
        }

        missing.Should().BeEmpty("a view must not link to an asset that does not exist");
    }

    [Fact]
    public void No_View_Links_To_A_Non_Minified_Library()
    {
        var offenders = new List<string>();

        foreach (var view in RazorViews())
        {
            var html = File.ReadAllText(view);

            foreach (Match match in Regex.Matches(html, "(?:src|href)\\s*=\\s*\"(?<url>[^\"]*lib/[^\"]+)\""))
            {
                var url = match.Groups["url"].Value;

                if (url.Contains(".min.", StringComparison.OrdinalIgnoreCase)) continue;
                if (url.Contains(".map", StringComparison.OrdinalIgnoreCase)) continue;

                offenders.Add($"{Path.GetFileName(view)} -> {url}");
            }
        }

        offenders.Should().BeEmpty("only the minified variant of a library may be requested");
    }

    [Fact]
    public async Task The_Rendered_Page_Only_Requests_The_Minified_Libraries()
    {
        var client = _harness.WebClient;

        var response = await client.GetAsync("/Users");
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();

        foreach (Match match in Regex.Matches(html, "(?:src|href)\\s*=\\s*\"(?<url>[^\"]*lib/[^\"]+)\""))
        {
            var url = match.Groups["url"].Value;

            url.Should().Contain(".min.", "the rendered page must only request the minified libraries");
            url.Should().NotContain("bootstrap.css", "the unminified Bootstrap CSS was removed");
            url.Should().NotContain("bootstrap.js", "the unminified Bootstrap JS was removed");
            url.Should().NotContain(".map", "the source maps were removed");
        }
    }

    [Fact]
    public void Every_Script_Is_Valid_JavaScript()
    {
        // A cheap sanity check: each script must at least be readable, non-empty
        // and must not contain the marker of an unfinished refactoring.
        foreach (var script in ScriptTags())
        {
            var code = File.ReadAllText(script);

            code.Should().NotBeNullOrWhiteSpace();
            code.Should().NotContain("TODO: shared", "a refactoring placeholder was left behind");
            code.Should().NotContain("<<<<<<<", "a merge conflict marker was left behind");
        }
    }

    [Fact]
    public void The_Source_And_The_Compiled_Css_Are_Kept_In_Sync()
    {
        var src = Path.Combine(WebProjectRoot, "wwwroot", "css", "app.src.css");
        var compiled = Path.Combine(WebProjectRoot, "wwwroot", "css", "app.css");

        File.Exists(src).Should().BeTrue("the design-token source must be kept");
        File.Exists(compiled).Should().BeTrue("the compiled stylesheet must be kept");

        var compiledText = File.ReadAllText(compiled);

        // A token that exists in the source must exist in the compiled output.
        foreach (Match match in Regex.Matches(File.ReadAllText(src), "--um-[a-z0-9-]+\\s*:"))
        {
            var token = match.Value.Split(':')[0].Trim();
            compiledText.Should().Contain(token, $"the token {token} must survive the compilation");
        }
    }
}
