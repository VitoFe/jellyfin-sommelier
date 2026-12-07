using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.MlRecommendations.Configuration;
using Jellyfin.Plugin.MlRecommendations.Engine;
using Jellyfin.Plugin.MlRecommendations.Library;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MlRecommendations;

/// <summary>
/// Owns the trained model and the per-user caches, and answers recommendation queries.
/// </summary>
public sealed class RecommendationService : IDisposable
{
    private static readonly TimeSpan _userCacheLifetime = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly LibraryDocumentReader _documentReader;
    private readonly UserHistoryReader _historyReader;
    private readonly ILogger<RecommendationService> _logger;
    private readonly SemaphoreSlim _trainLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, UserState> _users = new();

    private ContentModel? _model;
    private HouseholdActivity? _household;
    private int _backgroundTrainingQueued;
    private TimeSpan? _lastTrainingDuration;
    private string? _lastError;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecommendationService"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="documentReader">The library document reader.</param>
    /// <param name="historyReader">The user history reader.</param>
    /// <param name="logger">The logger.</param>
    public RecommendationService(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        LibraryDocumentReader documentReader,
        UserHistoryReader historyReader,
        ILogger<RecommendationService> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _documentReader = documentReader;
        _historyReader = historyReader;
        _logger = logger;

        _userDataManager.UserDataSaved += OnUserDataSaved;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Trains a new model from the current library and swaps it in. Concurrent calls run one after the other.
    /// </summary>
    /// <param name="progress">Progress, 0-100.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the new model is live.</returns>
    public async Task TrainAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _trainLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = Config;
            var stopwatch = Stopwatch.StartNew();
            progress?.Report(0);

            var documents = await Task.Run(() => _documentReader.ReadAll(cancellationToken), cancellationToken).ConfigureAwait(false);
            progress?.Report(60);

            var builder = new ContentModelBuilder(config.ToFeatureWeights(), config.ToModelOptions());
            var model = await Task.Run(() => builder.Build(documents, DateTime.UtcNow), cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _model, model);
            _users.Clear();
            _lastTrainingDuration = stopwatch.Elapsed;
            _lastError = null;
            progress?.Report(100);

            _logger.LogInformation(
                "Trained recommendation model on {ItemCount} items with {FeatureCount} features in {Elapsed}",
                model.DocumentCount,
                model.FeatureCount,
                stopwatch.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastError = ex.Message;
            throw;
        }
        finally
        {
            _trainLock.Release();
        }
    }

    /// <summary>
    /// Gets items similar to each source item, nudged towards the user's taste when there is a user, with
    /// titles just added to the library lifted when they fit.
    /// </summary>
    /// <param name="sourceItems">The items to find similar items for.</param>
    /// <param name="query">The query from Jellyfin's similar-items manager.</param>
    /// <returns>Results per source id. Sources the model cannot place are missing, so Jellyfin falls back to its other providers.</returns>
    public Dictionary<Guid, IReadOnlyList<BaseItem>> GetSimilarItems(IReadOnlyList<BaseItem> sourceItems, SimilarItemsQuery query)
    {
        ArgumentNullException.ThrowIfNull(sourceItems);
        ArgumentNullException.ThrowIfNull(query);

        var result = new Dictionary<Guid, IReadOnlyList<BaseItem>>();
        var model = GetModelOrQueueTraining();
        if (model is null || sourceItems.Count == 0)
        {
            return result;
        }

        var config = Config;
        var userState = query.User is null ? null : GetUserState(query.User, model);
        var excluded = query.ExcludeItemIds.ToHashSet();
        var limit = query.Limit ?? 50;

        // In a batch (the "Because you watched" rows) every row gets titles no earlier row used,
        // so the rows do not all repeat the same handful of picks that match the viewer's taste.
        var usedInEarlierRows = new HashSet<Guid>();
        var rankedBySource = new Dictionary<Guid, IReadOnlyList<ScoredItem>>();
        foreach (var source in sourceItems)
        {
            if (!model.TryGetVector(source.Id, out var sourceVector) || sourceVector.IsEmpty)
            {
                continue;
            }

            var kind = source.GetBaseItemKind().ToString();
            var profile = userState?.GetProfile(kind, config.ToTasteOptions()) ?? SparseVector.Empty;
            var sourceId = source.Id;

            var ranked = TasteProfile.RankSimilar(model, sourceVector, profile, config.PersonalizationWeight, new RankingOptions
            {
                Limit = limit,
                Kind = kind,
                QualityWeight = config.QualityWeight,
                NowUtc = DateTime.UtcNow,
                NewArrivalBoost = config.NewArrivalBoost,
                NewArrivalDays = config.NewArrivalDays,
                IsAllowed = id => !id.Equals(sourceId)
                    && !excluded.Contains(id)
                    && !usedInEarlierRows.Contains(id)
                    && (userState is null || userState.IsAllowed(id, config.ExcludePlayed)),
            });

            rankedBySource[sourceId] = ranked;
            if (sourceItems.Count > 1)
            {
                usedInEarlierRows.UnionWith(ranked.Select(r => r.Id));
            }
        }

        var items = Materialize(rankedBySource.Values.SelectMany(r => r), query.User, query.DtoOptions);
        foreach (var (sourceId, ranked) in rankedBySource)
        {
            var ordered = ranked
                .Select(r => items.GetValueOrDefault(r.Id))
                .OfType<BaseItem>()
                .ToList();
            if (ordered.Count > 0)
            {
                result[sourceId] = ordered;
            }
        }

        return result;
    }

