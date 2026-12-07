using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// The household signal: on a shared server, what the other users watched lately is a good hint of what a
/// viewer will pick next (films watched together, series passed around).
/// </summary>
public static class Household
{
    /// <summary>How far back other users' plays count, in days.</summary>
    public const int WindowDays = 60;

    /// <summary>
    /// Counts, for each title, how many of the other users played it lately.
    /// </summary>
    /// <param name="otherUsersRecentPlays">One set of recently played titles per other user.</param>
    /// <returns>The number of other users per title.</returns>
    public static Dictionary<Guid, int> CountViewers(IEnumerable<IReadOnlySet<Guid>> otherUsersRecentPlays)
    {
        ArgumentNullException.ThrowIfNull(otherUsersRecentPlays);

        var counts = new Dictionary<Guid, int>();
        foreach (var plays in otherUsersRecentPlays)
        {
            foreach (var id in plays)
            {
                counts[id] = counts.GetValueOrDefault(id) + 1;
            }
        }

        return counts;
    }

    /// <summary>
    /// Turns viewer counts into a <see cref="RankingOptions.Bonus"/>: half the weight for one other viewer,
    /// the whole weight for two or more.
    /// </summary>
    /// <param name="viewers">Other viewers per title.</param>
    /// <param name="weight">The bonus for a title two or more others watched.</param>
    /// <returns>The bonus, or <see langword="null"/> when there is none to give.</returns>
    public static Func<Guid, float>? Bonus(IReadOnlyDictionary<Guid, int> viewers, float weight)
    {
        ArgumentNullException.ThrowIfNull(viewers);

        if (weight <= 0f || viewers.Count == 0)
        {
            return null;
        }

        return id => viewers.TryGetValue(id, out var n) ? weight * Math.Min(n, 2) / 2f : 0f;
    }
}
