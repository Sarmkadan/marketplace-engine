#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using MarketplaceEngine.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace MarketplaceEngine.Middleware;

/// <summary>
/// Rate limiting middleware using sliding window algorithm.
/// Prevents API abuse by limiting requests per IP address.
/// Configuration: 100 requests per minute per IP.
/// </summary>
public class RateLimitingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitingMiddleware> _logger;

    // Sliding window rate limiter using in-memory store
    // In production, this should use Redis for distributed rate limiting
    internal static readonly ConcurrentDictionary<string, RateLimitBucket> RateLimitBuckets =
        new();

    internal const int MaxRequestsPerMinute = AppConstants.RateLimitMaxRequestsPerMinute;
    private const int WindowSizeMinutes = AppConstants.RateLimitWindowSizeMinutes;
    private const int RetryAfterSeconds = AppConstants.RateLimitRetryAfterSeconds;
    private const int CleanupIntervalMinutes = AppConstants.RateLimitCleanupIntervalMinutes;
    private const int BucketExpiryMinutes = AppConstants.RateLimitBucketExpiryMinutes;
    private const string HealthCheckPathPrefix = AppConstants.RateLimitHealthCheckPathPrefix;
    private const string UnknownIpAddress = AppConstants.RateLimitUnknownIpAddress;
    private const string TrustedProxiesConfigurationKey = "Marketplace:RateLimiting:TrustedProxies";

    private readonly HashSet<IPAddress> _trustedProxies;

    /// <summary>
    /// Creates the middleware and starts the background cleanup of expired buckets.
    /// </summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    /// <param name="logger">The logger used for rate limit warnings.</param>
    /// <param name="configuration">
    /// Source of <c>Marketplace:RateLimiting:TrustedProxies</c>, an array of IP addresses whose
    /// X-Forwarded-For header is honoured. Empty or missing means no proxies are trusted.
    /// Invalid entries are ignored.
    /// </param>
    /// <param name="applicationLifetime">Stops the cleanup loop when the host begins shutting down.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> or <paramref name="applicationLifetime"/> is null.</exception>
    public RateLimitingMiddleware(
        RequestDelegate next,
        ILogger<RateLimitingMiddleware> logger,
        IConfiguration configuration,
        IHostApplicationLifetime applicationLifetime)
    {
        _next = next;
        _logger = logger;
        _trustedProxies = ParseTrustedProxies(configuration ?? throw new ArgumentNullException(nameof(configuration)));

        var lifetime = applicationLifetime ?? throw new ArgumentNullException(nameof(applicationLifetime));

        // Start cleanup task to remove old buckets
        _ = CleanupExpiredBucketsAsync(lifetime.ApplicationStopping);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Get client IP address - X-Forwarded-For is only honoured when the direct connection
        // comes from a trusted proxy; otherwise the direct connection address is used
        var clientIp = GetClientIp(context);

        // Skip rate limiting for health check endpoint
        if (context.Request.Path.StartsWithSegments(HealthCheckPathPrefix))
        {
            await _next(context);
            return;
        }

        if (!IsRateLimitAllowed(clientIp))
        {
            _logger.LogWarning("Rate limit exceeded for IP: {ClientIp}", clientIp);
            context.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
            context.Response.Headers.Add("Retry-After", RetryAfterSeconds.ToString());
            await context.Response.WriteAsJsonAsync(new
            {
                error = "Rate limit exceeded",
                retryAfter = RetryAfterSeconds
            });
            return;
        }

        await _next(context);
    }

    private string GetClientIp(HttpContext context)
    {
        var remoteAddress = context.Connection.RemoteIpAddress;
        if (remoteAddress is null)
        {
            return UnknownIpAddress;
        }

        var forwardedFor = context.Request.Headers["X-Forwarded-For"].ToString();
        if (!IsTrustedProxy(remoteAddress) || string.IsNullOrWhiteSpace(forwardedFor))
        {
            return remoteAddress.ToString();
        }

        // Each trusted proxy appends the address it received the request from, so walk the chain
        // right-to-left and take the first hop that is not a trusted proxy. Entries further left
        // are supplied by the client and must not be trusted.
        var hops = forwardedFor.Split(',');
        IPAddress? clientAddress = null;
        for (var i = hops.Length - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(hops[i].Trim(), out var hop))
            {
                // Malformed entry added by a trusted proxy: fall back to the proxy's own address
                return remoteAddress.ToString();
            }

            clientAddress = Normalize(hop);
            if (!IsTrustedProxy(clientAddress))
            {
                return clientAddress.ToString();
            }
        }

        // Every hop was a trusted proxy: the left-most entry is the original client
        return clientAddress?.ToString() ?? remoteAddress.ToString();
    }

    private bool IsTrustedProxy(IPAddress address) => _trustedProxies.Contains(Normalize(address));

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static HashSet<IPAddress> ParseTrustedProxies(IConfiguration configuration)
    {
        var proxies = new HashSet<IPAddress>();
        foreach (var child in configuration.GetSection(TrustedProxiesConfigurationKey).GetChildren())
        {
            if (IPAddress.TryParse(child.Value, out var address))
            {
                proxies.Add(Normalize(address));
            }
        }

        return proxies;
    }

    private static bool IsRateLimitAllowed(string clientIp)
    {
        var now = DateTime.UtcNow;
        var windowStart = now.AddMinutes(-WindowSizeMinutes);

        var bucket = RateLimitBuckets.AddOrUpdate(
            clientIp,
            _ => new RateLimitBucket { WindowStart = now, RequestCount = 1 },
            (_, existing) =>
            {
                // If window has expired, start a fresh bucket
                if (existing.WindowStart < windowStart)
                {
                    return new RateLimitBucket { WindowStart = now, RequestCount = 1 };
                }

                // Atomically increment the shared counter; the update factory
                // may be invoked multiple times under contention, so mutating
                // the existing instance without an atomic operation would lose counts.
                existing.Increment();
                return existing;
            });

        return bucket.RequestCount <= MaxRequestsPerMinute;
    }

    private async Task CleanupExpiredBucketsAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Clean up old rate limit buckets every 5 minutes until the host stops
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(CleanupIntervalMinutes), cancellationToken);

                var expiredKeys = RateLimitBuckets
                    .Where(kvp =>
                        kvp.Value.WindowStart < DateTime.UtcNow.AddMinutes(-BucketExpiryMinutes))
                    .Select(kvp => kvp.Key)
                    .ToList();

                foreach (var key in expiredKeys)
                {
                    RateLimitBuckets.TryRemove(key, out _);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Application is shutting down; stop cleaning up
        }
    }

    internal class RateLimitBucket
    {
        private int _requestCount;

        public DateTime WindowStart { get; set; }

        public int RequestCount
        {
            get => _requestCount;
            set => _requestCount = value;
        }

        public void Increment() => Interlocked.Increment(ref _requestCount);
    }
}