    /// <summary>
    /// Gets personalised picks for a user: unwatched items closest to their taste profile. Titles just added
    /// to the library, the rest of a collection and titles the rest of the household watched lately rank higher.
    /// Users without history get the best-rated items they can access.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="kind">Movie or Series.</param>
    /// <param name="limit">The maximum number of items.</param>
    /// <param name="dtoOptions">The DTO options used to load the items.</param>
    /// <returns>The items, best first; empty while no model is trained.</returns>
    public IReadOnlyList<BaseItem> GetForYou(User user, BaseItemKind kind, int limit, DtoOptions dtoOptions)
    {
        ArgumentNullException.ThrowIfNull(user);

        var model = GetModelOrQueueTraining();
        if (model is null)
        {
            return [];
        }

        var config = Config;
        var userState = GetUserState(user, model);
        var kindName = kind.ToString();
        var options = new RankingOptions
        {
            Limit = limit,
            Kind = kindName,
            QualityWeight = config.QualityWeight,
            IsAllowed = id => userState.IsAllowed(id, config.ExcludePlayed),
            NowUtc = DateTime.UtcNow,
            NewArrivalBoost = config.NewArrivalBoost,
            NewArrivalDays = config.NewArrivalDays,
            Bonus = RankingOptions.Sum(
                config.HouseholdWeight > 0f ? Household.Bonus(GetHouseholdViewers(user), config.HouseholdWeight) : null,
                config.CollectionWeight > 0f ? Franchise.Bonus(userState.RecentSiblings, config.CollectionWeight) : null),
        };

        var profile = userState.GetProfile(kindName, config.ToTasteOptions());
        var ranked = profile.IsEmpty ? model.RankByQuality(options) : model.Rank(profile, options);

        var items = Materialize(ranked, user, dtoOptions);
        return ranked.Select(r => items.GetValueOrDefault(r.Id)).OfType<BaseItem>().ToList();
    }

    /// <summary>
    /// Explains why <paramref name="candidateId"/> is similar to <paramref name="itemId"/>: the shared features that weigh most.
    /// </summary>
    /// <param name="itemId">The source item.</param>
    /// <param name="candidateId">The recommended item.</param>
    /// <param name="top">How many features to return.</param>
    /// <returns>The contributions, or <see langword="null"/> if either item is not in the model.</returns>
    public IReadOnlyList<FeatureContribution>? Explain(Guid itemId, Guid candidateId, int top)
    {
        var model = GetModelOrQueueTraining();
        if (model is null || !model.TryGetVector(itemId, out var vector) || !model.TryGetVector(candidateId, out _))
        {
            return null;
        }

        return model.Explain(vector, candidateId, top);
    }

