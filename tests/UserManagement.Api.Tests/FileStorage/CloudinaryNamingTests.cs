using FluentAssertions;
using UserManagement.Api.FileStorage;
using Xunit;

namespace UserManagement.Api.Tests.FileStorage;

/// <summary>
/// Tests of the normalization of the asset names and the folder paths (Phase 6).
///
/// <para>
/// The public id ends up in a delivery URL and in a CDN path, so the parts of it that
/// come from the caller must not be able to escape their folder or smuggle a query
/// string into the URL.
/// </para>
/// </summary>
public class CloudinaryNamingTests
{
    [Theory]
    [InlineData("front", "front")]
    [InlineData("FRONT", "FRONT")]
    [InlineData("front-1", "front-1")]
    [InlineData("front_1", "front_1")]
    [InlineData("front 1", "front-1")]
    [InlineData("front/1", "front-1")]
    [InlineData("../etc/passwd", "etc-passwd")]
    [InlineData("front?x=1", "front-x-1")]
    [InlineData("front#frag", "front-frag")]
    [InlineData("front\r\nX-Injected: 1", "front-X-Injected-1")]
    public void NormalizeAssetPrefix_Removes_Everything_That_Is_Not_Safe(string input, string expected)
    {
        CloudinaryStorage.NormalizeAssetPrefix(input).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("///")]
    [InlineData("!!!")]
    public void NormalizeAssetPrefix_Falls_Back_To_A_Default_Name(string? input)
    {
        CloudinaryStorage.NormalizeAssetPrefix(input).Should().Be("asset");
    }

    [Fact]
    public void NormalizeAssetPrefix_Truncates_A_Long_Name()
    {
        var normalized = CloudinaryStorage.NormalizeAssetPrefix(new string('a', 200));

        normalized.Should().HaveLength(40);
    }

    [Fact]
    public void NormalizeAssetPrefix_Collapses_Runs_Of_Invalid_Characters()
    {
        CloudinaryStorage.NormalizeAssetPrefix("a///b").Should().Be("a-b");
    }

    [Theory]
    [InlineData("identity-documents/abc", "identity-documents/abc")]
    [InlineData("/identity-documents/abc/", "identity-documents/abc")]
    [InlineData("identity-documents//abc", "identity-documents/abc")]
    [InlineData("../identity-documents", "identity-documents")]
    [InlineData("identity-documents/../../etc", "identity-documents/etc")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("///", "")]
    public void NormalizeFolderSegment_Produces_A_Safe_Path(string? input, string expected)
    {
        CloudinaryStorage.NormalizeFolderSegment(input).Should().Be(expected);
    }

    [Fact]
    public void NormalizeFolderSegment_Never_Contains_A_Dot_Dot_Segment()
    {
        var normalized = CloudinaryStorage.NormalizeFolderSegment("a/../../b");

        normalized.Should().NotContain("..");
    }
}
