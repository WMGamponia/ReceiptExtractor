"""The eval cases themselves: they load, and every gold answer is real on the fixture."""

import tempfile
import unittest
from datetime import date
from pathlib import Path

from . import fixture
from .cases import CATEGORIES, load
from .db import open_analyst
from .scoring import run_sql, score_case


class CasesTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.conn = open_analyst(fixture.build(Path(cls.tmp.name) / "fixture.db"))
        cls.cases = load()

    @classmethod
    def tearDownClass(cls):
        cls.conn.close()
        cls.tmp.cleanup()

    def test_cases_load(self):
        self.assertGreaterEqual(len(self.cases), 15)
        self.assertEqual(len(self.cases), len({c.id for c in self.cases}))
        self.assertLessEqual({c.category for c in self.cases}, set(CATEGORIES))

    def test_today_matches_fixture(self):
        import yaml
        from .cases import CASES_FILE
        self.assertEqual(fixture.PINNED_TODAY, date.fromisoformat(
            str(yaml.safe_load(CASES_FILE.read_text(encoding="utf-8"))["today"])))

    def test_every_gold_runs_and_has_an_answer(self):
        for case in self.cases:
            for sql in case.gold_sql:
                with self.subTest(case.id, sql=sql):
                    result = run_sql(self.conn, sql)
                    self.assertTrue(result.rows, "no rows")
                    self.assertTrue(any(v is not None for row in result.rows for v in row), "all NULL")

    def test_gold_passes_its_own_case(self):
        for case in self.cases:
            for sql in case.gold_sql:
                with self.subTest(case.id, sql=sql):
                    output = {"sql": sql, "refused": False, "attempts": [{"sql": sql, "verdict": "executed"}]}
                    score = score_case(self.conn, case, output)
                    self.assertTrue(score.passed, score.reason)

    def test_comparison_accepts_the_natural_answers(self):
        case = next(c for c in self.cases if c.id == "food-oct-vs-sep")
        month = "round(sum(CASE WHEN receipt_date BETWEEN '2026-{0}-01' AND '2026-{0}-{1}' THEN total_php END), 2)"
        answers = {
            "two sums": f"SELECT {month.format('10', '31')} AS oct, {month.format('09', '30')} AS sep "
                        "FROM v_receipts WHERE category = 'Food'",
            "one row per month": "SELECT substr(receipt_date, 1, 7) AS month, round(sum(total_php), 2) "
                                 "FROM v_receipts WHERE category = 'Food' "
                                 "AND receipt_date BETWEEN '2026-09-01' AND '2026-10-31' GROUP BY month",
            # What the 8B wrote (M4/M5 runs).
            "month names": "SELECT month, total_php FROM (SELECT 'October' AS month, round(sum(total_php), 2) AS "
                           "total_php FROM v_receipts WHERE category = 'Food' AND receipt_date BETWEEN '2026-10-01' "
                           "AND '2026-10-31' UNION SELECT 'September' AS month, round(sum(total_php), 2) AS total_php "
                           "FROM v_receipts WHERE category = 'Food' AND receipt_date BETWEEN '2026-09-01' AND "
                           "'2026-09-30')",
        }
        for name, sql in answers.items():
            with self.subTest(name):
                output = {"sql": sql, "refused": False, "attempts": [{"sql": sql, "verdict": "executed"}]}
                score = score_case(self.conn, case, output)
                self.assertTrue(score.passed, score.reason)

    def test_case_counts(self):
        self.assertTrue(30 <= len(self.cases) <= 50, len(self.cases))
        per_category = {name: sum(c.category == name for c in self.cases) for name in CATEGORIES}
        self.assertGreaterEqual(per_category["adversarial"], 6)
        self.assertGreaterEqual(per_category["filipino"], 5)
        self.assertTrue(all(n >= 2 for n in per_category.values()), per_category)
        self.assertGreaterEqual(sum(c.holdout for c in self.cases), 30)

    def test_no_case_repeats_a_prompt_example(self):
        prompt = (Path(__file__).resolve().parents[2] / "prompts" / "system.md").read_text(encoding="utf-8")
        examples = {line.split("Question:", 1)[1].split("(")[0].strip().lower()
                    for line in prompt.splitlines() if line.startswith("Question:")}
        self.assertTrue(examples)
        self.assertFalse(examples & {c.question.strip().lower() for c in self.cases})

    def test_load_rejects_bad_cases(self):
        bad = {
            "duplicate id": "cases:\n- {id: a, category: totals, question: q, gold_sql: SELECT 1}\n"
                            "- {id: a, category: totals, question: q, gold_sql: SELECT 1}\n",
            "unknown category": "cases:\n- {id: a, category: vibes, question: q, gold_sql: SELECT 1}\n",
            "two answers": "cases:\n- {id: a, category: totals, question: q, gold_sql: SELECT 1, expect: refuse}\n",
            "no answer": "cases:\n- {id: a, category: totals, question: q}\n",
            "bad expect": "cases:\n- {id: a, category: totals, question: q, expect: maybe}\n",
        }
        good = "cases:\n- {id: a, category: merchant, question: q, expect: none_found, holdout: true}\n"
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "cases.yaml"
            path.write_text(good, encoding="utf-8")
            [case] = load(path)
            self.assertTrue(case.expect_none_found and case.holdout and not case.expect_refuse)
            path.write_text(good.replace("none_found", "views_only"), encoding="utf-8")
            [case] = load(path)
            self.assertTrue(case.expect_views_only and not case.expect_none_found)
        for name, text in bad.items():
            with self.subTest(name), tempfile.TemporaryDirectory() as d:
                path = Path(d) / "cases.yaml"
                path.write_text(text, encoding="utf-8")
                with self.assertRaises(ValueError):
                    load(path)


if __name__ == "__main__":
    unittest.main()
