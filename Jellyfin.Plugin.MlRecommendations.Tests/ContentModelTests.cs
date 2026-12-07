using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MlRecommendations.Engine;
using Xunit;
using static Jellyfin.Plugin.MlRecommendations.Tests.TestLibrary;

namespace Jellyfin.Plugin.MlRecommendations.Tests;

public class ContentModelTests
{
    private readonly ContentModel _model = Build();

    [Fact]
    public void Vectors_AreNoLongerThanOne_AndShorterWhenMetadataIsMissing()
    {
        foreach (var doc in Documents)
        {
            Assert.True(_model.TryGetVector(doc.Id, out var vector));
            Assert.InRange(vector.Norm(), 0.01f, 1.0001f);
        }

        // The Expanse has no director, so its vector is shorter than Alien's: missing metadata cannot
        // be made up for by inflating what is there.
        Assert.True(Vector(TheExpanse).Norm() < Vector(Alien).Norm());
    }

    [Fact]
    public void Rank_ItemWithOnlyAYear_ScoresNoMoreThanTheDecadeShare()
    {
        // A title with no metadata but its year shares only the decade with Aliens, so it scores at most
        // the decade's share of the total weight, and less than a real match such as Terminator.
        var yearOnly = Guid.NewGuid();
        var model = new ContentModelBuilder(FeatureWeights.Default, new ContentModelOptions()).Build(
            [.. Documents, new ItemDocument(yearOnly, "Movie") { ProductionYear = 1985 }],
            DateTime.UtcNow);
        Assert.True(model.TryGetVector(Aliens, out var aliens));
        var weights = FeatureWeights.Default;
        var decadeShare = weights[FeatureGroup.Era] / Enum.GetValues<FeatureGroup>().Sum(g => weights[g]);

        var score = model.Rank(aliens, new RankingOptions { Kind = "Movie", IsAllowed = id => id == yearOnly }).Single().Score;

        Assert.InRange(score, 0f, decadeShare + 1e-4f);
        Assert.True(model.Rank(aliens, new RankingOptions { Kind = "Movie", IsAllowed = id => id == Terminator }).Single().Score > score);
    }

    [Fact]
    public void DampedGroup_OneCommonStudioCountsLessThanOneRareStudio()
    {
        // Six series on one big network, two from a small studio, nothing else in common.
        var network = Enumerable.Range(0, 6).Select(_ => new ItemDocument(Guid.NewGuid(), "Series") { Studios = ["Netflix"] }).ToList();
        var small = Enumerable.Range(0, 2).Select(_ => new ItemDocument(Guid.NewGuid(), "Series") { Studios = ["Tiny Films"] }).ToList();

        float Similarity(ContentModelOptions options, ItemDocument a, ItemDocument b)
        {
            var model = new ContentModelBuilder(FeatureWeights.Default, options).Build([.. network, .. small], DateTime.UtcNow);
            Assert.True(model.TryGetVector(a.Id, out var va));
            Assert.True(model.TryGetVector(b.Id, out var vb));
            return va.Dot(vb);
        }

        var damped = new ContentModelOptions();
        var undamped = new ContentModelOptions { DampedGroups = new HashSet<FeatureGroup>() };

        Assert.True(Similarity(damped, network[0], network[1]) < Similarity(damped, small[0], small[1]));
        Assert.Equal(Similarity(undamped, network[0], network[1]), Similarity(undamped, small[0], small[1]), 4);
        Assert.Equal(Similarity(undamped, small[0], small[1]), Similarity(damped, small[0], small[1]), 4);
    }

    [Fact]
    public void Rank_WithAHugeLimit_ReturnsEveryMatch()
    {
        var results = _model.Rank(Vector(Alien), new RankingOptions { Limit = int.MaxValue });

        Assert.Contains(results, r => r.Id == TheExpanse);
    }

    [Fact]
    public void Rank_SimilarToAlien_PutsAliensFirst_AndLeavesOutUnrelatedTitles()
    {
        var results = Similar(Alien, "Movie");

        Assert.Equal(Aliens, results[0].Id);
        Assert.DoesNotContain(results, r => r.Id == NottingHill);
        Assert.DoesNotContain(results, r => r.Id == Alien);
    }

