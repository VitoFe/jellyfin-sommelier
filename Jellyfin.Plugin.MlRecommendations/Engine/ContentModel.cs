using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// A fitted content model: one vector per item plus an inverted index for fast top-k dot-product search.
/// Immutable, so one instance can serve concurrent requests while a new one is trained.
/// </summary>
public sealed class ContentModel
{
    private readonly Guid[] _ids;
    private readonly string[] _kinds;
    private readonly SparseVector[] _vectors;
    private readonly float[] _quality;
    private readonly DateTime?[] _added;
    private readonly Dictionary<Guid, Guid[]> _siblings;
    private readonly float[] _batchDiscount;
    private readonly Dictionary<Guid, int> _rows;
    private readonly string[] _featureTerms;
    private readonly FeatureGroup[] _featureGroups;
    private readonly int[][] _postingRows;
    private readonly float[][] _postingValues;

    internal ContentModel(
        Guid[] ids,
        string[] kinds,
        SparseVector[] vectors,
        float[] quality,
        DateTime?[] added,
        Dictionary<Guid, Guid[]> siblings,
        string[] featureTerms,
        FeatureGroup[] featureGroups,
        DateTime trainedAtUtc)
    {
        _ids = ids;
        _kinds = kinds;
        _vectors = vectors;
        _quality = quality;
        _added = added;
        _siblings = siblings;
        _batchDiscount = BatchDiscounts(kinds, added);
        _featureTerms = featureTerms;
        _featureGroups = featureGroups;
        TrainedAtUtc = trainedAtUtc;

        _rows = new Dictionary<Guid, int>(ids.Length);
        for (var row = 0; row < ids.Length; row++)
        {
            _rows[ids[row]] = row;
        }

        // Inverted index: for each feature, the items that have it and with what weight.
        var counts = new int[featureTerms.Length];
        foreach (var vector in vectors)
        {
            foreach (var feature in vector.Indices)
            {
                counts[feature]++;
            }
        }

        _postingRows = new int[featureTerms.Length][];
        _postingValues = new float[featureTerms.Length][];
        for (var feature = 0; feature < featureTerms.Length; feature++)
        {
            _postingRows[feature] = new int[counts[feature]];
            _postingValues[feature] = new float[counts[feature]];
        }

        var fill = new int[featureTerms.Length];
        for (var row = 0; row < vectors.Length; row++)
        {
            var indices = vectors[row].Indices;
            var values = vectors[row].Values;
            for (var i = 0; i < indices.Length; i++)
            {
                var feature = indices[i];
                var slot = fill[feature]++;
                _postingRows[feature][slot] = row;
                _postingValues[feature][slot] = values[i];
            }
        }
    }

    /// <summary>Gets when the model was trained.</summary>
    public DateTime TrainedAtUtc { get; }

    /// <summary>Gets the number of items in the model.</summary>
    public int DocumentCount => _ids.Length;

    /// <summary>Gets the number of features kept after pruning.</summary>
    public int FeatureCount => _featureTerms.Length;

    /// <summary>Gets the number of items in a collection with at least one other item.</summary>
    public int ItemsInCollections => _siblings.Count;