    /// <summary>
    /// Gets the model status for the settings page.
    /// </summary>
    /// <returns>The status.</returns>
    public ModelStatus GetStatus()
    {
        var model = Volatile.Read(ref _model);
        return new ModelStatus
        {
            IsTrained = model is not null,
            IsTraining = _trainLock.CurrentCount == 0,
            TrainedAtUtc = model?.TrainedAtUtc,
            ItemCount = model?.DocumentCount ?? 0,
            FeatureCount = model?.FeatureCount ?? 0,
            ItemsInCollections = model?.ItemsInCollections ?? 0,
            ItemsByKind = model?.CountByKind().ToDictionary() ?? [],
            FeaturesByGroup = model?.CountByFeatureGroup().ToDictionary(kvp => kvp.Key.ToString(), kvp => kvp.Value) ?? [],
            LastTrainingSeconds = _lastTrainingDuration?.TotalSeconds,
            LastError = _lastError,
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        _trainLock.Dispose();
    }

    private ContentModel? GetModelOrQueueTraining()
    {
        var model = Volatile.Read(ref _model);
        if (model is null)
        {
            QueueBackgroundTraining();
        }

        return model;
    }

    private void QueueBackgroundTraining()
    {
        if (Interlocked.Exchange(ref _backgroundTrainingQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TrainAsync(null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background training of the recommendation model failed");
            }
            finally
            {
                Interlocked.Exchange(ref _backgroundTrainingQueued, 0);
            }
        });
    }

    private UserState GetUserState(User user, ContentModel model)
    {
        var now = DateTime.UtcNow;
        if (_users.TryGetValue(user.Id, out var cached) && cached.Model == model && now - cached.CreatedUtc < _userCacheLifetime)
        {
            return cached;
        }

        var state = new UserState(_historyReader.Read(user), model, now);
        _users[user.Id] = state;
        return state;
    }

    // How many other users watched each title lately. Everyone's recent plays are read at most once every 10 minutes.
    private Dictionary<Guid, int> GetHouseholdViewers(User user)
    {
        var now = DateTime.UtcNow;
        var activity = Volatile.Read(ref _household);
        if (activity is null || now - activity.CreatedUtc > _userCacheLifetime)
        {
            var since = now.AddDays(-Household.WindowDays);
            activity = new HouseholdActivity(now, _userManager.GetUsers().ToDictionary(u => u.Id, u => _historyReader.ReadRecentlyPlayed(u, since)));
            Volatile.Write(ref _household, activity);
        }

        return Household.CountViewers(activity.PlaysByUser.Where(kvp => !kvp.Key.Equals(user.Id)).Select(kvp => kvp.Value));
    }

    private Dictionary<Guid, BaseItem> Materialize(IEnumerable<ScoredItem> ranked, User? user, DtoOptions? dtoOptions)
    {
        var ids = ranked.Select(r => r.Id).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                ItemIds = ids,
                DtoOptions = dtoOptions ?? new DtoOptions(),
            })
            .DistinctBy(i => i.Id)
            .ToDictionary(i => i.Id);
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        // Progress ticks arrive every few seconds during playback and change nothing we use.
        if (e.SaveReason is UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackStart)
        {
            return;
        }

        _users.TryRemove(e.UserId, out _);
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        _logger.LogInformation("Recommendation settings changed, retraining");
        QueueBackgroundTraining();
    }

    private sealed record HouseholdActivity(DateTime CreatedUtc, IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> PlaysByUser);

    private sealed class UserState
    {
        private readonly UserSnapshot _snapshot;
        private readonly HashSet<Guid> _known;
        private readonly ConcurrentDictionary<string, SparseVector> _profiles = new(StringComparer.Ordinal);
        private readonly Lazy<Dictionary<Guid, float>> _recentSiblings;

        public UserState(UserSnapshot snapshot, ContentModel model, DateTime createdUtc)
        {
            _snapshot = snapshot;
            Model = model;
            CreatedUtc = createdUtc;

            // Favourites are titles the user already knows, watched here or not.
            _known = [.. snapshot.Watched, .. snapshot.Interactions.Where(i => i.IsFavorite).Select(i => i.ItemId)];
            _recentSiblings = new Lazy<Dictionary<Guid, float>>(() => Franchise.RecentSiblings(model, snapshot.Interactions));
        }

        public ContentModel Model { get; }

        public DateTime CreatedUtc { get; }

        // The other titles in the collections of what the user watched lately.
        public IReadOnlyDictionary<Guid, float> RecentSiblings => _recentSiblings.Value;

        public bool IsAllowed(Guid id, bool excludeKnown)
            => _snapshot.Accessible.Contains(id) && !(excludeKnown && _known.Contains(id));

        public SparseVector GetProfile(string kind, TasteOptions options)
            => _profiles.GetOrAdd(kind, k => TasteProfile.Build(Model, _snapshot.Interactions, k, options));
    }
}
