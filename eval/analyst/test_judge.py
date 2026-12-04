"""The faithfulness judge's driver: runner command and which cases go to the judge."""

import json
import sys
import threading
import unittest
from pathlib import Path

from .judge import judge_command, judge_requests, stream_lines


def output(case_id, judgeable=True):
    return {"id": case_id, "question": "How much?", "answer": "₱1.00\n\n1 receipt is still waiting for review.",
            "answer_body": "₱1.00", "data": '{"rows":[]}', "judgeable": judgeable}


class JudgeTests(unittest.TestCase):
    def test_command_has_judge_flag(self):
        cmd = judge_command("2026-11-18", Path("runs") / "calls.db")

        self.assertEqual(["dotnet", "run"], cmd[:2])
        self.assertIn("--AnalystEval:Enabled=true", cmd)
        self.assertIn("--AnalystEval:Judge=true", cmd)
        self.assertIn(f"--Analyst:LogPath={Path('runs') / 'calls.db'}", cmd)
        self.assertLess(cmd.index("--"), cmd.index("--AnalystEval:Judge=true"))

    def test_large_input_with_replies_does_not_deadlock(self):
        # The child answers each line before reading the next, like the runner. Writing all the input before reading
        # any output filled both pipes (about 4 KB on Windows) and hung the first judge run.
        child = [sys.executable, "-c",
                 "import sys\nfor line in sys.stdin:\n    print('{\"n\": \"' + 'x' * 2000 + '\"}', flush=True)"]
        lines = [json.dumps({"data": "y" * 5000}) for _ in range(50)]
        result = []
        worker = threading.Thread(target=lambda: result.extend(stream_lines(child, lines)), daemon=True)

        worker.start()
        worker.join(timeout=30)

        self.assertFalse(worker.is_alive(), "stream_lines deadlocked")
        self.assertEqual(50, len(result))

    def test_only_judgeable_cases_are_sent(self):
        outputs = [output("a"), output("b", judgeable=False), output("c"), {"id": "old", "question": "q"}]

        requests = judge_requests(outputs)

        self.assertEqual(["a", "c"], [r["id"] for r in requests])
        self.assertEqual({"id": "a", "question": "How much?", "data": '{"rows":[]}', "answer": "₱1.00"}, requests[0])


if __name__ == "__main__":
    unittest.main()
