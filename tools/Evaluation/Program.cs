// Offline evaluation of the recommendation engine on a dump made by tools/dump_library.py.
//
//   dotnet run --project tools/Evaluation -c Release -- path/to/library.json [--user NAME] [--probe TITLE]... [--gap HOURS]
//       [--keep-bulk] [--embeddings FILE] [--tune] [--lsa] [--features] [--holdout] [--llm-export DIR]
//
// Proxies, since there are no ratings to score against:
//   Similar items:  for every title in a collection (Harry Potter, Ghibli, ...), how many of its
//                   collection siblings make its top 10 (recall@10). Siblings are not a model feature.
//                   Plus the share of top-10 matches that rest only on features more than 3% of the
//                   library shares (common-only, per kind): "Netflix + TV-MA + 2010s" matches.
//   Personalised:   time-aware next-title prediction. For every title a user watched (except their first
//                   five), rebuild the taste profile from what they had watched before it, rank the titles
//                   that were in the library at that moment and not yet watched, and count a hit when the
//                   title they actually watched next is in the top 20. Micro = over all targets, macro = mean
//                   of per-user rates. "+w/-l" counts targets this config hits and the reference misses, and
//                   the reverse: a difference of a few is noise. "sim" is the mean cosine between the 20
//                   picks (lower = more varied). Titles logged in a "mark as played" burst (three or more less
//                   than two minutes apart) stay in the history but are not targets: their order is alphabetical.
//   --holdout:      a taste test on those bulk-marked titles instead: hide each in turn, find it from the rest.
using System.Text.Json;
using Jellyfin.Plugin.MlRecommendations.Engine;

var path = args.Length > 0 ? args[0] : throw new ArgumentException("Usage: Evaluation <library.json>");
var dump = JsonSerializer.Deserialize<Dump>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

// Collections get made-up ids: only membership matters.
var collectionsOf = dump.Collections
    .SelectMany((c, index) => c.Items.Select(id => (Item: Guid.Parse(id), Collection: new Guid(index + 1, 0, 0, new byte[8]))))
    .GroupBy(x => x.Item)
    .ToDictionary(g => g.Key, g => g.Select(x => x.Collection).ToList());
