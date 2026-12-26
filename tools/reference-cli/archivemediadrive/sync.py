from __future__ import annotations

import json
import os
import tempfile
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path

from .ia import ResolvedSource, resolve_source
from .model import AppConfig, Paths
from .rclone import render_config

_MAX_SOURCE_WORKERS = 4


def catalog_payload(resolved: tuple[ResolvedSource, ...]) -> dict[str, object]:
    return {
        "schemaVersion": 1,
        "generatedAt": datetime.now(timezone.utc).isoformat(),
        "sources": [
            {
                "name": result.source.name,
                "kind": result.source.kind,
                "value": result.source.value,
                "path": result.source.path,
                "identifiers": list(result.identifiers),
            }
            for result in resolved
        ],
    }


def synchronize(config: AppConfig, paths: Paths, *, ia_binary: str = "ia") -> tuple[ResolvedSource, ...]:
    resolved = _resolve_sources(config, ia_binary=ia_binary)
    paths.state_dir.mkdir(parents=True, exist_ok=True)

    catalog = json.dumps(catalog_payload(resolved), indent=2, ensure_ascii=False) + "\n"
    rclone_config = render_config(resolved, library_remote=config.serve.remote_name)

    _atomic_write(paths.catalog, catalog)
    _atomic_write(paths.rclone_config, rclone_config)
    return resolved


def _resolve_sources(config: AppConfig, *, ia_binary: str) -> tuple[ResolvedSource, ...]:
    if not config.sources:
        return ()
    if len(config.sources) == 1:
        return (resolve_source(config.sources[0], ia_binary=ia_binary),)
    max_workers = min(_MAX_SOURCE_WORKERS, len(config.sources))
    with ThreadPoolExecutor(max_workers=max_workers) as executor:
        futures = [executor.submit(resolve_source, source, ia_binary=ia_binary) for source in config.sources]
        return tuple(future.result() for future in futures)


def _atomic_write(path: Path, content: str) -> None:
    descriptor, temporary_name = tempfile.mkstemp(
        dir=path.parent,
        prefix=f".{path.name}.",
        suffix=".tmp",
    )
    temporary = Path(temporary_name)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
            handle.write(content)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    except BaseException:
        try:
            temporary.unlink(missing_ok=True)
        except OSError:
            pass
        raise
