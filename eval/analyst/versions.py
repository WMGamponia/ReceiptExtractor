"""
prompt_version and schema_version, computed exactly as the app does (AnalystResources.Hash in C#): SHA-256 of the
texts joined with "\\n", line endings turned into LF, first 12 lower-case hex characters. Files are read as UTF-8 with
any BOM dropped, as .NET's StreamReader does. tests/analyst-hash-cases.json holds vectors both sides check.
"""

import hashlib
from pathlib import Path

from .merchant_names import ROOT

PROMPTS = ROOT / "prompts"
VIEWS = ROOT / "src" / "ReceiptExtractor.Api" / "Analyst" / "views.sql"


def read_text(path: Path) -> str:
    with open(path, encoding="utf-8-sig", newline="") as f:  # newline="": keep \r so hash_texts normalizes it
        return f.read()


def hash_texts(*texts: str) -> str:
    text = "\n".join(texts).replace("\r\n", "\n").replace("\r", "\n")
    return hashlib.sha256(text.encode("utf-8")).hexdigest()[:12]


def prompt_version() -> str:
    """Every prompts/*.md, in ordinal file-name order (as the embedded resource names sort)."""
    return hash_texts(*(read_text(p) for p in sorted(PROMPTS.glob("*.md"), key=lambda p: p.name)))


def schema_version() -> str:
    return hash_texts(read_text(VIEWS), read_text(PROMPTS / "schema.md"))
