#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using MarketplaceEngine.Domain.Enums;
using MarketplaceEngine.Domain.Models;
using MarketplaceEngine.Infrastructure.Caching;
using MarketplaceEngine.Recommendations;
using MarketplaceEngine.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace MarketplaceEngine.Tests;

public class CollaborativeFilteringEngineTests
{
    [Fact]
    public async Task ComputeForUserAsync_WithNoHistory_ReturnsTrendingColdStart()
    {
        using var fx = new Fixture();
        var listingA = fx.AddListing();
        var listingB = fx.AddListing();
        var other = Guid.NewGuid();
        await fx.Sut.RecordSignalAsync(Signal(other, listingA.Id, SignalType.View));
        await fx.Sut.RecordSignalAsync(Signal(other, listingB.Id, SignalType.Enquiry));

        var result = await fx.Sut.ComputeForUserAsync(Guid.NewGuid(), 10);

        result.Should().NotBeEmpty();
        result.Should().OnlyContain(r => r.Reason == RecommendationReason.Trending);
        result.Select(r => r.ListingId).Should().Contain(new[] { listingA.Id, listingB.Id });
    }

    [Fact]
    public async Task ComputeForUserAsync_ExcludesListingsTheUserAlreadyInteractedWith()
    {
        using var fx = new Fixture();
        var seen = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var unseen = Enumerable.Range(0, 2).Select(_ => fx.AddListing().Id).ToArray();
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        foreach (var id in seen)
        {
            await fx.Sut.RecordSignalAsync(Signal(user, id));
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
        }
        foreach (var id in unseen)
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));

        var result = await fx.Sut.ComputeForUserAsync(user, 10);

        result.Select(r => r.ListingId).Should().NotContain(seen);
        result.Select(r => r.ListingId).Should().BeEquivalentTo(unseen);
    }

    [Fact]
    public async Task ComputeForUserAsync_RanksNeighboursUnseenItemsFirst()
    {
        using var fx = new Fixture();
        var overlap = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var neighbourOnly = Enumerable.Range(0, 2).Select(_ => fx.AddListing().Id).ToArray();
        var unrelated = fx.AddListing().Id;
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();
        var stranger = Guid.NewGuid();

        foreach (var id in overlap)
        {
            await fx.Sut.RecordSignalAsync(Signal(user, id));
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
        }
        foreach (var id in neighbourOnly)
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));

        // A user with no overlap with the target user must not contribute candidates.
        await fx.Sut.RecordSignalAsync(Signal(stranger, unrelated));

        var result = await fx.Sut.ComputeForUserAsync(user, 10);

        result.Take(2).Select(r => r.ListingId).Should().BeEquivalentTo(neighbourOnly);
        result.Select(r => r.ListingId).Should().NotContain(unrelated);
    }

    [Fact]
    public async Task ComputeForUserAsync_WithRepeatedSignalsOnSameListing_ReturnsNeighbourCandidates()
    {
        using var fx = new Fixture();
        var listings = Enumerable.Range(0, 4).Select(_ => fx.AddListing().Id).ToArray();
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        // The user views the same listing twice (View then Save is common) and has >= MinOverlap signals.
        await fx.Sut.RecordSignalAsync(Signal(user, listings[0], SignalType.View));
        await fx.Sut.RecordSignalAsync(Signal(user, listings[0], SignalType.Save));
        await fx.Sut.RecordSignalAsync(Signal(user, listings[1]));
        await fx.Sut.RecordSignalAsync(Signal(user, listings[2]));

        foreach (var id in listings[..3])
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
        await fx.Sut.RecordSignalAsync(Signal(neighbour, listings[3]));

        var result = await fx.Sut.ComputeForUserAsync(user, 10);

        result.Should().ContainSingle(r => r.ListingId == listings[3])
            .Which.Reason.Should().Be(RecommendationReason.CollaborativeFiltering);
    }

    [Fact]
    public async Task ComputeSimilarAsync_NeverReturnsTheSourceListing()
    {
        using var fx = new Fixture();
        var source = fx.AddListing().Id;
        var other = fx.AddListing().Id;
        var viewer = Guid.NewGuid();
        var secondViewer = Guid.NewGuid();

        await fx.Sut.RecordSignalAsync(Signal(viewer, source));
        await fx.Sut.RecordSignalAsync(Signal(viewer, other));
        await fx.Sut.RecordSignalAsync(Signal(secondViewer, source));

        var result = await fx.Sut.ComputeSimilarAsync(source, 10);

        result.Select(r => r.ListingId).Should().NotContain(source);
        result.Select(r => r.ListingId).Should().Contain(other);
    }

    [Fact]
    public async Task ComputeForUserAsync_RespectsCountAndSortsByDescendingScore()
    {
        using var fx = new Fixture();
        var overlap = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var candidates = Enumerable.Range(0, 5).Select(_ => fx.AddListing().Id).ToArray();
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();
        var secondNeighbour = Guid.NewGuid();

        foreach (var id in overlap)
        {
            await fx.Sut.RecordSignalAsync(Signal(user, id));
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
            await fx.Sut.RecordSignalAsync(Signal(secondNeighbour, id));
        }
        // Candidates carry different weights so the ordering is meaningful.
        for (var i = 0; i < candidates.Length; i++)
            await fx.Sut.RecordSignalAsync(Signal(neighbour, candidates[i], weight: i + 1));
        await fx.Sut.RecordSignalAsync(Signal(secondNeighbour, candidates[0], weight: 1));

        var result = await fx.Sut.ComputeForUserAsync(user, 2);

        result.Should().HaveCount(2);
        result.Select(r => r.Score).Should().BeInDescendingOrder();
        result.Should().OnlyContain(r => r.Score >= 0.0 && r.Score <= 1.0);
    }

    [Fact]
    public async Task ComputeSimilarAsync_RespectsRequestedCountAndSortsByDescendingScore()
    {
        using var fx = new Fixture();
        var source = fx.AddListing().Id;
        var candidates = Enumerable.Range(0, 5).Select(_ => fx.AddListing().Id).ToArray();
        var viewer = Guid.NewGuid();

        await fx.Sut.RecordSignalAsync(Signal(viewer, source));
        for (var i = 0; i < candidates.Length; i++)
            await fx.Sut.RecordSignalAsync(Signal(viewer, candidates[i], weight: i + 1));

        var result = await fx.Sut.ComputeSimilarAsync(source, 3);

        result.Should().HaveCount(3);
        result.Select(r => r.Score).Should().BeInDescendingOrder();
    }

    [Fact]
    public async Task ComputeByAffinityAsync_ExcludesInactiveAndInteractedListings()
    {
        using var fx = new Fixture();
        var category = Guid.NewGuid();
        var user = Guid.NewGuid();
        var seen = fx.AddListing(category).Id;
        var active = fx.AddListing(category).Id;
        var inactive = fx.AddListing(category, ListingStatus.Inactive).Id;

        await fx.Sut.RecordSignalAsync(Signal(user, seen, category: category));
        await fx.Sut.RecordSignalAsync(Signal(user, fx.AddListing(category).Id, category: category));

        var result = await fx.Sut.ComputeByAffinityAsync(user, 10);

        result.Select(r => r.ListingId).Should().Contain(active);
        result.Select(r => r.ListingId).Should().NotContain(new[] { seen, inactive });
    }

    [Fact]
    public async Task ComputeByAffinityAsync_WithoutCategorisedSignals_FallsBackToTrending()
    {
        var options = new RecommendationOptions { MinAffinitySignals = 0 };
        using var fx = new Fixture(options);
        var listing = fx.AddListing().Id;
        var user = Guid.NewGuid();

        await fx.Sut.RecordSignalAsync(Signal(user, fx.AddListing().Id));
        await fx.Sut.RecordSignalAsync(Signal(Guid.NewGuid(), listing));

        var result = await fx.Sut.ComputeByAffinityAsync(user, 10);

        result.Should().OnlyContain(r => r.Reason == RecommendationReason.Trending);
        result.Select(r => r.ListingId).Should().Contain(listing);
    }

    [Fact]
    public async Task ComputeTrendingAsync_ColdStartUsesActiveListingsOnly()
    {
        using var fx = new Fixture();
        var active = fx.AddListing();
        active.ViewCount = 5;
        var inactive = fx.AddListing(status: ListingStatus.Inactive);
        inactive.ViewCount = 500;

        var result = await fx.Sut.ComputeTrendingAsync(10);

        result.Select(r => r.ListingId).Should().ContainSingle().Which.Should().Be(active.Id);
        result.Should().OnlyContain(r => r.Reason == RecommendationReason.Trending);
    }

    [Fact]
    public async Task ComputeForUserAsync_WhenUserVectorIsZero_ReturnsFiniteScores()
    {
        using var fx = new Fixture();
        var overlap = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var neighbourOnly = fx.AddListing().Id;
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        // Zero-weight history gives the user a zero-magnitude vector: cosine similarity must be 0, not NaN.
        foreach (var id in overlap)
        {
            await fx.Sut.RecordSignalAsync(Signal(user, id, weight: 0.0));
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
        }
        await fx.Sut.RecordSignalAsync(Signal(neighbour, neighbourOnly));

        var result = await fx.Sut.ComputeForUserAsync(user, 10);

        // No neighbour clears the similarity threshold, so the feed falls back to trending.
        result.Should().OnlyContain(r => !double.IsNaN(r.Score) && !double.IsInfinity(r.Score));
        result.Should().OnlyContain(r => r.Reason == RecommendationReason.Trending);
    }

    [Fact]
    public async Task ComputeForUserAsync_WhenNeighbourVectorIsZero_ReturnsFiniteScores()
    {
        using var fx = new Fixture();
        var overlap = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var neighbourOnly = fx.AddListing().Id;
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        foreach (var id in overlap)
            await fx.Sut.RecordSignalAsync(Signal(user, id));
        foreach (var id in overlap)
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id, weight: 0.0));
        await fx.Sut.RecordSignalAsync(Signal(neighbour, neighbourOnly, weight: 0.0));

        var result = await fx.Sut.ComputeForUserAsync(user, 10);

        result.Should().OnlyContain(r => !double.IsNaN(r.Score) && !double.IsInfinity(r.Score));
    }

    [Fact]
    public async Task ComputeTrendingAsync_WhenAllSignalWeightsAreZero_ReturnsZeroScoresNotNaN()
    {
        var options = new RecommendationOptions { ViewWeight = 0.0 };
        using var fx = new Fixture(options);
        var listing = fx.AddListing().Id;

        await fx.Sut.RecordSignalAsync(Signal(Guid.NewGuid(), listing, SignalType.View));

        var result = await fx.Sut.ComputeTrendingAsync(10);

        result.Should().ContainSingle().Which.Score.Should().Be(0.0);
    }

    [Fact]
    public async Task RecordSignalAsync_InvalidatesCachedUserFeed()
    {
        using var fx = new Fixture();
        var overlap = Enumerable.Range(0, 3).Select(_ => fx.AddListing().Id).ToArray();
        var recommended = fx.AddListing().Id;
        var alternative = fx.AddListing().Id;
        var user = Guid.NewGuid();
        var neighbour = Guid.NewGuid();

        foreach (var id in overlap)
        {
            await fx.Sut.RecordSignalAsync(Signal(user, id));
            await fx.Sut.RecordSignalAsync(Signal(neighbour, id));
        }
        await fx.Sut.RecordSignalAsync(Signal(neighbour, recommended));
        await fx.Sut.RecordSignalAsync(Signal(neighbour, alternative));

        var before = await fx.Sut.ComputeForUserAsync(user, 10);
        before.Select(r => r.ListingId).Should().BeEquivalentTo(new[] { recommended, alternative });

        // Interacting with one recommendation must drop it from the next feed rather than serve the cached one.
        await fx.Sut.RecordSignalAsync(Signal(user, recommended));

        var after = await fx.Sut.ComputeForUserAsync(user, 10);
        after.Select(r => r.ListingId).Should().BeEquivalentTo(new[] { alternative });
    }

    private static UserActivitySignal Signal(
        Guid userId, Guid listingId, SignalType type = SignalType.View, double weight = 1.0, Guid? category = null)
        => new()
        {
            UserId = userId,
            ListingId = listingId,
            SignalType = type,
            Weight = weight,
            CategoryId = category
        };

    private sealed class Fixture : IDisposable
    {
        private readonly List<Listing> _listings = [];

        public Fixture(RecommendationOptions? options = null)
        {
            Options = options ?? new RecommendationOptions();
            Tracker = new UserActivityTracker(Options, NullLogger<UserActivityTracker>.Instance);
            Cache = new CacheService(NullLogger<CacheService>.Instance);

            var repository = new Mock<IListingRepository>();
            repository.Setup(r => r.GetActiveListingsAsync())
                .ReturnsAsync(() => _listings.Where(l => l.Status == ListingStatus.Active).ToList());
            ListingRepository = repository.Object;

            Sut = new CollaborativeFilteringEngine(
                Tracker, ListingRepository, Cache, Options, NullLogger<CollaborativeFilteringEngine>.Instance);
        }

        public RecommendationOptions Options { get; }
        public UserActivityTracker Tracker { get; }
        public CacheService Cache { get; }
        public IListingRepository ListingRepository { get; }
        public CollaborativeFilteringEngine Sut { get; }

        public Listing AddListing(Guid? category = null, ListingStatus status = ListingStatus.Active)
        {
            var listing = new Listing
            {
                Id = Guid.NewGuid(),
                CategoryId = category ?? Guid.NewGuid(),
                Status = status,
                Title = "Listing"
            };
            _listings.Add(listing);
            return listing;
        }

        public void Dispose() => Cache.Dispose();
    }
}
