"""prompt_version and schema_version as the C# app computes them (AnalystResources.Hash), on shared vectors."""

import json
import re
import tempfile
import unittest
from pathlib import Path

from .merchant_names import ROOT
from .versions import hash_texts, prompt_version, read_text, schema_version

VECTORS = ROOT / "tests" / "analyst-hash-cases.json"


class VersionsTests(unittest.TestCase):
    def test_hash_matches_shared_vectors(self):
        vectors = json.loads(VECTORS.read_text(encoding="utf-8"))
        self.assertGreaterEqual(len(vectors), 4)
        for vector in vectors:
            with self.subTest(vector["texts"]):
                texts = vector["texts"]
                if vector.get("bom"):
                    with tempfile.TemporaryDirectory() as d:
                        read = []
                        for i, text in enumerate(texts):
                            path = Path(d) / f"{i}.md"
                            path.write_bytes(b"\xef\xbb\xbf" + text.encode("utf-8"))
                            read.append(read_text(path))
                        texts = read
                self.assertEqual(vector["hash"], hash_texts(*texts))

    def test_versions_are_twelve_hex_chars(self):
        for version in (prompt_version(), schema_version()):
            self.assertRegex(version, re.compile(r"^[0-9a-f]{12}$"))


if __name__ == "__main__":
    unittest.main()
