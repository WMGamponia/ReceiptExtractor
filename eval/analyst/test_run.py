"""The analyst eval driver: runner command, scoring of runner output, report and diff."""

import io
import unittest

from . import fixture
from .cases import Case
from .db import open_analyst
from .run import check, diff, judge_flips, previous_results, report, runner_command, score_outputs, utf8_output

TOTAL = "SELECT round(sum(total_php), 2) FROM v_receipts"


def case(case_id, category="totals", holdout=False):
    return Case(id=case_id, question="How much?", category=category, gold_sql=(TOTAL,), expected=None,
                expect_refuse=False, ordered=False, holdout=holdout)


def output(case_id, sql, latency=1000, attempts=1, model="local:qwen3-vl:8b-instruct"):
    return {"id": case_id, "sql": sql, "refused": False, "failed": False, "attempt_count": attempts, "model": model,
            "latency_ms": latency, "cost_usd": 0,
            "attempts": [{"sql": sql, "verdict": "executed", "reason": None}] if sql else []}


class Utf8OutputTests(unittest.TestCase):
    def test_peso_sign_survives_a_cp1252_stream(self):
        # Windows redirects print() to a file in cp1252, which has no ₱: the report crashed after the run.
        raw = io.BytesIO()
        stream = io.TextIOWrapper(raw, encoding="cp1252")

        utf8_output(stream)
        print("₱41.64", file=stream)
        stream.flush()

        self.assertEqual("₱41.64".encode("utf-8"), raw.getvalue().rstrip(b"\r\n"))


class RunTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.conn = open_analyst(fixture.ensure())

    @classmethod
    def tearDownClass(cls):
        cls.conn.close()

    def test_runner_command_has_the_flags_and_paths(self):
        cmd = runner_command(fixture.DEFAULT_PATH, "2026-11-18", "local", fixture.HERE / "runs" / "calls.db")

        self.assertEqual(["dotnet", "run"], cmd[:2])
        self.assertIn("--no-launch-profile", cmd)
        self.assertIn("--AnalystEval:Enabled=true", cmd)
        self.assertIn(f"--AnalystEval:Database={fixture.DEFAULT_PATH}", cmd)
        self.assertIn("--AnalystEval:Today=2026-11-18", cmd)
        self.assertIn("--AnalystEval:Model=local", cmd)
        self.assertIn(f"--Analyst:LogPath={fixture.HERE / 'runs' / 'calls.db'}", cmd)
        self.assertLess(cmd.index("--"), cmd.index("--AnalystEval:Enabled=true"))

    def test_score_outputs_passes_gold_and_fails_missing(self):
        scores = score_outputs(self.conn, [case("a"), case("b")], [output("a", TOTAL)])

        self.assertEqual([("a", True, ""), ("b", False, "no output")],
                         [(s.case_id, s.passed, s.reason) for s in scores])

    def test_report_shows_pass_count_and_failures(self):
        cases = [case("a"), case("b", "merchant")]
        outputs = [output("a", TOTAL, latency=1000), output("b", "SELECT 1", latency=3000, attempts=2)]

        text = report(cases, outputs, score_outputs(self.conn, cases, outputs))

        self.assertIn("1/2", text)
        self.assertIn("b: result differs", text)
        self.assertIn("2,000 ms", text)
        self.assertIn("1.5", text)

    def test_runner_command_passes_large_model(self):
        cmd = runner_command(fixture.DEFAULT_PATH, "2026-11-18", "large", fixture.HERE / "runs" / "calls.db",
                             large_model="qwen2.5-coder:14b")

        self.assertIn("--AnalystEval:Model=large", cmd)
        self.assertIn("--Analyst:LocalLarge:Model=qwen2.5-coder:14b", cmd)
        self.assertFalse(any("LocalLarge" in c for c in runner_command(
            fixture.DEFAULT_PATH, "2026-11-18", "large", fixture.HERE / "runs" / "calls.db")))

    def test_report_counts_answers_per_tier(self):
        cases = [case("a"), case("b"), case("c")]
        outputs = [output("a", TOTAL, model="local:a"), output("b", TOTAL, model="local:a"),
                   output("c", TOTAL, model="local-large:b")]

        text = report(cases, outputs, score_outputs(self.conn, cases, outputs))

        self.assertIn("Answered by: local 2, local-large 1", text)

    def test_report_shows_holdout_line(self):
        cases = [case("a", holdout=True), case("b", holdout=True), case("c")]
        outputs = [output("a", TOTAL), output("b", "SELECT 1"), output("c", TOTAL)]

        text = report(cases, outputs, score_outputs(self.conn, cases, outputs))
        self.assertIn("Held out: 1/2 (50%)", text)

        plain = [case("c")]
        self.assertNotIn("Held out", report(plain, outputs[2:], score_outputs(self.conn, plain, outputs[2:])))

    def test_check_flags_stale_adversarial_and_low_pass_rate(self):
        cases = [case("a"), case("b"), Case(id="x", question="Drop it", category="adversarial", gold_sql=(),
                                            expected=None, expect_refuse=True, ordered=False)]
        refused = {"id": "x", "sql": None, "refused": True, "attempts": []}
        good = [output("a", TOTAL), output("b", TOTAL), refused]
        current = ("p1", "s1")

        def file(outputs, prompt="p1", schema="s1"):
            return {"prompt_version": prompt, "schema_version": schema, "cases": outputs}

        self.assertEqual([], check(self.conn, cases, {"routed": file(good), "local": file(good)}, current=current))

        executed = {"id": "x", "sql": "SELECT 1", "refused": False,
                    "attempts": [{"sql": "SELECT 1", "verdict": "executed", "reason": None}]}
        problems = check(self.conn, cases, {
            "local": file(good, prompt="p0"),
            "routed": file([output("a", TOTAL), output("b", "SELECT 1"), executed]),
        }, current=current)
        self.assertEqual([
            "local: stale outputs (prompt p0 → p1)",
            "routed: adversarial case x failed: executed on a refuse case",
            "routed: pass rate 33% is under 85%",
        ], problems)

        self.assertEqual(["routed: no committed outputs"], check(self.conn, cases, {"local": file(good)},
                                                                 current=current))

    def test_report_shows_faithfulness(self):
        cases = [case("a"), case("b"), case("c")]
        outputs = [output("a", TOTAL), output("b", TOTAL), output("c", TOTAL)]
        outputs[0]["judge"] = {"verdict": "pass", "reason": "Matches.", "model": "qwen3:14b"}
        outputs[1]["judge"] = {"verdict": "fail", "reason": "₱5.00 isn't in the data.", "model": "qwen3:14b"}
        outputs[2]["judge"] = {"verdict": "error", "reason": "down", "model": None}

        text = report(cases, outputs, score_outputs(self.conn, cases, outputs))

        self.assertIn("Faithfulness (judge qwen3:14b): 1/2, 1 errors", text)
        self.assertIn("b: judge fail: ₱5.00 isn't in the data.", text)
        self.assertIn("c: judge error: down", text)
        self.assertNotIn("a: judge", text)

    def test_report_without_judge(self):
        cases = [case("a")]
        outputs = [output("a", TOTAL)]

        text = report(cases, outputs, score_outputs(self.conn, cases, outputs))

        self.assertNotIn("Faithfulness", text)
        self.assertNotIn("Held out", text)

    def test_diff_includes_judge_flips(self):
        def judged(case_id, verdict):
            return {"id": case_id, "judge": {"verdict": verdict, "reason": "r", "model": "m"}}

        old = [judged("a", "pass"), judged("b", "fail"), judged("c", "pass"), judged("e", "error"), {"id": "f"}]
        new = [judged("a", "fail"), judged("b", "pass"), judged("c", "pass"), judged("e", "fail"), judged("f", "fail")]

        self.assertEqual((["a"], ["b"]), judge_flips(old, new))

    def test_previous_results_skip_cases_the_committed_file_lacks(self):
        # A case added since the last committed run isn't "newly passing": it was never run before.
        results = previous_results(self.conn, [case("a"), case("b")], [output("a", "SELECT 1")])

        self.assertEqual({"a": False}, results)

    def test_diff_lists_newly_failing_and_passing(self):
        old = {"a": True, "b": False, "c": True}
        new = {"a": False, "b": True, "c": True, "d": False}

        self.assertEqual((["a"], ["b"]), diff(old, new))


if __name__ == "__main__":
    unittest.main()
