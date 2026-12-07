"""Collaborative vectors borrowed from MovieLens, for the evaluation harness's --embeddings: titles watched by the same
MovieLens users end up close.

    pip install numpy pandas scipy
    python tools/movielens_vectors.py ml-32m_dir library.json out.json

ml-32m_dir is the MovieLens 32M dataset (https://grouplens.org/datasets/movielens/32m/; its licence allows research use,
not redistribution, so it is not bundled). Any rating counts as watched, each user's ratings weighted by 1/sqrt(how many
they rated); a truncated SVD (k=128) of the movie x user matrix of movies with at least 20 ratings gives unit vectors,
matched to the library's movies by TMDb id, then IMDb id. The plugin does not use these vectors; the results are in
docs/DESIGN.md.
"""
import json
import sys
import time
from pathlib import Path

import numpy as np
import pandas as pd
from scipy.sparse import csr_matrix
from scipy.sparse.linalg import svds

K = 128
MIN_RATINGS = 20


def main():
    src, library, out = sys.argv[1], sys.argv[2], sys.argv[3]
    start = time.time()
    ratings = pd.read_csv(f"{src}/ratings.csv", usecols=["userId", "movieId"], dtype={"userId": np.int32, "movieId": np.int32})
    links = pd.read_csv(f"{src}/links.csv", dtype={"movieId": np.int32, "imdbId": str, "tmdbId": "Int64"})
    counts = ratings["movieId"].value_counts()
    ratings = ratings[ratings["movieId"].isin(counts[counts >= MIN_RATINGS].index)]

    movie_codes, movies = pd.factorize(ratings["movieId"])
    user_codes, users = pd.factorize(ratings["userId"])
    activity = np.bincount(user_codes).astype(np.float32)
    matrix = csr_matrix((1.0 / np.sqrt(activity[user_codes]), (movie_codes, user_codes)), shape=(len(movies), len(users)), dtype=np.float32)
    u, s, _ = svds(matrix, k=K)
    vectors = u * s
    vectors /= np.maximum(np.linalg.norm(vectors, axis=1, keepdims=True), 1e-9)
    print(f"{len(movies):,} MovieLens movies, SVD k={K}, {time.time() - start:.0f} s")

    by_movie = links.set_index("movieId")
    by_tmdb = {str(int(t)): i for i, t in enumerate(by_movie["tmdbId"].reindex(movies)) if not pd.isna(t)}
    by_imdb = {f"tt{m}": i for i, m in enumerate(by_movie["imdbId"].reindex(movies)) if not pd.isna(m)}
    dump = json.loads(Path(library).read_text(encoding="utf-8"))
    found, total = {}, 0
    for item in dump["items"]:
        if item["kind"] != "Movie":
            continue
        total += 1
        ids = item.get("providerIds") or {}
        row = by_tmdb.get(str(ids.get("Tmdb") or ""), by_imdb.get(ids.get("Imdb") or ""))
        if row is not None:
            found[item["id"]] = [round(float(x), 5) for x in vectors[row]]
    Path(out).write_text(json.dumps({"model": f"movielens-32m-svd{K}", "variant": "collaborative", "embeddings": found}), encoding="utf-8")
    print(f"{len(found)} of {total} library movies matched -> {out}")


if __name__ == "__main__":
    main()
