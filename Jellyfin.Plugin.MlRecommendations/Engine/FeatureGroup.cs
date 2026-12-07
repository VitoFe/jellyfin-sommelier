namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// A family of metadata features. Each group is normalised on its own and then scaled by its weight,
/// so a movie with forty credited actors does not drown out its three genres.
/// </summary>
public enum FeatureGroup
{
    /// <summary>Genres.</summary>
    Genre = 0,

    /// <summary>User or provider tags (TMDB keywords end up here).</summary>
    Tag = 1,

    /// <summary>Studios and networks.</summary>
    Studio = 2,

    /// <summary>Directors.</summary>
    Director = 3,

    /// <summary>Writers.</summary>
    Writer = 4,

    /// <summary>Top-billed actors and guest stars.</summary>
    Actor = 5,

    /// <summary>Words from the plot overview.</summary>
    Keyword = 6,

    /// <summary>Production decade.</summary>
    Era = 7,

    /// <summary>Official (parental) rating.</summary>
    Rating = 8,

    /// <summary>Production country.</summary>
    Country = 9,

    /// <summary>
    /// A dense vector per title (<see cref="ItemDocument.Embedding"/>), such as a sentence-model embedding of the
    /// overview. The plugin supplies none, so the group is off; the evaluation harness uses it to test embeddings.
    /// </summary>
    Embedding = 10,
}
