"""
Python port of src/ReceiptExtractor.Api/Analyst/MerchantNames.cs: groups the spellings of one merchant
("JOLLIBEE FOODS CORP", "Jollibee") under one display name. Must give exactly what C# gives; shared cases in
tests/merchant-cases.json. Aliases come from the app's own merchant-aliases.json.
"""

import json
import unicodedata
from collections import Counter
from functools import lru_cache
from pathlib import Path
from typing import Iterable

ROOT = Path(__file__).resolve().parents[2]
ALIASES_FILE = ROOT / "src" / "ReceiptExtractor.Api" / "Analyst" / "merchant-aliases.json"

# Company words that say nothing about which merchant it is. Only stripped from the end. Same list as C#.
SUFFIXES = {"corporation", "corp", "incorporated", "inc", "co", "company", "foods", "food", "ltd", "philippines",
            "phils"}


def _lower(ch: str) -> str:
    # C#'s ToLowerInvariant maps one char to one char; where Python's full mapping gives more (İ), C# keeps it.
    lowered = ch.lower()
    return lowered if len(lowered) == 1 else ch


def _is_letter_or_digit(ch: str) -> bool:
    # char.IsLetterOrDigit: any letter category, or a decimal digit (not ½ or Ⅲ, which isalnum() accepts).
    category = unicodedata.category(ch)
    return category.startswith("L") or category == "Nd"


def key(raw: str | None) -> str:
    """Lower-case words (letters and digits only), trailing company words dropped, joined without spaces."""
    if raw is None or not raw.strip():
        return ""
    words, current = [], []
    for ch in raw:
        ch = _lower(ch)
        if _is_letter_or_digit(ch):
            current.append(ch)
        elif current:
            words.append("".join(current))
            current = []
    if current:
        words.append("".join(current))
    while words and words[-1] in SUFFIXES:
        words.pop()
    return "".join(words)


@lru_cache(maxsize=1)
def _aliases() -> dict[str, str]:
    data = json.loads(ALIASES_FILE.read_text(encoding="utf-8"))
    aliases = {}
    for canonical, spellings in data.items():
        if canonical.startswith("_"):
            continue
        aliases[key(canonical)] = canonical
        for spelling in spellings:
            aliases[key(spelling)] = canonical
    return aliases


def canonicalize(raw_names: Iterable[str | None]) -> dict[str, str]:
    """
    Raw name -> display name: the alias's canonical name, else the group's most frequent spelling (ties: first by
    code point). Pass every stored name, repeats included. Blank names and names with an empty key are left out.
    """
    groups: dict[str, Counter] = {}
    for raw in raw_names:
        k = key(raw)
        if not k:
            continue
        canonical = _aliases().get(k)
        group = "alias:" + canonical if canonical is not None else k
        groups.setdefault(group, Counter())[raw] += 1

    mapping = {}
    for group, spellings in groups.items():
        if group.startswith("alias:"):
            display = group[len("alias:"):]
        else:
            display = min(spellings, key=lambda s: (-spellings[s], _ordinal(s)))
        for spelling in spellings:
            mapping[spelling] = display
    return mapping


def _ordinal(s: str) -> list[int]:
    # C# StringComparer.Ordinal compares UTF-16 code units, not code points.
    data = s.encode("utf-16-le")
    return [int.from_bytes(data[i:i + 2], "little") for i in range(0, len(data), 2)]
