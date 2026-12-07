using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Relative importance of each <see cref="FeatureGroup"/> in the item vectors.
/// </summary>
public sealed class FeatureWeights
{
    private static readonly int _groupCount = Enum.GetValues<FeatureGroup>().Length;

    private readonly float[] _weights;

    /// <summary>
    /// Initializes a new instance of the <see cref="FeatureWeights"/> class.
    /// Groups missing from <paramref name="weights"/> get a weight of zero, which removes them from the model.
    /// </summary>
    /// <param name="weights">The weight for each group. Negative values are treated as zero.</param>
    public FeatureWeights(IReadOnlyDictionary<FeatureGroup, float> weights)
    {
        ArgumentNullException.ThrowIfNull(weights);

        _weights = new float[_groupCount];
        foreach (var (group, weight) in weights)
        {
            _weights[(int)group] = Math.Max(0f, weight);
        }
    }

    /// <summary>
    /// Gets the default weights, tuned on a real household library (see tools/Evaluation). A weight is the
    /// share of the similarity score a group can contribute: specific credits (director, actors, tags) count
    /// most; genres, decade and rating only nudge, because on their own they match half the library.
    /// </summary>
    public static FeatureWeights Default { get; } = new(new Dictionary<FeatureGroup, float>
    {
        [FeatureGroup.Genre] = 0.5f,
        [FeatureGroup.Tag] = 1.0f,
        [FeatureGroup.Keyword] = 0.6f,
        [FeatureGroup.Actor] = 1.0f,
        [FeatureGroup.Director] = 1.0f,
        [FeatureGroup.Writer] = 0.6f,
        [FeatureGroup.Studio] = 0.8f,
        [FeatureGroup.Era] = 0.3f,
        [FeatureGroup.Rating] = 0.3f,
    });

    /// <summary>
    /// Gets the weight of a group.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <returns>The weight, zero or more.</returns>
    public float this[FeatureGroup group] => _weights[(int)group];
}
