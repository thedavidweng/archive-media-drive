from __future__ import annotations

import subprocess
from dataclasses import dataclass
from typing import Callable, Iterable, Sequence

from .config import normalize_favorites_owner, normalize_identifier
from .model import Source

Runner = Callable[..., subprocess.CompletedProcess[str]]


class IAError(RuntimeError):
    pass


@dataclass(frozen=True)
class ResolvedSource:
    source: Source
    identifiers: tuple[str, ...]


def build_search_query(kind: str, value: str) -> str | None:
    if kind == "item":
        return None
    if kind == "collection":
        return f"collection:{normalize_identifier(value)}"
    if kind == "favorites":
        return f"collection:fav-{normalize_favorites_owner(value)}"
    return value


def source_query(source: Source) -> str | None:
    return build_search_query(source.kind, source.value)


def run_ia_command(
    command: Sequence[str],
    *,
    ia_binary: str,
    runner: Runner,
    error_cls: type[Exception],
    context: str,
) -> str:
    try:
        completed = runner(
            command,
            check=False,
            capture_output=True,
            text=True,
        )
    except OSError as exc:
        raise error_cls(f"failed to execute {ia_binary!r}: {exc}") from exc
    if completed.returncode != 0:
        stderr = (completed.stderr or "").strip()
        stdout = (completed.stdout or "").strip()
        detail = stderr or stdout or "unknown error"
        raise error_cls(f"{context}: {detail}")
    return completed.stdout or ""


def parse_identifier_lines(
    lines: Iterable[str],
    *,
    cap: int | None = None,
    error_cls: type[Exception] = IAError,
) -> tuple[tuple[str, ...], bool]:
    identifiers: list[str] = []
    seen: set[str] = set()
    truncated = False
    for line in lines:
        value = line.strip()
        if not value:
            continue
        try:
            identifier = normalize_identifier(value)
        except ValueError as exc:
            raise error_cls(f"ia returned an invalid identifier: {value!r}") from exc
        if identifier in seen:
            continue
        seen.add(identifier)
        identifiers.append(identifier)
        if cap is not None and len(identifiers) >= cap:
            truncated = True
            break
    return tuple(identifiers), truncated


def resolve_source(
    source: Source,
    *,
    ia_binary: str = "ia",
    runner: Runner = subprocess.run,
) -> ResolvedSource:
    if source.kind == "item":
        return ResolvedSource(source, (normalize_identifier(source.value),))

    query = source_query(source)
    assert query is not None
    command = [ia_binary, "search", query, "--itemlist"]
    stdout = run_ia_command(
        command,
        ia_binary=ia_binary,
        runner=runner,
        error_cls=IAError,
        context=f"ia search failed for {source.name!r}",
    )
    identifiers, _ = parse_identifier_lines(stdout.splitlines())
    return ResolvedSource(source, identifiers)
