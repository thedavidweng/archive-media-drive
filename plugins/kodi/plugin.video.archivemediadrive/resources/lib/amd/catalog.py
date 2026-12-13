from __future__ import annotations

import time

from .cache import clear_item_caches, load_cache, load_item_cache, save_cache, save_item_cache
from .settings import load_sources


def _files_to_dicts(files) -> list[dict]:
    return [{"name": f.name, "size": f.size, "format": f.format} for f in files]


def _dicts_to_files(dicts) -> list:
    from .ia_client import IaFile

    return [IaFile(name=f["name"], size=f["size"], format=f["format"]) for f in dicts]


def _source_query(source: dict) -> str:
    kind = source.get("kind", "")
    value = source.get("value", "")
    if kind == "collection":
        return f"collection:{value}"
    if kind == "favorites":
        owner = value[4:] if value.startswith("fav-") else value
        return f"collection:fav-{owner}"
    return value


def _resolve_source(addon, ia_client, source: dict, xbmcgui, force: bool = False) -> dict:
    refresh_minutes = source.get("refreshMinutes", source.get("refresh_minutes", 360))
    if not force:
        cached = load_cache(addon, source["id"], refresh_minutes)
        if cached:
            return cached

    if source["kind"] == "item":
        files_data = None if force else load_item_cache(addon, source["id"], source["value"], refresh_minutes)
        if files_data is None:
            files = ia_client.get_item(source["value"]).files
            files_data = _files_to_dicts(files)
            save_item_cache(addon, source["id"], source["value"], files_data)
        data = {
            "resolvedAt": int(time.time()),
            "source": source,
            "results": [{"identifier": source["value"], "title": source["name"]}],
            "items": {source["value"]: files_data},
        }
    else:
        progress = xbmcgui.DialogProgress()
        progress.create("ArchiveMediaDrive", f"Loading {source['name']}")
        results = []
        try:
            for i, result in enumerate(ia_client.search(_source_query(source))):
                if progress.iscanceled():
                    break
                if i % 100 == 0:
                    progress.update(0, f"{i} results")
                title = getattr(result, "title", None) or result.identifier
                results.append({"identifier": result.identifier, "title": title})
        finally:
            progress.close()

        data = {
            "resolvedAt": int(time.time()),
            "source": source,
            "results": results,
            "items": {},
        }

    cache_data = {**data, "items": {}} if source["kind"] == "item" else data
    save_cache(addon, source["id"], cache_data)
    if force and source["kind"] != "item":
        clear_item_caches(addon, source["id"])
    return data


def _get_item_files(addon, ia_client, identifier: str, source_id: str):
    if source_id:
        source = next((s for s in load_sources(addon) if s.get("id") == source_id), None)
        if source:
            refresh_minutes = source.get("refreshMinutes", source.get("refresh_minutes", 360))
            cached = load_item_cache(addon, source_id, identifier, refresh_minutes)
            if cached is not None:
                return _dicts_to_files(cached)
            files = ia_client.get_item(identifier).files
            save_item_cache(addon, source_id, identifier, _files_to_dicts(files))
            return files

    return ia_client.get_item(identifier).files


def collect_entries(files, current_path: str) -> list[tuple[str, bool, str]]:
    prefix = f"{current_path}/" if current_path else ""
    dirs: dict[str, str] = {}
    file_entries: list[tuple[str, str]] = []

    for f in files:
        name = f.name
        is_format_dir = (f.format or "").lower() in ("directory",) or name.endswith("/")
        rel = name.rstrip("/") if is_format_dir else name

        if prefix and not rel.startswith(prefix):
            continue
        remainder = rel[len(prefix):]
        if not remainder:
            continue

        slash_idx = remainder.find("/")
        if slash_idx >= 0:
            dir_name = remainder[:slash_idx]
            if dir_name not in dirs:
                dirs[dir_name] = f"{prefix}{dir_name}"
        elif is_format_dir:
            dirs[remainder] = rel
        else:
            file_entries.append((remainder, rel))

    result = [(name, True, path) for name, path in sorted(dirs.items())]
    result += [(name, False, rel) for name, rel in sorted(file_entries)]
    return result


_collect_entries = collect_entries
