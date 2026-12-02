using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UserManagement.Api.Data.Mongo.Repositories;
using UserManagement.Api.Services;
using Xunit;

namespace UserManagement.Api.Tests.Phase4;

/// <summary>
/// Unit tests for the idempotency key handling.
/// </summary>
public class IdempotencyKeyTests
{
    [Fact]
    public void ValidateKey_ReturnsNull_WhenTheHeaderIsMissing()
    {
        IdempotencyOptions.ValidateKey(null, 128).Should().BeNull();
        IdempotencyOptions.ValidateKey("   ", 128).Should().BeNull();
    }

    [Fact]
    public void ValidateKey_Trims_TheValue()
    {
        IdempotencyOptions.ValidateKey("  key-1  ", 128).Should().Be("key-1");
    }

    [Fact]
    public void ValidateKey_Accepts_TheSafeCharacters()
    {
        IdempotencyOptions.ValidateKey("abc-123_XYZ.1:2", 128).Should().Be("abc-123_XYZ.1:2");
    }

    [Fact]
    public void ValidateKey_Throws_WhenTheKeyIsTooLong()
    {
        var longKey = new string('a', 200);

        var action = () => IdempotencyOptions.ValidateKey(longKey, 128);

        action.Should().Throw<UserManagement.Api.Exceptions.ValidationException>();
    }

    [Theory]
    [InlineData("key with space")]
    [InlineData("key\r\ninjected")]
    [InlineData("key;semicolon")]
    [InlineData("key\"quote")]
    public void ValidateKey_Throws_WhenTheKeyIsNotSafe(string key)
    {
        var action = () => IdempotencyOptions.ValidateKey(key, 128);

        action.Should().Throw<UserManagement.Api.Exceptions.ValidationException>();
    }
}
