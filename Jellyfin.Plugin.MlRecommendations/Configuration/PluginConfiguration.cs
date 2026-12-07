using System.Collections.Generic;
using Jellyfin.Plugin.MlRecommendations.Engine;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.MlRecommendations.Configuration;

/// <summary>
/// Plugin configuration. Saving it retrains the model.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the weight of genres.</summary>
    public float GenreWeight { get; set; } = 0.5f;

    /// <summary>Gets or sets the weight of tags.</summary>
    public float TagWeight { get; set; } = 1.0f;

    /// <summary>Gets or sets the weight of plot overview words.</summary>
    public float KeywordWeight { get; set; } = 0.6f;

    /// <summary>Gets or sets the weight of actors.</summary>
    public float ActorWeight { get; set; } = 1.0f;

    /// <summary>Gets or sets the weight of directors.</summary>
    public float DirectorWeight { get; set; } = 1.0f;

    /// <summary>Gets or sets the weight of writers.</summary>
    public float WriterWeight { get; set; } = 0.6f;

    /// <summary>Gets or sets the weight of studios.</summary>
    public float StudioWeight { get; set; } = 0.8f;

    /// <summary>Gets or sets the weight of the production decade.</summary>
    public float EraWeight { get; set; } = 0.3f;

    /// <summary>Gets or sets the weight of the official rating.</summary>
    public float RatingWeight { get; set; } = 0.3f;

    /// <summary>Gets or sets how many top-billed actors per item are used.</summary>
    public int MaxActorsPerItem { get; set; } = 8;

    /// <summary>Gets or sets the minimum number of items a feature must appear in.</summary>
    public int MinDocumentFrequency { get; set; } = 2;

    /// <summary>
    /// Gets or sets how far "similar items" results lean towards the user's taste, from 0 (pure item similarity) to 1 (taste only).
    /// </summary>
    public float PersonalizationWeight { get; set; } = 0.3f;

    /// <summary>Gets or sets how much the community rating shifts scores.</summary>
    public float QualityWeight { get; set; } = 0.05f;

    /// <summary>Gets or sets a value indicating whether items the user already watched (or started, for series) or marked as favourite are left out.</summary>
    public bool ExcludePlayed { get; set; } = true;

    /// <summary>Gets or sets the movie watch-history half-life, in movies.</summary>
    public float HistoryHalfLife { get; set; } = 5f;

    /// <summary>Gets or sets the series watch-history half-life, in series.</summary>
    public float SeriesHistoryHalfLife { get; set; } = 25f;

    /// <summary>Gets or sets the extra weight of favourites in the taste profile.</summary>
    public float FavoriteBoost { get; set; } = 1.5f;

    /// <summary>Gets or sets how much series history counts towards movie taste, and the other way round.</summary>
    public float CrossKindWeight { get; set; } = 0.2f;

    /// <summary>
    /// Gets or sets how much recommendations lift titles that were just added and fit the viewer's taste or the
    /// title they are similar to. A title added today on its own scores up to (1 + this) times higher; when n
    /// titles are added within a day of each other (a whole saga at once), each gets this divided by √n.
    /// 0 turns it off.
    /// </summary>
    public float NewArrivalBoost { get; set; } = 6f;

    /// <summary>Gets or sets how fast the new-arrival boost fades, in days.</summary>
    public float NewArrivalDays { get; set; } = 21f;

    /// <summary>
    /// Gets or sets the "For you" bonus for titles other users of the server watched in the last 60 days
    /// (half for one other viewer, all of it for two or more). 0 turns it off.
    /// </summary>
    public float HouseholdWeight { get; set; } = 0.1f;

    /// <summary>
    /// Gets or sets the "For you" bonus for titles in the same collection as one the viewer watched recently,
    /// such as the next film of a saga (all of it for a sibling of the latest title, halving every five
    /// titles back). 0 turns it off.
    /// </summary>
    public float CollectionWeight { get; set; } = 0.1f;

    /// <summary>
    /// Builds the engine's feature weights from this configuration.
    /// </summary>
    /// <returns>The feature weights.</returns>
    public FeatureWeights ToFeatureWeights() => new(new Dictionary<FeatureGroup, float>
    {
        [FeatureGroup.Genre] = GenreWeight,
        [FeatureGroup.Tag] = TagWeight,
        [FeatureGroup.Keyword] = KeywordWeight,
        [FeatureGroup.Actor] = ActorWeight,
        [FeatureGroup.Director] = DirectorWeight,
        [FeatureGroup.Writer] = WriterWeight,
        [FeatureGroup.Studio] = StudioWeight,
        [FeatureGroup.Era] = EraWeight,
        [FeatureGroup.Rating] = RatingWeight,
    });

    /// <summary>
    /// Builds the engine's model options from this configuration.
    /// </summary>
    /// <returns>The model options.</returns>
    public ContentModelOptions ToModelOptions() => new()
    {
        MaxActorsPerItem = MaxActorsPerItem,
        MinDocumentFrequency = MinDocumentFrequency,
    };

    /// <summary>
    /// Builds the engine's taste options from this configuration.
    /// </summary>
    /// <returns>The taste options.</returns>
    public TasteOptions ToTasteOptions() => new()
    {
        HistoryHalfLife = HistoryHalfLife,
        SeriesHistoryHalfLife = SeriesHistoryHalfLife,
        FavoriteBoost = FavoriteBoost,
        CrossKindWeight = CrossKindWeight,
    };
}
