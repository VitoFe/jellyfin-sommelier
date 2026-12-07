using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// The collection signal: after a title that is part of a collection (a saga, a box set), the rest of
/// that collection is a likely next pick. Collections are not a similarity feature, so this is the only place
/// they count.
/// </summary>
public static class Franchise
{
    /// <summary>How many of the most recent titles of each kind are looked at.</summary>
    public const int RecentTitles = 40;

    /// <summary>A title's pull halves every this many newer titles of its kind.</summary>
    public const float HalfLife = 5f;

    /// <summary>
    /// Finds the other members of the collections of what the user watched recently, each with the recency
    /// of the most recent watched title it is a sibling of (1 for the latest title, halving every
    /// <see cref="HalfLife"/> titles).
    /// </summary>
    /// <param name="model">The content model, which knows the collections.</param>
    /// <param name="interactions">The user's interactions; those without a recency rank are skipped.</param>
    /// <returns>Recency by sibling id.</returns>
    public static Dictionary<Guid, float> RecentSiblings(ContentModel model, IEnumerable<Interaction> interactions)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(interactions);

        var result = new Dictionary<Guid, float>();
        foreach (var interaction in interactions)
        {
            if (interaction.RecencyRank is not { } rank || rank >= RecentTitles)
            {
                continue;
            }

            var recency = MathF.Pow(0.5f, Math.Max(0, rank) / HalfLife);
            foreach (var sibling in model.GetSiblings(interaction.ItemId))
            {
                if (!result.TryGetValue(sibling, out var current) || current < recency)
                {
                    result[sibling] = recency;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the score bonus: <c>weight × recency</c> for a sibling of a recently watched title.
    /// </summary>
    /// <param name="siblings">Recency by sibling, from <see cref="RecentSiblings"/>.</param>
    /// <param name="weight">The bonus for a sibling of the latest title; 0 turns the signal off.</param>
    /// <returns>The bonus function, or <see langword="null"/> when there is nothing to add.</returns>
    public static Func<Guid, float>? Bonus(IReadOnlyDictionary<Guid, float> siblings, float weight)
    {
        ArgumentNullException.ThrowIfNull(siblings);

        return weight <= 0f || siblings.Count == 0
            ? null
            : id => siblings.TryGetValue(id, out var recency) ? weight * recency : 0f;
    }
}
