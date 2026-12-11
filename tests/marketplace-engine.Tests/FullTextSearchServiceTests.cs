#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using MarketplaceEngine.Constants;
using MarketplaceEngine.Domain.Enums;
using MarketplaceEngine.Domain.Models;
using MarketplaceEngine.Domain.ValueObjects;
using MarketplaceEngine.DTOs;
using MarketplaceEngine.Exceptions;
using MarketplaceEngine.Repositories;
using MarketplaceEngine.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace MarketplaceEngine.Tests;

/// <summary>
/// Unit tests for <see cref="FullTextSearchService"/>: relevance ranking, filters, facets,
/// suggestions and query validation. Listings are supplied by a mocked <see cref="IListingRepository"/>.
/// </summary>
public class FullTextSearchServiceTests
{
    private const string PlainDescription = "A well kept item in good order, sold locally.";

    private static Listing MakeListing(
        string title,
        decimal price = 50m,
        Guid? categoryId = null,
        string[]? tags = null,
        string description = PlainDescription,
        bool featured = false,
        int viewCount = 0) =>
        new()
        {
            Id = Guid.NewGuid(),
            SellerId = Guid.NewGuid(),
            Title = title,
            Description = description,
            Price = new Money(price, "USD"),
            CategoryId = categoryId ?? Guid.NewGuid(),
            Status = ListingStatus.Active,
            Tags = tags?.ToList() ?? [],
            IsFeatured = featured,
            ViewCount = viewCount,
            ImageUrls = ["https://img.example.com/img.jpg"],
            PublishedAt = DateTime.UtcNow
        };

    private static (FullTextSearchService sut, Mock<IListingRepository> repo) CreateSut(
        IReadOnlyList<Listing> activeListings)
    {
        var repo = new Mock<IListingRepository>();
        repo.Setup(r => r.GetActiveListingsAsync()).ReturnsAsync(activeListings.ToList());
        var sut = new FullTextSearchService(repo.Object, NullLogger<FullTextSearchService>.Instance);
        return (sut, repo);
    }

    private static ScoredListingDto Hit(FacetedSearchResult result, Listing listing) =>
        result.Hits.Single(h => h.Id == listing.Id);

    private static Facet Facet(FacetedSearchResult result, string name) =>
        result.Facets.Single(f => f.Name == name);

    // ── Ranking and matched fields ─────────────────────────────────────────

