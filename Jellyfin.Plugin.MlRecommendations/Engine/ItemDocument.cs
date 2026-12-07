using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// The metadata of one library item, flattened into plain values the engine can learn from.
/// Kept free of Jellyfin types so the engine can be tested (and reused) on its own.
/// </summary>
public sealed class ItemDocument
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ItemDocument"/> class.
    /// </summary>
    /// <param name="id">The item id.</param>
    /// <param name="kind">The item kind, such as <c>Movie</c> or <c>Series</c>. Items are only recommended for items of the same kind.</param>
    public ItemDocument(Guid id, string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        Id = id;
        Kind = kind;
    }

    /// <summary>Gets the item id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the item kind.</summary>
    public string Kind { get; }

    /// <summary>Gets the genres.</summary>
    public IReadOnlyList<string> Genres { get; init; } = [];

    /// <summary>Gets the tags.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Gets the studios.</summary>
    public IReadOnlyList<string> Studios { get; init; } = [];

    /// <summary>Gets the directors.</summary>
    public IReadOnlyList<string> Directors { get; init; } = [];

    /// <summary>Gets the writers.</summary>
    public IReadOnlyList<string> Writers { get; init; } = [];

    /// <summary>Gets the actors, in billing order.</summary>
    public IReadOnlyList<string> Actors { get; init; } = [];

    /// <summary>Gets the production countries.</summary>
    public IReadOnlyList<string> Countries { get; init; } = [];

    /// <summary>
    /// Gets the ids of the collections (box sets) the item is in. Not a similarity feature: they only point from
    /// a title to the rest of its saga (see <see cref="Franchise"/>).
    /// </summary>
    public IReadOnlyList<Guid> Collections { get; init; } = [];

    /// <summary>
    /// Gets a dense embedding of the item's text, or <see langword="null"/>. All embeddings given to one model
    /// must come from the same encoder and have the same length.
    /// </summary>
    public IReadOnlyList<float>? Embedding { get; init; }

    /// <summary>Gets the plot overview.</summary>
    public string? Overview { get; init; }

    /// <summary>Gets when the item was added to the library.</summary>
    public DateTime? DateAdded { get; init; }

    /// <summary>Gets the production year.</summary>
    public int? ProductionYear { get; init; }

    /// <summary>Gets the official (parental) rating.</summary>
    public string? OfficialRating { get; init; }

    /// <summary>Gets the community rating on a 0-10 scale.</summary>
    public float? CommunityRating { get; init; }
}
