"""
The faithfulness judge (spec section 5): a second model (the API's Analyst:Judge tier, qwen3:14b) checks every
answer the analyst wrote against the data it was written from. Runs the API's --AnalystEval:Judge mode.

    python -m eval.analyst.judge                 # judges the committed outputs/routed.json
    python -m eval.analyst.judge --model all     # every committed outputs file

Each judged case gets a "judge" field ({"verdict": "pass"|"fail"|"error", "reason", "model"}) and the file is saved.
Refusals, failures and "nothing found" answers aren't judged: there is nothing to check them against.
Needs Ollama running with the judge's model.
"""

import argparse
import json
import subprocess
import sys
import tempfile
import threading
from pathlib import Path

from . import fixture
from .merchant_names import ROOT

HERE = Path(__file__).resolve().parent
OUTPUTS = HERE / "outputs"
RUNS = HERE / "runs"
PROJECT = ROOT / "src" / "ReceiptExtractor.Api"
MODELS = ("local", "large", "routed")


def stream_lines(command: list[str], lines: list[str], name: str = "runner"):
    """
    Runs command with the lines on stdin and yields its stdout lines as they come. The input is written on its own
    thread: the runner answers each line before reading the next, so writing it all first fills both pipes (about
    4 KB on Windows) and hangs.
    """
    process = subprocess.Popen(command, cwd=ROOT, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True,
                               encoding="utf-8")

    def feed():
        try:
            for line in lines:
                process.stdin.write(line + "\n")
            process.stdin.close()
        except (BrokenPipeError, OSError):
            pass  # the runner stopped early; its exit code says why

    writer = threading.Thread(target=feed, daemon=True)
    writer.start()
    yield from process.stdout
    writer.join()
    if process.wait() != 0:
        raise SystemExit(f"The {name} exited with code {process.returncode}.")


def judge_command(today: str, log_path: Path) -> list[str]:
    build = Path(tempfile.gettempdir()) / "receipt-analyst-eval-build"
    return ["dotnet", "run", "--project", str(PROJECT), "-c", "Release", "--artifacts-path", str(build),
            "--no-launch-profile", "--",
            "--AnalystEval:Enabled=true", "--AnalystEval:Judge=true", f"--AnalystEval:Today={today}",
            f"--Analyst:LogPath={log_path}"]


def judge_requests(outputs: list[dict]) -> list[dict]:
    """One judge request per judgeable case: the answer without the lines about uncounted receipts."""
    return [{"id": o["id"], "question": o["question"], "data": o["data"], "answer": o["answer_body"]}
            for o in outputs if o.get("judgeable")]


def judge_outputs(outputs: list[dict], today: str, log_path: Path) -> dict[str, dict]:
    """Case id → {"verdict", "reason", "model"} for every judgeable case, printing progress as verdicts come."""
    requests = judge_requests(outputs)
    if not requests:
        return {}
    verdicts = {}
    for line in stream_lines(judge_command(today, log_path), [json.dumps(r, ensure_ascii=False) for r in requests],
                             "judge runner"):
        line = line.strip()
        if not line.startswith("{"):
            continue  # dotnet run's own build messages
        out = json.loads(line)
        if "error" in out:
            raise SystemExit(f"Judge runner: {out['error']}")
        verdicts[out["id"]] = {"verdict": out["verdict"], "reason": out["reason"], "model": out["model"]}
        print(f"  {out['id']}: {out['verdict']} ({out['latency_ms']:,} ms)", flush=True)
    return verdicts


def apply(outputs: list[dict], verdicts: dict[str, dict]) -> None:
    """Writes each verdict into its case; cases the judge skipped lose any old verdict."""
    for o in outputs:
        o.pop("judge", None)
        if o["id"] in verdicts:
            o["judge"] = verdicts[o["id"]]


def write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--model", default="routed", choices=MODELS + ("all",))
    args = parser.parse_args(argv)

    for model in MODELS if args.model == "all" else (args.model,):
        path = OUTPUTS / f"{model}.json"
        if not path.exists():
            print(f"{path} doesn't exist yet: run python -m eval.analyst.run --model {model} first")
            continue
        data = json.loads(path.read_text(encoding="utf-8"))
        print(f"Judging {model}...", flush=True)
        verdicts = judge_outputs(data["cases"], data.get("today") or fixture.PINNED_TODAY.isoformat(),
                                 RUNS / "calls.db")
        apply(data["cases"], verdicts)
        write_json(path, data)
        passed = sum(v["verdict"] == "pass" for v in verdicts.values())
        errors = sum(v["verdict"] == "error" for v in verdicts.values())
        print(f"{model}: {passed}/{len(verdicts) - errors} faithful, {errors} errors")
    return 0


if __name__ == "__main__":
    sys.exit(main())
