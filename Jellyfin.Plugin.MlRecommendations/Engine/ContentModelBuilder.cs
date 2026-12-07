using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.MlRecommendations.Engine;

/// <summary>
/// Fits a <see cref="ContentModel"/>: a TF-IDF vector per item where every feature group is
/// normalised separately and scaled by the square root of its share of the total weight. The dot
/// product of two such vectors is the weighted average of their per-group cosine similarities, with
/// groups an item has no metadata for counting as zero. Vectors have length 1 only for items that
/// have every group.
/// </summary>
public sealed class ContentModelBuilder
{
    private readonly FeatureWeights _weights;
    private readonly ContentModelOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="ContentModelBuilder"/> class.
    /// </summary>
    /// <param name="weights">The feature group weights.</param>
    /// <param name="options">The model options.</param>
    public ContentModelBuilder(FeatureWeights weights, ContentModelOptions options)
    {
        ArgumentNullException.ThrowIfNull(weights);
        ArgumentNullException.ThrowIfNull(options);

        _weights = weights;
        _options = options;
    }

    /// <summary>
    /// Fits the model on a set of items.
    /// </summary>
    /// <param name="documents">The items. Repeated ids after the first are ignored.</param>
    /// <param name="trainedAtUtc">The time stamp stored in the model.</param>
    /// <returns>The fitted model.</returns>
    public ContentModel Build(IReadOnlyList<ItemDocument> documents, DateTime trainedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(documents);

        var seen = new HashSet<Guid>();
        var docs = documents.Where(d => seen.Add(d.Id)).ToList();
        var n = docs.Count;

        // Pass 1: raw term frequencies per item, and in how many items each feature appears.
        var termsPerDoc = new List<Dictionary<FeatureKey, int>>(n);
        var documentFrequency = new Dictionary<FeatureKey, int>();
        foreach (var doc in docs)
        {
            var terms = ExtractTerms(doc);
            termsPerDoc.Add(terms);
            foreach (var key in terms.Keys)
            {
                documentFrequency[key] = documentFrequency.GetValueOrDefault(key) + 1;
            }
        }

        // Pass 2: vocabulary and inverse document frequency. Sorted so feature ids are stable between runs.
        var minDf = Math.Max(1, _options.MinDocumentFrequency);
        var maxKeywordDf = Math.Max(minDf, (int)Math.Floor(n * _options.MaxKeywordDocumentFrequencyRatio));
        var vocabulary = new Dictionary<FeatureKey, int>();
        var featureTerms = new List<string>();
        var featureGroups = new List<FeatureGroup>();
        var idf = new List<float>();
        foreach (var (key, df) in documentFrequency
            .OrderBy(kvp => kvp.Key.Group)
            .ThenBy(kvp => kvp.Key.Term, StringComparer.Ordinal))
        {
            if (_weights[key.Group] <= 0f
                || df < minDf
                || (key.Group == FeatureGroup.Keyword && df > maxKeywordDf))
            {
                continue;
            }

            vocabulary[key] = featureTerms.Count;
            featureTerms.Add(key.Term);
            featureGroups.Add(key.Group);
            // Coarse groups have a handful of values, and a common one ("Animation" in a family library)
            // still says a lot about a title. Damping their IDF keeps rare genres from drowning it out.
            var exponent = IsCoarse(key.Group) ? _options.CoarseGroupIdfExponent : 1.0;
            idf.Add((float)Math.Pow(Math.Log((1.0 + n) / (1.0 + df)) + 1.0, exponent));
        }

        // Dense embeddings become features of their own, one per dimension, after the sparse vocabulary.
        var embeddings = DenseEmbeddings(docs);
        var embeddingStart = featureTerms.Count;
        if (embeddings is not null)
        {
            for (var dim = 0; dim < embeddings.Dimensions; dim++)
            {
                featureTerms.Add(string.Create(CultureInfo.InvariantCulture, $"dim{dim}"));
                featureGroups.Add(FeatureGroup.Embedding);
                idf.Add(1f);
            }
        }

        // The IDF of each group's rarest feature: the norm a group made of one rare feature has.
        var maxIdf = new Dictionary<FeatureGroup, float>();
        for (var feature = 0; feature < idf.Count; feature++)
        {
            maxIdf[featureGroups[feature]] = Math.Max(maxIdf.GetValueOrDefault(featureGroups[feature]), idf[feature]);
        }

        // Pass 3: per-group TF-IDF, normalised per group and scaled by √weight. Dividing by the total weight
        // of all groups, including those the item has no metadata for, makes the dot product a weighted
        // average of per-group cosines in which missing metadata counts as "no match". With each item
        // normalised to unit length, an item with only a year would look like every film from that decade.
        var totalWeight = Enum.GetValues<FeatureGroup>().Sum(g => _weights[g]);
        var outerScale = totalWeight > 0f ? 1f / MathF.Sqrt(totalWeight) : 0f;
        var vectors = new SparseVector[n];
        var quality = new float[n];
        for (var row = 0; row < n; row++)
        {
            var byGroup = new Dictionary<FeatureGroup, List<KeyValuePair<int, float>>>();
            foreach (var (key, tf) in termsPerDoc[row])
            {
                if (!vocabulary.TryGetValue(key, out var featureId))
                {
                    continue;
                }

                if (!byGroup.TryGetValue(key.Group, out var list))
                {
                    list = [];
                    byGroup[key.Group] = list;
                }

                var termWeight = (float)(1.0 + Math.Log(tf)) * idf[featureId];
                list.Add(new KeyValuePair<int, float>(featureId, termWeight));
            }

            var entries = new List<KeyValuePair<int, float>>();
            foreach (var (group, list) in byGroup)
            {
                // Scaling by √weight makes a group's share of the cosine proportional to its weight,
                // since the cosine sums weight × per-group cosine.
                var norm = (float)Math.Sqrt(list.Sum(e => e.Value * e.Value));
                if (_options.DampedGroups.Contains(group))
                {
                    norm = Math.Max(norm, maxIdf[group]);
                }

                var scale = MathF.Sqrt(_weights[group]) / norm * outerScale;
                entries.AddRange(list.Select(e => new KeyValuePair<int, float>(e.Key, e.Value * scale)));
            }

            if (embeddings?.Rows[row] is { } embedding)
            {
                var scale = MathF.Sqrt(_weights[FeatureGroup.Embedding]) * outerScale;
                for (var dim = 0; dim < embedding.Length; dim++)
                {
                    if (embedding[dim] != 0f)
                    {
                        entries.Add(new KeyValuePair<int, float>(embeddingStart + dim, embedding[dim] * scale));
                    }
                }
            }

            vectors[row] = SparseVector.FromEntries(entries);
            quality[row] = docs[row].CommunityRating is { } rating
                ? Math.Clamp(rating / 10f, 0f, 1f)
                : 0.5f;
        }

        return new ContentModel(
            docs.Select(d => d.Id).ToArray(),
            docs.Select(d => d.Kind).ToArray(),
            vectors,
            quality,
            docs.Select(d => d.DateAdded).ToArray(),
            Siblings(docs),
            featureTerms.ToArray(),
            featureGroups.ToArray(),
            trainedAtUtc);
    }

