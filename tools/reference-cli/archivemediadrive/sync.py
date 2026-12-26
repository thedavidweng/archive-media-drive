from __future__ import annotations

import json
import os
import tempfile
from concurrent.futures import FIRST_COMPLETED, Future, ThreadPoolExecutor, wait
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
    results: dict[int, ResolvedSource] = {}
    errors: dict[int, BaseException] = {}
    next_index = 0
    with ThreadPoolExecutor(max_workers=max_workers) as executor:
        futures: dict[Future[ResolvedSource], int] = {}

        def submit_waiting() -> None:
            nonlocal next_index
            while not errors and next_index < len(config.sources) and len(futures) < max_workers:
                future = executor.submit(resolve_source, config.sources[next_index], ia_binary=ia_binary)
                futures[future] = next_index
                next_index += 1

        submit_waiting()
        while futures:
            done, _ = wait(tuple(futures), return_when=FIRST_COMPLETED)
            for future in done:
                index = futures.pop(future)
                try:
                    results[index] = future.result()
                except BaseException as exc:
                    errors[index] = exc
            submit_waiting()

    if errors:
        raise errors[min(errors)]
    return tuple(results[index] for index in range(len(config.sources)))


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
