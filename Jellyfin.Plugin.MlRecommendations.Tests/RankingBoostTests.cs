using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MlRecommendations.Engine;
using Xunit;
using static Jellyfin.Plugin.MlRecommendations.Tests.TestLibrary;

namespace Jellyfin.Plugin.MlRecommendations.Tests;

public class RankingBoostTests
{
    private static readonly Guid SagaId = new("5a9a0000-0000-0000-0000-000000000001");

    private static readonly RankingOptions _similarToAlien = new() { Kind = "Movie", Limit = 10, IsAllowed = id => id != Alien, NowUtc = Now };

    [Fact]
    public void NewArrivalBoost_LiftsANewTitleThatFits()
    {
        // Blade Runner shares Alien's director; Aliens shares its star, genres and plot, so it comes first...
        var model = BuildAdded(new Dictionary<Guid, DateTime> { [BladeRunner] = Now.AddDays(-1) });
        var alien = Vector(model, Alien);
        var plain = model.Rank(alien, _similarToAlien);
        Assert.Equal(Aliens, plain[0].Id);

        // ...until Blade Runner is a new arrival.
        var boosted = model.Rank(alien, _similarToAlien with { NewArrivalBoost = 3f });
        Assert.Equal(BladeRunner, boosted[0].Id);
        Assert.Equal(plain.Select(r => r.Id).Order(), boosted.Select(r => r.Id).Order());
    }

    [Fact]
    public void NewArrivalBoost_DoesNotBringInATitleThatMatchesNothing()
    {
        // Notting Hill shares nothing with Alien; being new does not make it a match.
        var model = BuildAdded(new Dictionary<Guid, DateTime> { [NottingHill] = Now.AddDays(-1) });

        var boosted = model.Rank(Vector(model, Alien), _similarToAlien with { NewArrivalBoost = 3f });

        Assert.DoesNotContain(boosted, r => r.Id == NottingHill);
    }

    [Fact]
    public void NewArrivalBoost_FadesWithAge_AndNeedsTheTime()
    {
        var fresh = BuildAdded(new Dictionary<Guid, DateTime> { [Terminator] = Now.AddDays(-1) });
        var old = BuildAdded(new Dictionary<Guid, DateTime> { [Terminator] = Now.AddDays(-120) });
        var options = _similarToAlien with { NewArrivalBoost = 3f };

        float Score(ContentModel m, RankingOptions o) => m.Rank(Vector(m, Alien), o).Single(r => r.Id == Terminator).Score;

        var plain = Score(fresh, _similarToAlien);
        Assert.Equal(plain * (1f + (3f * MathF.Exp(-1f / 21f))), Score(fresh, options), 4);
        Assert.True(Score(old, options) < plain * 1.01f);
        Assert.Equal(plain, Score(fresh, options with { NowUtc = null }), 4);
    }

    [Fact]
    public void Bonus_RanksATitleThatSharesNothing_UnlessItIsNotAllowed()
    {
        var model = Build();
        var options = _similarToAlien with { Bonus = id => id == NottingHill ? 1f : 0f };

        Assert.Equal(NottingHill, model.Rank(Vector(model, Alien), options)[0].Id);
        Assert.DoesNotContain(
            model.Rank(Vector(model, Alien), options with { IsAllowed = id => id != Alien && id != NottingHill }),
            r => r.Id == NottingHill);
    }

    [Fact]
    public void RankSimilar_BoostsOnlyReorderTheClosestTitles()
    {
        var model = BuildAdded(new Dictionary<Guid, DateTime> { [Terminator] = Now.AddDays(-1) });
        var alien = Vector(model, Alien);
        var options = _similarToAlien with { Limit = 1, NewArrivalBoost = 50f };

        // Boosted over the whole library, the new Terminator wins...
        Assert.Equal(Terminator, model.Rank(alien, options)[0].Id);

        // ...but the row only reorders the titles closest to Alien, and Terminator is not the closest.
        var closest = model.Rank(alien, options with { NewArrivalBoost = 0f })[0].Id;
        Assert.NotEqual(Terminator, closest);
        Assert.Equal(closest, TasteProfile.RankSimilar(model, alien, SparseVector.Empty, 0f, options, poolFactor: 1)[0].Id);
    }

