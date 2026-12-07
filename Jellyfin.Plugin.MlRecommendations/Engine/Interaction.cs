using System;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// One thing a user did with an item: watched it (how recently, how much) and/or marked it favourite.
/// </summary>
public sealed class Interaction
{
    /// <summary>Gets the item id.</summary>
    public required Guid ItemId { get; init; }

    /// <summary>Gets the item kind.</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Gets the position in the user's watch history among items of the same kind, 0 being the most
    /// recently played; <see langword="null"/> if never played.
    /// </summary>
    public int? RecencyRank { get; init; }

    /// <summary>Gets how much of it was watched: play count for a movie, episodes for a series. At least 1.</summary>
    public int Engagement { get; init; } = 1;

    /// <summary>Gets a value indicating whether the user marked the item as favourite.</summary>
    public bool IsFavorite { get; init; }
}
