from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from archivemediadrive.ia import ResolvedSource
from archivemediadrive.model import Source
from archivemediadrive.rclone import RcloneError, mount_command, render_config, webdav_command


class RcloneTests(unittest.TestCase):
    def test_render_preserves_all_item_files_by_mounting_item_root(self) -> None:
        source = Source("Favorites", "favorites", "david", "Favorites")
        text = render_config(
            (ResolvedSource(source, ("item-a", "item-b")),),
            library_remote="archive-media-drive",
        )
        self.assertIn("[archive-media-drive-src-0]", text)
        self.assertIn('"item-a=archive-media-drive-ia:item-a"', text)
        self.assertIn('"Favorites=archive-media-drive-src-0:"', text)
        self.assertNotIn("filter", text.lower())

    def test_render_merges_sources_sharing_a_path(self) -> None:
        first = Source("Fav A", "favorites", "david", "Favorites")
        second = Source("Fav B", "favorites", "other", "Favorites")
        text = render_config(
            (
                ResolvedSource(first, ("item-a",)),
                ResolvedSource(second, ("item-b",)),
            ),
            library_remote="archive-media-drive",
        )
        self.assertEqual(text.count("type = combine"), 2)
        self.assertIn('"item-a=archive-media-drive-ia:item-a"', text)
        self.assertIn('"item-b=archive-media-drive-ia:item-b"', text)
        self.assertIn('"Favorites=archive-media-drive-src-0:"', text)

    def test_render_rejects_duplicate_virtual_paths(self) -> None:
        source = Source("Favorites", "favorites", "david", "Favorites")
        with self.assertRaises(RcloneError):
            render_config(
                (
                    ResolvedSource(source, ("item-a",)),
                    ResolvedSource(source, ("item-a",)),
                ),
                library_remote="archive-media-drive",
            )

    def test_render_rejects_catalog_above_library_item_limit(self) -> None:
        source = Source("Favorites", "favorites", "david", "Favorites")
        identifiers = tuple(f"item-{i:04d}" for i in range(201))
        with self.assertRaises(RcloneError) as ctx:
            render_config(
                (ResolvedSource(source, identifiers),),
                library_remote="archive-media-drive",
            )
        self.assertIn("200", str(ctx.exception))

    def test_render_accepts_catalog_at_library_item_limit(self) -> None:
        source = Source("Favorites", "favorites", "david", "Favorites")
        identifiers = tuple(f"item-{i:04d}" for i in range(200))
        text = render_config(
            (ResolvedSource(source, identifiers),),
            library_remote="archive-media-drive",
        )
        self.assertIn('"item-0199=archive-media-drive-ia:item-0199"', text)

    def test_webdav_command_preserves_option_order(self) -> None:
        with tempfile.TemporaryDirectory() as directory, patch.dict(
            os.environ,
            {"AMD_WEBDAV_USER": "user", "AMD_WEBDAV_PASS": "pass"},
            clear=True,
        ):
            config_path = Path(directory) / "rclone.conf"
            command = webdav_command(
                config_path=config_path,
                remote_name="archive-media-drive",
                address="127.0.0.1:8080",
                allow_public=False,
                extra_args=["--max-depth", "2"],
            )
        self.assertEqual(
            command,
            [
                "rclone",
                "serve",
                "webdav",
                "archive-media-drive:",
                "--config",
                str(config_path),
                "--read-only",
                "--addr",
                "127.0.0.1:8080",
                "--user",
                "user",
                "--pass",
                "pass",
                "--max-depth",
                "2",
            ],
        )

    def test_mount_command_uses_shared_config_options(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            config_path = Path(directory) / "rclone.conf"
            mountpoint = Path(directory) / "mount"
            command = mount_command(
                config_path=config_path,
                remote_name="archive-media-drive",
                mountpoint=mountpoint,
                extra_args=["--vfs-cache-mode", "writes"],
            )
        self.assertEqual(
            command,
            [
                "rclone",
                "mount",
                "archive-media-drive:",
                str(mountpoint),
                "--config",
                str(config_path),
                "--read-only",
                "--vfs-cache-mode",
                "writes",
            ],
        )

    def test_refuses_public_unauthenticated_bind(self) -> None:
        with tempfile.TemporaryDirectory() as directory, patch.dict(os.environ, {}, clear=True):
            with self.assertRaises(RcloneError):
                webdav_command(
                    config_path=Path(directory) / "rclone.conf",
                    remote_name="archive-media-drive",
                    address="0.0.0.0:8080",
                    allow_public=False,
                )


if __name__ == "__main__":
    unittest.main()
