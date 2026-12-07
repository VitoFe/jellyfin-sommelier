using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.MlRecommendations.Engine;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MlRecommendations.Library;

/// <summary>
/// Reads a user's watch history, favourites and library access.
/// </summary>
public sealed class UserHistoryReader
{
    private const int MaxMovieHistory = 300;
    private const int MaxEpisodeHistory = 3000;

    private static readonly string _movieKind = BaseItemKind.Movie.ToString();
    private static readonly string _seriesKind = BaseItemKind.Series.ToString();

    private readonly ILibraryManager _libraryManager;
    private readonly IUserDataManager _userDataManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserHistoryReader"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    public UserHistoryReader(ILibraryManager libraryManager, IUserDataManager userDataManager)
    {
        _libraryManager = libraryManager;
        _userDataManager = userDataManager;
    }

    /// <summary>
    /// Reads the movies and series (through their episodes) a user finished since a point in time:
    /// what that user adds to the household signal.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="sinceUtc">The oldest play that counts.</param>
    /// <returns>The ids of the movies and series.</returns>
    public IReadOnlySet<Guid> ReadRecentlyPlayed(User user, DateTime sinceUtc)
    {
        ArgumentNullException.ThrowIfNull(user);

        var minimal = new DtoOptions(false) { EnableImages = false, EnableUserData = false };
        var result = new HashSet<Guid>();
        foreach (var (type, limit) in new[] { (BaseItemKind.Movie, 200), (BaseItemKind.Episode, 1000) })
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [type],
                IsPlayed = true,
                Recursive = true,
                OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
                Limit = limit,
                DtoOptions = minimal,
            });

            foreach (var item in items)
            {
                // Titles marked played by hand have no date; skip them.
                if (_userDataManager.GetUserData(user, item)?.LastPlayedDate is not { } played)
                {
                    continue;
                }

                // Newest first, so the first play that is too old ends the list.
                if (played < sinceUtc)
                {
                    break;
                }

                var id = item is Episode episode ? episode.SeriesId : item.Id;
                if (!id.Equals(Guid.Empty))
                {
                    result.Add(id);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Reads a snapshot of the user's state.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>The snapshot.</returns>
    public UserSnapshot Read(User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        var minimal = new DtoOptions(false) { EnableImages = false, EnableUserData = false };

        // Without ItemIds/ParentId, a user query is scoped to the libraries that user can open,
        // and parental limits apply, so this is the user's candidate pool.
        var accessible = _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsVirtualItem = false,
            Recursive = true,
        }).ToHashSet();

        // Played movies and fully played series. The history lists below are capped, this is not.
        var watched = _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsPlayed = true,
            Recursive = true,
        }).ToHashSet();

        var favorites = _libraryManager.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            IsFavorite = true,
            Recursive = true,
        }).ToHashSet();

        var playedMovies = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Movie],
            IsPlayed = true,
            Recursive = true,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = MaxMovieHistory,
            DtoOptions = minimal,
        });

        var playedEpisodes = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            IsPlayed = true,
            Recursive = true,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = MaxEpisodeHistory,
            DtoOptions = minimal,
        });

        // A series counts as watched as soon as one episode was; it is ranked by its latest episode
        // and its engagement is the number of episodes played.
        var seriesHistory = playedEpisodes
            .OfType<Episode>()
            .Where(e => !e.SeriesId.Equals(Guid.Empty))
            .GroupBy(e => e.SeriesId)
            .Select(g => (SeriesId: g.Key, Episodes: g.Count()))
            .ToList();

        var interactions = new List<Interaction>();
        foreach (var (rank, movie) in playedMovies.Index())
        {
            watched.Add(movie.Id);
            interactions.Add(new Interaction
            {
                ItemId = movie.Id,
                Kind = _movieKind,
                RecencyRank = rank,
                IsFavorite = favorites.Remove(movie.Id),
            });
        }

        foreach (var (rank, series) in seriesHistory.Index())
        {
            watched.Add(series.SeriesId);
            interactions.Add(new Interaction
            {
                ItemId = series.SeriesId,
                Kind = _seriesKind,
                RecencyRank = rank,
                Engagement = series.Episodes,
                IsFavorite = favorites.Remove(series.SeriesId),
            });
        }

        // Favourites the user never played still say something about their taste.
        foreach (var item in favorites)
        {
            var kind = _libraryManager.GetItemById(item)?.GetBaseItemKind().ToString();
            if (kind is not null)
            {
                interactions.Add(new Interaction { ItemId = item, Kind = kind, IsFavorite = true });
            }
        }

        return new UserSnapshot(accessible, watched, interactions);
    }
}
