from __future__ import annotations

import argparse
import datetime
import hashlib
import json
import re
import zipfile
from pathlib import Path


def build_manifest(tag: str, zip_path: Path, manifest_path: Path, out_path: Path) -> None:
    match = re.fullmatch(r"jellyfin-v(\d+\.\d+\.\d+)", tag)
    if not match or zip_path.name != f"ArchiveMediaDrive.Jellyfin-{tag}.zip":
        raise ValueError("Jellyfin tag and ZIP filename do not match")
    if out_path.resolve() == manifest_path.resolve():
        raise ValueError("release manifest must be written outside the source template")

    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    entry = manifest[0]["versions"][0]
    if entry["version"] != match[1]:
        raise ValueError("Jellyfin manifest version does not match tag")
    if not re.fullmatch(r"\d+\.\d+\.\d+\.\d+", entry["targetAbi"]):
        raise ValueError("Jellyfin manifest targetAbi must contain four version parts")
    if any(entry.get(key) != "" for key in ("checksum", "sourceUrl", "timestamp")):
        raise ValueError("Jellyfin template must leave release fields blank")

    if not zipfile.is_zipfile(zip_path):
        raise ValueError("Jellyfin package must be a readable ZIP")

    # Jellyfin's catalog installer expects bare MD5 hex; release integrity uses separate SHA-256 sums.
    entry["checksum"] = hashlib.md5(zip_path.read_bytes(), usedforsecurity=False).hexdigest()
    entry["timestamp"] = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    entry["sourceUrl"] = (
        f"https://github.com/thedavidweng/ArchiveMediaDrive/releases/download/{tag}/{zip_path.name}"
    )
    out_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("tag")
    for name in ("zip_path", "manifest_path", "out_path"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    try:
        build_manifest(args.tag, args.zip_path, args.manifest_path, args.out_path)
    except (OSError, ValueError) as error:
        parser.exit(1, f"Jellyfin manifest: {error}\n")


if __name__ == "__main__":
    main()