    [Fact]
    public async Task SearchAsync_TitleMatch_RanksAboveDescriptionOnlyMatch()
    {
        var titleHit = MakeListing("Vintage camera body");
        var descriptionHit = MakeListing("Old tripod", description: "Works with a vintage camera.");
        var (sut, _) = CreateSut([descriptionHit, titleHit]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage camera" });

        result.Hits.Select(h => h.Id).Should().Equal(titleHit.Id, descriptionHit.Id);
        result.Hits[0].RelevanceScore.Should().Be(1.0);
        result.Hits[1].RelevanceScore.Should().BeLessThan(1.0);
    }

    [Fact]
    public async Task SearchAsync_ReportsEachFieldThatMatched()
    {
        var everywhere = MakeListing("Vintage camera", tags: ["vintage"],
            description: "A vintage camera in fine order.");
        var tagOnly = MakeListing("Old tripod", tags: ["vintage"]);
        var descriptionOnly = MakeListing("Old lens", description: "Vintage glass, well kept.");
        var (sut, _) = CreateSut([everywhere, tagOnly, descriptionOnly]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage" });

        Hit(result, everywhere).MatchedFields.Should().Equal("title", "tags", "description");
        Hit(result, tagOnly).MatchedFields.Should().Equal("tags");
        Hit(result, descriptionOnly).MatchedFields.Should().Equal("description");
    }

    [Fact]
    public async Task SearchAsync_OnlyReadsActiveListingsFromRepository()
    {
        // Status exclusion is delegated to IListingRepository.GetActiveListingsAsync; this pins that delegation.
        var active = MakeListing("Vintage camera");
        var (sut, repo) = CreateSut([active]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage" });

        result.Hits.Select(h => h.Id).Should().Equal(active.Id);
        repo.Verify(r => r.GetActiveListingsAsync(), Times.Once);
        repo.Verify(r => r.GetAllAsync(), Times.Never);
    }

    [Theory]
    [InlineData("VINTAGE-camera, body!")]
    [InlineData("vintage camera body")]
    [InlineData("  Vintage.Camera (BODY)  ")]
    public async Task SearchAsync_PunctuationAndCase_TokenizeConsistently(string query)
    {
        var listing = MakeListing("Vintage-Camera, (BODY)!");
        var (sut, _) = CreateSut([listing]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = query });

        result.TotalHits.Should().Be(1);
        Hit(result, listing).MatchedFields.Should().Equal("title");
    }

    [Fact]
    public async Task SearchAsync_TagsMatchRegardlessOfCase_InQueryAndTagFilter()
    {
        var listing = MakeListing("Old tripod", tags: ["Photo"]);
        var other = MakeListing("Old radio", tags: ["audio"]);
        var (sut, _) = CreateSut([listing, other]);

        var byQuery = await sut.SearchAsync(new FullTextSearchRequest { Query = "photo" });
        var byFilter = await sut.SearchAsync(new FullTextSearchRequest { Query = "old", Tags = ["photo"] });

        byQuery.Hits.Select(h => h.Id).Should().Equal(listing.Id);
        Hit(byQuery, listing).MatchedFields.Should().Equal("tags");
        byFilter.Hits.Select(h => h.Id).Should().Equal(listing.Id);
    }

    // ── Filters and facets ─────────────────────────────────────────────────

    [Fact]
    public async Task SearchAsync_CategoryFilter_NarrowsHitsButFacetsCountFullMatchSet()
    {
        var catA = Guid.NewGuid();
        var catB = Guid.NewGuid();
        var listings = new[]
        {
            MakeListing("Vintage camera", price: 20m, categoryId: catA),
            MakeListing("Vintage lens", price: 150m, categoryId: catA),
            MakeListing("Vintage radio", price: 600m, categoryId: catB),
            MakeListing("Vintage record", price: 1200m, categoryId: catB),
            MakeListing("Vintage clock", price: 30m, categoryId: catB)
        };
        var (sut, _) = CreateSut(listings);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage", CategoryId = catA });

        result.TotalHits.Should().Be(2);
        result.Hits.Select(h => h.Id).Should().BeEquivalentTo(new[] { listings[0].Id, listings[1].Id });

        // Facets are built before ApplyFilters runs, so catB still shows all three of its matches.
        var categoryFacet = Facet(result, "Category");
        categoryFacet.Values.Single(v => v.Value == catA.ToString()).Count.Should().Be(2);
        categoryFacet.Values.Single(v => v.Value == catB.ToString()).Count.Should().Be(3);
    }

    [Fact]
    public async Task SearchAsync_PriceFilter_IncludesBoundsAndLeavesFacetsUnfiltered()
    {
        var listings = new[] { 20m, 30m, 150m, 600m, 1200m }
            .Select(p => MakeListing("Vintage item", price: p))
            .ToList();
        var (sut, _) = CreateSut(listings);

        var result = await sut.SearchAsync(new FullTextSearchRequest
        {
            Query = "vintage",
            MinPrice = 20m,
            MaxPrice = 150m
        });

        result.TotalHits.Should().Be(3);
        result.Hits.Select(h => h.Id).Should().BeEquivalentTo(listings.Take(3).Select(l => l.Id).ToList());
        Facet(result, "Price Range").Values.Sum(v => v.Count).Should().Be(5);
    }

    [Fact]
    public async Task SearchAsync_TagFilter_NarrowsHitsToMatchingListings()
    {
        var glass = MakeListing("Vintage lens", tags: ["photo", "glass"]);
        var radio = MakeListing("Vintage radio", tags: ["audio"]);
        var (sut, _) = CreateSut([glass, radio]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage", Tags = ["glass"] });

        result.Hits.Select(h => h.Id).Should().Equal(glass.Id);
    }

    [Fact]
    public async Task SearchAsync_PriceFacet_PlacesBoundaryValuesInUpperBucket()
    {
        decimal[] prices = [0m, 24.99m, 25m, 99.99m, 100m, 499.99m, 500m, 999.99m, 1000m];
        var (sut, _) = CreateSut(prices.Select(p => MakeListing("Vintage item", price: p)).ToList());

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage" });

        Facet(result, "Price Range").Values.Select(v => (v.Label, v.Count)).Should().Equal(
            ("Under $25", 2),
            ("$25 – $100", 2),
            ("$100 – $500", 2),
            ("$500 – $1,000", 2),
            ("Over $1,000", 1));
    }

    [Fact]
    public async Task SearchAsync_TagFacet_CapsBucketsAtTenOrderedByCount()
    {
        var listings = Enumerable.Range(0, 12)
            .Select(i => MakeListing($"Vintage item {i}", tags: new[] { $"tag{i:D2}", "popular" }))
            .ToList();
        var (sut, _) = CreateSut(listings);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage" });

        var tagFacet = Facet(result, "Tags");
        tagFacet.Values.Should().HaveCount(10);
        tagFacet.Values[0].Label.Should().Be("popular");
        tagFacet.Values[0].Count.Should().Be(12);
    }

    [Fact]
    public async Task SearchAsync_TagsDifferingOnlyByCase_ShareOneFacetBucket()
    {
        var upper = MakeListing("Vintage lens", tags: ["Photo"]);
        var lower = MakeListing("Vintage radio", tags: ["photo"]);
        var (sut, _) = CreateSut([upper, lower]);

        var result = await sut.SearchAsync(new FullTextSearchRequest { Query = "vintage" });

        var tagFacet = Facet(result, "Tags");
        tagFacet.Values.Should().HaveCount(1);
        tagFacet.Values[0].Count.Should().Be(2);
    }

    // ── Suggestions ────────────────────────────────────────────────────────

    [Fact]
    public async Task GetSuggestionsAsync_MatchesTitlePrefixCaseInsensitively_AndDeduplicates()
    {
        var (sut, _) = CreateSut(
        [
            MakeListing("Camera Lens"),
            MakeListing("Camera Lens"),
            MakeListing("camera bag", featured: true),
            MakeListing("Vintage Camera")
        ]);

        var suggestions = await sut.GetSuggestionsAsync("CAM");

        suggestions.Should().Equal("camera bag", "Camera Lens");
    }

    [Fact]
    public async Task GetSuggestionsAsync_ShortPrefix_ReturnsEmpty_AndHonoursLimit()
    {
        var (sut, _) = CreateSut([MakeListing("Camera Lens"), MakeListing("Camera bag")]);

        (await sut.GetSuggestionsAsync("c")).Should().BeEmpty();
        (await sut.GetSuggestionsAsync("cam", limit: 1)).Should().HaveCount(1);
    }

    // ── Query validation ───────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    public async Task SearchAsync_EmptyOrTooShortQuery_ThrowsValidationException(string query)
    {
        var (sut, _) = CreateSut([]);

        var act = async () => await sut.SearchAsync(new FullTextSearchRequest { Query = query });

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task SearchAsync_QueryLongerThanMaximum_ThrowsValidationException()
    {
        var (sut, _) = CreateSut([]);
        var query = new string('x', AppConstants.SearchMaxQueryLength + 1);

        var act = async () => await sut.SearchAsync(new FullTextSearchRequest { Query = query });

        await act.Should().ThrowAsync<ValidationException>();
    }
}
