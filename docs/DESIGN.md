# Design notes: plugin vs. core PR

Research done on 2026-12-06 against `jellyfin/jellyfin` `master` (assembly version 13.0.0, commit
`4acaa56`) and the `v12.4` tag. File/line references are to `master`. The similar-items files below
are byte-identical on `v12.4`.

## How Jellyfin plugins work (the parts that matter here)

- A plugin is a .NET assembly in `<data dir>/plugins/<Name>_<version>/` with a `meta.json`
  manifest. `PluginManager` loads it, and `ApplicationHost.GetComposablePartAssemblies()` scans
  **plugin assemblies first**, then the server's own (`Emby.Server.Implementations/ApplicationHost.cs:881`).
- Extension points are interfaces. `ApplicationHost` instantiates every concrete implementation it
  finds through DI (`GetExports<T>()`), so constructors can take any server service. Examples:
  `IScheduledTask`, `ILibraryPostScanTask`, `IMetadataProvider`, `ISimilarItemsProvider`.
- `IPluginServiceRegistrator` lets a plugin add its own singletons to the container. This plugin
  uses it for the shared model.
- ASP.NET controllers in a plugin assembly are picked up automatically, which is how
  `/MlRecommendations/*` exists.
- `BasePlugin<TConfig>` with `IHasWebPages` gives an XML-persisted config and a dashboard page.

## Where recommendations live in core

| Surface | Endpoint | Server code | Pluggable? |
| --- | --- | --- | --- |
| Item page "More like this" | `GET /Items/{id}/Similar` | `ISimilarItemsManager.GetSimilarItemsAsync` | Yes: `ILocalSimilarItemsProvider<T>` / `IRemoteSimilarItemsProvider<T>`, ordered per library |
| Movies → Suggestions tab | `GET /Movies/Recommendations` | `SimilarItemsManager.GetMovieRecommendationsAsync` | Partly: uses the first `IBatchLocalSimilarItemsProvider` |
| `GET /Items/Suggestions` | `SuggestionsController` | random order (`ItemSortBy.Random`) | No. Not called by jellyfin-web. |

Built-in local providers live in `Emby.Server.Implementations/Library/SimilarItems/`. The movie one
(`MovieSimilarItemsProvider`, "Local Genre/Tag") is a weighted overlap count: genre 10, tag 5,
studio 5, director 50, actor 15. It has no IDF, so "Drama" counts as much as "Space Western". It
also uses no per-user signal beyond hiding played items.

A plugin is enough for "More like this" and the Movies Suggestions tab. A core PR is only needed to
make the hooks cleaner, or to add a "for you" surface to the web client.

## Gaps worth a core PR

Ordered from smallest and most clearly a bug to largest and most in need of maintainer buy-in.

1. **Batch provider choice ignores library settings.**
   `SimilarItemsManager.GetSimilarItemsRecommendationsAsync` takes
   `_similarItemsProviders.OfType<IBatchLocalSimilarItemsProvider>().FirstOrDefault()`
   (`SimilarItemsManager.cs:433`). Which provider builds the Movies Suggestions rows therefore
   depends on assembly scan order, not on the "Similar item providers" ranking the admin set. Fix:
   pick the highest-ranked enabled batch provider from the movie library's `TypeOptions`, and fall
   back to the built-in. The fix is small and testable, and it makes this plugin's takeover explicit.
2. **The enable checkbox does nothing for local providers.** The library editor shows a checkbox per
   similar-item provider (`jellyfin-web` `libraryoptionseditor.js:339`), but the server always runs
   local providers (`SimilarItemsManager.cs:114`, "Local providers are always enabled"). Unticking
   "Local Genre/Tag" has no effect. Either honour the checkbox or hide it for local providers.
3. **No blending across providers.** Providers are asked in order and the loop stops once `limit`
   results are collected (`SimilarItemsManager.cs:143`). A second provider can only fill gaps; it
   can never re-rank. An optional `ISimilarItemsReranker` (or score-based merge across all enabled
   providers) would let an ML plugin combine with TMDB "similar" results instead of replacing them.
   This needs design discussion first.
4. **No personalised surface.** `/Items/Suggestions` is random and unused by the web client. A
   provider-backed "Recommended for you" row (server interface and jellyfin-web home section) is
   the feature users would notice most. It is also the largest change: open a feature request or
   discussion before writing code.

Suggested path: ship and use the plugin, then open #1 as a focused PR (it helps any third-party
provider). Use the plugin's `ForYou` endpoint as the working prototype when
proposing #4.

## Algorithm choices

- **Content-based first.** Most Jellyfin servers have one to five users, too few for collaborative
  filtering (matrix factorisation, item-item co-watch) to learn anything. Metadata is rich on every
  server. TF-IDF with per-group normalisation is cheap, explainable (`/Explain`), and needs no
  native ML runtime.
- **Scores are weighted averages of per-group cosines.** Each group's part of a vector is
  normalised and scaled by the square root of its share of the total weight, and the whole vector is
  not normalised again. So a weight is exactly the share of the score a group can contribute, and a
  title with sparse metadata scores low instead of having its few features inflated. 0.1.0.0
  normalised the whole vector; a title with only a year then matched every film of its decade.
