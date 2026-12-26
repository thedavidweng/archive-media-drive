from __future__ import annotations

import subprocess
import unittest

from archivemediadrive.ia import (
    IAError,
    build_search_query,
    parse_identifier_lines,
    resolve_source,
    run_ia_command,
    source_query,
)
from archivemediadrive.model import Source


class IATests(unittest.TestCase):
    def test_collection_query(self) -> None:
        source = Source("Collection", "collection", "prelinger", "Collection")
        self.assertEqual(source_query(source), "collection:prelinger")

    def test_favorites_query(self) -> None:
        source = Source("Favorites", "favorites", "fav-david", "Favorites")
        self.assertEqual(source_query(source), "collection:fav-david")

    def test_item_source_has_no_search_query(self) -> None:
        source = Source("Item", "item", "TripDown1905", "Item")
        self.assertIsNone(source_query(source))

    def test_build_search_query_passes_searches_through(self) -> None:
        self.assertEqual(build_search_query("search", "mediatype:movies"), "mediatype:movies")

    def test_build_search_query_returns_none_for_items(self) -> None:
        self.assertIsNone(build_search_query("item", "TripDown1905"))

    def test_parse_identifier_lines_applies_cap_to_unique_identifiers(self) -> None:
        lines = ["zeta", "alpha", "zeta", "omega"]
        self.assertEqual(parse_identifier_lines(lines, cap=2), (("zeta", "alpha"), True))

    def test_parse_identifier_lines_uses_supplied_error_type(self) -> None:
        class CustomError(RuntimeError):
            pass

        with self.assertRaises(CustomError):
            parse_identifier_lines(["not a valid identifier"], error_cls=CustomError)

    def test_parse_identifier_lines_wraps_malformed_urls(self) -> None:
        with self.assertRaisesRegex(IAError, "ia returned an invalid identifier"):
            parse_identifier_lines(["http://[::1"])

    def test_run_ia_command_raises_contextual_error(self) -> None:
        def runner(*args, **kwargs):
            return subprocess.CompletedProcess(args[0], 1, "", "boom")

        with self.assertRaisesRegex(IAError, "ia search failed for 'Source': boom"):
            run_ia_command(
                ["ia", "search", "collection:prelinger", "--itemlist"],
                ia_binary="ia",
                runner=runner,
                error_cls=IAError,
                context="ia search failed for 'Source'",
            )

    def test_search_results_preserve_order_and_deduplicate(self) -> None:
        def runner(*args, **kwargs):
            return subprocess.CompletedProcess(args[0], 0, "zeta\nalpha\nzeta\n", "")

        source = Source("Search", "search", "mediatype:movies", "Search")
        result = resolve_source(source, runner=runner)
        self.assertEqual(result.identifiers, ("zeta", "alpha"))


if __name__ == "__main__":
    unittest.main()
