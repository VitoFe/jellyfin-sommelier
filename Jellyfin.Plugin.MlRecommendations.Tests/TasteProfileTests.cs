using System;
using System.Linq;
using Jellyfin.Plugin.MlRecommendations.Engine;
using Xunit;
using static Jellyfin.Plugin.MlRecommendations.Tests.TestLibrary;

namespace Jellyfin.Plugin.MlRecommendations.Tests;

public class TasteProfileTests
{
    private static readonly TasteOptions _options = new() { HistoryHalfLife = 10, SeriesHistoryHalfLife = 25, FavoriteBoost = 1.5f, CrossKindWeight = 0.3f };

    private readonly ContentModel _model = Build();

    [Theory]
    [InlineData(0, 1.0f)]
    [InlineData(10, 0.5f)]
    [InlineData(20, 0.25f)]
    public void Weight_HalvesEveryHalfLife(int rank, float expected)
    {
        var weight = TasteProfile.Weight(new Interaction { ItemId = Alien, Kind = "Movie", RecencyRank = rank }, "Movie", _options);

        Assert.Equal(expected, weight, 4);
    }

    [Fact]
    public void Weight_UsesTheSeriesHalfLifeForSeries()
    {
        var weight = TasteProfile.Weight(new Interaction { ItemId = TheExpanse, Kind = "Series", RecencyRank = 25 }, "Series", _options);

        Assert.Equal(0.5f, weight, 4);
    }

    [Fact]
    public void Weight_AddsFavouriteBoost_AndScalesOtherKinds()
    {
        var favourite = new Interaction { ItemId = Alien, Kind = "Movie", RecencyRank = 0, IsFavorite = true };

        Assert.Equal(2.5f, TasteProfile.Weight(favourite, "Movie", _options), 4);
        Assert.Equal(0.75f, TasteProfile.Weight(favourite, "Series", _options), 4);
    }

    [Fact]
    public void Weight_IsZeroWithoutPlayOrFavourite()
    {
        Assert.Equal(0f, TasteProfile.Weight(new Interaction { ItemId = Alien, Kind = "Movie" }, "Movie", _options));
    }

    [Fact]
    public void Weight_GrowsWithEngagement()
    {
        var oneEpisode = TasteProfile.Weight(new Interaction { ItemId = TheExpanse, Kind = "Series", RecencyRank = 0, Engagement = 1 }, "Series", _options);
        var tenEpisodes = TasteProfile.Weight(new Interaction { ItemId = TheExpanse, Kind = "Series", RecencyRank = 0, Engagement = 10 }, "Series", _options);

        Assert.True(tenEpisodes > oneEpisode);
    }

    [Fact]
    public void Profile_OfARomComFan_RecommendsTheUnwatchedRomCom()
    {
        Interaction[] history =
        [
            new() { ItemId = NottingHill, Kind = "Movie", RecencyRank = 0 },
            new() { ItemId = FourWeddings, Kind = "Movie", RecencyRank = 1 },
        ];

        var profile = TasteProfile.Build(_model, history, "Movie", _options);
        var picks = _model.Rank(profile, new RankingOptions
        {
            Kind = "Movie",
            IsAllowed = id => id != NottingHill && id != FourWeddings,
        });

        Assert.Equal(PrettyWoman, picks[0].Id);
    }

    [Fact]
    public void Profile_IsEmptyWithoutHistory()
    {
        Assert.True(TasteProfile.Build(_model, [], "Movie", _options).IsEmpty);
    }

    [Fact]
    public void Personalize_WithZeroWeightOrNoProfile_ReturnsTheSource()
    {
        var source = Vector(Alien);
        var profile = Vector(NottingHill);

        Assert.Same(source, TasteProfile.Personalize(source, profile, 0f));
        Assert.Same(source, TasteProfile.Personalize(source, SparseVector.Empty, 0.5f));
    }

    [Fact]
    public void Personalize_MovesTheQueryTowardsTheProfile()
    {
        var source = Vector(Alien);
        var profile = Vector(NottingHill);

        var blended = TasteProfile.Personalize(source, profile, 0.5f);

        Assert.Equal(1f, blended.Norm(), 4);
        Assert.True(blended.Dot(profile) > source.Dot(profile));
        Assert.True(blended.Dot(source) < 1f);
    }

    [Fact]
    public void RankSimilar_LetsTasteReorderButNotChangeTheTopic()
    {
        // A rom-com fan looking at Alien, with taste weighing a lot.
        var options = new RankingOptions { Kind = "Movie", Limit = 1, IsAllowed = id => id != Alien };
        var profile = Vector(NottingHill);
        var pool = _model.Rank(Vector(Alien), options with { Limit = TasteProfile.PoolFactor }).Select(r => r.Id).ToList();

        // Blending the query alone lets the taste take over and return a rom-com.
        var blended = _model.Rank(TasteProfile.Personalize(Vector(Alien), profile, 0.9f), options);
        Assert.Contains(blended[0].Id, new[] { FourWeddings, PrettyWoman, NottingHill });

        var ranked = TasteProfile.RankSimilar(_model, Vector(Alien), profile, 0.9f, options);
        Assert.Contains(ranked[0].Id, pool);
    }

    [Fact]
    public void RankSimilar_WithoutTaste_IsPlainSimilarity()
    {
        var options = new RankingOptions { Kind = "Movie", IsAllowed = id => id != Alien };

        var ranked = TasteProfile.RankSimilar(_model, Vector(Alien), SparseVector.Empty, 0.5f, options);

        Assert.Equal(_model.Rank(Vector(Alien), options).Select(r => r.Id), ranked.Select(r => r.Id));
    }

    private SparseVector Vector(Guid id)
    {
        Assert.True(_model.TryGetVector(id, out var vector));
        return vector;
    }
}
