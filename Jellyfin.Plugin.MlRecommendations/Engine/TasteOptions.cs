namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Settings for <see cref="TasteProfile"/>.
/// </summary>
public sealed class TasteOptions
{
    /// <summary>
    /// Gets the movie history half-life, in titles: a watched movie counts half as much after this many newer ones.
    /// Short, because the next movie someone picks follows their last few more than their whole history.
    /// </summary>
    public float HistoryHalfLife { get; init; } = 5f;

    /// <summary>
    /// Gets the history half-life for items of kind <c>Series</c>, in series. Series are followed for months,
    /// so older ones stay relevant longer than older movies.
    /// </summary>
    public float SeriesHistoryHalfLife { get; init; } = 25f;

    /// <summary>Gets the weight added for a favourite.</summary>
    public float FavoriteBoost { get; init; } = 1.5f;

    /// <summary>
    /// Gets the factor for items of another kind than the one being recommended, so watched
    /// series still say something about which movies a user may like, but less.
    /// </summary>
    public float CrossKindWeight { get; init; } = 0.2f;
}
