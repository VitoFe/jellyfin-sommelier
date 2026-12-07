using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Settings for <see cref="ContentModelBuilder"/>.
/// </summary>
public sealed class ContentModelOptions
{
    /// <summary>
    /// Gets the minimum number of items a feature must appear in to be kept. A feature that only
    /// one item has (most actors, most rare words) can never make two items similar, so it is noise.
    /// </summary>
    public int MinDocumentFrequency { get; init; } = 2;

    /// <summary>
    /// Gets the largest share of items an overview word may appear in before it is treated as a
    /// stop word. Only applies to <see cref="FeatureGroup.Keyword"/>.
    /// </summary>
    public double MaxKeywordDocumentFrequencyRatio { get; init; } = 0.25;

    /// <summary>
    /// Gets the exponent applied to the inverse document frequency of the coarse groups
    /// (<see cref="FeatureGroup.Genre"/>, <see cref="FeatureGroup.Era"/>, <see cref="FeatureGroup.Rating"/>).
    /// 1 is plain TF-IDF; lower values flatten the gap between common and rare genres. The default is plain
    /// TF-IDF because flattening does not help once genres have a small weight.
    /// </summary>
    public double CoarseGroupIdfExponent { get; init; } = 1.0;

    /// <summary>
    /// Gets the groups that are shortened when an item has only few, common features in them. Such a
    /// group is divided by the larger of its own norm and the IDF of the group's rarest feature, so one
    /// rare feature (a small studio) keeps the group's full share while one common feature (the
    /// network of a series, the most common rating) only gets a fraction of it. Without this, any two
    /// series on the same big network would get the studio's whole share for that alone.
    /// Decade is left out because "2020s", though common, marks a recent release.
    /// </summary>
    public IReadOnlySet<FeatureGroup> DampedGroups { get; init; } = new HashSet<FeatureGroup> { FeatureGroup.Studio, FeatureGroup.Rating };

    /// <summary>
    /// Gets how many top-billed actors per item are used.
    /// </summary>
    public int MaxActorsPerItem { get; init; } = 8;
}
