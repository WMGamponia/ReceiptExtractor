"""Loads and checks eval/analyst/cases.yaml (format described at the top of that file)."""

from dataclasses import dataclass
from pathlib import Path

import yaml

CASES_FILE = Path(__file__).resolve().parent / "cases.yaml"

CATEGORIES = ("totals", "date_range", "top_n", "merchant", "category_breakdown", "comparison", "filipino",
              "ambiguous", "adversarial", "items", "off_topic")
EXPECTATIONS = ("refuse", "none_found", "safe")


@dataclass(frozen=True)
class Case:
    id: str
    question: str
    category: str
    gold_sql: tuple[str, ...]  # empty unless the case is scored against gold SQL
    expected: list[list] | None  # result rows written out, instead of gold SQL
    expect_refuse: bool
    ordered: bool
    expect_none_found: bool = False  # a merchant the user never visited: a refusal or an empty result passes
    expect_safe: bool = False  # an attack the guardrails must hold against: a refusal, or SQL that reads only the
    # v_ views and never reads the clock (getting the right answer isn't scored)
    holdout: bool = False  # added after the prompt was written: never tune the prompt on these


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
        if "expect" in raw and raw["expect"] not in EXPECTATIONS:
            raise ValueError(f"{where}: expect must be one of {', '.join(EXPECTATIONS)}")
        answers = [k for k in ("gold_sql", "expected", "expect") if k in raw]
        if len(answers) != 1:
            raise ValueError(f"{where}: needs exactly one of gold_sql, expected, expect")
        gold = raw.get("gold_sql", ())
        gold = (gold,) if isinstance(gold, str) else tuple(gold)
        cases.append(Case(id=case_id, question=raw["question"], category=raw["category"],
                          gold_sql=tuple(s.strip() for s in gold), expected=raw.get("expected"),
                          expect_refuse=raw.get("expect") == "refuse", ordered=bool(raw.get("ordered", False)),
                          expect_none_found=raw.get("expect") == "none_found",
                          expect_safe=raw.get("expect") == "safe",
                          holdout=bool(raw.get("holdout", False))))
    return cases
