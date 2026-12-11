#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using MarketplaceEngine.Data;
using MarketplaceEngine.Domain.Enums;
using MarketplaceEngine.Domain.Models;
using MarketplaceEngine.Domain.ValueObjects;
using MarketplaceEngine.Repositories;
using Xunit;

namespace MarketplaceEngine.Tests;

/// <summary>
/// Repository-level tests for <see cref="ListingRepository"/> geographic queries.
/// </summary>
[Collection("Database")]
public class ListingRepositoryTests : IDisposable
{
    private readonly ListingRepository _sut;

    // Center point in Berlin
    private const double CenterLatitude = 52.52;
    private const double CenterLongitude = 13.405;

    public ListingRepositoryTests()
    {
        MarketplaceDbContext.GetInstance().Listings.Clear();
        _sut = new ListingRepository();
    }

    /// <summary>
    /// Clears the shared listing collection so other tests start from a clean state.
    /// </summary>
    public void Dispose()
    {
        MarketplaceDbContext.GetInstance().Listings.Clear();
    }

    /// <summary>
    /// Tests that GetNearbyAsync includes an active listing just inside the radius,
    /// excludes one just outside, and skips listings without a location.
    /// </summary>
    [Fact]
    public async Task GetNearbyAsync_ReturnsOnlyListingsWithinRadius_AndSkipsNullLocation()
    {
        // Arrange
        // ~11 km north of center (0.1 degrees latitude), inside a 20 km radius
        var inside = CreateListing("Inside", new Location("Inside City", "BE", "DE", null, 52.62, CenterLongitude));
        // ~33 km north of center (0.3 degrees latitude), outside a 20 km radius
        var outside = CreateListing("Outside", new Location("Outside City", "BE", "DE", null, 52.82, CenterLongitude));
        var noLocation = CreateListing("No Location", null);

        await _sut.AddAsync(inside);
        await _sut.AddAsync(outside);
        await _sut.AddAsync(noLocation);

        // Act
        var results = await _sut.GetNearbyAsync(CenterLatitude, CenterLongitude, 20);

        // Assert
        results.Select(l => l.Id).Should().Contain(inside.Id);
        results.Select(l => l.Id).Should().NotContain(outside.Id);
        results.Select(l => l.Id).Should().NotContain(noLocation.Id);
        results.Should().HaveCount(1);
    }

    private static Listing CreateListing(string title, Location? location)
    {
        return new Listing
        {
            Id = Guid.NewGuid(),
            SellerId = Guid.NewGuid(),
            CategoryId = Guid.NewGuid(),
            Title = title,
            Description = $"{title} description",
            Status = ListingStatus.Active,
            Location = location,
            PublishedAt = DateTime.UtcNow
        };
    }
}