    [Fact]
    public void Household_CountsOtherViewers_AndGivesHalfForOne()
    {
        var viewers = Household.CountViewers(
        [
            new HashSet<Guid> { Alien, Aliens },
            new HashSet<Guid> { Alien },
            new HashSet<Guid> { Alien },
        ]);

        Assert.Equal(3, viewers[Alien]);
        Assert.Equal(1, viewers[Aliens]);

        var bonus = Household.Bonus(viewers, 0.1f)!;
        Assert.Equal(0.1f, bonus(Alien), 4);
        Assert.Equal(0.05f, bonus(Aliens), 4);
        Assert.Equal(0f, bonus(NottingHill));
        Assert.Null(Household.Bonus(viewers, 0f));
        Assert.Null(Household.Bonus(new Dictionary<Guid, int>(), 0.1f));
    }

    [Fact]
    public void NewArrivalBoost_IsSharedByTitlesAddedTogether()
    {
        // Terminator added on its own gets the whole boost; added with three other films the same evening, half.
        var alone = BuildAdded(new Dictionary<Guid, DateTime> { [Terminator] = Now.AddDays(-1) });
        var together = BuildAdded(new Dictionary<Guid, DateTime>
        {
            [Terminator] = Now.AddDays(-1),
            [NottingHill] = Now.AddDays(-1).AddHours(2),
            [FourWeddings] = Now.AddDays(-1).AddHours(-3),
            [PrettyWoman] = Now.AddDays(-1).AddHours(5),

            // A series added the same day and a film two days later are not part of the batch.
            [TheExpanse] = Now.AddDays(-1),
            [BladeRunner] = Now.AddDays(1),
        });
        var options = _similarToAlien with { NewArrivalBoost = 3f };
        float Score(ContentModel m, RankingOptions o) => m.Rank(Vector(m, Alien), o).Single(r => r.Id == Terminator).Score;

        var plain = Score(alone, _similarToAlien);
        var fade = MathF.Exp(-1f / 21f);
        Assert.Equal(plain * (1f + (3f * fade)), Score(alone, options), 4);
        Assert.Equal(plain * (1f + (3f / 2f * fade)), Score(together, options), 4);
        Assert.Equal(plain * (1f + (3f * fade)), Score(together, options with { ShareBoostWithinBatch = false }), 4);
    }

    [Fact]
    public void Collections_LinkSiblings_AndTheBonusFollowsTheMostRecentWatch()
    {
        var saga = new[] { Alien, Aliens, Terminator };
        var model = BuildWith(null, saga.ToDictionary(id => id, _ => new[] { SagaId }));
        Assert.Equal(new[] { Aliens, Terminator }.Order(), model.GetSiblings(Alien).Order());
        Assert.Empty(model.GetSiblings(NottingHill));

        // Watched Notting Hill last, Alien three films before it, and Aliens long ago (past the window).
        var siblings = Franchise.RecentSiblings(model,
        [
            new Interaction { ItemId = NottingHill, Kind = "Movie", RecencyRank = 0 },
            new Interaction { ItemId = Alien, Kind = "Movie", RecencyRank = 3 },
            new Interaction { ItemId = Aliens, Kind = "Movie", RecencyRank = Franchise.RecentTitles },
            new Interaction { ItemId = Terminator, Kind = "Movie", IsFavorite = true },
        ]);

        var recency = MathF.Pow(0.5f, 3f / Franchise.HalfLife);
        Assert.Equal(recency, siblings[Aliens], 4);
        Assert.Equal(recency, siblings[Terminator], 4);
        Assert.False(siblings.ContainsKey(Alien));

        var bonus = Franchise.Bonus(siblings, 0.1f)!;
        Assert.Equal(0.1f * recency, bonus(Aliens), 4);
        Assert.Equal(0f, bonus(PrettyWoman));
        Assert.Null(Franchise.Bonus(siblings, 0f));
    }

    [Fact]
    public void Sum_AddsBonuses_AndSkipsMissingOnes()
    {
        Assert.Null(RankingOptions.Sum(null, null));

        Func<Guid, float> one = id => id == Alien ? 1f : 0f;
        Assert.Same(one, RankingOptions.Sum(null, one));

        var both = RankingOptions.Sum(one, id => 0.5f, null)!;
        Assert.Equal(1.5f, both(Alien));
        Assert.Equal(0.5f, both(Aliens));
    }

    private static SparseVector Vector(ContentModel model, Guid id)
    {
        Assert.True(model.TryGetVector(id, out var vector));
        return vector;
    }
}
