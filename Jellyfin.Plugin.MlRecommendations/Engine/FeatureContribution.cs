namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// One shared feature's share of a similarity score.
/// </summary>
/// <param name="Group">The feature group.</param>
/// <param name="Term">The normalised term, such as <c>science fiction</c>.</param>
/// <param name="Contribution">The amount it adds to the cosine.</param>
public readonly record struct FeatureContribution(FeatureGroup Group, string Term, float Contribution);
