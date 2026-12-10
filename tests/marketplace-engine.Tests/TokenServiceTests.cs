#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections;
using System.Reflection;
using FluentAssertions;
using MarketplaceEngine.Infrastructure.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceEngine.Tests;

public class TokenServiceTests
{
    private const string Secret = "test-secret";
    private readonly TokenService _sut = new(NullLogger<TokenService>.Instance, Secret);

    [Fact]
    public void GenerateToken_ProducesUrlSafeTokenWithoutPadding()
    {
        var token = _sut.GenerateToken(Guid.NewGuid()).Token;

        token.Should().MatchRegex("^[A-Za-z0-9_-]+$");
        token.Should().NotContain("=");
        token.Should().HaveLength(43);
    }

    [Fact]
    public void IsTokenValid_ExpiredToken_ReturnsFalse()
    {
        var token = new ApiToken
        {
            Token = "expired-token",
            UserId = Guid.NewGuid(),
            IssuedAt = DateTime.UtcNow.AddDays(-31),
            ExpiresAt = DateTime.UtcNow.AddDays(-1)
        };

        _sut.IsTokenValid(token).Should().BeFalse();
    }

    [Fact]
    public void IsTokenValid_RevokedToken_ReturnsFalse()
    {
        var token = _sut.GenerateToken(Guid.NewGuid());
        _sut.RevokeToken(token.Token);

        _sut.IsTokenValid(token).Should().BeFalse();
    }

    [Fact]
    public void IsTokenValid_RevocationExpired_PrunesEntryAndAcceptsToken()
    {
        var token = _sut.GenerateToken(Guid.NewGuid());
        _sut.RevokeToken(token.Token, DateTime.UtcNow.AddMinutes(-1));
        RevokedCount(_sut).Should().Be(1);

        _sut.IsTokenValid(token).Should().BeTrue();
        RevokedCount(_sut).Should().Be(0);
    }

    [Fact]
    public void RevokeToken_ReachingPruneThreshold_RemovesExpiredEntries()
    {
        var expiredAt = DateTime.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 1024; i++)
        {
            _sut.RevokeToken($"token-{i}", expiredAt);
        }

        RevokedCount(_sut).Should().Be(0);
    }

    [Fact]
    public void RevokeToken_StoresHashNotPlaintext()
    {
        const string tokenValue = "plaintext-token-value";
        _sut.RevokeToken(tokenValue);

        var storedKeys = RevokedKeys(_sut);
        storedKeys.Should().ContainSingle().Which.Should().Be(_sut.HashToken(tokenValue));
    }

    [Fact]
    public void HashToken_IsDeterministic()
    {
        _sut.HashToken("some-token").Should().Be(_sut.HashToken("some-token"));
    }

    [Fact]
    public void HashToken_DependsOnSecret()
    {
        var other = new TokenService(NullLogger<TokenService>.Instance, "different-secret");

        _sut.HashToken("some-token").Should().NotBe(other.HashToken("some-token"));
    }

    [Fact]
    public void HashToken_DoesNotCollideAcrossTokenSecretSplits()
    {
        var first = new TokenService(NullLogger<TokenService>.Instance, "c");
        var second = new TokenService(NullLogger<TokenService>.Instance, "bc");

        first.HashToken("ab").Should().NotBe(second.HashToken("a"));
    }

    [Fact]
    public void ApiKeyValidator_RegisteredKey_Validates()
    {
        var sut = new ApiKeyValidator(NullLogger<ApiKeyValidator>.Instance);
        var userId = Guid.NewGuid();
        sut.RegisterApiKey("key-123", userId);

        var isValid = sut.TryValidateApiKey("key-123", out var resolvedUserId);

        isValid.Should().BeTrue();
        resolvedUserId.Should().Be(userId);
    }

    [Fact]
    public void ApiKeyValidator_RevokedKey_DoesNotValidate()
    {
        var sut = new ApiKeyValidator(NullLogger<ApiKeyValidator>.Instance);
        sut.RegisterApiKey("key-456", Guid.NewGuid());
        sut.RevokeApiKey("key-456");

        sut.TryValidateApiKey("key-456", out _).Should().BeFalse();
    }

    [Fact]
    public void ApiKeyValidator_StoresHashNotRawKey()
    {
        var sut = new ApiKeyValidator(NullLogger<ApiKeyValidator>.Instance);
        sut.RegisterApiKey("key-789", Guid.NewGuid());

        var storedKeys = ApiKeyStoredKeys(sut);
        storedKeys.Should().ContainSingle().Which.Should().NotBe("key-789");
    }

    private static int RevokedCount(TokenService sut) => RevokedKeys(sut).Count;

    private static List<string> RevokedKeys(TokenService sut) =>
        ((IDictionary)GetField(sut, "_revokedTokens").GetValue(sut)!).Keys.Cast<string>().ToList();

    private static List<string> ApiKeyStoredKeys(ApiKeyValidator sut) =>
        ((IDictionary)GetField(sut, "_validApiKeys").GetValue(sut)!).Keys.Cast<string>().ToList();

    private static FieldInfo GetField(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"Field '{name}' not found.");
}