- **Genre, decade and rating get small weights.** They are shared by hundreds of titles, so with
  equal weights a romance + drama was "similar" to every other romance + drama. Plain TF-IDF on
  them is kept: damping their IDF further (exponent 0.5) changed nothing measurable once their
  weights were small.
- **Common studios and ratings are shortened.** Per-group normalisation would give a series whose
  only studio is its network ("Netflix") the studio's whole share, so any two Netflix series scored
  13% for that alone; the same for one rating ("TV-MA"). For studio and rating, each group is divided
  by the larger of its norm and the IDF of the group's rarest feature: one rare studio keeps the full
  share, one common network gets a fraction. On one household this lifted the series backtest from
  29.3% to 33.3% and franchise recall from 95% to 98.4% (movies 18.5% to 18.0%, one hit). Decade is
  not shortened: "2020s" is common but means "new release", and shortening it cost series hits
  (29.3% to 25.3%). Shortening every group improved the similarity metrics most but lost movie hits
  (18.5% to 15.1%).
- **Similarity picks the candidates; taste and freshness reorder them.** "Similar to X" picks the
  5 × limit titles closest to X and only then lets the viewer's taste and the new-arrival boost
  reorder them, so a row about a horror film cannot fill up with the anime the viewer watches most, or with a new
  release that only shares the decade. Boosting before picking the pool scored better on movies
  (41% vs 38% in the row test) but let such loosely related new titles in; a 5× pool instead of 3×
  recovered most of the difference.
- **Rocchio taste profiles** turn watch history into a point in the same space, so personalising
  means blending two vectors. Movies and series have separate history half-lives
  (5 and 25 titles): the next movie someone picks follows their last few, while series are followed
  for months. Each kind counts at 20% towards the other.
- **New arrivals are the strongest signal on a home server.** People add a film because someone
  wants to watch it. In the time-aware backtest, "newest first" alone predicts the next movie 37% of
  the time and the next series 54%, against 20% and 30% for 0.3's taste profile. The boost
  multiplies the score. An additive boost scored about the same but turned For You into a copy of
  the "Recently added" row, while a multiplier only lifts new titles that already fit.
- **A bulk import shares one boost.** Ten Marvel films added in one evening each got the full boost
  in 0.4 and filled half of a superhero fan's For You. Since 0.5 the boost is
  `1 + 6/√n·e^(−days/21)`, where `n` counts the titles of the same kind added within a day: a title
  added on its own gets more than before (6 instead of 3), one of ten added together about a third
  less. One movie hit and two series hits more than 0.4's flat 3. A 1/n share cost a few movie
  hits: households do watch the sagas they add, just not all at once.
- **Collections point to the next title.** For You adds 0.1 to the other titles of a collection (box
  set) the viewer watched something from, halving every five movies back: after the third Harry
  Potter, the fourth. Collections are not a similarity feature (franchise recall stays an honest
  check, and the rows already find sequels by credits), so this bonus is the only place they count.
  Movies 40.1% to 44.6% in the backtest, the largest single gain since the new-arrival boost, and
  37% to 61% in the hold-out test. In the similar-title rows it added one point, within noise, so it
  is off there.
- **The household is a signal too, for series.** Titles other users watched in the last 60 days get
  a small bonus in For You (0.05 for one other viewer, 0.1 for two or more): series 47.5% to 51.2%
  in the backtest, movies flat. Measured honestly, the movie gain in 0.4 was an artefact: people who
  watch together on separate accounts log the same play minutes apart, and the backtest counted the
  other account's play as known beforehand. The evaluation only counts other users' plays at least
  12 hours older than the target, which halved the household-only baseline for movies. A bonus
  of 0.2 or more costs movie hits (the household's taste is not the viewer's). It is off in the
  similar-title rows, which stay about their title.
- **Bulk-marked plays have no order.** Jellyfin logs "mark as played" on a whole list as plays
  seconds apart, in the list's (alphabetical) order. One account of the household had 275 of its
  285 movies logged that way, so about half of the backtest's movie targets used to be "the next
  title in alphabetical order", sequels side by side. The evaluation keeps such titles (three or more
  less than two minutes apart) in the history and never uses them as targets; the numbers from 0.5
  on in this document and the README are measured that way. The collection
  bonus held up (it had looked even bigger on the alphabetical targets). In the plugin, giving a
  burst one shared recency step, or ranking it behind real plays, changed one of 106 affected
  targets, so the plugin still ranks bulk-marked titles like any other play.
- **Training cost** is one pass over movies and series plus three batched people queries and one
  box-set query. Serving is an inverted-index dot product plus one item load per request; For You
  also reads every user's recent plays once every 10 minutes for the household signal.

## What did not work

All measured on one household (about 1,000 titles, 5 users) with `tools/Evaluation`; a different
library could disagree. The entries from the overview embeddings on were measured with bulk-marked
plays left out of the targets; the earlier ones were not, but none of them came close to shipping.

