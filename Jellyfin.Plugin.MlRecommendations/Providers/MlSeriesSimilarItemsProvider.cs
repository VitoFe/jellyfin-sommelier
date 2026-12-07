using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyfin.Plugin.MlRecommendations.Providers;

/// <summary>
/// Similar series from the ML model, for "More Like This" on series pages.
/// </summary>
public sealed class MlSeriesSimilarItemsProvider : ILocalSimilarItemsProvider<Series>
{
    private readonly RecommendationService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="MlSeriesSimilarItemsProvider"/> class.
    /// </summary>
    /// <param name="service">The recommendation service.</param>
    public MlSeriesSimilarItemsProvider(RecommendationService service)
    {
        _service = service;
    }

    /// <inheritdoc />
    public string Name => ProviderNames.Similar;

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.LocalSimilarityProvider;

    /// <inheritdoc />
    public Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(Series item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var results = _service.GetSimilarItems([item], query);
        return Task.FromResult(results.GetValueOrDefault(item.Id) ?? []);
    }
}
