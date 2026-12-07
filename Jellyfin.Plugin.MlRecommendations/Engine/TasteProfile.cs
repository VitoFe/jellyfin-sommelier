using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// A user's taste as a point in the content space: the weighted centroid of what they watched
/// and liked (Rocchio relevance feedback), recency-decayed.
/// </summary>
public static class TasteProfile
{
    /// <summary>
    /// How many times the requested number of items <see cref="RankSimilar"/> considers before reordering by taste.
    /// </summary>
    public const int PoolFactor = 5;

    /// <summary>
    /// Computes how much one interaction counts towards the profile.
    /// </summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="targetKind">The kind of item being recommended.</param>
    /// <param name="options">The options.</param>
    /// <returns>The weight, zero or more.</returns>
    public static float Weight(Interaction interaction, string targetKind, TasteOptions options)
    {
        ArgumentNullException.ThrowIfNull(interaction);
        ArgumentNullException.ThrowIfNull(options);

        float weight = 0;
        if (interaction.RecencyRank is { } rank)
        {
            var halfLife = Math.Max(1f, string.Equals(interaction.Kind, "Series", StringComparison.Ordinal)
                ? options.SeriesHistoryHalfLife
                : options.HistoryHalfLife);
            var recency = (float)Math.Pow(0.5, Math.Max(0, rank) / halfLife);
            var engagement = 1f + (0.25f * (float)Math.Log(Math.Max(1, interaction.Engagement)));
            weight += recency * engagement;
        }

        if (interaction.IsFavorite)
        {
            weight += options.FavoriteBoost;
        }

        if (!string.Equals(interaction.Kind, targetKind, StringComparison.Ordinal))
        {
            weight *= options.CrossKindWeight;
        }

        return Math.Max(0f, weight);
    }

    /// <summary>
    /// Builds a user's profile for one kind of item.
    /// </summary>
    /// <param name="model">The content model.</param>
    /// <param name="interactions">The user's interactions, any kind.</param>
    /// <param name="targetKind">The kind of item being recommended.</param>
    /// <param name="options">The options.</param>
    /// <returns>A unit vector, or the empty vector when the user has no usable history.</returns>
    public static SparseVector Build(ContentModel model, IEnumerable<Interaction> interactions, string targetKind, TasteOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(interactions);

        return model.Centroid(interactions.Select(i => (i.ItemId, Weight(i, targetKind, options))));
    }

    /// <summary>
    /// Ranks the items most similar to <paramref name="source"/>, reordered by the user's taste and by the
    /// new-arrival boost and bonus in <paramref name="options"/>. The candidates are the
    /// <see cref="PoolFactor"/> × limit items closest to the source alone, so the reordering never brings
    /// in an item that is not about the source (an anime in a row about a horror film just because the
    /// viewer watches a lot of anime, or a new arrival that only shares the decade).
    /// </summary>
    /// <param name="model">The content model.</param>
    /// <param name="source">The vector of the item the user is looking at.</param>
    /// <param name="profile">The user's profile vector; may be empty.</param>
    /// <param name="personalization">How far to lean towards the profile, from 0 to 1.</param>
    /// <param name="options">Filters and limits.</param>
    /// <param name="poolFactor">How many times the limit the candidate pool holds.</param>
    /// <returns>Up to <see cref="RankingOptions.Limit"/> items, best first.</returns>
    public static IReadOnlyList<ScoredItem> RankSimilar(
        ContentModel model,
        SparseVector source,
        SparseVector profile,
        float personalization,
        RankingOptions options,
        int poolFactor = PoolFactor)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);

        var query = Personalize(source, profile, personalization);
        var boosts = (options.NewArrivalBoost > 0f && options.NowUtc is not null) || options.Bonus is not null;
        if (ReferenceEquals(query, source) && !boosts)
        {
            return model.Rank(source, options);
        }

        var pool = model
            .Rank(source, options with
            {
                Limit = Math.Min(options.Limit, int.MaxValue / Math.Max(1, poolFactor)) * Math.Max(1, poolFactor),
                QualityWeight = 0f,
                NewArrivalBoost = 0f,
                Bonus = null,
            })
            .Select(r => r.Id)
            .ToHashSet();
        return model.Rank(query, options with { IsAllowed = pool.Contains });
    }

    /// <summary>
    /// Nudges an item-to-item query towards the user's taste:
    /// <c>normalize((1 − p) · source + p · profile)</c>.
    /// </summary>
    /// <param name="source">The vector of the item the user is looking at.</param>
    /// <param name="profile">The user's profile vector; may be empty.</param>
    /// <param name="personalization">How far to move towards the profile, from 0 (not at all) to 1 (profile only).</param>
    /// <returns>The query vector.</returns>
    public static SparseVector Personalize(SparseVector source, SparseVector profile, float personalization)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);

        var p = Math.Clamp(personalization, 0f, 1f);
        if (profile.IsEmpty || p == 0f)
        {
            return source;
        }

        if (source.IsEmpty)
        {
            return profile;
        }

        // Item vectors are shorter than 1 when metadata is missing, so both sides are normalised and only
        // their directions are blended.
        return SparseVector.WeightedSum([(source.Normalize(), 1f - p), (profile.Normalize(), p)]).Normalize();
    }
}
