using System;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Filters and limits for <see cref="ContentModel.Rank"/>.
/// </summary>
public sealed record RankingOptions
{
    /// <summary>Gets the maximum number of results.</summary>
    public int Limit { get; init; } = 20;

    /// <summary>Gets the item kind to keep, or <see langword="null"/> for all kinds.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets a predicate that a candidate id must pass, or <see langword="null"/> to allow all.</summary>
    public Func<Guid, bool>? IsAllowed { get; init; }

    /// <summary>
    /// Gets how much the community rating shifts the score: <c>QualityWeight · (rating/10 − 0.5)</c>.
    /// Small values only break near-ties in favour of better-rated titles.
    /// </summary>
    public float QualityWeight { get; init; }

    /// <summary>
    /// Gets the current time, for <see cref="NewArrivalBoost"/>. Without it there is no new-arrival boost.
    /// </summary>
    public DateTime? NowUtc { get; init; }

    /// <summary>
    /// Gets how much a title just added to the library is lifted: its score is multiplied by
    /// <c>1 + NewArrivalBoost / √n · e^(−days since added / NewArrivalDays)</c>, where <c>n</c> counts the titles
    /// of its kind added within a day of it (a bulk import shares one boost). A multiplier, so only new titles
    /// that already fit the query rise; one that matches nothing stays out.
    /// </summary>
    public float NewArrivalBoost { get; init; }

    /// <summary>Gets how fast the new-arrival boost fades, in days.</summary>
    public float NewArrivalDays { get; init; } = 21f;

    /// <summary>
    /// Gets a value indicating whether titles added within a day of each other share the new-arrival boost
    /// (divided by √n). The plugin leaves it on; turned off, every new title gets the whole boost.
    /// </summary>
    public bool ShareBoostWithinBatch { get; init; } = true;

    /// <summary>
    /// Gets a bonus added to a candidate's score after everything else, or <see langword="null"/> for none.
    /// A candidate with a positive bonus is ranked even if it shares no feature with the query.
    /// </summary>
    public Func<Guid, float>? Bonus { get; init; }

    /// <summary>
    /// Adds bonus functions together, for <see cref="Bonus"/>.
    /// </summary>
    /// <param name="bonuses">The bonuses; <see langword="null"/> ones are skipped.</param>
    /// <returns>Their sum, or <see langword="null"/> when all are <see langword="null"/>.</returns>
    public static Func<Guid, float>? Sum(params Func<Guid, float>?[] bonuses)
    {
        ArgumentNullException.ThrowIfNull(bonuses);

        var parts = Array.FindAll(bonuses, b => b is not null);
        return parts.Length switch
        {
            0 => null,
            1 => parts[0],
            _ => id =>
            {
                var total = 0f;
                foreach (var part in parts)
                {
                    total += part!(id);
                }

                return total;
            },
        };
    }
}
