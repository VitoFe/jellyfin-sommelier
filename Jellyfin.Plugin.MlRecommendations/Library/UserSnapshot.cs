using System;
using System.Collections.Generic;
using Jellyfin.Plugin.MlRecommendations.Engine;

namespace Jellyfin.Plugin.MlRecommendations.Library;

/// <summary>
/// What the recommender needs to know about one user, read once and cached for a few minutes.
/// </summary>
/// <param name="Accessible">The movies and series the user is allowed to see.</param>
/// <param name="Watched">Movies the user played, and series the user played at least one episode of.</param>
/// <param name="Interactions">The user's history and favourites.</param>
public sealed record UserSnapshot(
    IReadOnlySet<Guid> Accessible,
    IReadOnlySet<Guid> Watched,
    IReadOnlyList<Interaction> Interactions);