// --embeddings FILE: a dense vector per title, as {"embeddings": {id: [..]}}, from tools/embed_overviews.py (text
// embeddings) or tools/movielens_vectors.py (MovieLens collaborative vectors).
var embeddingsIndex = Array.IndexOf(args, "--embeddings");
var embeddingsOf = embeddingsIndex > 0 && embeddingsIndex + 1 < args.Length
    ? JsonSerializer.Deserialize<EmbeddingFile>(File.ReadAllText(args[embeddingsIndex + 1]), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!
        .Embeddings.ToDictionary(kv => Guid.Parse(kv.Key), kv => kv.Value)
    : null;
var docs = dump.Items.Select(i => new ItemDocument(Guid.Parse(i.Id), i.Kind)
{
    Collections = collectionsOf.GetValueOrDefault(Guid.Parse(i.Id)) ?? [],
    Embedding = embeddingsOf?.GetValueOrDefault(Guid.Parse(i.Id)),
    Genres = i.Genres,
    Tags = i.Tags,
    Studios = i.Studios,
    Directors = i.Directors,
    Writers = i.Writers,
    Actors = i.Actors,
    Countries = i.Countries ?? [],
    Overview = i.Overview,
    DateAdded = i.DateCreated,
    ProductionYear = i.Year,
    OfficialRating = i.OfficialRating,
    CommunityRating = i.CommunityRating,
}).ToList();
var kindOf = docs.ToDictionary(d => d.Id, d => d.Kind);
var nameOf = dump.Items.ToDictionary(i => Guid.Parse(i.Id), i => i.Name);
var addedOn = dump.Items.ToDictionary(i => Guid.Parse(i.Id), i => i.DateCreated ?? DateTime.MinValue);
var episodeTotal = dump.Items.ToDictionary(i => Guid.Parse(i.Id), i => i.EpisodeCount ?? 0);
var quality = docs.ToDictionary(d => d.Id, d => d.CommunityRating is { } r ? Math.Clamp(r / 10f, 0f, 1f) : 0.5f);
var users = dump.Histories.Select(kv => UserData.From(kv.Key, kv.Value, kindOf)).ToList();
Console.WriteLine($"{docs.Count} items, {dump.Collections.Count} collections, {users.Count} users");

// --gap HOURS (default 12): other users' plays count only when they are more than this much older than the target.
// People who watch together on separate accounts log the same play minutes apart, and the plugin could not have
// known about the other account's play beforehand.
var gapIndex = Array.IndexOf(args, "--gap");
var togetherGap = TimeSpan.FromHours(gapIndex > 0 && gapIndex + 1 < args.Length ? double.Parse(args[gapIndex + 1], System.Globalization.CultureInfo.InvariantCulture) : 12);

var df = DocumentFrequencies();
var commonDf = docs.Count * 0.03;

// Targets: every watched title with at least five earlier plays of its kind, except titles logged in a
// "mark as played" burst (--keep-bulk counts them too).
const int MinPast = 5;
const int K = 20;
var keepBulk = args.Contains("--keep-bulk");
var targets = new List<Target>();
foreach (var user in users)
{
    foreach (var (kind, list) in new[] { ("Movie", user.Movies), ("Series", user.Series) })
    {
        for (var index = 0; index < list.Count - MinPast; index++)
        {
            if (keepBulk || !list[index].Bulk)
            {
                targets.Add(new Target(user, kind, index));
            }
        }
    }
}

foreach (var user in users)
{
    int Count(string kind, bool bulk) => targets.Count(t => t.User == user && t.Kind == kind && t.Item.Bulk == bulk);
    Console.WriteLine($"  {user.Name,-12} movies {user.Movies.Count,4} ({user.Movies.Count(w => w.Bulk)} bulk-marked), series {user.Series.Count,4} ({user.Series.Count(w => w.Bulk)} bulk-marked)" +
        $" -> targets M {Count("Movie", false) + Count("Movie", true)}, S {Count("Series", false) + Count("Series", true)}");
}

var unavailable = targets.Count(t => addedOn[t.Item.Id] > t.Item.Date);
Console.WriteLine($"{targets.Count(t => t.Kind == "Movie")} movie / {targets.Count(t => t.Kind == "Series")} series targets " +
    $"({unavailable} dated before the title was added, kept as candidates)");
Console.WriteLine();

var models = new Dictionary<(FeatureWeights, ContentModelOptions), ContentModel>();
ContentModel ModelFor(Config c)
{
    if (!models.TryGetValue((c.Weights, c.ModelOptions), out var m))
    {
        m = new ContentModelBuilder(c.Weights, c.ModelOptions).Build(docs, DateTime.UtcNow);
        models[(c.Weights, c.ModelOptions)] = m;
    }

    return m;
}

var all = Configs.All.ToList();
if (embeddingsOf is not null)
{
    Console.WriteLine($"{embeddingsOf.Count} titles with an embedding of {embeddingsOf.Values.First().Length} dimensions");
    all = [all[0], all[1], .. Configs.Embeddings(all[1])];
}
if (args.Contains("--lsa"))
{
    Lsa(ModelFor(all[1]));
    return;
}

if (args.Contains("--tune"))
{
    Tune(all[1]);
    return;
}

// --llm-export DIR: a fixed sample of movie targets (up to 8 per user) as re-ranking tasks over the top 100, in batches that hold at
// most one case per user (batchN.txt), so no case's history gives away another's answer; key.json holds the answers, to score an
// LLM that re-orders the candidates against the plugin's own top 20.
var llmIndex = Array.IndexOf(args, "--llm-export");
if (llmIndex > 0 && llmIndex + 1 < args.Length)
{
    LlmExport(all[1], args[llmIndex + 1], 8);
    return;
}

if (args.Contains("--holdout"))
{
    Holdout(all);
    return;
}

if (args.Contains("--features"))
{
    Features(all[1]);
    return;
}

var reference = all[0];
var referenceHits = Evaluate(ModelFor(reference), reference).Hits;
var similarCache = new Dictionary<ContentModel, (double, double, double)>();

Console.WriteLine($"{"config",-44} {"franchise",9} {"common M",8} {"common S",8} {"row M",6} {"row S",6} | {"movies",6} {"macro",6} {"vs ref",7} | {"series",6} {"macro",6} {"vs ref",7} | {"sim",4}");
foreach (var config in all)
{
    var model = ModelFor(config);
    if (!similarCache.TryGetValue(model, out var similar))
    {
        similar = (CollectionRecall(model), CommonOnlyShare(model, "Movie"), CommonOnlyShare(model, "Series"));
        similarCache[model] = similar;
    }

    var result = Evaluate(model, config);
    string Cell(string kind)
    {
        var idx = Enumerable.Range(0, targets.Count).Where(i => targets[i].Kind == kind).ToList();
        var micro = idx.Average(i => result.Hits[i] ? 1.0 : 0.0);
        var macro = idx.GroupBy(i => targets[i].User.Name).Where(g => g.Count() >= 10).Average(g => g.Average(i => result.Hits[i] ? 1.0 : 0.0));
        var wins = idx.Count(i => result.Hits[i] && !referenceHits[i]);
        var losses = idx.Count(i => !result.Hits[i] && referenceHits[i]);
        return $"{micro,6:P1} {macro,6:P1} {"+" + wins + "/-" + losses,7}";
    }

    var (rowMovies, rowSeries) = RowHits(model, config);
    Console.WriteLine($"{config.Name,-44} {similar.Item1,9:P1} {similar.Item2,8:P1} {similar.Item3,8:P1} {rowMovies,6:P1} {rowSeries,6:P1} | {Cell("Movie")} | {Cell("Series")} | {result.Similarity,4:F2}");

    var userIndex = Array.IndexOf(args, "--user");
    if (userIndex > 0 && userIndex + 1 < args.Length && users.FirstOrDefault(u => u.Name == args[userIndex + 1]) is { } shown)
    {
        foreach (var kind in new[] { "Movie", "Series" })
        {
            var picks = Recommend(model, config, ContextNow(shown, kind), 15);
            Console.WriteLine($"    {kind}: {string.Join("; ", picks.Select(id => nameOf[id]))}");
        }
    }

    // --probe TITLE (repeatable): the 8 titles most similar to the first title whose name starts with TITLE.
    foreach (var probe in args.Select((a, i) => (a, i)).Where(x => x.a == "--probe" && x.i + 1 < args.Length).Select(x => args[x.i + 1]))
    {
        foreach (var id in nameOf.Where(kvp => kvp.Value.StartsWith(probe, StringComparison.OrdinalIgnoreCase)).Select(kvp => kvp.Key).Take(1))
        {
            model.TryGetVector(id, out var v);
            var top = model.Rank(v!, new RankingOptions { Limit = 8, Kind = kindOf[id], IsAllowed = c => c != id });
            Console.WriteLine($"    {nameOf[id]}: {string.Join("; ", top.Select(t => nameOf[t.Id]))}");
        }
    }
}

// Burst handling only changes targets with a bulk-marked burst among their 40 latest plays, so the configs that set
// Bursts are compared with the current defaults on those targets alone.
var affected = Enumerable.Range(0, targets.Count).Where(i => ContextAt(targets[i]).Past.Take(40).Any(w => w.Bulk)).ToList();
if (affected.Count > 0 && !keepBulk)
{
    var currentHits = Evaluate(ModelFor(all[1]), all[1], affected).Hits;
    Console.WriteLine();
    Console.WriteLine($"{affected.Count} targets with a bulk-marked burst among the 40 latest plays ({string.Join(", ", affected.GroupBy(i => targets[i].User.Name).Select(g => $"{g.Count()} {g.Key}"))}):");
    foreach (var config in all.Where(c => c == all[1] || c.Bursts != ""))
    {
        var hits = Evaluate(ModelFor(config), config, affected).Hits;
        Console.WriteLine($"  {config.Name,-44} M {affected.Count(i => targets[i].Kind == "Movie" && hits[i])}/{affected.Count(i => targets[i].Kind == "Movie")}, " +
            $"S {affected.Count(i => targets[i].Kind == "Series" && hits[i])}/{affected.Count(i => targets[i].Kind == "Series")}, " +
            $"+{affected.Count(i => hits[i] && !currentHits[i])}/-{affected.Count(i => !hits[i] && currentHits[i])} vs current");
    }
}

Console.WriteLine();
foreach (var kind in new[] { "Movie", "Series" })
{
    var idx = Enumerable.Range(0, targets.Count).Where(i => targets[i].Kind == kind).ToList();
    double random = 0, rated = 0, fresh = 0, household = 0;
    foreach (var i in idx)
    {
        var ctx = ContextAt(targets[i]);
        var candidates = docs.Where(d => d.Kind == kind && ctx.IsCandidate(d.Id)).Select(d => d.Id).ToList();
        random += Math.Min(1.0, (double)K / Math.Max(1, candidates.Count));
        rated += candidates.OrderByDescending(id => quality[id]).Take(K).Contains(ctx.TargetId) ? 1 : 0;
        fresh += candidates.OrderByDescending(id => addedOn[id]).Take(K).Contains(ctx.TargetId) ? 1 : 0;
        var counts = HouseholdCounts(ctx);
        household += candidates.OrderByDescending(id => counts.GetValueOrDefault(id)).ThenByDescending(id => quality[id]).Take(K).Contains(ctx.TargetId) ? 1 : 0;
    }

    Console.WriteLine($"{kind} baselines: random {random / idx.Count:P1}, by rating {rated / idx.Count:P1}, " +
        $"newest first {fresh / idx.Count:P1}, what the rest of the household watched {household / idx.Count:P1}");
}

// ---------------------------------------------------------------------------------------------------

(bool[] Hits, double Similarity) Evaluate(ContentModel model, Config config, IReadOnlyList<int>? subset = null)
{
    var hits = new bool[targets.Count];
    double similarity = 0;
    var lists = 0;
    foreach (var i in subset ?? Enumerable.Range(0, targets.Count).ToList())
    {
        var ctx = ContextAt(targets[i]);
        var picks = Recommend(model, config, ctx, K);
        hits[i] = picks.Contains(ctx.TargetId);
        if (picks.Count > 1)
        {
            similarity += MeanPairwiseCosine(model, picks);
            lists++;
        }
    }

    return (hits, similarity / Math.Max(1, lists));
}

// "Because you watched A" rows: when a user watched B right after A, is B in A's row (top 20)?
// Ranked as the plugin ranks similar items: the titles closest to A, reordered by the viewer's taste.
(double Movies, double Series) RowHits(ContentModel model, Config config)
{
    double movieHits = 0, seriesHits = 0;
    int movies = 0, series = 0;
    foreach (var target in targets)
    {
        var list = target.Kind == "Movie" ? target.User.Movies : target.User.Series;
        var previous = list[target.Index + 1];
        if ((previous.Bulk && !keepBulk) || !model.TryGetVector(previous.Id, out var source) || source.IsEmpty)
        {
            continue;
        }

        var ctx = ContextAt(target);
        var interactions = Interactions(ctx.Past, ctx.User, config.Bursts).Concat(Interactions(ctx.Other, ctx.User, config.Bursts)).ToList();
        var profile = TasteProfile.Build(model, interactions, ctx.Kind, config.Taste);
        var options = new RankingOptions
        {
            Limit = K,
            Kind = ctx.Kind,
            QualityWeight = config.QualityWeight,
            IsAllowed = ctx.IsCandidate,
            NowUtc = config.RowNewArrivals ? ctx.Time : null,
            NewArrivalBoost = config.NewArrivalBoost,
            ShareBoostWithinBatch = config.ShareBoost,
            NewArrivalDays = config.NewArrivalDays,
            Bonus = RankingOptions.Sum(
                config.RowHousehold ? Household.Bonus(HouseholdCounts(ctx), config.Household) : null,
                config.RowCollection ? Franchise.Bonus(Franchise.RecentSiblings(model, interactions), config.Collection) : null),
        };
        var hit = TasteProfile.RankSimilar(model, source, profile, config.Personalization, options, config.RowPool).Any(r => r.Id == ctx.TargetId) ? 1 : 0;
        if (target.Kind == "Movie")
        {
            movieHits += hit;
            movies++;
        }
        else
        {
            seriesHits += hit;
            series++;
        }
    }

    return (movieHits / Math.Max(1, movies), seriesHits / Math.Max(1, series));
}

// Latent semantic analysis: the top eigenvectors of the item Gram matrix give each title a dense vector
// in which titles whose features co-occur (an actor who keeps working with a director) end up close even
// when they share no feature. Blended with the sparse cosine and scored on franchise recall and rows.
void Lsa(ContentModel model)
{
    var n = docs.Count;
    var ids = docs.Select(d => d.Id).ToArray();
    var vectors = ids.Select(id => model.TryGetVector(id, out var v) ? v : SparseVector.Empty).ToArray();
    var gram = new double[n, n];
    for (var i = 0; i < n; i++)
    {
        for (var j = i; j < n; j++)
        {
            gram[i, j] = gram[j, i] = vectors[i].Dot(vectors[j]);
        }
    }

    foreach (var k in new[] { 50, 150 })
    {
        // Subspace iteration for the top-k eigenpairs.
        var rng = new Random(1);
        var q = new double[n, k];
        for (var i = 0; i < n; i++)
        {
            for (var c = 0; c < k; c++)
            {
                q[i, c] = rng.NextDouble() - 0.5;
            }
        }

        var lambda = new double[k];
        for (var iteration = 0; iteration < 60; iteration++)
        {
            var y = new double[n, k];
            Parallel.For(0, n, i =>
            {
                for (var j = 0; j < n; j++)
                {
                    var g = gram[i, j];
                    if (g == 0)
                    {
                        continue;
                    }

                    for (var c = 0; c < k; c++)
                    {
                        y[i, c] += g * q[j, c];
                    }
                }
            });

            // Modified Gram-Schmidt; the column norms before normalising converge to the eigenvalues.
            for (var c = 0; c < k; c++)
            {
                for (var prev = 0; prev < c; prev++)
                {
                    double dot = 0;
                    for (var i = 0; i < n; i++)
                    {
                        dot += y[i, c] * y[i, prev];
                    }

                    for (var i = 0; i < n; i++)
                    {
                        y[i, c] -= dot * y[i, prev];
                    }
                }

                double norm = 0;
                for (var i = 0; i < n; i++)
                {
                    norm += y[i, c] * y[i, c];
                }

                norm = Math.Sqrt(norm);
                lambda[c] = norm;
                for (var i = 0; i < n; i++)
                {
                    y[i, c] /= Math.Max(norm, 1e-12);
                }
            }

            q = y;
        }

        // Latent vectors z_i = U_i * sqrt(lambda), unit length.
        var z = new double[n][];
        for (var i = 0; i < n; i++)
        {
            z[i] = new double[k];
            double norm = 0;
            for (var c = 0; c < k; c++)
            {
                z[i][c] = q[i, c] * Math.Sqrt(lambda[c]);
                norm += z[i][c] * z[i][c];
            }

            norm = Math.Sqrt(norm);
            for (var c = 0; c < k; c++)
            {
                z[i][c] /= Math.Max(norm, 1e-12);
            }
        }

        var row = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        foreach (var beta in new[] { 0.0, 0.2, 0.4, 0.7 })
        {
            List<Guid> Similar(Guid source, Func<Guid, bool> allowed, string kind)
            {
                var a = row[source];
                var norm = vectors[a].Norm();
                return Enumerable.Range(0, n)
                    .Where(j => j != a && docs[j].Kind == kind && allowed(ids[j]))
                    .Select(j =>
                    {
                        var sparse = norm > 0 ? vectors[a].Dot(vectors[j]) / norm : 0;
                        var latent = z[a].Zip(z[j]).Sum(p => p.First * p.Second);
                        return (Id: ids[j], Score: ((1 - beta) * sparse) + (beta * latent));
                    })
                    .OrderByDescending(x => x.Score)
                    .Take(K)
                    .Select(x => x.Id)
                    .ToList();
            }

            // Franchise recall@10.
            double recallSum = 0;
            var sources = 0;
            foreach (var collection in dump.Collections)
            {
                var members = collection.Items.Select(Guid.Parse).Where(kindOf.ContainsKey).ToList();
                foreach (var member in members)
                {
                    var siblings = members.Where(m => m != member && kindOf[m] == kindOf[member]).ToHashSet();
                    if (siblings.Count == 0 || vectors[row[member]].IsEmpty)
                    {
                        continue;
                    }

                    var top = Similar(member, _ => true, kindOf[member]).Take(10);
                    recallSum += (double)top.Count(siblings.Contains) / Math.Min(10, siblings.Count);
                    sources++;
                }
            }

            // Rows: next title in the previous title's top 20 (plain similarity, no taste or boosts).
            double movieHits = 0, seriesHits = 0;
            int movies = 0, series = 0;
            foreach (var target in targets)
            {
                var previous = (target.Kind == "Movie" ? target.User.Movies : target.User.Series)[target.Index + 1];
                if (vectors[row[previous.Id]].IsEmpty)
                {
                    continue;
                }

                var ctx = ContextAt(target);
                var hit = Similar(previous.Id, ctx.IsCandidate, ctx.Kind).Contains(ctx.TargetId) ? 1 : 0;
                if (target.Kind == "Movie")
                {
                    movieHits += hit;
                    movies++;
                }
                else
                {
                    seriesHits += hit;
                    series++;
                }
            }

            Console.WriteLine($"LSA k={k}, blend {beta:0.0}: franchise {recallSum / sources:P1}, row M {movieHits / movies:P1}, row S {seriesHits / series:P1}");
        }
    }
}

// --holdout: a taste test on titles marked as played in bulk, whose order says nothing. Each one in turn is hidden; the rest of
// the user's history up to the end of that burst (the burst sharing one recency step) has to find it among the titles in the
// library by then. The ranking has no new-arrival boost or household bonus, so this measures how well the content model
// matches a long history.
void Holdout(List<Config> configs)
{
    var cases = new List<(UserData User, Watch Hidden, List<Watch> Movies, List<Watch> Series, DateTime End)>();
    foreach (var user in users)
    {
        var movies = user.Movies;
        for (var i = 0; i < movies.Count; i++)
        {
            if (!movies[i].Bulk)
            {
                continue;
            }

            // Walk to the newest title of i's burst (bulk-marked titles each less than BurstGap from the next); the
            // burst ends at its date.
            var first = i;
            while (first > 0 && movies[first - 1].Bulk && movies[first - 1].Date - movies[first].Date < UserData.BurstGap)
            {
                first--;
            }

            var end = movies[first].Date;
            cases.Add((user, movies[i], movies.Where(w => w.Date <= end && w != movies[i]).ToList(), user.Series.Where(w => w.Date <= end).ToList(), end));
        }
    }

    if (cases.Count == 0)
    {
        Console.WriteLine("no bulk-marked movies");
        return;
    }

    Console.WriteLine($"hold-out over {cases.Count} bulk-marked movies ({string.Join(", ", cases.GroupBy(c => c.User.Name).Select(g => $"{g.Key} {g.Count()}"))}), hit@{K}:");
    foreach (var config in configs)
    {
        var model = ModelFor(config);
        var hits = cases.Select(c =>
        {
            var watched = c.Movies.Select(w => w.Id).ToHashSet();
            var interactions = Interactions(c.Movies, c.User, "share").Concat(Interactions(c.Series, c.User, "share")).ToList();
            var profile = TasteProfile.Build(model, interactions, "Movie", config.Taste);
            var options = new RankingOptions
            {
                Limit = K,
                Kind = "Movie",
                QualityWeight = config.QualityWeight,
                IsAllowed = id => id == c.Hidden.Id || (c.User.Accessible.Contains(id) && !watched.Contains(id) && addedOn[id] <= c.End),
                Bonus = config.Collection > 0f ? Franchise.Bonus(Franchise.RecentSiblings(model, interactions), config.Collection) : null,
            };
            return model.Rank(profile, options).Any(r => r.Id == c.Hidden.Id);
        }).ToList();
        Console.WriteLine($"  {config.Name,-44} {hits.Count(h => h),4} / {cases.Count} ({(double)hits.Count(h => h) / cases.Count:P1})  " +
            string.Join(", ", cases.Select((c, i) => (c, i)).GroupBy(x => x.c.User.Name).Select(g => $"{g.Key} {g.Count(x => hits[x.i])}/{g.Count()}")));
    }
}

// What the plugin would know right before the user watched the target.
Context ContextAt(Target target)
{
    var t = target.Item.Date;
    var list = target.Kind == "Movie" ? target.User.Movies : target.User.Series;
    var other = target.Kind == "Movie" ? target.User.Series : target.User.Movies;
    var past = list.Skip(target.Index + 1).ToList();
    var watched = past.Select(w => w.Id).ToHashSet();
    var targetId = target.Item.Id;
    return new Context(
        target.User,
        target.Kind,
        t,
        targetId,
        past,
        other.Where(w => w.Date < t).ToList(),
        target.User.Partials.Where(p => p.Date < t).ToList(),
        id => target.User.Accessible.Contains(id) && !watched.Contains(id) && (addedOn[id] <= t || id == targetId));
}

// What the plugin knows now, for the --user listing.
Context ContextNow(UserData user, string kind)
{
    var list = kind == "Movie" ? user.Movies : user.Series;
    var other = kind == "Movie" ? user.Series : user.Movies;
    var watched = user.Movies.Concat(user.Series).Select(w => w.Id).Concat(user.Favorites).ToHashSet();
    return new Context(user, kind, DateTime.UtcNow, Guid.Empty, list, other, user.Partials, id => user.Accessible.Contains(id) && !watched.Contains(id));
}

List<Guid> Recommend(ContentModel model, Config config, Context ctx, int limit)
{
    var t = ctx.Time;
    bool Dropped(Watch w) => config.DropAbandonedSeries && w.Kind == "Series" && w.Episodes <= 2
        && episodeTotal[w.Id] >= 6 && w.Date < t.AddDays(-30);

    var interactions = Interactions(ctx.Past.Where(w => !Dropped(w)).ToList(), ctx.User, config.Bursts)
        .Concat(Interactions(ctx.Other.Where(w => !Dropped(w)).ToList(), ctx.User, config.Bursts))
        .ToList();
    var profile = TasteProfile.Build(model, interactions, ctx.Kind, config.Taste);

    if (config.Negative > 0f && !profile.IsEmpty)
    {
        var negatives = ctx.Partials
            .Where(p => p.Kind == ctx.Kind && p.Percent < 60 && p.Date < t.AddDays(-14))
            .Select(p => (p.Id, 1f))
            .Concat(ctx.Past.Concat(ctx.Other)
                .Where(w => w.Kind == ctx.Kind && w.Kind == "Series" && w.Episodes <= 2 && episodeTotal[w.Id] >= 6 && w.Date < t.AddDays(-30))
                .Select(w => (w.Id, 1f)))
            .ToList();
        if (negatives.Count > 0)
        {
            profile = SparseVector.WeightedSum([(profile, 1f), (model.Centroid(negatives), -config.Negative)]).Normalize();
        }
    }

    // The ranking itself is the engine's, as the plugin runs it.
    var options = new RankingOptions
    {
        Limit = config.Diversity > 0f ? limit * 4 : limit,
        Kind = ctx.Kind,
        QualityWeight = config.QualityWeight,
        IsAllowed = ctx.IsCandidate,
        NowUtc = t,
        NewArrivalBoost = config.NewArrivalBoost,
        ShareBoostWithinBatch = config.ShareBoost,
        NewArrivalDays = config.NewArrivalDays,
        Bonus = RankingOptions.Sum(
            config.Household > 0f ? Household.Bonus(HouseholdCounts(ctx), config.Household) : null,
            config.Collection > 0f ? Franchise.Bonus(Franchise.RecentSiblings(model, interactions), config.Collection) : null),
    };
    var ranked = profile.IsEmpty ? model.RankByQuality(options) : model.Rank(profile, options);
    return config.Diversity > 0f
        ? Mmr(model, ranked.Select(r => (r.Id, r.Score)).ToList(), limit, config.Diversity)
        : ranked.Select(r => r.Id).ToList();
}

// A user's plays of one kind, most recent first, as interactions, with the burst handling of Config.Bursts.
IEnumerable<Interaction> Interactions(List<Watch> list, UserData user, string bursts)
{
    var ranks = new int[list.Count];
    for (var i = 0; i < list.Count; i++)
    {
        ranks[i] = bursts switch
        {
            "share" when i > 0 && list[i].Bulk && list[i - 1].Bulk && list[i - 1].Date - list[i].Date < UserData.BurstGap => ranks[i - 1],
            "share" when i > 0 => ranks[i - 1] + 1,
            "behind" => list[i].Bulk ? list.Count(w => !w.Bulk) + list.Take(i).Count(w => w.Bulk) : list.Take(i).Count(w => !w.Bulk),
            _ => i,
        };
    }

    return list.Select((w, i) => Interaction(w, ranks[i], user));
}

Interaction Interaction(Watch w, int rank, UserData user) => new()
{
    ItemId = w.Id,
    Kind = w.Kind,
    RecencyRank = rank,
    Engagement = w.Episodes,
    IsFavorite = user.Favorites.Contains(w.Id),
};

// How many other users watched each candidate in the 60 days before the target, leaving out plays within --gap of it.
Dictionary<Guid, int> HouseholdCounts(Context ctx)
{
    var counts = new Dictionary<Guid, int>();
    foreach (var other in users.Where(u => u != ctx.User))
    {
        foreach (var w in (ctx.Kind == "Movie" ? other.Movies : other.Series).Where(w => w.Date < ctx.Time - togetherGap && w.Date >= ctx.Time.AddDays(-60)))
        {
            if (ctx.IsCandidate(w.Id))
            {
                counts[w.Id] = counts.GetValueOrDefault(w.Id) + 1;
            }
        }
    }

    return counts;
}

// Maximal marginal relevance: trade a little score for picks that are less alike.
List<Guid> Mmr(ContentModel model, List<(Guid Id, float Score)> ranked, int limit, float diversity)
{
    var pool = ranked.Take(limit * 4).ToList();
    if (pool.Count == 0)
    {
        return [];
    }

    var top = Math.Max(1e-6f, pool[0].Score);
    var picked = new List<Guid>();
    var maxSim = pool.ToDictionary(p => p.Id, _ => 0f);
    while (picked.Count < limit && pool.Count > 0)
    {
        var best = pool.MaxBy(p => ((1f - diversity) * p.Score / top) - (diversity * maxSim[p.Id]));
        pool.Remove(best);
        picked.Add(best.Id);
        foreach (var p in pool)
        {
            maxSim[p.Id] = Math.Max(maxSim[p.Id], Cosine(model, p.Id, best.Id));
        }
    }

    return picked;
}

float Cosine(ContentModel model, Guid a, Guid b)
{
    if (!model.TryGetVector(a, out var va) || !model.TryGetVector(b, out var vb) || va.IsEmpty || vb.IsEmpty)
    {
        return 0f;
    }

    return va.Dot(vb) / (va.Norm() * vb.Norm());
}

double MeanPairwiseCosine(ContentModel model, List<Guid> ids)
{
    double sum = 0;
    var pairs = 0;
    for (var i = 0; i < ids.Count; i++)
    {
        for (var j = i + 1; j < ids.Count; j++)
        {
            sum += Cosine(model, ids[i], ids[j]);
            pairs++;
        }
    }

    return sum / Math.Max(1, pairs);
}

// Coordinate search over the feature weights on the older half of the targets, checked on the newer half.
void Tune(Config start)
{
    var cut = targets.Select(t => t.Item.Date).Order().ElementAt(targets.Count / 2);
    var trainIdx = Enumerable.Range(0, targets.Count).Where(i => targets[i].Item.Date < cut).ToList();
    var testIdx = Enumerable.Range(0, targets.Count).Where(i => targets[i].Item.Date >= cut).ToList();
    var groups = Enum.GetValues<FeatureGroup>();
    var weights = groups.ToDictionary(g => g, g => start.Weights[g]);

    double Objective(Dictionary<FeatureGroup, float> w, List<int> idx)
    {
        var config = start with { Weights = new FeatureWeights(w) };
        var model = new ContentModelBuilder(config.Weights, config.ModelOptions).Build(docs, DateTime.UtcNow);
        var hits = Evaluate(model, config, idx).Hits;
        double Rate(string kind) => idx.Where(i => targets[i].Kind == kind).Select(i => hits[i] ? 1.0 : 0.0).DefaultIfEmpty().Average();

        // Equal say for movies and series, plus franchise recall so similar-title quality is not traded away.
        return Rate("Movie") + Rate("Series") + (0.5 * CollectionRecall(model));
    }

    var best = Objective(weights, trainIdx);
    Console.WriteLine($"start: train {best:F3}, test {Objective(weights, testIdx):F3}  ({trainIdx.Count} train / {testIdx.Count} test targets, cut {cut:yyyy-MM-dd})");
    float[] factors = [0f, 0.5f, 0.75f, 1.33f, 2f];
    for (var round = 0; round < 3; round++)
    {
        var improved = false;
        foreach (var g in groups)
        {
            var current = weights[g];
            foreach (var f in factors)
            {
                var candidate = current == 0f ? 0.3f * f : current * f;
                if (candidate == weights[g])
                {
                    continue;
                }

                var trial = new Dictionary<FeatureGroup, float>(weights) { [g] = candidate };
                var score = Objective(trial, trainIdx);
                if (score > best + 0.005)
                {
                    best = score;
                    weights = trial;
                    improved = true;
                }
            }
        }

        Console.WriteLine($"round {round + 1}: train {best:F3}, test {Objective(weights, testIdx):F3}  " +
            string.Join(", ", groups.Select(g => $"{g} {weights[g]:0.##}")));
        if (!improved)
        {
            break;
        }
    }
}

Dictionary<(FeatureGroup, string), int> DocumentFrequencies()
{
    // Document frequency of every feature, keyed like Explain's output, for the "common-only" metric.
    var result = new Dictionary<(FeatureGroup, string), int>();
    foreach (var doc in docs)
    {
        var terms = new HashSet<(FeatureGroup, string)>();
        void Add(FeatureGroup g, IEnumerable<string> values)
        {
            foreach (var v in values)
            {
                if (TextTokenizer.NormalizeTerm(v) is { } term)
                {
                    terms.Add((g, term));
                }
            }
        }

        Add(FeatureGroup.Genre, doc.Genres);
        Add(FeatureGroup.Tag, doc.Tags);
        Add(FeatureGroup.Studio, doc.Studios);
        Add(FeatureGroup.Director, doc.Directors);
        Add(FeatureGroup.Writer, doc.Writers);
        Add(FeatureGroup.Actor, doc.Actors);
        Add(FeatureGroup.Country, doc.Countries);
        Add(FeatureGroup.Rating, doc.OfficialRating is null ? [] : [doc.OfficialRating]);
        if (doc.ProductionYear is { } y)
        {
            terms.Add((FeatureGroup.Era, $"{y / 10 * 10}s"));
        }

        foreach (var token in TextTokenizer.Tokenize(doc.Overview))
        {
            terms.Add((FeatureGroup.Keyword, token));
        }

        foreach (var term in terms)
        {
            result[term] = result.GetValueOrDefault(term) + 1;
        }
    }

    return result;
}

// Share of top-10 similar results (of one kind) whose similarity comes only from features more than
// 3% of the library shares ("Netflix", "TV-MA", "Drama", "2010s"): matches that say little.
double CommonOnlyShare(ContentModel model, string kind)
{
    int common = 0, total = 0;
    foreach (var doc in docs.Where(d => d.Kind == kind))
    {
        if (!model.TryGetVector(doc.Id, out var vector) || vector.IsEmpty)
        {
            continue;
        }

        foreach (var hit in model.Rank(vector, new RankingOptions { Limit = 10, Kind = doc.Kind, IsAllowed = id => id != doc.Id }))
        {
            var specific = model.Explain(vector, hit.Id, 1000)
                .Where(r => df.GetValueOrDefault((r.Group, r.Term)) <= commonDf)
                .Sum(r => r.Contribution);
            common += specific < 0.02f ? 1 : 0;
            total++;
        }
    }

    return (double)common / Math.Max(1, total);
}

double CollectionRecall(ContentModel model)
{
    double recallSum = 0;
    var sources = 0;
    foreach (var collection in dump.Collections)
    {
        var members = collection.Items.Select(Guid.Parse).Where(kindOf.ContainsKey).ToList();
        foreach (var member in members)
        {
            var siblings = members.Where(m => m != member && kindOf[m] == kindOf[member]).ToHashSet();
            if (siblings.Count == 0 || !model.TryGetVector(member, out var vector) || vector.IsEmpty)
            {
                continue;
            }

            var top = model.Rank(vector, new RankingOptions { Limit = 10, Kind = kindOf[member], IsAllowed = id => id != member });
            recallSum += (double)top.Count(r => siblings.Contains(r.Id)) / Math.Min(10, siblings.Count);
            sources++;
        }
    }

    return recallSum / Math.Max(1, sources);
}

void LlmExport(Config config, string dir, int perUser)
{
    var model = ModelFor(config);
    // Per user, a seeded sample of their movie targets; batch b gets each user's b-th case.
    var byUser = Enumerable.Range(0, targets.Count).Where(i => targets[i].Kind == "Movie")
        .GroupBy(i => targets[i].User.Name)
        .Select(g => g.OrderBy(i => new Random((i * 7919) + 17).Next()).Take(perUser).ToList())
        .ToList();
    var batches = Enumerable.Range(0, byUser.Max(g => g.Count))
        .Select(b => byUser.Where(g => b < g.Count).Select(g => g[b]).ToList())
        .ToList();
    var year = dump.Items.ToDictionary(i => Guid.Parse(i.Id), i => i.Year);
    var genres = dump.Items.ToDictionary(i => Guid.Parse(i.Id), i => i.Genres);
    var key = new List<object>();
    var n = 0;
    var hits = 0;
    Directory.CreateDirectory(dir);
    foreach (var (batch, b) in batches.Select((batch, b) => (batch, b + 1)))
    {
        var text = new System.Text.StringBuilder();
        foreach (var i in batch)
        {
            n++;
            var ctx = ContextAt(targets[i]);
            var top = Recommend(model, config, ctx, 100);
            text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"=== Case {n}");
            text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"Recently watched, most recent first: {string.Join("; ", ctx.Past.Take(15).Select(w => $"{nameOf[w.Id]} ({year[w.Id]})"))}");
            text.AppendLine("Candidates, in the recommender's current order:");
            foreach (var (id, r) in top.Select((id, r) => (id, r + 1)))
            {
                var days = Math.Max(0, (int)(ctx.Time - addedOn[id]).TotalDays);
                text.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{r}. {nameOf[id]} ({year[id]}) [{string.Join(", ", genres[id].Take(3))}] added {days} days ago");
            }

            text.AppendLine();
            var full = Recommend(model, config, ctx, 1000);
            var rank = full.IndexOf(ctx.TargetId) + 1;
            hits += rank is > 0 and <= K ? 1 : 0;
            key.Add(new { Case = n, Batch = b, User = targets[i].User.Name, TargetN = top.IndexOf(ctx.TargetId) + 1, TargetRank = rank, Target = nameOf[ctx.TargetId] });
        }

        File.WriteAllText(Path.Combine(dir, $"batch{b}.txt"), text.ToString());
    }

    File.WriteAllText(Path.Combine(dir, "key.json"), JsonSerializer.Serialize(key, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{n} cases in {batches.Count} batches written to {dir}; the plugin's top 20 holds the answer in {hits}");
}

// ---------------------------------------------------------------------------------------------------
// --features: every candidate signal as a column of a (target, candidate) table. Each is scored alone and
// added to the current formula, then a blend is fitted on the older half of the targets (a softmax over the
// candidates: "which title comes next") and checked on the newer half.
void Features(Config config)
{
    var model = ModelFor(config);
    string[] names =
    [
        "taste", "taste×new", "quality", "household", "new", "knn", "knn×new", "max", "max×new", "cowatch",
        "cowatch×new", "collection", "household-all", "taste-days", "taste-days×new", "completion", "taste×new/√batch",
        "taste×new/∜batch", "taste×new/batch",
    ];
    const int Taste = 0, TasteNew = 1, Quality = 2, Hh = 3, New = 4, Knn = 5, KnnNew = 6, Max = 7, MaxNew = 8,
        CoWatch = 9, CoWatchNew = 10, Collection = 11, HhAll = 12, TasteDays = 13, TasteDaysNew = 14, Completion = 15,
        TasteNewBatch = 16, TasteNewBatch4 = 17, TasteNewBatch1 = 18;
    var f = names.Length;

    // Similarity of every pair of titles with any overlap.
    var sim = new Dictionary<Guid, Dictionary<Guid, float>>();
    foreach (var d in docs)
    {
        sim[d.Id] = model.TryGetVector(d.Id, out var v) && !v.IsEmpty
            ? model.Rank(v, new RankingOptions { Limit = docs.Count, IsAllowed = c => c != d.Id }).ToDictionary(r => r.Id, r => r.Score)
            : [];
    }

    // Item-kNN neighbourhoods: the 20 closest titles of each kind.
    var near = sim.ToDictionary(
        kv => kv.Key,
        kv => kv.Value.GroupBy(x => kindOf[x.Key]).SelectMany(g => g.OrderByDescending(x => x.Value).Take(20)).ToDictionary(x => x.Key, x => x.Value));

    var siblingsOf = new Dictionary<Guid, HashSet<Guid>>();
    foreach (var collection in dump.Collections)
    {
        var members = collection.Items.Select(Guid.Parse).ToList();
        foreach (var m in members)
        {
            if (!siblingsOf.TryGetValue(m, out var set))
            {
                siblingsOf[m] = set = [];
            }

            set.UnionWith(members.Where(x => x != m));
        }
    }

    var samples = new List<Sample>();
    foreach (var target in targets)
    {
        var ctx = ContextAt(target);
        var t = ctx.Time;
        var candidates = docs.Where(d => d.Kind == ctx.Kind && ctx.IsCandidate(d.Id)).Select(d => d.Id).ToList();
        var label = candidates.IndexOf(ctx.TargetId);
        if (label < 0)
        {
            continue;
        }

        var byKind = new RankingOptions { Limit = docs.Count, Kind = ctx.Kind, IsAllowed = ctx.IsCandidate };
        var interactions = ctx.Past.Select((w, rank) => Interaction(w, rank, ctx.User))
            .Concat(ctx.Other.Select((w, rank) => Interaction(w, rank, ctx.User)))
            .ToList();
        var weighted = interactions.Select(i => (i.ItemId, Weight: TasteProfile.Weight(i, ctx.Kind, config.Taste))).Where(x => x.Weight > 0f).ToList();
        var profile = model.Centroid(weighted);
        var taste = profile.IsEmpty ? [] : model.Rank(profile, byKind).ToDictionary(r => r.Id, r => r.Score);

        // The same profile with plays decaying by date (half-life 90 days) instead of by count.
        float DayWeight(Watch w, bool sameKind) => (float)Math.Pow(0.5, Math.Max(0, (t - w.Date).TotalDays) / 90)
            * (1f + (0.25f * MathF.Log(Math.Max(1, w.Episodes))))
            * (sameKind ? 1f : config.Taste.CrossKindWeight)
            + (ctx.User.Favorites.Contains(w.Id) ? config.Taste.FavoriteBoost : 0f);
        var profileDays = model.Centroid(ctx.Past.Select(w => (w.Id, DayWeight(w, true))).Concat(ctx.Other.Select(w => (w.Id, DayWeight(w, false)))));
        var tasteDays = profileDays.IsEmpty ? [] : model.Rank(profileDays, byKind).ToDictionary(r => r.Id, r => r.Score);

        // Series weighted by how much of them the user watched (episodes / episodes in the library).
        float CompletionWeight(Watch w, int rank, bool sameKind)
        {
            var share = w.Kind == "Series" && episodeTotal[w.Id] > 0 ? Math.Min(1f, (float)w.Episodes / episodeTotal[w.Id]) : 1f;
            var halfLife = w.Kind == "Series" ? config.Taste.SeriesHistoryHalfLife : config.Taste.HistoryHalfLife;
            return MathF.Pow(0.5f, rank / halfLife) * (0.25f + share) * (sameKind ? 1f : config.Taste.CrossKindWeight);
        }

        var profileDone = model.Centroid(ctx.Past.Select((w, r) => (w.Id, CompletionWeight(w, r, true))).Concat(ctx.Other.Select((w, r) => (w.Id, CompletionWeight(w, r, false)))));
        var completion = profileDone.IsEmpty ? [] : model.Rank(profileDone, byKind).ToDictionary(r => r.Id, r => r.Score);

        // Item-kNN: each watched title votes for its 20 nearest titles, by its taste weight.
        var knn = new Dictionary<Guid, float>();
        var totalWeight = weighted.Sum(x => x.Weight);
        foreach (var (id, weight) in weighted)
        {
            if (near.TryGetValue(id, out var neighbours))
            {
                foreach (var (c, s) in neighbours)
                {
                    knn[c] = knn.GetValueOrDefault(c) + (weight * s / totalWeight);
                }
            }
        }

        // Multi-interest: the best match to any one recent title, discounted by how long ago it was watched.
        var max = new Dictionary<Guid, float>();
        foreach (var (w, rank) in ctx.Past.Take(40).Select((w, r) => (w, r)))
        {
            var recency = MathF.Pow(0.5f, rank / 5f);
            foreach (var (c, s) in sim[w.Id])
            {
                max[c] = Math.Max(max.GetValueOrDefault(c), recency * s);
            }
        }

        // Co-watching: titles other users watched within five titles of one this user watched recently.
        var cowatch = new Dictionary<Guid, float>();
        foreach (var other in users.Where(u => u != ctx.User))
        {
            var sequence = (ctx.Kind == "Movie" ? other.Movies : other.Series).Where(w => w.Date < t - togetherGap).Select(w => w.Id).Reverse().ToList();
            var position = new Dictionary<Guid, int>();
            for (var p = 0; p < sequence.Count; p++)
            {
                position.TryAdd(sequence[p], p);
            }

            foreach (var (w, rank) in ctx.Past.Take(20).Select((w, r) => (w, r)))
            {
                if (position.TryGetValue(w.Id, out var p))
                {
                    for (var q = Math.Max(0, p - 5); q <= Math.Min(sequence.Count - 1, p + 5); q++)
                    {
                        if (q != p)
                        {
                            cowatch[sequence[q]] = cowatch.GetValueOrDefault(sequence[q]) + MathF.Pow(0.5f, rank / 5f);
                        }
                    }
                }
            }
        }

        // Collections: a sibling of a recently watched title (the next Harry Potter).
        var collection = new Dictionary<Guid, float>();
        foreach (var (w, rank) in ctx.Past.Take(40).Select((w, r) => (w, r)))
        {
            if (siblingsOf.TryGetValue(w.Id, out var siblings))
            {
                foreach (var c in siblings)
                {
                    collection[c] = Math.Max(collection.GetValueOrDefault(c), MathF.Pow(0.5f, rank / 5f));
                }
            }
        }

        var recent = HouseholdCounts(ctx);
        var ever = new Dictionary<Guid, int>();
        foreach (var other in users.Where(u => u != ctx.User))
        {
            foreach (var w in (ctx.Kind == "Movie" ? other.Movies : other.Series).Where(w => w.Date < t - togetherGap))
            {
                ever[w.Id] = ever.GetValueOrDefault(w.Id) + 1;
            }
        }

        var x = new float[candidates.Count * f];
        for (var r = 0; r < candidates.Count; r++)
        {
            var c = candidates[r];
            var row = x.AsSpan(r * f, f);
            var fresh = t >= addedOn[c] ? MathF.Exp(-(float)(t - addedOn[c]).TotalDays / 21f) : 0f;
            row[Taste] = taste.GetValueOrDefault(c);
            row[TasteNew] = row[Taste] * fresh;
            row[Quality] = quality[c] - 0.5f;
            row[Hh] = Math.Min(recent.GetValueOrDefault(c), 2) / 2f;
            row[New] = fresh;
            row[Knn] = knn.GetValueOrDefault(c);
            row[KnnNew] = row[Knn] * fresh;
            row[Max] = max.GetValueOrDefault(c);
            row[MaxNew] = row[Max] * fresh;
            row[CoWatch] = 1f - MathF.Exp(-cowatch.GetValueOrDefault(c));
            row[CoWatchNew] = row[CoWatch] * fresh;
            row[Collection] = collection.GetValueOrDefault(c);
            row[HhAll] = Math.Min(ever.GetValueOrDefault(c), 2) / 2f;
            row[TasteDays] = tasteDays.GetValueOrDefault(c);
            row[TasteDaysNew] = row[TasteDays] * fresh;
            row[Completion] = completion.GetValueOrDefault(c);

            // Count the titles of the same kind added within a day of this one, as far as known at the time, so the
            // new-arrival boost of a bulk import (a whole saga, a new library) can be divided among its titles.
            var batch = 0;
            foreach (var d in docs)
            {
                if (d.Kind == ctx.Kind && addedOn[d.Id] <= t && Math.Abs((addedOn[d.Id] - addedOn[c]).TotalHours) < 24)
                {
                    batch++;
                }
            }

            row[TasteNewBatch] = row[TasteNew] / MathF.Sqrt(Math.Max(1, batch));
            row[TasteNewBatch4] = row[TasteNew] / MathF.Pow(Math.Max(1, batch), 0.25f);
            row[TasteNewBatch1] = row[TasteNew] / Math.Max(1, batch);
        }

        samples.Add(new Sample(ctx.Kind, t, x, candidates.Count, label));
    }

    var cut = samples.OrderBy(s => s.Time).ElementAt(samples.Count / 2).Time;
    Console.WriteLine($"{samples.Count} targets, cut {cut:yyyy-MM-dd}: older half fits, newer half tests");
    Console.WriteLine();

    bool Hit(Sample s, float[] w)
    {
        var target = s.Score(s.Label, w);
        var above = 0;
        for (var r = 0; r < s.Rows; r++)
        {
            // Ties count against the target, so a signal that is zero for most titles gets no free hits.
            if (r != s.Label && s.Score(r, w) >= target && ++above >= K)
            {
                return false;
            }
        }

        return true;
    }

    string Rate(IEnumerable<Sample> set, float[] w)
    {
        var list = set.ToList();
        return $"{list.Average(s => Hit(s, w) ? 1.0 : 0.0),6:P1}";
    }

    float[] Vector(params (int Feature, float Weight)[] terms)
    {
        var w = new float[f];
        foreach (var (feature, weight) in terms)
        {
            w[feature] = weight;
        }

        return w;
    }

    // "current" below is the 0.4.0.0 formula: (taste + 0.05·quality)·(1 + 3·new) + 0.1·household, less the small quality×new term.
    var current = Vector((Taste, 1f), (TasteNew, 3f), (Quality, 0.05f), (Hh, 0.1f));
    foreach (var kind in new[] { "Movie", "Series" })
    {
        var set = samples.Where(s => s.Kind == kind).ToList();
        var train = set.Where(s => s.Time < cut).ToList();
        var test = set.Where(s => s.Time >= cut).ToList();
        Console.WriteLine($"{kind}s: {set.Count} targets ({train.Count} older / {test.Count} newer)");
        Console.WriteLine($"  {"signal",-16} {"alone",6}   current + signal at weight 0.03 / 0.1 / 0.3 / 1 / 3 (all targets) | best on older -> newer (current: {Rate(test, current)})");
        Console.WriteLine($"  {"current formula",-16} {Rate(set, current)}");
        var withCollection = (float[])current.Clone();
        withCollection[Collection] = 0.1f;
        var plainHits = set.Select(s => Hit(s, withCollection)).ToArray();
        Console.WriteLine($"  + collection 0.1, plain boost 3          all {Rate(set, withCollection)} older {Rate(train, withCollection)} newer {Rate(test, withCollection)}");
        foreach (var (label, column, boost) in new[] { ("boost 3 / √batch", TasteNewBatch, 3f), ("boost 4.5 / √batch", TasteNewBatch, 4.5f), ("boost 6 / √batch", TasteNewBatch, 6f), ("boost 9 / √batch", TasteNewBatch, 9f), ("boost 4.5 / ∜batch", TasteNewBatch4, 4.5f), ("boost 6 / batch", TasteNewBatch1, 6f), ("boost 9 / batch", TasteNewBatch1, 9f), ("boost 12 / batch", TasteNewBatch1, 12f) })
        {
            var w = (float[])withCollection.Clone();
            w[TasteNew] = 0f;
            w[column] = boost;
            var hits = set.Select(s => Hit(s, w)).ToArray();
            Console.WriteLine($"  + collection 0.1, {label,-22} all {Rate(set, w)} older {Rate(train, w)} newer {Rate(test, w)}  vs plain +{hits.Where((h, i) => h && !plainHits[i]).Count()}/-{hits.Where((h, i) => !h && plainHits[i]).Count()}");
        }

        float[] grid = [0.03f, 0.1f, 0.3f, 1f, 3f];
        for (var j = 0; j < f; j++)
        {
            var alone = Vector((j, 1f));
            var cells = new List<string>();
            var best = (Rate: -1.0, Weight: 0f);
            foreach (var g in grid)
            {
                var w = (float[])current.Clone();
                w[j] += g;
                cells.Add(Rate(set, w));
                var trainRate = train.Average(s => Hit(s, w) ? 1.0 : 0.0);
                if (trainRate > best.Rate)
                {
                    best = (trainRate, g);
                }
            }

            var chosen = (float[])current.Clone();
            chosen[j] += best.Weight;
            Console.WriteLine($"  {names[j],-16} {Rate(set, alone)}   {string.Join(" ", cells)} | {best.Weight,4} -> {Rate(test, chosen)}");
        }

        // Collection, max and cowatch together on a small grid, with wins and losses against the current formula.
        var currentHits = set.Select(s => Hit(s, current)).ToArray();
        foreach (var (a, b, c) in from a in new[] { 0f, 0.1f, 0.3f }
                                  from b in new[] { 0f, 0.2f, 0.3f, 0.5f }
                                  from c in new[] { 0f, 0.05f, 0.1f }
                                  select (a, b, c))
        {
            var w = (float[])current.Clone();
            w[Collection] += a;
            w[Max] += b;
            w[CoWatch] += c;
            var hits = set.Select(s => Hit(s, w)).ToArray();
            var wins = hits.Where((h, i) => h && !currentHits[i]).Count();
            var losses = hits.Where((h, i) => !h && currentHits[i]).Count();
            Console.WriteLine($"  + collection {a,-4} max {b,-4} cowatch {c,-5} all {hits.Average(h => h ? 1.0 : 0.0),6:P1} (+{wins}/-{losses})  older {Rate(train, w)}  newer {Rate(test, w)}");
        }

        // Softmax blends fitted on the older half, over the four signals of the current formula and over all signals,
        // to compare fitted weights with the hand-set ones.
        int[] shipped = [Taste, TasteNew, Quality, Hh];
        foreach (var (label, columns) in new[] { ("fit: shipped signals", shipped), ("fit: all signals", Enumerable.Range(0, f).ToArray()) })
        {
            foreach (var lambda in new[] { 0.001f, 0.01f, 0.1f })
            {
                var w = FitSoftmax(train, columns, f, lambda);
                Console.WriteLine($"  {label} (L2 {lambda}): older {Rate(train, w)}, newer {Rate(test, w)}  " +
                    string.Join(", ", columns.Where(c => Math.Abs(w[c]) > 1e-3).Select(c => $"{names[c]} {w[c]:0.##}")));
            }
        }

        Console.WriteLine();
    }
}

// Multinomial logistic regression over each target's candidates (only the score differences between the
// candidates of one target matter), on standardised columns, by Adam. Returns weights on the raw columns.
static float[] FitSoftmax(List<Sample> samples, int[] columns, int f, float lambda)
{
    var mean = new double[f];
    var sd = new double[f];
    var count = 0L;
    foreach (var s in samples)
    {
        for (var r = 0; r < s.Rows; r++)
        {
            foreach (var c in columns)
            {
                mean[c] += s.X[(r * f) + c];
            }
        }

        count += s.Rows;
    }

    foreach (var c in columns)
    {
        mean[c] /= count;
    }

    foreach (var s in samples)
    {
        for (var r = 0; r < s.Rows; r++)
        {
            foreach (var c in columns)
            {
                var d = s.X[(r * f) + c] - mean[c];
                sd[c] += d * d;
            }
        }
    }

    foreach (var c in columns)
    {
        sd[c] = Math.Max(1e-6, Math.Sqrt(sd[c] / count));
    }

    var w = new double[f];
    var m = new double[f];
    var v = new double[f];
    var scores = new double[samples.Max(s => s.Rows)];
    for (var step = 1; step <= 400; step++)
    {
        var grad = new double[f];
        foreach (var s in samples)
        {
            var top = double.MinValue;
            for (var r = 0; r < s.Rows; r++)
            {
                double z = 0;
                foreach (var c in columns)
                {
                    z += w[c] * s.X[(r * f) + c] / sd[c];
                }

                scores[r] = z;
                top = Math.Max(top, z);
            }

            double total = 0;
            for (var r = 0; r < s.Rows; r++)
            {
                scores[r] = Math.Exp(scores[r] - top);
                total += scores[r];
            }

            for (var r = 0; r < s.Rows; r++)
            {
                var p = scores[r] / total - (r == s.Label ? 1 : 0);
                foreach (var c in columns)
                {
                    grad[c] += p * s.X[(r * f) + c] / sd[c];
                }
            }
        }

        foreach (var c in columns)
        {
            var g = (grad[c] / samples.Count) + (lambda * w[c]);
            m[c] = (0.9 * m[c]) + (0.1 * g);
            v[c] = (0.999 * v[c]) + (0.001 * g * g);
            var mHat = m[c] / (1 - Math.Pow(0.9, step));
            var vHat = v[c] / (1 - Math.Pow(0.999, step));
            w[c] -= 0.05 * mHat / (Math.Sqrt(vHat) + 1e-8);
        }
    }

    return columns.Aggregate(new float[f], (acc, c) =>
    {
        acc[c] = (float)(w[c] / sd[c]);
        return acc;
    });
}

internal sealed record Sample(string Kind, DateTime Time, float[] X, int Rows, int Label)
{
    public float Score(int row, float[] w)
    {
        var f = w.Length;
        float z = 0;
        for (var c = 0; c < f; c++)
        {
            z += w[c] * X[(row * f) + c];
        }

        return z;
    }
}

// Bulk: logged in a "mark as played" burst (see UserData.MarkBursts), so its date says nothing about when it was watched.
internal sealed record Watch(Guid Id, string Kind, DateTime Date, int Episodes, bool Bulk = false);

internal sealed record Partial(Guid Id, string Kind, DateTime Date, double Percent);

internal sealed record Target(UserData User, string Kind, int Index)
{
    public Watch Item => (Kind == "Movie" ? User.Movies : User.Series)[Index];
}

internal sealed record Context(
    UserData User,
    string Kind,
    DateTime Time,
    Guid TargetId,
    List<Watch> Past,
    List<Watch> Other,
    List<Partial> Partials,
    Func<Guid, bool> IsCandidate);

internal sealed class UserData
{
    public required string Name { get; init; }

    // Most recent first.
    public required List<Watch> Movies { get; init; }

    public required List<Watch> Series { get; init; }

    public required HashSet<Guid> Accessible { get; init; }

    public required HashSet<Guid> Favorites { get; init; }

    // Movies started and not finished.
    public required List<Partial> Partials { get; init; }

    public static UserData From(string name, DumpHistory h, Dictionary<Guid, string> kindOf)
    {
        var dates = h.MovieDates ?? [];
        return new UserData
        {
            Name = name,
            Movies = MarkBursts(h.Movies.Select((id, i) => (Id: Guid.Parse(id), Date: i < dates.Count ? dates[i] : null))
                .Where(x => kindOf.ContainsKey(x.Id) && x.Date is not null)
                .Select(x => new Watch(x.Id, "Movie", x.Date!.Value, 1))
                .ToList()),
            Series = MarkBursts(h.Series.Where(s => kindOf.ContainsKey(Guid.Parse(s.Id)) && s.Date is not null)
                .Select(s => new Watch(Guid.Parse(s.Id), "Series", s.Date!.Value, s.Episodes))
                .ToList()),
            Accessible = h.Accessible.Select(Guid.Parse).ToHashSet(),
            Favorites = h.Favorites.Select(Guid.Parse).ToHashSet(),
            Partials = (h.Resumable ?? [])
                .Where(r => r.SeriesId is null && r.Date is not null && kindOf.ContainsKey(Guid.Parse(r.Id)))
                .Select(r => new Partial(Guid.Parse(r.Id), "Movie", r.Date!.Value, r.Percent ?? 0))
                .ToList(),
        };
    }

    // "Mark as played" on a whole list logs every title within seconds: no one finishes three titles less than
    // two minutes apart. Such runs are flagged; the titles stay in the history (the user did see them) but their
    // order is whatever the list was sorted by, so they are not next-title targets.
    public static readonly TimeSpan BurstGap = TimeSpan.FromSeconds(120);

    public const int BurstRun = 3;

    private static List<Watch> MarkBursts(List<Watch> watches)
    {
        var sorted = watches.OrderByDescending(w => w.Date).ToList();
        var bulk = new bool[sorted.Count];
        var start = 0;
        for (var i = 1; i <= sorted.Count; i++)
        {
            if (i < sorted.Count && sorted[i - 1].Date - sorted[i].Date < BurstGap)
            {
                continue;
            }

            if (i - start >= BurstRun)
            {
                Array.Fill(bulk, true, start, i - start);
            }

            start = i;
        }

        return sorted.Select((w, i) => bulk[i] ? w with { Bulk = true } : w).ToList();
    }
}

internal sealed record Config(string Name, FeatureWeights Weights, ContentModelOptions ModelOptions, TasteOptions Taste, float QualityWeight)
{
    // RankingOptions.NewArrivalBoost / NewArrivalDays.
    public float NewArrivalBoost { get; init; }

    public float NewArrivalDays { get; init; } = 21f;

    // RankingOptions.ShareBoostWithinBatch.
    public bool ShareBoost { get; init; } = true;

    // Household.Bonus weight.
    public float Household { get; init; }

    // Franchise.Bonus weight.
    public float Collection { get; init; }

    // Similar-item rows: how far taste reorders them, which boosts and bonuses apply there, and the candidate pool
    // as a multiple of the row length.
    public float Personalization { get; init; } = 0.3f;

    public bool RowNewArrivals { get; init; }

    public bool RowHousehold { get; init; }

    public bool RowCollection { get; init; }

    public int RowPool { get; init; } = TasteProfile.PoolFactor;

    // The options below exist only in this harness, for the "tried:" configs.
    // Rocchio negative weight for movies abandoned before 60% and series dropped after one or two episodes.
    public float Negative { get; init; }

    // Leave series dropped after one or two episodes out of the profile.
    public bool DropAbandonedSeries { get; init; }

    // Maximal-marginal-relevance trade-off; 0 = plain ranking.
    public float Diversity { get; init; }

    // Titles marked as played in one burst: "" = ranked by their (alphabetical) log order like any play, "share" = the
    // whole burst takes one recency step, "behind" = they rank after every real play.
    public string Bursts { get; init; } = "";
}

internal static class Configs
{
    // The 0.1.0.0 weights, in Groups order: Genre, Tag, Studio, Director, Writer, Actor, Keyword, Era, Rating.
    // The engine scales each group by the square root of its weight, so squaring these reproduces 0.1.0.0's scaling.
    private static readonly float[] _v01 = [1.0f, 0.8f, 0.4f, 0.7f, 0.5f, 0.8f, 0.8f, 0.3f, 0.2f];
    private static readonly ContentModelOptions _model = new();
    private static readonly Dictionary<(FeatureGroup, float), FeatureWeights> _with = [];

    private static FeatureGroup[] Groups =>
    [
        FeatureGroup.Genre, FeatureGroup.Tag, FeatureGroup.Studio, FeatureGroup.Director, FeatureGroup.Writer,
        FeatureGroup.Actor, FeatureGroup.Keyword, FeatureGroup.Era, FeatureGroup.Rating,
    ];

    public static IEnumerable<Config> All
    {
        get
        {
            var taste03 = new TasteOptions { HistoryHalfLife = 10f, SeriesHistoryHalfLife = 25f, CrossKindWeight = 0.3f };
            var v03 = new Config("0.3.0.0 (reference)", FeatureWeights.Default, _model, taste03, 0.05f) { RowPool = 3 };
            var v04 = new Config("0.4.0.0", FeatureWeights.Default, _model, new TasteOptions(), 0.05f)
            {
                NewArrivalBoost = 3f,
                NewArrivalDays = 21f,
                ShareBoost = false,
                Household = 0.1f,
                RowNewArrivals = true,
            };
            var current = v04 with { Name = "current defaults", NewArrivalBoost = 6f, ShareBoost = true, Collection = 0.1f };

            yield return v03;
            yield return current;
            yield return v04;
            yield return new Config(
                "0.1.0.0",
                new FeatureWeights(Groups.Select((g, i) => (g, _v01[i] * _v01[i])).ToDictionary(x => x.g, x => x.Item2)),
                new ContentModelOptions { CoarseGroupIdfExponent = 1.0, DampedGroups = new HashSet<FeatureGroup>() },
                new TasteOptions { HistoryHalfLife = 25f, SeriesHistoryHalfLife = 25f, CrossKindWeight = 0.3f },
                0.05f);
            yield return v03 with { Name = "0.2.0.0", ModelOptions = new ContentModelOptions { DampedGroups = new HashSet<FeatureGroup>() } };
            yield return current with { Name = "current, no new-arrival boost", NewArrivalBoost = 0f };
            yield return current with { Name = "current, no household bonus", Household = 0f };
            yield return current with { Name = "current, no collection signal", Collection = 0f };
            yield return current with { Name = "current, boost 3 not shared by bulk imports", NewArrivalBoost = 3f, ShareBoost = false };
            yield return current with { Name = "current, collection signal 0.3", Collection = 0.3f };
            yield return current with { Name = "tried: rows + collection signal", RowCollection = true };
            yield return current with { Name = "current, 0.3's half-lives", Taste = taste03 };
            yield return current with { Name = "tried: + country 0.3", Weights = With(FeatureGroup.Country, 0.3f) };
            yield return current with { Name = "tried: + abandoned titles as negatives", Negative = 0.25f };
            yield return current with { Name = "tried: + dropped series left out", DropAbandonedSeries = true };
            yield return current with { Name = "tried: + diversity re-rank (MMR 0.2)", Diversity = 0.2f };
            yield return current with { Name = "tried: household 0.3", Household = 0.3f };
            yield return current with { Name = "current, rows without new-arrival boost", RowNewArrivals = false };
            yield return current with { Name = "current, rows without taste reorder", Personalization = 0f };
            yield return current with { Name = "tried: rows + household bonus", RowHousehold = true };
            yield return current with { Name = "tried: bulk-marked titles share one rank", Bursts = "share" };
            yield return current with { Name = "tried: bulk-marked behind real plays", Bursts = "behind" };
        }
    }

    // The --embeddings vectors as a feature group at several weights (the other groups' default weights sum to 6.1), and alone.
    public static IEnumerable<Config> Embeddings(Config current)
    {
        foreach (var weight in new[] { 0.3f, 0.6f, 1f, 2f, 4f })
        {
            yield return current with { Name = $"current + embedding {weight}", Weights = With(FeatureGroup.Embedding, weight) };
        }

        yield return current with
        {
            Name = "embedding only",
            Weights = new FeatureWeights(new Dictionary<FeatureGroup, float> { [FeatureGroup.Embedding] = 1f }),
        };
    }

    // Cached so configs that share weights share one model.
    public static FeatureWeights With(FeatureGroup group, float weight)
    {
        if (!_with.TryGetValue((group, weight), out var w))
        {
            w = new(Enum.GetValues<FeatureGroup>().ToDictionary(g => g, g => g == group ? weight : FeatureWeights.Default[g]));
            _with[(group, weight)] = w;
        }

        return w;
    }
}

internal sealed record Dump(List<DumpItem> Items, List<DumpCollection> Collections, Dictionary<string, DumpHistory> Histories);

internal sealed record DumpItem(
    string Id,
    string Kind,
    string Name,
    List<string> Genres,
    List<string> Tags,
    List<string> Studios,
    List<string> Directors,
    List<string> Writers,
    List<string> Actors,
    string? Overview,
    int? Year,
    string? OfficialRating,
    float? CommunityRating,
    DateTime? DateCreated = null,
    List<string>? Countries = null,
    int? EpisodeCount = null);

internal sealed record DumpCollection(List<string> Items);

internal sealed record EmbeddingFile(Dictionary<string, float[]> Embeddings);

internal sealed record DumpHistory(
    List<string> Movies,
    List<DumpSeries> Series,
    List<string> Favorites,
    List<string> Accessible,
    List<DateTime?>? MovieDates = null,
    List<DumpResumable>? Resumable = null);

internal sealed record DumpSeries(string Id, int Episodes, DateTime? Date = null);

internal sealed record DumpResumable(string Id, string? SeriesId, DateTime? Date, double? Percent);
