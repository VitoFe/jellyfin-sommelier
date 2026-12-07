using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;

namespace Jellyfin.Plugin.MlRecommendations.Providers;

/// <summary>
/// Similar movies from the ML model.
/// </summary>
/// <remarks>
/// <para>As an <see cref="ILocalSimilarItemsProvider"/> it feeds "More Like This" on movie pages
/// (<c>GET /Items/{id}/Similar</c>), next to the built-in "Local Genre/Tag" provider; the order
/// between the two is set per library in the library's similar-items settings.</para>
/// <para>As an <see cref="IBatchLocalSimilarItemsProvider"/> it also builds the "Because you watched"
/// rows of <c>GET /Movies/Recommendations</c>. Jellyfin 12.4 uses the first batch provider it finds,
/// and plugin assemblies are scanned before the server's own, so this one takes over that endpoint.</para>
/// </remarks>
public sealed class MlMovieSimilarItemsProvider : ILocalSimilarItemsProvider<Movie>, IBatchLocalSimilarItemsProvider
{
    private readonly RecommendationService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="MlMovieSimilarItemsProvider"/> class.
    /// </summary>
    /// <param name="service">The recommendation service.</param>
    public MlMovieSimilarItemsProvider(RecommendationService service)
    {
        _service = service;
    }

    /// <inheritdoc />
    public string Name => ProviderNames.Similar;

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.LocalSimilarityProvider;

    /// <inheritdoc />
    public Task<IReadOnlyList<BaseItem>> GetSimilarItemsAsync(Movie item, SimilarItemsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);

        var results = _service.GetSimilarItems([item], query);
        return Task.FromResult(results.GetValueOrDefault(item.Id) ?? []);
    }

    /// <inheritdoc />
    public Task<Dictionary<Guid, IReadOnlyList<BaseItem>>> GetBatchSimilarItemsAsync(
        IReadOnlyList<BaseItem> sourceItems,
        SimilarItemsQuery query,
        CancellationToken cancellationToken)
        => Task.FromResult(_service.GetSimilarItems(sourceItems, query));
}