    /// <summary>
    /// Counts the items per kind.
    /// </summary>
    /// <returns>The number of items for each kind.</returns>
    public IReadOnlyDictionary<string, int> CountByKind()
        => _kinds.GroupBy(k => k, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>
    /// Counts the features per group.
    /// </summary>
    /// <returns>The number of features for each group.</returns>
    public IReadOnlyDictionary<FeatureGroup, int> CountByFeatureGroup()
        => _featureGroups.GroupBy(g => g).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>
    /// Gets the vector of an item.
    /// </summary>
    /// <param name="id">The item id.</param>
    /// <param name="vector">The vector (length at most 1), possibly empty when the item shares no feature with any other.</param>
    /// <returns><see langword="true"/> if the item is in the model.</returns>
    public bool TryGetVector(Guid id, [NotNullWhen(true)] out SparseVector? vector)
    {
        if (_rows.TryGetValue(id, out var row))
        {
            vector = _vectors[row];
            return true;
        }

        vector = null;
        return false;
    }

    /// <summary>
    /// Gets the other items in the collections (box sets) an item is in: the rest of its saga.
    /// </summary>
    /// <param name="id">The item id.</param>
    /// <returns>The other members, or an empty list.</returns>
    public IReadOnlyList<Guid> GetSiblings(Guid id)
        => _siblings.TryGetValue(id, out var siblings) ? siblings : [];

    /// <summary>
    /// Builds a unit vector from weighted items (a taste profile, a Rocchio centroid). Unknown ids are skipped.
    /// </summary>
    /// <param name="items">The items and their weights.</param>
    /// <returns>The normalised weighted sum, or the empty vector.</returns>
    public SparseVector Centroid(IEnumerable<(Guid ItemId, float Weight)> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        return SparseVector.WeightedSum(items
                .Where(i => i.Weight != 0f && _rows.ContainsKey(i.ItemId))
                .Select(i => (_vectors[_rows[i.ItemId]], i.Weight)))
            .Normalize();
    }

    /// <summary>
    /// Finds the items whose vectors are closest to <paramref name="query"/>.
    /// </summary>
    /// <param name="query">The query vector; only its direction affects the order.</param>
    /// <param name="options">Filters and limits.</param>
    /// <returns>
    /// Up to <see cref="RankingOptions.Limit"/> items, best first. Only items sharing at least one feature with
    /// the query, or with a positive <see cref="RankingOptions.Bonus"/>, are returned.
    /// </returns>
    public IReadOnlyList<ScoredItem> Rank(SparseVector query, RankingOptions options)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);

        if (query.IsEmpty || options.Limit <= 0 || _ids.Length == 0)
        {
            return [];
        }

