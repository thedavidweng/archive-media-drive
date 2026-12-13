from __future__ import annotations

import json
import os
import shutil
import tempfile
import time
from pathlib import Path

from .settings import _profile_dir
from .source import _ID_RE, _IDENTIFIER_RE, SourceError


def _cache_path(addon, source_id: str) -> Path:
    if not _ID_RE.fullmatch(source_id):
        raise SourceError(f"invalid source id: {source_id!r}")
    return _profile_dir(addon) / "cache" / f"{source_id}.json"


def _item_cache_path(addon, source_id: str, identifier: str) -> Path:
    cache_dir = _cache_path(addon, source_id).parent
    if not _IDENTIFIER_RE.fullmatch(identifier):
        raise SourceError(f"invalid Internet Archive identifier: {identifier!r}")
    return cache_dir / source_id / f"{identifier}.json"


def _write_json_atomic(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, temporary = tempfile.mkstemp(prefix=f".{path.name}.", dir=path.parent)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as handle:
            json.dump(data, handle, ensure_ascii=False, separators=(",", ":"))
        Path(temporary).replace(path)
    except Exception:
        Path(temporary).unlink(missing_ok=True)
        raise


def _fresh(data: dict, refresh_minutes: int) -> bool:
    return time.time() - data.get("resolvedAt", 0) <= refresh_minutes * 60


def load_cache(addon, source_id: str, refresh_minutes: int) -> dict | None:
    path = _cache_path(addon, source_id)
    if not path.exists():
        return None
    data = json.loads(path.read_text(encoding="utf-8"))
    if not _fresh(data, refresh_minutes):
        return None
    return data


def save_cache(addon, source_id: str, data: dict) -> None:
    _write_json_atomic(_cache_path(addon, source_id), data)


def load_item_cache(addon, source_id: str, identifier: str, refresh_minutes: int) -> list[dict] | None:
    path = _item_cache_path(addon, source_id, identifier)
    if not path.exists():
        return None
    data = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(data, dict) or not _fresh(data, refresh_minutes):
        return None
    files = data.get("files")
    return files if isinstance(files, list) else None


def save_item_cache(addon, source_id: str, identifier: str, files: list[dict]) -> None:
    data = {"resolvedAt": int(time.time()), "files": files}
    _write_json_atomic(_item_cache_path(addon, source_id, identifier), data)


def clear_item_caches(addon, source_id: str) -> None:
    shutil.rmtree(_cache_path(addon, source_id).parent / source_id, ignore_errors=True)


def clear_cache(addon, source_id: str) -> None:
    _cache_path(addon, source_id).unlink(missing_ok=True)
    clear_item_caches(addon, source_id)
