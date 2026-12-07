using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.MlRecommendations.Engine;

namespace Jellyfin.Plugin.MlRecommendations.Tests;

/// <summary>
/// A tiny library with two obvious clusters (sci-fi/horror and romantic comedy) and one series.
/// </summary>
internal static class TestLibrary
{
    public static readonly Guid Alien = Id(1);
    public static readonly Guid Aliens = Id(2);
    public static readonly Guid BladeRunner = Id(3);
    public static readonly Guid Terminator = Id(4);
    public static readonly Guid NottingHill = Id(5);
    public static readonly Guid FourWeddings = Id(6);
    public static readonly Guid PrettyWoman = Id(7);
    public static readonly Guid TheExpanse = Id(8);

    public static IReadOnlyList<ItemDocument> Documents { get; } =
    [
        new(Alien, "Movie")
        {
            Genres = ["Science Fiction", "Horror"],
            Directors = ["Ridley Scott"],
            Actors = ["Sigourney Weaver", "Tom Skerritt"],
            Overview = "The crew of a commercial spaceship is hunted by a deadly alien creature.",
            ProductionYear = 1979,
            OfficialRating = "R",
            CommunityRating = 8.2f,
        },
        new(Aliens, "Movie")
        {
            Genres = ["Science Fiction", "Action", "Horror"],
            Directors = ["James Cameron"],
            Actors = ["Sigourney Weaver", "Michael Biehn"],
            Overview = "Ripley returns with a squad of marines to fight the alien creatures.",
            ProductionYear = 1986,
            OfficialRating = "R",
            CommunityRating = 7.9f,
        },
        new(BladeRunner, "Movie")
        {
            Genres = ["Science Fiction", "Thriller"],
            Directors = ["Ridley Scott"],
            Actors = ["Harrison Ford"],
            Overview = "A blade runner hunts rogue replicants in a dystopian Los Angeles.",
            ProductionYear = 1982,
            OfficialRating = "R",
            CommunityRating = 7.9f,
        },
        new(Terminator, "Movie")
        {
            Genres = ["Science Fiction", "Action"],
            Directors = ["James Cameron"],
            Actors = ["Arnold Schwarzenegger", "Michael Biehn"],
            Overview = "A cyborg assassin is sent back in time.",
            ProductionYear = 1984,
            OfficialRating = "R",
            CommunityRating = 7.7f,
        },
        new(NottingHill, "Movie")
        {
            Genres = ["Romance", "Comedy"],
            Directors = ["Roger Michell"],
            Actors = ["Julia Roberts", "Hugh Grant"],
            Overview = "A London bookshop owner falls in love with a famous actress.",
            ProductionYear = 1999,
            OfficialRating = "PG-13",
            CommunityRating = 7.2f,
        },
        new(FourWeddings, "Movie")
        {
            Genres = ["Romance", "Comedy"],
            Directors = ["Mike Newell"],
            Actors = ["Hugh Grant", "Andie MacDowell"],
            Overview = "A charming Londoner falls in love at a wedding.",
            ProductionYear = 1994,
            OfficialRating = "PG-13",
            CommunityRating = 7.1f,
        },
        new(PrettyWoman, "Movie")
        {
            Genres = ["Romance", "Comedy"],
            Directors = ["Garry Marshall"],
            Actors = ["Julia Roberts", "Richard Gere"],
            Overview = "A businessman falls for a woman he hires for a week.",
            ProductionYear = 1990,
            OfficialRating = "R",
            CommunityRating = 7.0f,
        },
        new(TheExpanse, "Series")
        {
            Genres = ["Science Fiction", "Drama"],
            Actors = ["Steven Strait"],
            Overview = "The crew of a spaceship uncovers a conspiracy across the solar system.",
            ProductionYear = 2015,
            OfficialRating = "TV-14",
            CommunityRating = 8.5f,
        },
    ];

    public static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static ContentModel Build(FeatureWeights? weights = null)
        => new ContentModelBuilder(weights ?? FeatureWeights.Default, new ContentModelOptions()).Build(Documents, Now);

    /// <summary>
    /// Builds the model with every title added two years ago, except the ones given.
    /// </summary>
    public static ContentModel BuildAdded(IReadOnlyDictionary<Guid, DateTime> added) => BuildWith(added, null);

    /// <summary>
    /// Builds the model with every title added two years ago except the ones given, and in the collections given.
    /// </summary>
    public static ContentModel BuildWith(IReadOnlyDictionary<Guid, DateTime>? added, IReadOnlyDictionary<Guid, Guid[]>? collections)
    {
        added ??= new Dictionary<Guid, DateTime>();
        var dated = Documents.Select(d => new ItemDocument(d.Id, d.Kind)
        {
            Genres = d.Genres,
            Tags = d.Tags,
            Studios = d.Studios,
            Directors = d.Directors,
            Writers = d.Writers,
            Actors = d.Actors,
            Countries = d.Countries,
            Overview = d.Overview,
            ProductionYear = d.ProductionYear,
            OfficialRating = d.OfficialRating,
            CommunityRating = d.CommunityRating,
            DateAdded = added.TryGetValue(d.Id, out var date) ? date : Now.AddYears(-2),
            Collections = collections?.GetValueOrDefault(d.Id) ?? [],
        }).ToList();
        return new ContentModelBuilder(FeatureWeights.Default, new ContentModelOptions()).Build(dated, Now);
    }

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
}