        var n = _ids.Length;
        var scores = ArrayPool<float>.Shared.Rent(n);
        try
        {
            Array.Clear(scores, 0, n);
            var indices = query.Indices;
            var values = query.Values;
            for (var i = 0; i < indices.Length; i++)
            {
                var feature = indices[i];
                if (feature >= _postingRows.Length)
                {
                    continue;
                }

                var weight = values[i];
                var rows = _postingRows[feature];
                var postingValues = _postingValues[feature];
                for (var p = 0; p < rows.Length; p++)
                {
                    scores[rows[p]] += weight * postingValues[p];
                }
            }

            return SelectTop(options, row => scores[row] > 0f ? scores[row] : null);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(scores);
        }
    }

    /// <summary>
    /// Ranks items by community rating alone. Used when there is nothing to personalise on yet.
    /// </summary>
    /// <param name="options">Filters and limits. <see cref="RankingOptions.QualityWeight"/> is ignored.</param>
    /// <returns>Up to <see cref="RankingOptions.Limit"/> items, best rated first.</returns>
    public IReadOnlyList<ScoredItem> RankByQuality(RankingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Limit <= 0)
        {
            return [];
        }

        return SelectTop(options with { QualityWeight = 0f }, row => _quality[row]);
    }

    /// <summary>
    /// Explains a score: the shared features that contributed most to the cosine between the query and an item.
    /// </summary>
    /// <param name="query">The query vector.</param>
    /// <param name="itemId">The candidate item.</param>
    /// <param name="top">How many features to return.</param>
    /// <returns>The top contributions, largest first; empty when the item is unknown.</returns>
    public IReadOnlyList<FeatureContribution> Explain(SparseVector query, Guid itemId, int top)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (!_rows.TryGetValue(itemId, out var row))
        {
            return [];
        }

        var item = _vectors[row];
        var contributions = new List<FeatureContribution>();
        int i = 0, j = 0;
        var qi = query.Indices;
        var qv = query.Values;
        var ci = item.Indices;
        var cv = item.Values;
        while (i < qi.Length && j < ci.Length)
        {
            if (qi[i] == ci[j])
            {
                var feature = qi[i];
                if (feature < _featureTerms.Length)
                {
                    contributions.Add(new FeatureContribution(_featureGroups[feature], _featureTerms[feature], qv[i] * cv[j]));
                }

                i++;
                j++;
            }
            else if (qi[i] < ci[j])
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return contributions
            .OrderByDescending(c => c.Contribution)
            .Take(Math.Max(0, top))
            .ToList();
    }

    private List<ScoredItem> SelectTop(RankingOptions options, Func<int, float?> baseScore)
    {
        // Min-heap of the best `Limit` rows seen so far.
        var heap = new PriorityQueue<int, (float Score, int Row)>(Math.Min(options.Limit, _ids.Length) + 1, TopComparer.Instance);
        var boostNewArrivals = options.NewArrivalBoost > 0f && options.NowUtc is not null;
        var fadeDays = Math.Max(1f, options.NewArrivalDays);
        for (var row = 0; row < _ids.Length; row++)
        {
            var matched = baseScore(row);
            if (matched is null && options.Bonus is null)
            {
                continue;
            }

            if (options.Kind is not null && !string.Equals(_kinds[row], options.Kind, StringComparison.Ordinal))
            {
                continue;
            }

            if (options.IsAllowed is not null && !options.IsAllowed(_ids[row]))
            {
                continue;
            }

            var bonus = options.Bonus?.Invoke(_ids[row]) ?? 0f;
            if (matched is null && bonus <= 0f)
            {
                continue;
            }

            var score = (matched ?? 0f) + (options.QualityWeight * (_quality[row] - 0.5f));
            if (boostNewArrivals && _added[row] is { } added && options.NowUtc!.Value >= added)
            {
                var days = (float)(options.NowUtc.Value - added).TotalDays;
                var share = options.ShareBoostWithinBatch ? _batchDiscount[row] : 1f;
                score *= 1f + (options.NewArrivalBoost * share * MathF.Exp(-days / fadeDays));
            }

            score += bonus;
            if (heap.Count < options.Limit)
            {
                heap.Enqueue(row, (score, row));
            }
            else if (heap.TryPeek(out _, out var worst) && TopComparer.Instance.Compare((score, row), worst) > 0)
            {
                heap.DequeueEnqueue(row, (score, row));
            }
        }

        var result = new List<ScoredItem>(heap.Count);
        while (heap.TryDequeue(out var row, out var priority))
        {
            result.Add(new ScoredItem(_ids[row], priority.Score));
        }

        result.Reverse();
        return result;
    }

    // 1/√n for each item, where n counts the items of the same kind added within a day of it (itself included),
    // so the titles of a bulk import (a whole saga, a new library) share one new-arrival boost.
    private static float[] BatchDiscounts(string[] kinds, DateTime?[] added)
    {
        var discounts = new float[added.Length];
        Array.Fill(discounts, 1f);
        var byKind = Enumerable.Range(0, added.Length)
            .Where(row => added[row] is not null)
            .GroupBy(row => kinds[row], StringComparer.Ordinal);
        foreach (var group in byKind)
        {
            var rows = group.OrderBy(row => added[row]!.Value).ToArray();
            var first = 0;
            var last = 0;
            for (var i = 0; i < rows.Length; i++)
            {
                var at = added[rows[i]]!.Value;
                while (added[rows[first]]!.Value <= at.AddDays(-1))
                {
                    first++;
                }

                last = Math.Max(last, i);
                while (last + 1 < rows.Length && added[rows[last + 1]]!.Value < at.AddDays(1))
                {
                    last++;
                }

                discounts[rows[i]] = 1f / MathF.Sqrt(last - first + 1);
            }
        }

        return discounts;
    }

    /// <summary>
    /// Orders by score, then by row so equal scores come out in a stable order. The heap keeps the
    /// smallest element on top, so the worst candidate is the one evicted.
    /// </summary>
    private sealed class TopComparer : IComparer<(float Score, int Row)>
    {
        public static readonly TopComparer Instance = new();

        public int Compare((float Score, int Row) x, (float Score, int Row) y)
        {
            var byScore = x.Score.CompareTo(y.Score);
            return byScore != 0 ? byScore : y.Row.CompareTo(x.Row);
        }
    }
}
