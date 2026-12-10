#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using FluentAssertions;
using MarketplaceEngine.Constants;
using MarketplaceEngine.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace MarketplaceEngine.Tests;

/// <summary>
/// Tests for <see cref="RateLimitingMiddleware"/> client IP resolution and limiting.
/// Shares the static bucket store, so the class is serialized and buckets are cleared around each test.
/// </summary>
[Collection("RateLimitBuckets")]
public class RateLimitingMiddlewareTests : IDisposable
{
    private const string TrustedProxy = "10.0.0.1";
    private const string SecondTrustedProxy = "10.0.0.2";
    private static readonly IPAddress UntrustedRemote = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress TrustedRemote = IPAddress.Parse(TrustedProxy);

    public RateLimitingMiddlewareTests()
    {
        RateLimitingMiddleware.RateLimitBuckets.Clear();
    }

    public void Dispose()
    {
        RateLimitingMiddleware.RateLimitBuckets.Clear();
    }

    [Fact]
    public async Task SpoofedForwardedFor_FromUntrustedRemote_DoesNotResetCounter()
    {
        var passedThrough = 0;
        var sut = CreateSut(_ => { passedThrough++; return Task.CompletedTask; });

        for (var i = 0; i < AppConstants.RateLimitMaxRequestsPerMinute; i++)
        {
            await sut.InvokeAsync(CreateContext(UntrustedRemote, forwardedFor: $"100.64.{i / 256}.{i % 256}"));
        }

        var blocked = CreateContext(UntrustedRemote, forwardedFor: "198.18.0.1");
        await sut.InvokeAsync(blocked);

        passedThrough.Should().Be(AppConstants.RateLimitMaxRequestsPerMinute);
        blocked.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        RateLimitingMiddleware.RateLimitBuckets.Keys.Should().ContainSingle()
            .Which.Should().Be(UntrustedRemote.ToString());
    }

    [Fact]
    public async Task ForwardedFor_FromTrustedProxy_UsesForwardedClientAddress()
    {
        var sut = CreateSut(_ => Task.CompletedTask, TrustedProxy);

        var context = CreateContext(TrustedRemote, forwardedFor: "198.51.100.7");
        await sut.InvokeAsync(context);

        RateLimitingMiddleware.RateLimitBuckets.Keys.Should().ContainSingle().Which.Should().Be("198.51.100.7");
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task ForwardedFor_FromTrustedProxy_UsesRightMostUntrustedHop()
    {
        var sut = CreateSut(_ => Task.CompletedTask, TrustedProxy, SecondTrustedProxy);

        await sut.InvokeAsync(CreateContext(TrustedRemote, forwardedFor: $"203.0.113.99, 198.51.100.7, {SecondTrustedProxy}"));

        RateLimitingMiddleware.RateLimitBuckets.Keys.Should().ContainSingle().Which.Should().Be("198.51.100.7");
    }

    [Fact]
    public async Task HealthCheckPath_IsNeverRateLimited()
    {
        var passedThrough = 0;
        var sut = CreateSut(_ => { passedThrough++; return Task.CompletedTask; });

        for (var i = 0; i < AppConstants.RateLimitMaxRequestsPerMinute + 5; i++)
        {
            var context = CreateContext(UntrustedRemote, path: "/api/v1/health");
            await sut.InvokeAsync(context);
            context.Response.StatusCode.Should().NotBe(StatusCodes.Status429TooManyRequests);
        }

        passedThrough.Should().Be(AppConstants.RateLimitMaxRequestsPerMinute + 5);
        RateLimitingMiddleware.RateLimitBuckets.Should().BeEmpty();
    }

    private static RateLimitingMiddleware CreateSut(RequestDelegate next, params string[] trustedProxies)
    {
        var settings = trustedProxies.Select((ip, index) =>
            new KeyValuePair<string, string?>($"Marketplace:RateLimiting:TrustedProxies:{index}", ip));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var lifetime = new Mock<IHostApplicationLifetime>();

        return new RateLimitingMiddleware(next, NullLogger<RateLimitingMiddleware>.Instance, configuration, lifetime.Object);
    }

    private static DefaultHttpContext CreateContext(IPAddress remoteAddress, string? forwardedFor = null, string path = "/api/v1/listings")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteAddress;
        context.Request.Path = path;
        if (forwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        return context;
    }
}