    private Dictionary<FeatureKey, int> ExtractTerms(ItemDocument doc)
    {
        var terms = new Dictionary<FeatureKey, int>();

        AddCategorical(terms, FeatureGroup.Genre, doc.Genres);
        AddCategorical(terms, FeatureGroup.Tag, doc.Tags);
        AddCategorical(terms, FeatureGroup.Studio, doc.Studios);
        AddCategorical(terms, FeatureGroup.Director, doc.Directors);
        AddCategorical(terms, FeatureGroup.Writer, doc.Writers);
        AddCategorical(terms, FeatureGroup.Actor, doc.Actors.Take(Math.Max(0, _options.MaxActorsPerItem)));
        AddCategorical(terms, FeatureGroup.Country, doc.Countries);

        foreach (var token in TextTokenizer.Tokenize(doc.Overview))
        {
            var key = new FeatureKey(FeatureGroup.Keyword, token);
            terms[key] = terms.GetValueOrDefault(key) + 1;
        }

        if (doc.ProductionYear is > 0 and var year)
        {
            var decade = (year / 10 * 10).ToString(CultureInfo.InvariantCulture) + "s";
            terms[new FeatureKey(FeatureGroup.Era, decade)] = 1;
        }

        if (TextTokenizer.NormalizeTerm(doc.OfficialRating) is { } rating)
        {
            terms[new FeatureKey(FeatureGroup.Rating, rating)] = 1;
        }

        return terms;
    }

