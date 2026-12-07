using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.MlRecommendations.Engine;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.MlRecommendations.Library;

/// <summary>
/// Reads movie and series metadata from the library into <see cref="ItemDocument"/>s.
/// </summary>
public sealed class LibraryDocumentReader
{
    private const int PeopleBatchSize = 500;

    private static readonly string[] _directorTypes = [nameof(PersonKind.Director)];
    private static readonly string[] _writerTypes = [nameof(PersonKind.Writer)];
    private static readonly string[] _actorTypes = [nameof(PersonKind.Actor), nameof(PersonKind.GuestStar)];

    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryDocumentReader"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    public LibraryDocumentReader(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Reads every movie and series in the server, across all libraries and users.
    /// Per-user access is applied later, when recommendations are served.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>One document per item; alternate versions of a movie are left out.</returns>
    public IReadOnlyList<ItemDocument> ReadAll(CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                IsVirtualItem = false,
                Recursive = true,
                DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
            })
            .Where(item => item is not Video { PrimaryVersionId: not null })
            .ToList();

        cancellationToken.ThrowIfCancellationRequested();

        var ids = items.Select(i => i.Id).ToArray();
        var directors = GetPeople(ids, _directorTypes, cancellationToken);
        var writers = GetPeople(ids, _writerTypes, cancellationToken);
        var actors = GetPeople(ids, _actorTypes, cancellationToken);
        var collections = GetCollections(cancellationToken);

        return items
            .Select(item => new ItemDocument(item.Id, item.GetBaseItemKind().ToString())
            {
                Genres = item.Genres ?? [],
                Tags = item.Tags ?? [],
                Studios = item.Studios ?? [],
                Directors = directors.GetValueOrDefault(item.Id) ?? [],
                Writers = writers.GetValueOrDefault(item.Id) ?? [],
                Actors = actors.GetValueOrDefault(item.Id) ?? [],
                Collections = collections.GetValueOrDefault(item.Id) ?? [],
                Overview = item.Overview,
                DateAdded = item.DateCreated,
                ProductionYear = item.ProductionYear,
                OfficialRating = item.OfficialRating,
                CommunityRating = item.CommunityRating,
            })
            .ToList();
    }

    // The collections (box sets) each item is in.
    private Dictionary<Guid, List<Guid>> GetCollections(CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, List<Guid>>();
        var boxSets = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.BoxSet],
            Recursive = true,
            DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
        });

        foreach (var boxSet in boxSets.OfType<Folder>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in boxSet.GetLinkedChildren())
            {
                if (!result.TryGetValue(child.Id, out var list))
                {
                    result[child.Id] = list = [];
                }

                list.Add(boxSet.Id);
            }
        }

        return result;
    }

    private Dictionary<Guid, IReadOnlyList<string>> GetPeople(Guid[] itemIds, string[] personTypes, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var batch in itemIds.Chunk(PeopleBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Names come back in billing order, so MaxActorsPerItem keeps the leads.
            foreach (var (itemId, names) in _libraryManager.GetPeopleNamesByItems(batch, personTypes))
            {
                result[itemId] = names;
            }
        }

        return result;
    }
}
