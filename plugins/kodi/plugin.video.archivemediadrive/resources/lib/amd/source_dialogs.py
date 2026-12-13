from __future__ import annotations

import re
import unicodedata

from .cache import clear_cache
from .catalog import _resolve_source, _source_query
from .settings import load_sources, save_sources
from .source import Source, SourceError

_KINDS = ["item", "collection", "favorites", "search"]
_KIND_LABELS = ["Single item", "Collection", "User's favorites", "Search"]
_VALUE_PROMPTS = {
    "item": "Item identifier or URL",
    "collection": "Collection identifier or URL",
    "favorites": "Internet Archive username",
    "search": "Search terms",
}
_MISSING = object()
_SUGGEST_WHITESPACE_RE = re.compile(r"\s+")
_SUGGEST_DASHES_RE = re.compile(r"-+")
_SUGGEST_START_RE = re.compile(r"^[a-z0-9]")


def _suggest_id(name: str) -> str:
    normalized = "".join(
        c if c.isalnum() or c in (" ", "-") else "-"
        for c in unicodedata.normalize("NFKD", name)
    )
    normalized = _SUGGEST_WHITESPACE_RE.sub("-", normalized.strip().lower())
    normalized = _SUGGEST_DASHES_RE.sub("-", normalized).strip("-")
    if not normalized:
        normalized = "source"
    if not _SUGGEST_START_RE.match(normalized):
        normalized = "source-" + normalized
    return normalized[:64]


def _notify(xbmcgui, message: str) -> None:
    xbmcgui.Dialog().notification("ArchiveMediaDrive", message)


def _log_error(message: str) -> None:
    try:
        import xbmc
    except ImportError:
        return
    xbmc.log(f"ArchiveMediaDrive: {message}", xbmc.LOGERROR)


def _input(dialog, heading: str, default=_MISSING) -> str:
    if default is _MISSING:
        return dialog.input(heading)
    return dialog.input(heading, default)


def _select(dialog, heading: str, choices: list[str], preselect: int | None = None) -> int:
    if preselect is None:
        return dialog.select(heading, choices)
    return dialog.select(heading, choices, preselect=preselect)


def _prompt_source(xbmcgui, source: dict | None = None) -> Source | None:
    dialog = xbmcgui.Dialog()
    editing = source is not None
    current = source or {}
    name_default = current.get("name", "") if editing else _MISSING
    name = _input(dialog, "Source name", name_default)
    if not name:
        return None

    if editing:
        source_id = current["id"]
    else:
        source_id = _input(dialog, "Source ID", _suggest_id(name))
        if not source_id:
            return None

    current_kind = current.get("kind", "item")
    preselect = _KINDS.index(current_kind) if editing else None
    kind_idx = _select(dialog, "Source type", _KIND_LABELS, preselect)
    if kind_idx < 0:
        return None

    value_default = current.get("value", "") if editing else _MISSING
    value = _input(dialog, _VALUE_PROMPTS[_KINDS[kind_idx]], value_default)
    if not value:
        return None

    refresh_default = str(current.get("refreshMinutes", current.get("refresh_minutes", 360))) if editing else "360"
    refresh = _input(dialog, "Refresh interval (minutes)", refresh_default)
    try:
        refresh_minutes = int(refresh)
    except ValueError:
        _notify(xbmcgui, "Refresh interval must be a number")
        return None

    try:
        return Source(
            id=source_id,
            name=name,
            kind=_KINDS[kind_idx],
            value=value,
            enabled=current.get("enabled", True),
            refresh_minutes=refresh_minutes,
            authentication_ref=current.get("authenticationRef", current.get("authentication_ref")),
        )
    except SourceError as exc:
        _notify(xbmcgui, str(exc))
        return None


def _add_source(addon, xbmcgui) -> None:
    source = _prompt_source(xbmcgui)
    if source is None:
        return
    sources = load_sources(addon)
    if any(s.get("id") == source.id for s in sources):
        _notify(xbmcgui, "Source ID already exists")
        return
    sources.append(source.to_dict())
    save_sources(addon, sources)
    _notify(xbmcgui, f"Added {source.name}")


