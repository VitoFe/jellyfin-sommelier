using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.MlRecommendations.Tasks;

/// <summary>
/// Retrains the model at startup and once a day. Also listed under Dashboard → Scheduled Tasks, where it can be run by hand.
/// </summary>
public sealed class TrainModelTask : IScheduledTask
{
    private readonly RecommendationService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrainModelTask"/> class.
    /// </summary>
    /// <param name="service">The recommendation service.</param>
    public TrainModelTask(RecommendationService service)
    {
        _service = service;
    }

    /// <inheritdoc />
    public string Name => "Train recommendation model";

    /// <inheritdoc />
    public string Key => "MlRecommendationsTrainModel";

    /// <inheritdoc />
    public string Description => "Rebuilds the ML recommendation model from the metadata of all movies and series.";

    /// <inheritdoc />
    public string Category => "Sommelier";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.TrainAsync(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger };
        yield return new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks };
    }
}
