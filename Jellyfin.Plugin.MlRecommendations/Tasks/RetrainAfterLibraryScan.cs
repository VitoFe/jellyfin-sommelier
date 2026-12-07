using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MlRecommendations.Tasks;

/// <summary>
/// Retrains the model after every library scan, so new items and metadata edits are picked up.
/// </summary>
public sealed class RetrainAfterLibraryScan : ILibraryPostScanTask
{
    private readonly RecommendationService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetrainAfterLibraryScan"/> class.
    /// </summary>
    /// <param name="service">The recommendation service.</param>
    public RetrainAfterLibraryScan(RecommendationService service)
    {
        _service = service;
    }

    /// <inheritdoc />
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
        => _service.TrainAsync(progress, cancellationToken);
}