def _find_unique_source(addon, xbmcgui, source_id: str, notify_missing: bool = True) -> dict | None:
    matches = [s for s in load_sources(addon) if s.get("id") == source_id]
    if not matches:
        if notify_missing:
            _notify(xbmcgui, "Source not found")
        return None
    if len(matches) > 1:
        _notify(xbmcgui, "Two sources have the same ID. Edit sources.json to fix this.")
        return None
    return matches[0]


def _edit_source(addon, xbmcgui, params) -> None:
    source_id = params.get("source_id", "")
    source = _find_unique_source(addon, xbmcgui, source_id)
    if source is None:
        return
    new = _prompt_source(xbmcgui, source)
    if new is None:
        return
    sources = [s for s in load_sources(addon) if s.get("id") != source_id]
    sources.append(new.to_dict())
    clear_cache(addon, source_id)
    save_sources(addon, sources)
    _notify(xbmcgui, f"Updated {new.name}")


def _delete_source(addon, xbmcgui, params) -> None:
    source_id = params.get("source_id", "")
    source = _find_unique_source(addon, xbmcgui, source_id, notify_missing=False)
    if source is None:
        return
    if not xbmcgui.Dialog().yesno("ArchiveMediaDrive", f"Delete {source.get('name')}?"):
        return
    sources = [s for s in load_sources(addon) if s.get("id") != source_id]
    clear_cache(addon, source_id)
    save_sources(addon, sources)
    _notify(xbmcgui, f"Deleted {source.get('name')}")


def _test_source(addon, xbmcgui, ia_client, params) -> None:
    source_id = params.get("source_id", "")
    source = next((s for s in load_sources(addon) if s.get("id") == source_id), None)
    if source is None:
        return
    try:
        if source.get("kind") == "item":
            count = len(ia_client.get_item(source.get("value", "")).files)
            _notify(xbmcgui, f"{count} files")
        else:
            count = sum(1 for _ in ia_client.search(_source_query(source)))
            _notify(xbmcgui, f"{count} results")
    except Exception as exc:
        _log_error(f"test of source {source_id} failed: {exc!r}")
        _notify(xbmcgui, f"Could not load {source.get('name')}. See the Kodi log for details.")


def _refresh_source(addon, xbmcgui, ia_client, params) -> None:
    source_id = params.get("source_id", "")
    source = next((s for s in load_sources(addon) if s.get("id") == source_id), None)
    if source is None:
        return
    try:
        data = _resolve_source(addon, ia_client, source, xbmcgui, force=True)
        if source.get("kind") == "item":
            count = len(data.get("items", {}).get(source.get("value", ""), []))
        else:
            count = len(data.get("results", []))
        _notify(xbmcgui, f"Refreshed {source.get('name')}: {count}")
    except Exception as exc:
        _log_error(f"refresh of source {source_id} failed: {exc!r}")
        _notify(xbmcgui, f"Could not refresh {source.get('name')}. See the Kodi log for details.")


def _source_menu(addon, xbmcgui, source, ia_client) -> None:
    options = ["Edit", "Delete", "Test", "Refresh"]
    idx = xbmcgui.Dialog().select(source.get("name", ""), options)
    params = {"source_id": source["id"]}
    if idx == 0:
        _edit_source(addon, xbmcgui, params)
    elif idx == 1:
        _delete_source(addon, xbmcgui, params)
    elif idx == 2:
        _test_source(addon, xbmcgui, ia_client, params)
    elif idx == 3:
        _refresh_source(addon, xbmcgui, ia_client, params)


def _settings(addon, xbmcgui, ia_client) -> None:
    sources = load_sources(addon)
    options = ["Add source"] + [f"{s.get('name')} ({s.get('kind')})" for s in sources]
    idx = xbmcgui.Dialog().select("ArchiveMediaDrive", options)
    if idx == 0:
        _add_source(addon, xbmcgui)
    elif idx > 0:
        _source_menu(addon, xbmcgui, sources[idx - 1], ia_client)
