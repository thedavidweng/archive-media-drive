import json
import shutil
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import MagicMock, call, patch
from urllib.parse import parse_qs, urlparse

import xbmcstub

from resources.lib.amd.cache import clear_cache, load_cache, load_item_cache, save_cache, save_item_cache
from resources.lib.amd.router import _add_source, _delete_source, _edit_source, _refresh_source, _resolve_source, _source_menu, _test_source, build_plugin_url, run_with_handles
from resources.lib.amd.catalog import _get_item_files
from resources.lib.amd.settings import load_sources, save_sources
from resources.lib.amd.source import SourceError


class RouterTests(unittest.TestCase):
    def setUp(self) -> None:
        self._xbmcgui = MagicMock()
        self._xbmcplugin = MagicMock()
        self._xbmcaddon = MagicMock()
        self._modules = {
            "xbmcgui": self._xbmcgui,
            "xbmcplugin": self._xbmcplugin,
            "xbmcaddon": self._xbmcaddon,
        }
        self._xbmcgui.Dialog.return_value.select.return_value = -1
        self._xbmcgui.Dialog.return_value.input.return_value = ""
        self._xbmcgui.Dialog.return_value.yesno.return_value = False
        self._xbmcgui.DialogProgress.return_value.iscanceled.return_value = False

    def _run(self, route: str, extra_params: dict | None = None, sources=None, ia_items=None, profile: str | None = None) -> str:
        params = {"route": route}
        if extra_params:
            params.update(extra_params)
        query = "&".join(f"{k}={v}" for k, v in params.items())
        handle = 0
        argv = ["plugin://plugin.video.archivemediadrive/", str(handle), f"?{query}"]

        tmpdir = profile or tempfile.mkdtemp()
        if profile is None:
            self.addCleanup(shutil.rmtree, tmpdir)

        addon = MagicMock()
        addon.getSettingString.return_value = json.dumps(sources or [])
        addon.getAddonInfo.return_value = tmpdir
        self._xbmcaddon.Addon.return_value = addon
        self._addon = addon

        list_items = []

        def make_list_item(label):
            li = MagicMock()
            li.label = label
            li._props = {}
            li.setPath = MagicMock()
            li.setProperty = MagicMock(side_effect=lambda k, v: li._props.__setitem__(k, v))
            list_items.append(li)
            return li

        self._xbmcgui.ListItem.side_effect = make_list_item
        self._xbmcplugin.addDirectoryItem.side_effect = lambda h, url, item, is_dir: list_items.append((url, item, is_dir))

        with patch.dict("sys.modules", self._modules):
            run_with_handles(argv, ia_client=_make_ia_client(ia_items or {}))

        self._list_items = list_items
        return tmpdir

    def test_root_lists_configured_sources_as_folders(self) -> None:
        sources = [
            {"id": "prelinger", "name": "Prelinger", "kind": "collection", "value": "prelinger"},
            {"id": "tripdown", "name": "Trip Down", "kind": "item", "value": "TripDown1905"},
        ]
        self._run("root", sources=sources)

        self._xbmcplugin.endOfDirectory.assert_called_once_with(0, cacheToDisc=False)
        calls = self._xbmcplugin.addDirectoryItem.call_args_list
        self.assertEqual(len(calls), 3)
        labels = [c.args[2].label for c in calls]
        self.assertIn("Prelinger", labels)
        self.assertIn("Trip Down", labels)
        self.assertIn("Manage sources", labels)

    def test_manage_adds_source_with_kodi_input_signature(self) -> None:
        dialog = self._xbmcgui.Dialog.return_value
        dialog.select.side_effect = [0, 0]
        dialog.input.side_effect = lambda heading, defaultt="": {
            "Source name": "Test",
            "Item identifier or URL": "opensource",
        }.get(heading, defaultt)

        self._run("settings")

        profile = Path(self._xbmcaddon.Addon.return_value.getAddonInfo.return_value)
        sources = json.loads((profile / "sources.json").read_text())
        self.assertEqual(sources[0]["id"], "test")
        self.assertEqual(sources[0]["value"], "opensource")
        self.assertEqual(sources[0]["refreshMinutes"], 360)
        dialog.input.assert_has_calls([
            call("Source name"),
            call("Source ID", "test"),
            call("Item identifier or URL"),
            call("Refresh interval (minutes)", "360"),
        ])

    def test_manage_edits_selected_source(self) -> None:
        dialog = self._xbmcgui.Dialog.return_value
        dialog.select.side_effect = [1, 0, 0]
        dialog.input.side_effect = lambda heading, defaultt="": (
            "Updated" if heading == "Source name" else defaultt
        )
        sources = [{"id": "test", "name": "Test", "kind": "item", "value": "opensource"}]

        self._run("settings", sources=sources)

        profile = Path(self._xbmcaddon.Addon.return_value.getAddonInfo.return_value)
        saved = json.loads((profile / "sources.json").read_text())
        self.assertEqual(saved[0]["name"], "Updated")
        self.assertEqual(saved[0]["id"], "test")
        self.assertEqual(saved[0]["value"], "opensource")
        self.assertEqual(saved[0]["refreshMinutes"], 360)
        dialog.input.assert_has_calls([
            call("Source name", "Test"),
            call("Item identifier or URL", "opensource"),
            call("Refresh interval (minutes)", "360"),
        ])

    def test_source_route_lists_items_from_ia_search(self) -> None:
        sources = [{"id": "prelinger", "name": "Prelinger", "kind": "collection", "value": "prelinger"}]
        ia_items = {
            "search:collection:prelinger": [
                ("alpha", "Alpha Film"),
                ("beta", "Beta Film"),
            ]
        }
        self._run("source", extra_params={"source_id": "prelinger"}, sources=sources, ia_items=ia_items)

        calls = self._xbmcplugin.addDirectoryItem.call_args_list
        self.assertEqual(len(calls), 2)
        urls = [c.args[1] for c in calls]
        for url in urls:
            parsed = urlparse(url)
            qs = parse_qs(parsed.query)
            self.assertEqual(qs["route"], ["item"])

    def test_single_item_source_route_uses_per_item_cache(self) -> None:
        sources = [{"id": "test", "name": "Test", "kind": "item", "value": "item-one"}]
        ia_items = {"item:item-one": [{"name": "seed.mp4", "size": 10, "format": "MPEG4"}]}
        profile = self._run("source", extra_params={"source_id": "test"}, sources=sources, ia_items=ia_items)
        save_cache(self._addon, "test", {
            "resolvedAt": time.time(),
            "source": sources[0],
            "results": [{"identifier": "item-one", "title": "Test"}],
            "items": {"item-one": [{"name": "stale.mp4", "size": 10, "format": "MPEG4"}]},
        })
        save_item_cache(self._addon, "test", "item-one", [{"name": "fresh.mp4", "size": 10, "format": "MPEG4"}])

        self._run("source", extra_params={"source_id": "test"}, sources=sources, profile=profile)

        labels = [c.args[2].label for c in self._xbmcplugin.addDirectoryItem.call_args_list]
        self.assertIn("fresh.mp4", labels)
        self.assertNotIn("stale.mp4", labels)

    def test_item_route_preserves_non_playable_files(self) -> None:
        ia_items = {
            "item:TripDown1905": [
                {"name": "TripDown1905.mp4", "size": 1000, "format": "MPEG4"},
                {"name": "TripDown1905.srt", "size": 200, "format": "SubRip"},
                {"name": "thumbs", "size": 0, "format": "Directory"},
            ]
        }
        self._run("item", extra_params={"identifier": "TripDown1905"}, ia_items=ia_items)

        calls = self._xbmcplugin.addDirectoryItem.call_args_list
        self.assertEqual(len(calls), 3)
        labels = [c.args[2].label for c in calls]
        self.assertIn("TripDown1905.mp4", labels)
        self.assertIn("TripDown1905.srt", labels)
        self.assertIn("thumbs", labels)

    def test_play_route_resolves_to_archive_download_url(self) -> None:
        ia_items = {
            "item:TripDown1905": [
                {"name": "TripDown1905.mp4", "size": 1000, "format": "MPEG4"},
            ]
        }
        self._run("play", extra_params={"identifier": "TripDown1905", "file": "TripDown1905.mp4"}, ia_items=ia_items)

        self._xbmcplugin.setResolvedUrl.assert_called_once()
        call = self._xbmcplugin.setResolvedUrl.call_args
        item = call.args[2]
        item.setPath.assert_called_with("https://archive.org/download/TripDown1905/TripDown1905.mp4")

    def test_nested_paths_build_directory_tree_at_root(self) -> None:
        ia_items = {
            "item:NestedItem": [
                {"name": "video/main.mkv", "size": 5000, "format": "Matroska"},
                {"name": "video/sub/trailer.mp4", "size": 1000, "format": "MPEG4"},
                {"name": "thumbs/image.jpg", "size": 200, "format": "JPEG"},
                {"name": "readme.txt", "size": 10, "format": "Text"},
            ]
        }
        self._run("item", extra_params={"identifier": "NestedItem"}, ia_items=ia_items)

        calls = self._xbmcplugin.addDirectoryItem.call_args_list
        labels = [c.args[2].label for c in calls]
        self.assertIn("video", labels)
        self.assertIn("thumbs", labels)
        self.assertIn("readme.txt", labels)
        self.assertNotIn("main.mkv", labels)
        self.assertNotIn("image.jpg", labels)

    def test_nested_paths_drills_into_subdirectory(self) -> None:
        ia_items = {
            "item:NestedItem": [
                {"name": "video/main.mkv", "size": 5000, "format": "Matroska"},
                {"name": "video/sub/trailer.mp4", "size": 1000, "format": "MPEG4"},
                {"name": "thumbs/image.jpg", "size": 200, "format": "JPEG"},
            ]
        }
        self._run("item", extra_params={"identifier": "NestedItem", "path": "video"}, ia_items=ia_items)

        calls = self._xbmcplugin.addDirectoryItem.call_args_list
        labels = [c.args[2].label for c in calls]
        self.assertIn("..", labels)
        self.assertIn("main.mkv", labels)
        self.assertIn("sub", labels)
        self.assertNotIn("thumbs", labels)
        self.assertNotIn("image.jpg", labels)


