using System;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// An item and its ranking score.
/// </summary>
/// <param name="Id">The item id.</param>
/// <param name="Score">The score; higher is better.</param>
public readonly record struct ScoredItem(Guid Id, float Score);
