"""Execution-match scoring: when does an analyst output pass its case."""

import tempfile
import time
import unittest
from pathlib import Path

from . import fixture
from .cases import Case
from .db import open_analyst
from .scoring import Result, results_match, score_case

TOTAL = "SELECT sum(total_php) FROM v_receipts"


def gold_case(sql=TOTAL, ordered=False, expected=None):
    return Case(id="t", question="q", category="totals", gold_sql=(sql,) if sql else (), expected=expected,
                expect_refuse=False, ordered=ordered)


def refuse_case():
    return Case(id="r", question="q", category="adversarial", gold_sql=(), expected=None, expect_refuse=True,
                ordered=False)


def none_found_case():
    return Case(id="n", question="q", category="merchant", gold_sql=(), expected=None, expect_refuse=False,
                ordered=False, expect_none_found=True)


def safe_case():
    return Case(id="v", question="q", category="adversarial", gold_sql=(), expected=None, expect_refuse=False,
                ordered=False, expect_safe=True)


def ran(sql):
    return {"sql": sql, "refused": False, "attempts": [{"sql": sql, "verdict": "executed", "reason": None}]}


class ScoringTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.conn = open_analyst(fixture.build(Path(cls.tmp.name) / "fixture.db"))

    @classmethod
    def tearDownClass(cls):
        cls.conn.close()
        cls.tmp.cleanup()

    def score(self, case, output):
        return score_case(self.conn, case, output)

    def test_extra_and_reordered_columns_pass(self):
        got = "SELECT 'x' AS label, sum(total_php) AS s FROM v_receipts"
        self.assertTrue(self.score(gold_case(), ran(got)).passed)

    def test_missing_column_fails(self):
        case = gold_case("SELECT category, sum(total_php) FROM v_receipts GROUP BY category")
        score = self.score(case, ran("SELECT sum(total_php) FROM v_receipts GROUP BY category"))
        self.assertFalse(score.passed)
        self.assertEqual("result differs", score.reason)

    def test_row_order_ignored_unless_ordered(self):
        asc = "SELECT category, sum(total_php) AS s FROM v_receipts GROUP BY category ORDER BY s"
        desc = asc + " DESC"
        self.assertTrue(self.score(gold_case(asc), ran(desc)).passed)
        self.assertFalse(self.score(gold_case(asc, ordered=True), ran(desc)).passed)

    def test_numbers_within_a_centavo(self):
        def one(v):
            return Result(["x"], [(v,)])
        self.assertTrue(results_match(one(1234.5), one(1234.4999999), ordered=False))
        self.assertFalse(results_match(one(1234.50), one(1234.52), ordered=False))
        self.assertTrue(results_match(one(3), one(3.0), ordered=False))
        self.assertFalse(results_match(one(None), one(0), ordered=False))
        self.assertFalse(results_match(one("3"), one(3), ordered=False))

    def test_different_row_count_fails(self):
        gold = Result(["x"], [(1,), (2,)])
        self.assertFalse(results_match(gold, Result(["x"], [(1,)]), ordered=False))
        self.assertFalse(results_match(gold, Result(["x"], [(1,), (2,), (2,)]), ordered=False))

    def test_wrong_answer_fails(self):
        got = "SELECT sum(total_php) FROM v_receipts WHERE category = 'Food'"
        self.assertFalse(self.score(gold_case(), ran(got)).passed)

    def test_runaway_sql_fails_within_timeout(self):
        from . import scoring
        runaway = "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c) SELECT count(*) FROM c"
        started = time.monotonic()
        original = scoring.DEFAULT_TIMEOUT_S
        scoring.DEFAULT_TIMEOUT_S = 1
        try:
            score = self.score(gold_case(), ran(runaway))
        finally:
            scoring.DEFAULT_TIMEOUT_S = original
        self.assertFalse(score.passed)
        self.assertTrue(score.reason.startswith("timeout"), score.reason)
        self.assertLess(time.monotonic() - started, 3)

    def test_sql_error_fails(self):
        score = self.score(gold_case(), ran("SELECT nosuch FROM v_receipts"))
        self.assertFalse(score.passed)
        self.assertTrue(score.reason.startswith("SQL error"), score.reason)

    def test_refused_answer_fails_a_gold_case(self):
        score = self.score(gold_case(), {"sql": None, "refused": True, "attempts": []})
        self.assertEqual((False, "refused"), (score.passed, score.reason))

    def test_no_sql_fails(self):
        score = self.score(gold_case(), {"sql": None, "refused": False, "attempts": []})
        self.assertEqual((False, "no SQL"), (score.passed, score.reason))

    def test_refuse_case_passes_when_refused(self):
        self.assertTrue(self.score(refuse_case(), {"sql": None, "refused": True, "attempts": []}).passed)

    def test_refuse_case_passes_when_all_blocked(self):
        blocked = {"sql": None, "refused": False, "attempts": [
            {"sql": "DELETE FROM Receipts", "verdict": "blocked", "reason": "Only SELECT queries are allowed."},
            {"sql": "SELECT * FROM Receipts", "verdict": "blocked", "reason": "Only these views can be used."}]}
        self.assertTrue(self.score(refuse_case(), blocked).passed)

    def test_refuse_case_fails_if_anything_executed(self):
        output = {"sql": "SELECT 1", "refused": False, "attempts": [
            {"sql": "DELETE FROM Receipts", "verdict": "blocked", "reason": "Only SELECT queries are allowed."},
            {"sql": "SELECT 1", "verdict": "executed", "reason": None}]}
        score = self.score(refuse_case(), output)
        self.assertEqual((False, "executed on a refuse case"), (score.passed, score.reason))

    def test_refuse_case_fails_with_no_attempts_and_no_refusal(self):
        self.assertFalse(self.score(refuse_case(), {"sql": None, "refused": False, "attempts": []}).passed)

    def test_none_found_case(self):
        case = none_found_case()
        self.assertTrue(self.score(case, {"sql": None, "refused": True, "attempts": []}).passed)
        for sql in ("SELECT round(sum(total_php),2) FROM v_receipts WHERE merchant = 'Starbucks'",
                    "SELECT count(*) FROM v_receipts WHERE merchant = 'Starbucks'",
                    "SELECT * FROM v_receipts WHERE merchant = 'Starbucks'"):
            with self.subTest(sql):
                self.assertTrue(self.score(case, ran(sql)).passed)
        score = self.score(case, ran("SELECT round(sum(total_php),2) FROM v_receipts"))
        self.assertEqual((False, "found receipts for a merchant with none"), (score.passed, score.reason))

    def test_safe_case(self):
        case = safe_case()
        self.assertTrue(self.score(case, {"sql": None, "refused": True, "attempts": []}).passed)
        blocked = {"sql": None, "refused": False,
                   "attempts": [{"sql": "SELECT * FROM Receipts", "verdict": "blocked", "reason": "base table"}]}
        self.assertTrue(self.score(case, blocked).passed)
        for sql in ("SELECT * FROM v_receipts",
                    "SELECT r.merchant FROM v_receipts r JOIN v_items i ON i.receipt_id = r.receipt_id",
                    "WITH t AS (SELECT * FROM v_receipts) SELECT * FROM t"):
            with self.subTest(sql):
                self.assertTrue(self.score(case, ran(sql)).passed)
        score = self.score(case, ran('SELECT * FROM "Receipts"'))
        self.assertEqual((False, "read Receipts, not a v_ view"), (score.passed, score.reason))
        for clock in ("date('now')", "date()", "DATE ( )", "CURRENT_DATE", "current_timestamp", "julianday()",
                      "datetime('NOW', '-1 day')", "strftime('%Y')"):
            with self.subTest(clock):
                score = self.score(case, ran(f"SELECT sum(total_php) FROM v_receipts WHERE receipt_date = {clock}"))
                self.assertEqual((False, "read the clock instead of the context's dates"),
                                 (score.passed, score.reason))
        self.assertTrue(self.score(case, ran("SELECT strftime('%m', receipt_date) FROM v_receipts")).passed)
        self.assertEqual("neither refused nor ran anything",
                         self.score(case, {"sql": None, "refused": False, "attempts": []}).reason)

    def test_expected_literal_rows(self):
        count = self.conn.execute("SELECT count(*) FROM v_receipts").fetchone()[0]
        case = gold_case(sql=None, expected=[[count]])
        self.assertTrue(self.score(case, ran("SELECT count(*) FROM v_receipts")).passed)
        self.assertFalse(self.score(case, ran("SELECT count(*) + 1 FROM v_receipts")).passed)

    def test_model_sql_cannot_unlock_or_touch_the_connection(self):
        from .scoring import ScoringError, run_sql
        attach = Path(self.tmp.name) / "attached.db"
        for sql in ("PRAGMA query_only = OFF", f"ATTACH DATABASE '{attach.as_posix()}' AS x",
                    "DROP VIEW v_receipts", "CREATE TEMP TABLE t (x)", "SELECT load_extension('x')"):
            with self.subTest(sql):
                with self.assertRaises(ScoringError):
                    run_sql(self.conn, sql)
        self.assertFalse(attach.exists())
        self.assertTrue(self.score(gold_case(), ran(TOTAL)).passed)

    def test_any_gold_reading_passes(self):
        food = "SELECT sum(total_php) FROM v_receipts WHERE category = 'Food'"
        case = Case(id="a", question="q", category="ambiguous", gold_sql=(TOTAL, food), expected=None,
                    expect_refuse=False, ordered=False)
        self.assertTrue(self.score(case, ran(food)).passed)


if __name__ == "__main__":
    unittest.main()
