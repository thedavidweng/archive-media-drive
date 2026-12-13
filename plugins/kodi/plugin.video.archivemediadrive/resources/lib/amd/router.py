from __future__ import annotations

import sys
from urllib.parse import parse_qs, quote, urlencode

from .catalog import _collect_entries, _dicts_to_files, _get_item_files, _resolve_source
from .settings import load_sources
from .source_dialogs import (
    _add_source,
    _delete_source,
    _edit_source,
    _refresh_source,
    _settings,
    _source_menu,
    _test_source,
)

_BASE_URL = "plugin://plugin.video.archivemediadrive/"
_PAGE_SIZE_SOURCE = 25
_PAGE_SIZE_ITEM = 50


def build_plugin_url(route: str, params: dict | None = None) -> str:
    query = {"route": route}
    if params:
        query.update(params)
    return f"{_BASE_URL}?{urlencode(query)}"


def _archive_download_url(identifier: str, filename: str) -> str:
    return f"https://archive.org/download/{identifier}/{quote(filename, safe='/')}"


def _add_directory_item(handle, xbmcgui, xbmcplugin, url: str, label: str, is_dir: bool, playable: bool = False) -> None:
    item = xbmcgui.ListItem(label=label)
    if playable:
        item.setProperty("isPlayable", "true")
        item.setPath(url)
    xbmcplugin.addDirectoryItem(handle, url, item, is_dir)


def run_with_handles(argv, *, ia_client=None) -> None:
    import xbmcaddon
    import xbmcgui
    import xbmcplugin

    handle = int(argv[1]) if len(argv) > 1 else 0
    query_string = argv[2] if len(argv) > 2 else ""
    params = {k: v[0] for k, v in parse_qs(query_string.lstrip("?")).items()}
    addon = xbmcaddon.Addon()
    route = params.get("route", "root")
    handler = _ROUTE_HANDLERS.get(route)
    if handler is None:
        xbmcplugin.endOfDirectory(handle, succeeded=False)
        return
    handler(handle, params, addon, xbmcgui, xbmcplugin, ia_client)


def _render_root(handle, params, addon, xbmcgui, xbmcplugin, ia_client) -> None:
    for source in load_sources(addon):
        label = source.get("name") or source.get("id") or "Internet Archive"
        url = build_plugin_url("source", {"source_id": source["id"]})
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, label, True)

    _add_directory_item(handle, xbmcgui, xbmcplugin, build_plugin_url("settings"), "Manage sources", True)
    xbmcplugin.endOfDirectory(handle, cacheToDisc=False)


def _render_source(handle, params, addon, xbmcgui, xbmcplugin, ia_client) -> None:
    source = next((s for s in load_sources(addon) if s.get("id") == params.get("source_id")), None)
    if source is None:
        xbmcplugin.endOfDirectory(handle, succeeded=False)
        return

    if source["kind"] == "item":
        data = _resolve_source(addon, ia_client, source, xbmcgui)
        files = _dicts_to_files(data["items"].get(source["value"], []))
        item_params = {"identifier": source["value"], "source_id": source["id"]}
        _render_item(handle, item_params, addon, xbmcgui, xbmcplugin, ia_client, files=files)
        return

    data = _resolve_source(addon, ia_client, source, xbmcgui)
    results = data.get("results", [])
    page = int(params.get("page", 0))
    start = page * _PAGE_SIZE_SOURCE
    end = start + _PAGE_SIZE_SOURCE

    if page > 0:
        url = build_plugin_url("source", {"source_id": source["id"], "page": page - 1})
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, "Previous page", True)

    for result in results[start:end]:
        identifier = result["identifier"]
        title = result.get("title") or identifier
        url = build_plugin_url("item", {"identifier": identifier, "source_id": source["id"]})
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, title, True)

    if len(results) > end:
        url = build_plugin_url("source", {"source_id": source["id"], "page": page + 1})
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, "Next page", True)

    xbmcplugin.endOfDirectory(handle)


def _item_params(identifier: str, source_id: str, path: str = "", page: int | None = None) -> dict:
    params = {"identifier": identifier, "source_id": source_id}
    if path:
        params["path"] = path
    if page is not None:
        params["page"] = page
    return params


def _render_item(handle, params, addon, xbmcgui, xbmcplugin, ia_client, files=None) -> None:
    identifier = params.get("identifier", "")
    if not identifier:
        xbmcplugin.endOfDirectory(handle, succeeded=False)
        return

    current_path = params.get("path", "").rstrip("/")
    source_id = params.get("source_id", "")
    if files is None:
        files = _get_item_files(addon, ia_client, identifier, source_id)

    entries = _collect_entries(files, current_path)
    page = int(params.get("page", 0))
    start = page * _PAGE_SIZE_ITEM
    end = start + _PAGE_SIZE_ITEM

    if current_path:
        parent = "/".join(current_path.split("/")[:-1])
        url = build_plugin_url("item", _item_params(identifier, source_id, parent))
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, "..", True)

    if page > 0:
        url = build_plugin_url("item", _item_params(identifier, source_id, current_path, page - 1))
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, "Previous page", True)

    for name, is_dir, full_path in entries[start:end]:
        if is_dir:
            url = build_plugin_url("item", _item_params(identifier, source_id, full_path))
            _add_directory_item(handle, xbmcgui, xbmcplugin, url, name, True)
        else:
            url = build_plugin_url("play", {"identifier": identifier, "source_id": source_id, "file": full_path})
            _add_directory_item(handle, xbmcgui, xbmcplugin, url, name, False, playable=True)

    if len(entries) > end:
        url = build_plugin_url("item", _item_params(identifier, source_id, current_path, page + 1))
        _add_directory_item(handle, xbmcgui, xbmcplugin, url, "Next page", True)

    xbmcplugin.endOfDirectory(handle)


def _resolve_play(handle, params, addon, xbmcgui, xbmcplugin, ia_client) -> None:
    identifier = params.get("identifier", "")
    filename = params.get("file", "")
    if not identifier or not filename:
        xbmcplugin.endOfDirectory(handle, succeeded=False)
        return

    item = xbmcgui.ListItem(label=filename)
    item.setPath(_archive_download_url(identifier, filename))
    xbmcplugin.setResolvedUrl(handle, True, item)


def _with_end(handler):
    def route(handle, params, addon, xbmcgui, xbmcplugin, ia_client) -> None:
        handler(params, addon, xbmcgui, ia_client)
        xbmcplugin.endOfDirectory(handle)

    return route


_ROUTE_HANDLERS = {
    "root": _render_root,
    "source": _render_source,
    "item": _render_item,
    "play": _resolve_play,
    "settings": _with_end(lambda p, a, g, c: _settings(a, g, c)),
    "add_source": _with_end(lambda p, a, g, c: _add_source(a, g)),
    "edit_source": _with_end(lambda p, a, g, c: _edit_source(a, g, p)),
    "delete_source": _with_end(lambda p, a, g, c: _delete_source(a, g, p)),
    "test_source": _with_end(lambda p, a, g, c: _test_source(a, g, c, p)),
    "refresh_source": _with_end(lambda p, a, g, c: _refresh_source(a, g, c, p)),
}


def run() -> None:
    try:
        import xbmcaddon
        import xbmcgui
        import xbmcplugin
    except ImportError as exc:
        raise RuntimeError("This entry point must run inside Kodi") from exc

    from .ia_client import create_client

    run_with_handles(list(sys.argv), ia_client=create_client())
