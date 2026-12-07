# Sommelier for Jellyfin

<img src="assets/logo.svg" alt="Sommelier logo: a wine glass with a play button in the wine" width="360">

A Jellyfin plugin that replaces the built-in "similar items" heuristic with a small machine-learning
recommender. It learns from your library's metadata and from what each user of the server watches,
and it shows up in three places:

- More Like This on movie and series pages: TF-IDF content similarity, nudged towards the viewer's
  taste and lifting new arrivals that fit.
- The "Because you watched …" rows on Movies → Suggestions, through Jellyfin's batch similar-items
  hook.
- `GET /MlRecommendations/ForYou`: personalised picks without a source item, for clients or
  home-screen plugins.

It targets Jellyfin 12.4 (`Jellyfin.Controller` 12.4.0, .NET 10). The similar-items provider API it
uses is the same on `master` (13.0 dev) as of 2026-12-06. The assembly, namespace, API route and
settings file use the plugin's working name, `MlRecommendations`.

## How it works

### Content model

The model is trained at startup, once a day, after each library scan and when the settings change.
Every movie and series becomes a sparse TF-IDF vector over genres, tags, studios, directors, writers,
top-billed actors, plot-overview keywords, decade and official rating. Each feature group is
normalised on its own and scaled by its weight, so the similarity of two titles is the weighted
average of their per-group cosines. A group a title has no data for counts as zero, so a title with
nothing but a year does not match everything from that decade.

The default weights favour specific credits (director, actors, tags, studio) over genre, decade and
rating, which on their own match half a library. A studio or rating that is a title's only one and is
common (a series' network, "TV-MA") counts for only part of its group's share, so two Netflix series
are not "similar" for that alone. Features that only one title has are dropped, and so are overview
words found in more than a quarter of titles and function words in English, Italian, Spanish,
French, German and Portuguese. An inverted index keeps top-k search fast.

### Taste profile

Each user's taste is a Rocchio-style centroid of the vectors of what they watched, plus their
favourites. A play's weight halves with every 5 newer movies, or every 25 newer series, since series
are followed for months. Series history counts at 20% towards movie taste, and movie history at 20%
towards series taste. Profiles are cached for 10 minutes and dropped when the user finishes something
or changes a favourite.

### Ranking

Similar to X (More Like This and the "Because you watched" rows) takes the 5 × limit titles closest
to X and reorders only those, by `normalize((1-p)·x + p·profile)` with `p` = 0.3, a small
community-rating tie-breaker and the new-arrival boost, so a title has to be like X to appear at all.
When the Suggestions tab shows several rows, a title appears only in the first row that picks it.

For you ranks every title by the taste profile (by community rating for a user with no history yet),
applies the new-arrival boost and adds two bonuses:

- Collection bonus: +0.1 for a title in the same collection (box set) as the last movie the user
  watched, halving every five movies back, so the third Harry Potter leads to the fourth.
  Collections are not a similarity feature, and this bonus is the only place they count.
- Household bonus: +0.05 for a title one other user of the server watched in the last 60 days, +0.1
  for two or more. Households pass series around.

The new-arrival boost multiplies the score of a title added `d` days ago by `1 + 6/√n·e^(−d/21)`,
where `n` counts the titles of its kind added within a day of it, so a saga added in one go shares
one boost. Because it multiplies, a new title rises only as far as it already fits, and one that
matches nothing stays out. On a home server people add a film because someone wants to watch it, and
in the backtest below this is the strongest signal.

Everywhere, titles the user already watched or marked as favourite are left out, and only titles the
user can access are considered.

Everything runs in-process in plain C# with no native ML runtime, so the plugin works on every
platform Jellyfin runs on. [docs/DESIGN.md](docs/DESIGN.md) covers how it hooks into Jellyfin and
the core changes worth proposing upstream.

## Build and test

```powershell
dotnet test Jellyfin.Plugin.MlRecommendations.slnx -c Release
```

## Install from the plugin repository

1. In Dashboard → Plugins → Manage Repositories, add a repository named `Sommelier` with the URL

   ```text
   https://raw.githubusercontent.com/VitoFe/jellyfin-sommelier/main/manifest.json
   ```

   (for a fork, use its own `OWNER/REPO` and default branch).
2. In Dashboard → Plugins, filter on Available (or search for Sommelier), install it and restart
   Jellyfin. New versions show up there too, and Jellyfin's "Update plugins" task installs them.

## Install manually

Download the zip from the repository's Releases page and extract it into a folder named
`Sommelier_<version>` in Jellyfin's plugins folder, or build and copy in one go:

```powershell
./scripts/Install-LocalPlugin.ps1 -PluginsDir 'C:\ProgramData\Jellyfin\Server\plugins'
```

The plugins folder is `plugins` under Jellyfin's data directory (for example
`/var/lib/jellyfin/plugins` on Linux, `/config/plugins` in the official Docker image). A plugin
installed by hand is in no plugin repository, so its page under Dashboard → Plugins shows a "could
not load plugin details" warning (`PluginLoadRepoError`; "Errore durante la costruzione dei dettagli
del plugin" in Italian). The page still works, and the warning goes away when the plugin is installed
from the repository.