    [Fact]
    public void Rank_SimilarToNottingHill_ReturnsTheRomanticComedies()
    {
        var top2 = Similar(NottingHill, "Movie").Take(2).Select(r => r.Id).ToHashSet();

        Assert.Equal(new HashSet<Guid> { FourWeddings, PrettyWoman }, top2);
    }

    [Fact]
    public void Rank_IsSortedByScore()
    {
        var scores = Similar(Alien, "Movie").Select(r => r.Score).ToList();

        Assert.Equal(scores.OrderByDescending(s => s), scores);
    }

    [Fact]
    public void Rank_RespectsKind()
    {
        Assert.DoesNotContain(Similar(Alien, "Movie"), r => r.Id == TheExpanse);
        Assert.Contains(Similar(Alien, kind: null), r => r.Id == TheExpanse);
        Assert.All(Similar(Alien, "Series"), r => Assert.Equal(TheExpanse, r.Id));
    }

    [Fact]
    public void Rank_RespectsIsAllowedAndLimit()
    {
        Assert.True(_model.TryGetVector(Alien, out var alien));

        var results = _model.Rank(alien, new RankingOptions
        {
            Limit = 2,
            IsAllowed = id => id != Alien && id != Aliens,
        });

        Assert.Equal(2, results.Count);
        Assert.DoesNotContain(results, r => r.Id == Aliens);
    }

    [Fact]
    public void Build_DropsFeaturesOnlyOneItemHas()
    {
        var model = new ContentModelBuilder(FeatureWeights.Default, new ContentModelOptions()).Build(
            [
                new ItemDocument(Guid.NewGuid(), "Movie") { Genres = ["Western"], Actors = ["Someone"] },
                new ItemDocument(Guid.NewGuid(), "Movie") { Genres = ["Musical"], Actors = ["Someone Else"] },
            ],
            DateTime.UtcNow);

        Assert.Equal(0, model.FeatureCount);
    }

    [Fact]
    public void Build_IgnoresRepeatedIds()
    {
        var id = Guid.NewGuid();
        var model = new ContentModelBuilder(FeatureWeights.Default, new ContentModelOptions()).Build(
            [new ItemDocument(id, "Movie"), new ItemDocument(id, "Movie")],
            DateTime.UtcNow);

        Assert.Equal(1, model.DocumentCount);
    }

    [Fact]
    public void Explain_ListsTheSharedFeatures()
    {
        Assert.True(_model.TryGetVector(Alien, out var alien));

        var explanation = _model.Explain(alien, Aliens, 20);

        Assert.Contains(explanation, c => c.Group == FeatureGroup.Actor && c.Term == "sigourney weaver");
        Assert.Contains(explanation, c => c.Group == FeatureGroup.Genre && c.Term == "horror");
        Assert.Contains(explanation, c => c.Group == FeatureGroup.Keyword && c.Term == "alien");
        Assert.Equal(alien.Dot(Vector(Aliens)), explanation.Sum(c => c.Contribution), 4);
    }

    [Fact]
    public void ZeroWeight_RemovesTheGroup()
    {
        var weights = new FeatureWeights(new Dictionary<FeatureGroup, float> { [FeatureGroup.Actor] = 1f });
        var model = Build(weights);

        Assert.All(model.CountByFeatureGroup().Keys, g => Assert.Equal(FeatureGroup.Actor, g));
    }

    [Fact]
    public void RankByQuality_OrdersByCommunityRating()
    {
        var results = _model.RankByQuality(new RankingOptions { Kind = "Movie", Limit = 3 });

        // Alien is rated 8.2; Aliens and Blade Runner tie at 7.9. The Expanse (8.5) is a series.
        Assert.Equal(3, results.Count);
        Assert.Equal(Alien, results[0].Id);
        Assert.Equal(new HashSet<Guid> { Aliens, BladeRunner }, results.Skip(1).Select(r => r.Id).ToHashSet());
    }

    private IReadOnlyList<ScoredItem> Similar(Guid id, string? kind)
    {
        return _model.Rank(Vector(id), new RankingOptions { Kind = kind, Limit = 10, IsAllowed = c => c != id });
    }

    private SparseVector Vector(Guid id)
    {
        Assert.True(_model.TryGetVector(id, out var vector));
        return vector;
    }
}