class BuildPluginUrlTests(unittest.TestCase):
    def test_builds_url_with_route_and_params(self) -> None:
        url = build_plugin_url("item", {"identifier": "TripDown1905", "file": "x.mp4"})
        parsed = urlparse(url)
        self.assertEqual(parsed.scheme, "plugin")
        qs = parse_qs(parsed.query)
        self.assertEqual(qs["route"], ["item"])
        self.assertEqual(qs["identifier"], ["TripDown1905"])


class SourceMenuTests(unittest.TestCase):
    def test_actions_receive_the_selected_source_id(self) -> None:
        for index, name in enumerate(("_edit_source", "_delete_source", "_test_source", "_refresh_source")):
            with self.subTest(action=name), patch(f"resources.lib.amd.source_dialogs.{name}") as action:
                addon, gui, client = MagicMock(), MagicMock(), MagicMock()
                gui.Dialog.return_value.select.return_value = index
                _source_menu(addon, gui, {"id": "test", "name": "Test"}, client)
                args = action.call_args.args
                self.assertEqual(args[2] if index < 2 else args[3], {"source_id": "test"})


class SourceMutationTests(unittest.TestCase):
    def setUp(self) -> None:
        self.profile = tempfile.TemporaryDirectory()
        self.addCleanup(self.profile.cleanup)
        self.addon, self.gui = MagicMock(), MagicMock()
        self.addon.getAddonInfo.return_value = self.profile.name
        self.addon.getSettingString.return_value = ""
        self.source = {"id": "test", "name": "Test", "kind": "item", "value": "old"}
        save_sources(self.addon, [self.source])
        save_cache(self.addon, "test", {"resolvedAt": time.time(), "items": {"old": []}})

    def test_duplicate_id_is_not_added(self) -> None:
        dialog = self.gui.Dialog.return_value
        dialog.input.side_effect = ["Test", "test", "new", "360"]
        dialog.select.return_value = 0
        _add_source(self.addon, self.gui)
        self.assertEqual(load_sources(self.addon), [self.source])
        self.assertIsNotNone(load_cache(self.addon, "test", 360))
        dialog.notification.assert_called_with("ArchiveMediaDrive", "Source ID already exists")

    def test_edit_invalidates_cache_and_loads_new_item(self) -> None:
        dialog = self.gui.Dialog.return_value
        dialog.input.side_effect = ["Test", "new", "360"]
        dialog.select.return_value = 0
        _edit_source(self.addon, self.gui, {"source_id": "test"})
        self.assertIsNone(load_cache(self.addon, "test", 360))
        client = _make_ia_client({"item:new": [{"name": "new.mp4"}]})
        result = _resolve_source(self.addon, client, load_sources(self.addon)[0], self.gui)
        self.assertEqual(result["items"]["new"][0]["name"], "new.mp4")

    def test_item_source_cache_does_not_store_file_list(self) -> None:
        client = _make_ia_client({"item:old": [{"name": "old.mp4"}]})
        result = _resolve_source(self.addon, client, self.source, self.gui, force=True)
        self.assertEqual(result["items"]["old"][0]["name"], "old.mp4")
        cached = load_cache(self.addon, "test", 360)
        self.assertEqual(cached["items"], {})

    def test_delete_invalidates_cache_before_id_is_reused(self) -> None:
        self.gui.Dialog.return_value.yesno.return_value = True
        _delete_source(self.addon, self.gui, {"source_id": "test"})
        self.assertEqual(load_sources(self.addon), [])
        self.assertIsNone(load_cache(self.addon, "test", 360))
        dialog = self.gui.Dialog.return_value
        dialog.input.side_effect = ["Test", "test", "new", "360"]
        dialog.select.return_value = 0
        _add_source(self.addon, self.gui)
        client = _make_ia_client({"item:new": [{"name": "new.mp4"}]})
        result = _resolve_source(self.addon, client, load_sources(self.addon)[0], self.gui)
        self.assertEqual(result["items"]["new"][0]["name"], "new.mp4")

    def test_existing_duplicate_ids_cannot_be_changed_or_deleted(self) -> None:
        sources = [self.source, {**self.source, "name": "Another"}]
        save_sources(self.addon, sources)
        self.gui.Dialog.return_value.yesno.return_value = True
        _edit_source(self.addon, self.gui, {"source_id": "test"})
        _delete_source(self.addon, self.gui, {"source_id": "test"})
        self.assertEqual(load_sources(self.addon), sources)
        self.assertIsNotNone(load_cache(self.addon, "test", 360))
        self.gui.Dialog.return_value.yesno.assert_not_called()

    def test_failed_test_and_refresh_show_a_plain_message(self) -> None:
        client = MagicMock()
        client.get_item.side_effect = OSError("connection reset")
        dialog = self.gui.Dialog.return_value
        _test_source(self.addon, self.gui, client, {"source_id": "test"})
        dialog.notification.assert_called_with("ArchiveMediaDrive", "Could not load Test. See the Kodi log for details.")
        _refresh_source(self.addon, self.gui, client, {"source_id": "test"})
        dialog.notification.assert_called_with("ArchiveMediaDrive", "Could not refresh Test. See the Kodi log for details.")

    def test_item_cache_round_trip_and_clear_removes_item_directory(self) -> None:
        files = [{"name": "movie.mp4", "size": 10, "format": "MPEG4"}]
        save_item_cache(self.addon, "test", "item-one", files)
        self.assertEqual(load_item_cache(self.addon, "test", "item-one", 360), files)
        clear_cache(self.addon, "test")
        self.assertIsNone(load_cache(self.addon, "test", 360))
        self.assertIsNone(load_item_cache(self.addon, "test", "item-one", 360))

    def test_item_files_use_per_item_cache_without_reading_source_cache(self) -> None:
        source = {"id": "test", "name": "Test", "kind": "collection", "value": "prelinger"}
        save_sources(self.addon, [source])
        files = [{"name": "movie.mp4", "size": 10, "format": "MPEG4"}]
        save_item_cache(self.addon, "test", "item-one", files)
        aggregate = Path(self.profile.name) / "cache" / "test.json"
        aggregate.write_text("not json", encoding="utf-8")
        client = _make_ia_client({})
        cached = _get_item_files(self.addon, client, "item-one", "test")
        self.assertEqual([f.name for f in cached], ["movie.mp4"])

    def test_forced_collection_refresh_invalidates_item_caches(self) -> None:
        source = {"id": "test", "name": "Test", "kind": "collection", "value": "prelinger"}
        save_sources(self.addon, [source])
        save_item_cache(self.addon, "test", "item-one", [{"name": "old.mp4", "size": 10, "format": "MPEG4"}])
        client = _make_ia_client({"search:collection:prelinger": [("item-one", "Item One")]})
        _resolve_source(self.addon, client, source, self.gui, force=True)
        self.assertIsNone(load_item_cache(self.addon, "test", "item-one", 360))

    def test_item_cache_rejects_invalid_identifier(self) -> None:
        with self.assertRaises(SourceError):
            save_item_cache(self.addon, "test", "../outside", [])

    def test_cache_rejects_invalid_source_id(self) -> None:
        with self.assertRaises(SourceError):
            clear_cache(self.addon, "../outside")


def _make_ia_client(items: dict):
    class FakeIaClient:
        def search(self, query):
            key = f"search:{query}"
            for identifier, title in items.get(key, []):
                yield MagicMock(identifier=identifier, title=title)

        def get_item(self, identifier):
            key = f"item:{identifier}"
            files = items.get(key, [])
            item = MagicMock()
            item.identifier = identifier
            file_mocks = []
            for f in files:
                m = MagicMock()
                m.name = f["name"]
                m.size = f.get("size", 0)
                m.format = f.get("format", "")
                file_mocks.append(m)
            item.files = file_mocks
            return item

    return FakeIaClient()


if __name__ == "__main__":
    unittest.main()
