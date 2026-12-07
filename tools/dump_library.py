"""Dumps what the recommender sees from a Jellyfin server into a JSON file for offline evaluation.

    python -I tools/dump_library.py --server http://host:8096 --key-file key.txt --out library.json --user NAME ...

The output holds your library metadata and the named users' watch history: keep it private, never commit it.
The API key is read from a file and never printed.
"""
import argparse
import json
import urllib.parse
import urllib.request
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--key-file", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--user", action="append", default=[], help="User name whose history to include; repeatable.")
    args = parser.parse_args()

    key = Path(args.key_file).read_text(encoding="utf-8-sig").strip()

    def get(path, **params):
        url = args.server.rstrip("/") + path + ("?" + urllib.parse.urlencode(params) if params else "")
        req = urllib.request.Request(url, headers={"Authorization": f'MediaBrowser Token="{key}"'})
        with urllib.request.urlopen(req, timeout=300) as resp:
            return json.loads(resp.read())

    users = {u["Name"]: u["Id"] for u in get("/Users")}
    admin_id = next(u["Id"] for u in get("/Users") if u["Policy"]["IsAdministrator"])

    raw = get("/Items", userId=admin_id, Recursive="true", IncludeItemTypes="Movie,Series", IsVirtualItem="false",
              Fields="Genres,Tags,Studios,People,Overview,OfficialRating,ProductionYear,DateCreated,ProductionLocations,ProviderIds,OriginalTitle")["Items"]
    # Episodes per series, from one listing of every episode.
    episode_total = {}
    for ep in get("/Items", userId=admin_id, Recursive="true", IncludeItemTypes="Episode", IsVirtualItem="false",
                  EnableImages="false", EnableUserData="false", Fields="")["Items"]:
        if ep.get("SeriesId"):
            episode_total[ep["SeriesId"]] = episode_total.get(ep["SeriesId"], 0) + 1
    items = []
    for i in raw:
        people = i.get("People") or []
        items.append({
            "id": i["Id"],
            "kind": i["Type"],
            "name": i["Name"],
            "genres": i.get("Genres") or [],
            "tags": i.get("Tags") or [],
            "studios": [s["Name"] for s in i.get("Studios") or []],
            "directors": [p["Name"] for p in people if p.get("Type") == "Director"],
            "writers": [p["Name"] for p in people if p.get("Type") == "Writer"],
            "actors": [p["Name"] for p in people if p.get("Type") in ("Actor", "GuestStar")],
            "overview": i.get("Overview"),
            "year": i.get("ProductionYear"),
            "officialRating": i.get("OfficialRating"),
            "communityRating": i.get("CommunityRating"),
            "criticRating": i.get("CriticRating"),
            "dateCreated": i.get("DateCreated"),
            "countries": i.get("ProductionLocations") or [],
            "episodeCount": episode_total.get(i["Id"]) if i["Type"] == "Series" else None,
            "originalTitle": i.get("OriginalTitle"),
            # TMDb / IMDb / TVDb ids, to match titles with public datasets.
            "providerIds": {k: v for k, v in (i.get("ProviderIds") or {}).items() if k in ("Tmdb", "Imdb", "Tvdb") and v},
        })

    collections = []
    for box in get("/Items", userId=admin_id, Recursive="true", IncludeItemTypes="BoxSet")["Items"]:
        children = get("/Items", userId=admin_id, ParentId=box["Id"])["Items"]
        ids = [c["Id"] for c in children if c["Type"] in ("Movie", "Series")]
        if len(ids) >= 2:
            collections.append({"name": box["Name"], "items": ids})

    histories = {}
    for name in args.user:
        uid = users[name]
        movies = get("/Items", userId=uid, Recursive="true", IncludeItemTypes="Movie", IsPlayed="true",
                     SortBy="DatePlayed", SortOrder="Descending", Limit=300)["Items"]
        episodes = get("/Items", userId=uid, Recursive="true", IncludeItemTypes="Episode", IsPlayed="true",
                       SortBy="DatePlayed", SortOrder="Descending", Limit=3000)["Items"]
        series_order, series_count, series_date = [], {}, {}
        for ep in episodes:
            sid = ep.get("SeriesId")
            if not sid:
                continue
            if sid not in series_count:
                series_order.append(sid)
                series_date[sid] = (ep.get("UserData") or {}).get("LastPlayedDate")
            series_count[sid] = series_count.get(sid, 0) + 1
        # Started but not finished: movies and episodes with a resume point.
        resumable = get("/Items", userId=uid, Recursive="true", IncludeItemTypes="Movie,Episode", Filters="IsResumable",
                        SortBy="DatePlayed", SortOrder="Descending", Limit=500, EnableImages="false")["Items"]
        favorites = get("/Items", userId=uid, Recursive="true", IncludeItemTypes="Movie,Series", IsFavorite="true")["Items"]
        accessible = get("/Items", userId=uid, Recursive="true", IncludeItemTypes="Movie,Series", IsVirtualItem="false",
                         EnableImages="false", Fields="")["Items"]
        histories[name] = {
            "movies": [m["Id"] for m in movies],
            "movieDates": [(m.get("UserData") or {}).get("LastPlayedDate") for m in movies],
            "series": [{"id": s, "episodes": series_count[s], "date": series_date[s]} for s in series_order],
            "resumable": [{
                "id": r["Id"],
                "seriesId": r.get("SeriesId"),
                "date": (r.get("UserData") or {}).get("LastPlayedDate"),
                "percent": (r.get("UserData") or {}).get("PlayedPercentage"),
            } for r in resumable],
            "favorites": [f["Id"] for f in favorites],
            "accessible": [a["Id"] for a in accessible],
        }

    Path(args.out).write_text(json.dumps({"items": items, "collections": collections, "histories": histories}), encoding="utf-8")
    print(f"items={len(items)} collections={len(collections)} users={list(histories)} -> {args.out}")


if __name__ == "__main__":
    main()