    private static bool IsCoarse(FeatureGroup group)
        => group is FeatureGroup.Genre or FeatureGroup.Era or FeatureGroup.Rating;

    private static void AddCategorical(Dictionary<FeatureKey, int> terms, FeatureGroup group, IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            if (TextTokenizer.NormalizeTerm(value) is { } term)
            {
                terms[new FeatureKey(group, term)] = 1;
            }
        }
    }

    // The documents' embeddings, centred on the library's mean and normalised, so unrelated plots score about
    // zero: sentence encoders put most texts in a narrow cone, where any two have a cosine of 0.7 or more.
    // Null when the group is off or no document has one.
    private DenseRows? DenseEmbeddings(IReadOnlyList<ItemDocument> docs)
    {
        if (_weights[FeatureGroup.Embedding] <= 0f)
        {
            return null;
        }

        var dimensions = docs.FirstOrDefault(d => d.Embedding is { Count: > 0 })?.Embedding!.Count ?? 0;
        if (dimensions == 0)
        {
            return null;
        }

        var mean = new double[dimensions];
        var count = 0;
        foreach (var doc in docs)
        {
            if (doc.Embedding is { } e && e.Count == dimensions)
            {
                for (var dim = 0; dim < dimensions; dim++)
                {
                    mean[dim] += e[dim];
                }

                count++;
            }
        }

        var rows = new float[]?[docs.Count];
        for (var row = 0; row < docs.Count; row++)
        {
            if (docs[row].Embedding is not { } e || e.Count != dimensions)
            {
                continue;
            }

            var centred = new float[dimensions];
            double norm = 0;
            for (var dim = 0; dim < dimensions; dim++)
            {
                centred[dim] = (float)(e[dim] - (mean[dim] / count));
                norm += centred[dim] * centred[dim];
            }

            if (norm <= 1e-12)
            {
                continue;
            }

            var inverse = (float)(1.0 / Math.Sqrt(norm));
            for (var dim = 0; dim < dimensions; dim++)
            {
                centred[dim] *= inverse;
            }

            rows[row] = centred;
        }

        return new DenseRows(dimensions, rows);
    }

    // For each item in a collection, the other items of every collection it is in.
    private static Dictionary<Guid, Guid[]> Siblings(IReadOnlyList<ItemDocument> docs)
    {
        var members = new Dictionary<Guid, List<Guid>>();
        foreach (var doc in docs)
        {
            foreach (var collection in doc.Collections.Distinct())
            {
                if (!members.TryGetValue(collection, out var list))
                {
                    members[collection] = list = [];
                }

                list.Add(doc.Id);
            }
        }

        var siblings = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var list in members.Values.Where(l => l.Count > 1))
        {
            foreach (var id in list)
            {
                if (!siblings.TryGetValue(id, out var set))
                {
                    siblings[id] = set = [];
                }

                set.UnionWith(list.Where(other => other != id));
            }
        }

        return siblings.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
    }

    private readonly record struct FeatureKey(FeatureGroup Group, string Term);

    private sealed record DenseRows(int Dimensions, float[]?[] Rows);
}