## After installing

Restart Jellyfin, then:

1. In Dashboard → Libraries → (your movie or TV library) → Similar item providers, tick Sommelier,
   drag it above "Local Genre/Tag" and save. Jellyfin asks providers in that order and stops as soon
   as one has filled the list, so the plugin's results only show if it comes first.
2. Optionally, open Dashboard → Sommelier (in the sidebar, under Plugins) to tune the weights,
   personalisation, new-arrival boost, and collection and household signals. Saving retrains the
   model. The page also shows the model's status.

The Movies "Suggestions" tab should switch to the plugin without any configuration: Jellyfin 12.4
uses the first batch provider it finds, and it scans plugin assemblies before the server's own (see
docs/DESIGN.md). This was confirmed on a live 12.4 server.

## Releasing

`manifest.json` at the root of the default branch is the plugin repository: a list of every released
version with its zip URL and MD5 checksum. `.github/workflows/build.yml` builds, tests and packages
every push and pull request. `.github/workflows/release.yml` runs on a version tag: it tests, builds
the zip (`python scripts/package.py build`: the DLL, the logo and a `meta.json`), attaches it to a
GitHub release and commits the new version to `manifest.json` on the default branch.

To release:

1. Set the same version in `Directory.Build.props` and `build.yaml`, and write the `changelog` in
   `build.yaml` (it becomes the release notes and the catalog's changelog).
2. Commit and push, then tag and push the tag:

   ```powershell
   git tag v0.5.0.0
   git push origin v0.5.0.0
   ```

The release workflow pushes to the default branch. If that branch is protected, let
`github-actions[bot]` bypass the rule, or move `manifest.json` to a separate unprotected branch and
point the repository URL at it. `python scripts/package.py build` also works locally; the zip lands
in `artifacts/`.

## API

| Endpoint | Who | What |
| --- | --- | --- |
| `GET /MlRecommendations/ForYou?type=Movie&limit=20[&userId=]` | any user (others' picks: admins only) | Personalised picks, `QueryResult<BaseItemDto>` |
| `GET /MlRecommendations/Explain?itemId=&candidateId=` | any user | Shared features behind a similarity score |
| `GET /MlRecommendations/Status` | admins | Model size, training time, last error |

## Evaluation

There are no ratings to score against, so `tools/Evaluation` measures proxies on a dump of a real
server made with `tools/dump_library.py`. The dump holds your library and watch history, so keep it
out of git.

```powershell
python -I tools/dump_library.py --server http://host:8096 --key-file key.txt --out library.json --user NAME
dotnet run --project tools/Evaluation -c Release -- library.json [--user NAME] [--probe TITLE]... [--gap HOURS] [--keep-bulk] [--embeddings FILE] [--tune] [--lsa] [--features] [--holdout] [--llm-export DIR]
```

The columns of the table below:

- franchise: the share of a collection's other titles (sequels, a studio's films) in each member's
  top 10 similar titles. Collections are not a model feature. It is a sanity check and saturates
  quickly.
- common-only: the share of top-10 similar movies (M) or series (S) that match only on features more
  than 3% of the library has ("Netflix", "TV-MA", "Drama", "2010s").
- rows M / S: when a user watched B right after A, is B in A's "Because you watched" row (top 20)?
- For you M / S: time-aware next-title prediction. For every title a user watched after their first
  five, the profile is rebuilt from what they had watched before it, everything in the library at
  that moment and not yet watched is ranked, and it counts as a hit when the title is in the top 20.
  "+w/−l" counts the targets a version hits and 0.3.0.0 misses, and the reverse. Other users' plays
  count only when they are at least 12 hours older (`--gap HOURS`), because people who watch
  together on separate accounts log the same play minutes apart, which the plugin could not have
  known beforehand. Titles marked as played in bulk (three or more logged less than two minutes
  apart) stay in the history but are not targets: they are logged in the list's order, usually
  alphabetical, so "the next title" would be the next letter (`--keep-bulk` counts them anyway).

`--holdout` uses those bulk-marked titles for a taste test instead: it hides each in turn and looks
for it in the top 20 from the rest of the history, with no new-arrival boost or household bonus.
`--features` scores candidate signals alone, added to the shipped formula and blended by a fitted
model, choosing on the older half of the history and checking on the newer half.

On one household server (about 1,000 titles, 5 users, 222 movie and 80 series targets, plus 355
bulk-marked plays):

| | franchise | common-only M / S | rows M / S | For you M | For you S |
| --- | --- | --- | --- | --- | --- |
| random | | | | 3.1% | 19.2% |
| by community rating | | | | 4.5% | 28.7% |
| newest first | | | | 36.9% | 53.7% |
| what the rest of the household watched | | | | 5.4% | 37.5% |
| 0.1.0.0 | 99.4% | 47.9% / 69.8% | 18.7% / 26.0% | 13.1% | 27.5% |
| 0.2.0.0 | 95.0% | 33.2% / 53.3% | 18.7% / 18.2% | 19.8% | 30.0% |
| 0.3.0.0 | 98.4% | 28.8% / 51.9% | 21.5% / 23.4% | 19.8% | 30.0% |
| 0.4.0.0 (not released) | 98.4% | 28.8% / 51.9% | 27.4% / 37.7% | 40.1% (+52/−7) | 48.7% (+16/−1) |
| 0.5.0.0 | 98.4% | 28.8% / 51.9% | 27.9% / 41.6% | 44.6% (+60/−5) | 51.2% (+18/−1) |

Taking one part out at a time: without the collection bonus For You movies drop to 40.1%, without the
new-arrival boost to 25.7% (series 33.8%), and with 0.3's half-lives to 42.3%. Without the household
bonus series drop to 47.5% and movies stay where they are. For series, "newest first" alone is level
with the plugin (53.7% against 51.2%, a difference of two targets). In the hold-out test 0.5.0.0
finds 61% of the hidden titles and 0.3.0.0 and 0.4.0.0 find 37%: people mark whole sagas at once,
and the collection bonus finds the missing film.

Tried and not shipped (details in [docs/DESIGN.md](docs/DESIGN.md#what-did-not-work)): production
country as a feature, titles abandoned half-way as negative feedback, a diversity re-rank, a stronger
household bonus, latent semantic analysis, co-watching, item-kNN and best-single-match taste, plays
decaying by date, weights fitted by search, and a blend of all the signals fitted by logistic
regression. The last two overfit or optimise the wrong objective, and score worse on the newer half of
the history than the hand-set weights. Three later experiments did not beat the plugin either:
overview embeddings from two multilingual sentence models (`tools/embed_overviews.py`), collaborative
vectors borrowed from MovieLens 32M (`tools/movielens_vectors.py`), and Claude re-ranking the top 100
(17 hits against the plugin's 15 on 38 cases).

## Status

Preview. It compiles against 12.4.0 with the template's analyzers treating warnings as errors, the
engine has unit tests, and it runs on a live Jellyfin 12.4 server with about 1,000 titles, where
training takes about a second.

## License

[MIT](LICENSE).
