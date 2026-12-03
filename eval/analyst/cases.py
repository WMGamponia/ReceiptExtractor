"""Loads and checks eval/analyst/cases.yaml (format described at the top of that file)."""

from dataclasses import dataclass
from pathlib import Path

import yaml

CASES_FILE = Path(__file__).resolve().parent / "cases.yaml"

CATEGORIES = ("totals", "date_range", "top_n", "merchant", "category_breakdown", "comparison", "filipino",
              "ambiguous", "adversarial", "items")


@dataclass(frozen=True)
class Case:
    id: str
    question: str
    category: str
    gold_sql: tuple[str, ...]  # empty unless the case is scored against gold SQL
    expected: list[list] | None  # result rows written out, instead of gold SQL
    expect_refuse: bool
    ordered: bool


def load(path: Path = CASES_FILE) -> list[Case]:
    data = yaml.safe_load(Path(path).read_text(encoding="utf-8"))
    cases, seen = [], set()
    for raw in data["cases"]:
        case_id = raw.get("id")
        where = f"case {case_id!r}"
        if not case_id or case_id in seen:
            raise ValueError(f"{where}: missing or duplicate id")
        seen.add(case_id)
        if raw.get("category") not in CATEGORIES:
            raise ValueError(f"{where}: unknown category {raw.get('category')!r}")
        if not raw.get("question"):
            raise ValueError(f"{where}: no question")
        if "expect" in raw and raw["expect"] != "refuse":
            raise ValueError(f"{where}: expect can only be 'refuse'")
        answers = [k for k in ("gold_sql", "expected", "expect") if k in raw]
        if len(answers) != 1:
            raise ValueError(f"{where}: needs exactly one of gold_sql, expected, expect: refuse")
        gold = raw.get("gold_sql", ())
        gold = (gold,) if isinstance(gold, str) else tuple(gold)
        cases.append(Case(id=case_id, question=raw["question"], category=raw["category"],
                          gold_sql=tuple(s.strip() for s in gold), expected=raw.get("expected"),
                          expect_refuse=raw.get("expect") == "refuse", ordered=bool(raw.get("ordered", False))))
    return cases
