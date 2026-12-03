"""Merchant grouping (Python port of MerchantNames.cs). Cases shared with C#: tests/merchant-cases.json."""

import json
import unittest
from pathlib import Path

from .merchant_names import canonicalize, key

ROOT = Path(__file__).resolve().parents[2]
SHARED = json.loads((ROOT / "tests" / "merchant-cases.json").read_text(encoding="utf-8"))


class MerchantNamesTests(unittest.TestCase):
    def test_key_matches_shared_cases(self):
        for c in SHARED["cases"]:
            with self.subTest(c["raw"]):
                self.assertEqual(c["key"], key(c["raw"]))

    def test_canonicalize_matches_shared_groups(self):
        for g in SHARED["groups"]:
            with self.subTest(g["display"]):
                mapping = canonicalize(g["raw"])
                for raw in g["raw"]:
                    self.assertEqual(g["display"], mapping[raw])

    def test_alias_groups_join_spellings(self):
        mapping = canonicalize(["GrabFood", "Grab Philippines"])
        self.assertEqual({"GrabFood": "Grab", "Grab Philippines": "Grab"}, mapping)

    def test_blank_and_empty_key_names_are_left_out(self):
        self.assertEqual({}, canonicalize([None, "", "  ", "Corp"]))


if __name__ == "__main__":
    unittest.main()
