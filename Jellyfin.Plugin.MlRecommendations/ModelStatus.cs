using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.MlRecommendations;

/// <summary>
/// The state of the recommendation model, for the settings page.
/// </summary>
public sealed class ModelStatus
{
    /// <summary>Gets a value indicating whether a model is loaded.</summary>
    public bool IsTrained { get; init; }

    /// <summary>Gets a value indicating whether training is running right now.</summary>
    public bool IsTraining { get; init; }

    /// <summary>Gets when the loaded model was trained.</summary>
    public DateTime? TrainedAtUtc { get; init; }

    /// <summary>Gets the number of items in the model.</summary>
    public int ItemCount { get; init; }

    /// <summary>Gets the number of features kept.</summary>
    public int FeatureCount { get; init; }

    /// <summary>Gets how many items are in a collection (box set) with at least one other item.</summary>
    public int ItemsInCollections { get; init; }

    /// <summary>Gets the number of items per kind.</summary>
    public IReadOnlyDictionary<string, int> ItemsByKind { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets the number of features per group.</summary>
    public IReadOnlyDictionary<string, int> FeaturesByGroup { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets how long the last training took, in seconds.</summary>
    public double? LastTrainingSeconds { get; init; }

    /// <summary>Gets the error of the last training, if it failed.</summary>
    public string? LastError { get; init; }
}
