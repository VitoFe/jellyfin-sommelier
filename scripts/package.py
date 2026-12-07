"""Builds the plugin zip and keeps the Jellyfin plugin repository manifest (manifest.json) up to date.

    python scripts/package.py build [--tag v0.5.0.0]
        Builds the plugin (Release), checks that build.yaml, Directory.Build.props and the tag agree on the
        version, and writes artifacts/sommelier_<version>.zip (the DLL, the logo and a meta.json, so the zip
        also works for a manual install) plus artifacts/package.json describing it.

    python scripts/package.py manifest --source-url URL --image-url URL [--owner NAME] [--manifest manifest.json]
        Adds the version described by artifacts/package.json to manifest.json, replacing an entry with the
        same version. Jellyfin reads the manifest as a list of packages, each with its versions.

    python scripts/package.py notes
        Prints the changelog of the version in build.yaml (for release notes).

Only the standard library is used, so it runs the same locally and on GitHub's runners.
"""
import argparse
import hashlib
import json
import re
import subprocess
import sys
import zipfile
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ARTIFACTS = ROOT / "artifacts"
PROJECT = ROOT / "Jellyfin.Plugin.MlRecommendations" / "Jellyfin.Plugin.MlRecommendations.csproj"
LOGO = ROOT / "assets" / "logo.svg"
# Zip entries get a fixed time so the same build gives the same checksum.
ZIP_TIME = (2020, 1, 1, 0, 0, 0)


def read_build_yaml():
    """Reads the flat build.yaml used by jprm: quoted scalars, folded (>) blocks and one string list."""
    meta, key, block, items = {}, None, None, None
    for line in (ROOT / "build.yaml").read_text(encoding="utf-8").splitlines():
        if block is not None:
            if line.startswith("  ") or not line.strip():
                block.append(line.strip())
                continue
            meta[key] = " ".join(part for part in block if part).strip()
            block = None
        if items is not None:
            if line.startswith("- "):
                items.append(line[2:].strip().strip('"'))
                continue
            meta[key] = items
            items = None
        match = re.match(r"^(\w+):\s*(.*)$", line)
        if not match:
            continue
        key, value = match.groups()
        if value == ">":
            block = []
        elif value == "":
            items = []
        else:
            meta[key] = value.strip().strip('"')
    if block is not None:
        meta[key] = " ".join(part for part in block if part).strip()
    if items is not None:
        meta[key] = items
    return meta


def props_version():
    text = (ROOT / "Directory.Build.props").read_text(encoding="utf-8")
    return re.search(r"<Version>([^<]+)</Version>", text).group(1).strip()


def build(args):
    meta = read_build_yaml()
    version = meta["version"]
    if props_version() != version:
        sys.exit(f"Directory.Build.props says {props_version()}, build.yaml says {version}: make them agree.")
    if args.tag and args.tag.lstrip("v") != version:
        sys.exit(f"Tag {args.tag} does not match version {version} in build.yaml.")

    subprocess.run(["dotnet", "build", str(PROJECT), "-c", "Release", "--nologo"], check=True)
    output = PROJECT.parent / "bin" / "Release" / meta["framework"]

    timestamp = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    plugin_meta = {
        "category": meta["category"],
        "changelog": meta["changelog"],
        "description": meta["description"],
        "guid": meta["guid"],
        "name": meta["name"],
        "overview": meta["overview"],
        "owner": meta["owner"],
        "targetAbi": meta["targetAbi"],
        "timestamp": timestamp,
        "version": version,
        "status": "Active",
        "autoUpdate": True,
        "imagePath": LOGO.name,
        "assemblies": [],
    }

    ARTIFACTS.mkdir(exist_ok=True)
    zip_path = ARTIFACTS / f"{meta['name'].lower().replace(' ', '-')}_{version}.zip"
    files = [(output / name, name) for name in meta["artifacts"]] + [(LOGO, LOGO.name)]
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as archive:
        for source, name in files:
            info = zipfile.ZipInfo(name, ZIP_TIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            archive.writestr(info, source.read_bytes())
        info = zipfile.ZipInfo("meta.json", ZIP_TIME)
        info.compress_type = zipfile.ZIP_DEFLATED
        info.external_attr = 0o644 << 16
        archive.writestr(info, json.dumps(plugin_meta, indent=2, ensure_ascii=False) + "\n")

    package = {
        "zip": zip_path.name,
        # Jellyfin checks downloads against an MD5 checksum.
        "checksum": hashlib.md5(zip_path.read_bytes()).hexdigest(),
        "timestamp": timestamp,
        **{k: meta[k] for k in ("guid", "name", "version", "targetAbi", "overview", "description", "owner", "category", "changelog")},
    }
    (ARTIFACTS / "package.json").write_text(json.dumps(package, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{zip_path.relative_to(ROOT)}  md5 {package['checksum']}")


def manifest(args):
    package = json.loads((ARTIFACTS / "package.json").read_text(encoding="utf-8"))
    path = Path(args.manifest)
    repo = json.loads(path.read_text(encoding="utf-8")) if path.exists() and path.read_text(encoding="utf-8").strip() else []

    entry = next((p for p in repo if p.get("guid") == package["guid"]), None)
    if entry is None:
        entry = {"guid": package["guid"], "versions": []}
        repo.append(entry)

    # The newest release describes the plugin in the catalog.
    entry.update({k: package[k] for k in ("name", "description", "overview", "owner", "category")})
    if args.owner:
        entry["owner"] = args.owner
    entry["imageUrl"] = args.image_url
    versions = [v for v in entry.get("versions", []) if v.get("version") != package["version"]]
    versions.append({
        "version": package["version"],
        "changelog": package["changelog"],
        "targetAbi": package["targetAbi"],
        "sourceUrl": args.source_url,
        "checksum": package["checksum"],
        "timestamp": package["timestamp"],
    })
    versions.sort(key=lambda v: tuple(int(x) for x in v["version"].split(".")), reverse=True)
    entry["versions"] = versions

    # Keep the key order Jellyfin's own manifests use, for readable diffs.
    order = ["guid", "name", "description", "overview", "owner", "category", "imageUrl", "versions"]
    repo = [{k: p[k] for k in order if k in p} | {k: v for k, v in p.items() if k not in order} for p in repo]
    path.write_text(json.dumps(repo, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"{path.name}: {package['name']} {package['version']} -> {args.source_url}")


def notes(_args):
    print(read_build_yaml()["changelog"])


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    b = commands.add_parser("build")
    b.add_argument("--tag", help="Release tag; must match the version (a leading v is ignored).")
    b.set_defaults(func=build)
    m = commands.add_parser("manifest")
    m.add_argument("--source-url", required=True, help="Where Jellyfin downloads the zip.")
    m.add_argument("--image-url", required=True, help="The logo shown in the plugin catalog.")
    m.add_argument("--manifest", default=str(ROOT / "manifest.json"))
    m.add_argument("--owner", help="Shown as the developer in the catalog; defaults to owner in build.yaml.")
    m.set_defaults(func=manifest)
    n = commands.add_parser("notes")
    n.set_defaults(func=notes)
    args = parser.parse_args()
    args.func(args)


if __name__ == "__main__":
    main()
