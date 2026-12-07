"""Embeds every title of a library dump with local multilingual sentence encoders, for the evaluation harness's --embeddings.

    pip install sentence-transformers
    python tools/embed_overviews.py library.json out_dir

Writes one JSON file per (model, text variant), {"model", "variant", "embeddings": {item id: [floats]}}: "overview" is the
overview alone, "rich" is title, genres, the first 12 tags and overview. The plugin does not use these embeddings; the
results are in docs/DESIGN.md.
"""
import json
import sys
import time
from pathlib import Path

from sentence_transformers import SentenceTransformer

MODELS = {
    "e5small": ("intfloat/multilingual-e5-small", "query: "),
    "minilm": ("sentence-transformers/paraphrase-multilingual-MiniLM-L12-v2", ""),
}


def texts(items, variant):
    out = {}
    for item in items:
        overview = (item.get("overview") or "").strip()
        if variant == "overview":
            if overview:
                out[item["id"]] = overview
        else:
            parts = [item["name"], ", ".join(item.get("genres") or []), ", ".join((item.get("tags") or [])[:12]), overview]
            out[item["id"]] = ". ".join(p for p in parts if p)
    return out


def main():
    dump = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    out_dir = Path(sys.argv[2])
    out_dir.mkdir(exist_ok=True)
    for key, (name, prefix) in MODELS.items():
        model = SentenceTransformer(name, device="cpu")
        for variant in ("overview", "rich"):
            by_id = texts(dump["items"], variant)
            ids = list(by_id)
            start = time.time()
            vectors = model.encode([prefix + by_id[i] for i in ids], batch_size=32, normalize_embeddings=True, show_progress_bar=False)
            path = out_dir / f"{key}-{variant}.json"
            path.write_text(json.dumps({
                "model": name,
                "variant": variant,
                "embeddings": {i: [round(float(x), 5) for x in v] for i, v in zip(ids, vectors)},
            }), encoding="utf-8")
            print(f"{path.name}: {len(ids)} titles, {vectors.shape[1]} dims, {time.time() - start:.0f} s")


if __name__ == "__main__":
    main()
