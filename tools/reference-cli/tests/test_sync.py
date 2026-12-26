from __future__ import annotations

import json
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

from archivemediadrive import sync as sync_module
from archivemediadrive.ia import IAError, ResolvedSource
from archivemediadrive.model import AppConfig, Paths, ServeConfig, Source
from archivemediadrive.sync import _atomic_write, synchronize


class SynchronizeTests(unittest.TestCase):
    def test_resolves_sources_in_parallel_and_preserves_config_order(self) -> None:
        sources = tuple(
            Source(f"Source {index}", "search", f"collection:coll{index}", f"Path{index}")
            for index in range(4)
        )
        config = AppConfig(sources=sources, serve=ServeConfig())
        active = 0
        max_active = 0
        lock = threading.Lock()
        delays = {source.name: 0.08 - (index * 0.02) for index, source in enumerate(sources)}

        def fake_resolve_source(source: Source, *, ia_binary: str = "ia") -> ResolvedSource:
            nonlocal active, max_active
            with lock:
                active += 1
                max_active = max(max_active, active)
            time.sleep(delays[source.name])
            with lock:
                active -= 1
            return ResolvedSource(source, (f"item-{source.path}",))

        with tempfile.TemporaryDirectory() as directory, patch.object(sync_module, "resolve_source", new=fake_resolve_source):
            resolved = synchronize(config, Paths(Path(directory)))
            catalog = json.loads((Path(directory) / "catalog.json").read_text(encoding="utf-8"))

        self.assertGreater(max_active, 1)
        self.assertEqual([result.source.name for result in resolved], [source.name for source in sources])
        self.assertEqual(
            [entry["name"] for entry in catalog["sources"]],
            [source.name for source in sources],
        )

    def test_resolution_error_follows_config_order(self) -> None:
        first = Source("First", "search", "collection:first", "First")
        second = Source("Second", "search", "collection:second", "Second")
        config = AppConfig(sources=(first, second), serve=ServeConfig())

        def fake_resolve_source(source: Source, *, ia_binary: str = "ia") -> ResolvedSource:
            if source is first:
                time.sleep(0.03)
                raise IAError("first failure")
            raise IAError("second failure")

        with tempfile.TemporaryDirectory() as directory, patch.object(sync_module, "resolve_source", new=fake_resolve_source):
            with self.assertRaisesRegex(IAError, "first failure"):
                synchronize(config, Paths(Path(directory)))

    def test_failure_prevents_unstarted_sources_from_running(self) -> None:
        sources = tuple(
            Source(f"Source {index}", "search", f"collection:coll{index}", f"Path{index}")
            for index in range(6)
        )
        config = AppConfig(sources=sources, serve=ServeConfig())
        started: list[str] = []
        lock = threading.Lock()

        def fake_resolve_source(source: Source, *, ia_binary: str = "ia") -> ResolvedSource:
            with lock:
                started.append(source.name)
            if source is sources[0]:
                raise IAError("first failure")
            time.sleep(0.02)
            return ResolvedSource(source, (f"item-{source.path}",))

        with tempfile.TemporaryDirectory() as directory, patch.object(sync_module, "resolve_source", new=fake_resolve_source):
            with self.assertRaisesRegex(IAError, "first failure"):
                synchronize(config, Paths(Path(directory)))

        self.assertEqual(set(started), {source.name for source in sources[:4]})

    def test_resolution_stays_bounded(self) -> None:
        sources = tuple(
            Source(f"Source {index}", "search", f"collection:coll{index}", f"Path{index}")
            for index in range(12)
        )
        config = AppConfig(sources=sources, serve=ServeConfig())
        active = 0
        max_active = 0
        lock = threading.Lock()

        def fake_resolve_source(source: Source, *, ia_binary: str = "ia") -> ResolvedSource:
            nonlocal active, max_active
            with lock:
                active += 1
                max_active = max(max_active, active)
            time.sleep(0.02)
            with lock:
                active -= 1
            return ResolvedSource(source, (f"item-{source.path}",))

        with tempfile.TemporaryDirectory() as directory, patch.object(sync_module, "resolve_source", new=fake_resolve_source):
            synchronize(config, Paths(Path(directory)))

        self.assertLessEqual(max_active, 4)


class AtomicWriteTests(unittest.TestCase):
    def test_replaces_content_without_leaving_temporary_files(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target = root / "catalog.json"
            _atomic_write(target, "first")
            _atomic_write(target, "second")
            self.assertEqual(target.read_text(encoding="utf-8"), "second")
            self.assertEqual([path for path in root.iterdir() if path != target], [])

    def test_cleans_up_and_preserves_target_when_replace_fails(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            target = root / "catalog.json"
            target.write_text("original", encoding="utf-8")
            with patch("archivemediadrive.sync.os.replace", side_effect=OSError("replace failed")):
                with self.assertRaisesRegex(OSError, "replace failed"):
                    _atomic_write(target, "updated")
            self.assertEqual(target.read_text(encoding="utf-8"), "original")
            self.assertEqual([path for path in root.iterdir() if path != target], [])


if __name__ == "__main__":
    unittest.main()