- **Overview embeddings.** Two local multilingual sentence models (multilingual-e5-small and
  paraphrase-multilingual-MiniLM-L12-v2) embedded each title's overview, alone or with title, genres
  and tags, as an extra feature group at weights 0.3 to 4 (the other groups sum to 6.1). Franchise
  recall stayed at 98 to 100%, but For You movies fell at every weight: by 0 to 3 points up to weight
  2, by up to 8 at 4; series by 0 to 5. In the hold-out test the best setting found 9 more of 329
  hidden titles (61% to 64%), and that same setting lost 6 movie targets in the backtest.
  Embeddings alone, without the sparse features, lost 16 to 27 points on movies (series about level).
  The genre, tag, credit and keyword features already carry what the overview says, and a 470 MB
  model inside the plugin would not pay for itself.
- **Borrowed collaborative vectors.** A 128-dimensional SVD of MovieLens 32M (200,000 users' ratings,
  each user weighted by 1/√ratings), matched by TMDb/IMDb id, as an extra feature group: worse at
  every weight in both tests (movies from 44.6% to between 33% and 44%, franchise recall down to
  77%). It covers only 77% of this library's movies, and none of the films released after 2023,
  which are what people add and watch, so it pulls the lists towards older films. Its licence would not allow shipping it
  either.
- **An LLM re-ranking the top 100.** Claude was given each case's last 15 movies and the plugin's top
  100 (title, year, genres, days since added) and asked for the 20 most likely next, on 38 cases
  across all five users: 17 hits against the plugin's own 15 (4 cases won, 2 lost; a sign test gives
  p ≈ 0.7). The target was in the top 100 in only 26 of the cases, so no re-ranking could have done
  much better. A first run scored 42 against 28 on 60 cases, but its batches held several cases of
  one viewer, and a later case's history showed an earlier case's answer: the LLM put the answer
  first in 22 of its 38 hits. On the 7 cases with no such leak it tied the plugin 4 to 4.
  `--llm-export` puts at most one case per viewer in each batch. Calling a remote model per request
  would also send each viewer's history out of the house.
- **Weights fitted by search.** A coordinate search over the feature weights on the older half of
  the history raised that half's score from 1.36 to 1.50 but lowered the newer half's from 1.30 to
  1.26, so it fitted this particular history and did not generalise. The hand-set weights stay.
- **A learned blend of the ranking signals.** A multinomial logistic regression ("which of the
  candidates comes next") over up to 18 signals, fitted on the older half of the history: with only
  the shipped signals it hit 28% of the newer half's movies against 44% for the hand-set formula
  (likelihood rewards the household bonus far more than top-20 hits do), and with every signal 47 to 48%
  against 49% for the hand-set formula plus collections. Self-tuning on each server's own history
  would need far more history than a household has.
- **Co-watching** ("others watched this right before or after what you just watched", within five
  titles): +1 point for movies on top of collections, worse for series, and nothing on a one-user
  server, which does not justify reading every user's whole history.
- **Item-kNN and best-single-match taste.** Each watched title voting for its 20 nearest titles
  scored like the centroid. Scoring a candidate by its best match among the last 40 movies,
  discounted by recency, gained 3 points alone but nothing on top of collections, which catch most
  of the same sequels.
- **Plays decaying by date** (half-life 90 days) instead of by count, and **series weighted by the
  share of episodes watched**: no gain.
- **Latent semantic analysis.** Blending the sparse cosine with the cosine of 50 or 150 latent
  dimensions (eigenvectors of the item Gram matrix) lowered franchise recall (from 98.4% to between
  80% and 96%) and the row test at every blend.
- **Production country** as a feature group (weight 0.3): more common-only matches, a few fewer hits.
- **Abandoned titles as negative feedback.** Movies stopped before 60% and series dropped after one
  or two episodes, subtracted from the profile (Rocchio γ 0.25 to 0.5) or left out of it: no change
  beyond noise.
- **Diversity re-ranking (MMR)** at 0.1 to 0.35: lists a little more varied (mean cosine 0.13 to 0.11),
  a few hits fewer. The new-arrival boost already varies For You more.
- **Several taste interests per user.** One centroid averages a minority interest away (a viewer of
  mostly anime who just watched two horror films got only anime in For You in 0.3). Scoring each
  title by its best match among the 20 heaviest history items lost hits (movies 18.0% to 15.1%,
  series 33.3% to 26.7% in 0.3's block backtest), and a 50/50 mix with the centroid did no better.
  In 0.4 the new-arrival boost and the shorter movie half-life fixed that viewer's list instead.
  The 0.5 study's recency-discounted variant (above) helped alone but not on top of collections.

## Roadmap

- Learn weights per server only once there is far more history than the households measured here
  (see the learned blend above), and with an objective closer to top-20 hits than likelihood.
- Optional co-watch signal for servers with many users.
- Music (albums/artists) and episodes.
- Persist the model to the plugin data folder to skip retraining on restart for very large libraries.
