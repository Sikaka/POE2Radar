using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class RuneMonolithCatalogTests
{
    [Fact]
    public void Offers_WhenAnchoredMonolithHasUnknownAnchor_ReturnsEmpty()
    {
        var offers = RuneMonolithCatalog.Instance.Offers(
            anchorIdx: -1,
            anchorPos: 0,
            holeCount: 5,
            isUnique: false,
            areaLevel: 66);

        Assert.Empty(offers);
        Assert.DoesNotContain(offers, o => o.Name.Contains("Divine", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Offers_WhenUniqueMonolithHasNoAnchor_ReturnsAllRecipesWithinSizeAndLevel()
    {
        var offers = RuneMonolithCatalog.Instance.Offers(
            anchorIdx: -1,
            anchorPos: -1,
            holeCount: 5,
            isUnique: true,
            areaLevel: 66);

        Assert.NotEmpty(offers);
        Assert.Contains(offers, o => o.Name == "Divine Orb" && o.Count == 2 && o.Size == 5);
    }

    [Fact]
    public void Offers_ForAnchoredFiveSlotCelestialAtFirstHole_ReturnsOnlyMatchingOffers()
    {
        var offers = RuneMonolithCatalog.Instance.Offers(
            anchorIdx: 19,
            anchorPos: 0,
            holeCount: 5,
            isUnique: false,
            areaLevel: 66);

        Assert.Contains(offers, o => o.Name == "Orb of Chance" && o.Size == 5);
        Assert.DoesNotContain(offers, o => o.Name.Contains("Divine", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TryFindRuneIndex_MatchesKnownRunesCaseInsensitivelyAndRejectsUnknown()
    {
        var catalog = RuneMonolithCatalog.Instance;

        Assert.True(catalog.TryFindRuneIndex("Celestial", out var celestialIdx));
        Assert.Equal(19, celestialIdx);

        Assert.True(catalog.TryFindRuneIndex("prismatic", out var prismaticIdx));
        Assert.Equal(16, prismaticIdx);

        Assert.True(catalog.TryFindRuneIndex("  fire  ", out var fireIdx));
        Assert.Equal(0, fireIdx);

        Assert.False(catalog.TryFindRuneIndex(null, out _));
        Assert.False(catalog.TryFindRuneIndex("", out _));
        Assert.False(catalog.TryFindRuneIndex("UnknownRune", out _));
    }
}
