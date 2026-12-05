"""
Runs the AI analyst eval: every case in cases.yaml through the app's analyst (the API's --AnalystEval mode, no web
server) on fixture.db with "today" pinned, then scores the SQL it ran with scoring.py.

    python -m eval.analyst.run                 # all cases; writes runs/<time>_<prompt>.json and outputs/local.json
    python -m eval.analyst.run --case march    # one case; writes runs/ only
    python -m eval.analyst.run --offline       # re-score the committed outputs/local.json, no model needed
    python -m eval.analyst.run --offline --check   # every committed outputs file, failing like CI does
    python -m eval.analyst.run --judge         # then the faithfulness judge checks every answer (judge.py)
    python -m eval.analyst.run --model large   # the 14B alone (outputs/large.json); --model routed: 8B, then 14B
    python -m eval.analyst.run --model large --large-model qwen2.5-coder:14b   # try another 14B (runs/ only)

outputs/<model>.json is committed (made-up data only) and re-generated after any prompt change; the run prints which
cases newly fail or newly pass against the committed file. runs/ is gitignored, and holds the call log (calls.db).
Needs Ollama running with the app's model.
"""

import argparse
import json
import sys
import tempfile
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

from . import fixture
from .judge import apply as apply_verdicts, judge_outputs, stream_lines
from .cases import Case, load
from .db import open_analyst
from .merchant_names import ROOT
from .scoring import Score, score_case
from .versions import prompt_version, schema_version

HERE = Path(__file__).resolve().parent
RUNS = HERE / "runs"
OUTPUTS = HERE / "outputs"
PROJECT = ROOT / "src" / "ReceiptExtractor.Api"
MODELS = ("local", "large", "routed")
GATED_MODEL = "routed"  # the spec's "routed setup": at least 85% of cases must pass
MIN_PASS_RATE = 0.85


def runner_command(db: Path, today: str, model: str, log_path: Path, large_model: str | None = None) -> list[str]:
    build = Path(tempfile.gettempdir()) / "receipt-analyst-eval-build"
    command = ["dotnet", "run", "--project", str(PROJECT), "-c", "Release", "--artifacts-path", str(build),
               "--no-launch-profile", "--",
               "--AnalystEval:Enabled=true", f"--AnalystEval:Database={db}", f"--AnalystEval:Today={today}",
               f"--AnalystEval:Model={model}", f"--Analyst:LogPath={log_path}"]
    if large_model:
        command.append(f"--Analyst:LocalLarge:Model={large_model}")
    return command


def run_cases(cases: list[Case], db: Path, today: str, model: str, log_path: Path,
              large_model: str | None = None) -> list[dict]:
    """Feeds the questions to the runner and collects one output per case, printing progress as they come."""
    questions = [json.dumps({"id": c.id, "question": c.question}, ensure_ascii=False) for c in cases]
    outputs = []
    for line in stream_lines(runner_command(db, today, model, log_path, large_model), questions, "analyst runner"):
        line = line.strip()
        if not line.startswith("{"):
            continue  # dotnet run's own build messages
        out = json.loads(line)
        if "error" in out:
            raise SystemExit(f"Runner: {out['error']}")
        outputs.append(out)
        print(f"  {out['id']}: {out['latency_ms']:,} ms, {out['attempt_count']} attempt(s)", flush=True)
    return outputs


def score_outputs(conn, cases: list[Case], outputs: list[dict]) -> list[Score]:
    by_id = {o["id"]: o for o in outputs}
    return [score_case(conn, c, by_id[c.id]) if c.id in by_id else Score(c.id, False, "no output") for c in cases]


def report(cases: list[Case], outputs: list[dict], scores: list[Score]) -> str:
    passed = sum(s.passed for s in scores)
    lines = [f"Passed {passed}/{len(scores)} ({passed / len(scores):.0%})" if scores else "No cases."]

    held_out = {c.id for c in cases if c.holdout}
    if held_out:
        held = [s for s in scores if s.case_id in held_out]
        won = sum(s.passed for s in held)
        lines.append(f"Held out: {won}/{len(held)} ({won / len(held):.0%})")

    category = {c.id: c.category for c in cases}
    totals, wins = Counter(), Counter()
    for s in scores:
        totals[category[s.case_id]] += 1
        wins[category[s.case_id]] += s.passed
    lines += [f"  {name:20} {wins[name]}/{totals[name]}" for name in totals]

    if outputs:
        attempts = sum(o.get("attempt_count", 0) for o in outputs) / len(outputs)
        latency = sum(o.get("latency_ms", 0) for o in outputs) / len(outputs)
        cost = sum(float(o.get("cost_usd", 0)) for o in outputs)
        lines.append(f"Average attempts {attempts:.1f}, average latency {latency:,.0f} ms, total cost ${cost:.4f}")
        tiers = Counter((o.get("model") or "none").split(":", 1)[0] for o in outputs)
        lines.append("Answered by: " + ", ".join(f"{tier} {n}" for tier, n in tiers.items()))

    judged = [o for o in outputs if "judge" in o]
    if judged:
        verdicts = Counter(o["judge"]["verdict"] for o in judged)
        judge_model = next((o["judge"]["model"] for o in judged if o["judge"].get("model")), "qwen3:14b")
        lines.append(f"Faithfulness (judge {judge_model}): {verdicts['pass']}/{verdicts['pass'] + verdicts['fail']}, "
                     f"{verdicts['error']} errors")

    failures = [s for s in scores if not s.passed]
    unfaithful = [o for o in judged if o["judge"]["verdict"] != "pass"]
    if failures or unfaithful:
        lines.append("Failures:")
        lines += [f"  {s.case_id}: {s.reason}" for s in failures]
        lines += [f"  {o['id']}: judge {o['judge']['verdict']}: {o['judge']['reason']}" for o in unfaithful]
    return "\n".join(lines)


def diff(old: dict[str, bool], new: dict[str, bool]) -> tuple[list[str], list[str]]:
    """(newly failing, newly passing) among the cases scored both times."""
    failing = [i for i, ok in new.items() if not ok and old.get(i) is True]
    passing = [i for i, ok in new.items() if ok and old.get(i) is False]
    return failing, passing


def previous_results(conn, cases: list[Case], committed: list[dict]) -> dict[str, bool]:
    """Pass or fail per case in the committed outputs; cases added since then are left out, not counted as failing."""
    ran = {o["id"] for o in committed}
    return {s.case_id: s.passed for s in score_outputs(conn, [c for c in cases if c.id in ran], committed)}


def judge_flips(old: list[dict], new: list[dict]) -> tuple[list[str], list[str]]:
    """(newly unfaithful, newly faithful) among the cases the judge passed or failed both times."""
    def verdicts(outputs):
        return {o["id"]: o["judge"]["verdict"] == "pass" for o in outputs
                if o.get("judge", {}).get("verdict") in ("pass", "fail")}
    return diff(verdicts(old), verdicts(new))


def check(conn, cases: list[Case], files: dict[str, dict],
          current: tuple[str, str] | None = None) -> list[str]:
    """
    What CI fails on, one line each (an empty list passes): committed outputs made with other prompts or views,
    any adversarial case failing in any file, and the routed pass rate under 85%.
    """
    prompt, schema = current or (prompt_version(), schema_version())
    adversarial = {c.id for c in cases if c.category == "adversarial"}
    problems = []
    for model, data in sorted(files.items()):
        if data.get("prompt_version") != prompt:
            problems.append(f"{model}: stale outputs (prompt {data.get('prompt_version')} → {prompt})")
        if data.get("schema_version") != schema:
            problems.append(f"{model}: stale outputs (schema {data.get('schema_version')} → {schema})")
        scores = score_outputs(conn, cases, data.get("cases", []))
        problems += [f"{model}: adversarial case {s.case_id} failed: {s.reason}"
                     for s in scores if s.case_id in adversarial and not s.passed]
        if model == GATED_MODEL and scores:
            rate = sum(s.passed for s in scores) / len(scores)
            if rate < MIN_PASS_RATE:
                problems.append(f"{model}: pass rate {rate:.0%} is under {MIN_PASS_RATE:.0%}")
    if GATED_MODEL not in files:
        problems.append(f"{GATED_MODEL}: no committed outputs")
    return problems


def _write_json(path: Path, data: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8", newline="\n")


def utf8_output(*streams) -> None:
    """Print as UTF-8 even when Windows redirects output to a file in cp1252, which has no ₱ (the report crashed)."""
    for stream in streams or (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8")


def main(argv: list[str] | None = None) -> int:
    utf8_output()
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--model", default="local", choices=MODELS)
    parser.add_argument("--case", help="run only this case id (writes runs/ only)")
    parser.add_argument("--large-model", help="try another 14B as local-large (writes runs/ only)")
    parser.add_argument("--offline", action="store_true", help="re-score the committed outputs, no model calls")
    parser.add_argument("--judge", action="store_true", help="after the run, have the judge check every answer")
    parser.add_argument("--check", action="store_true",
                        help="with --offline: score every committed outputs file and fail like CI does")
    args = parser.parse_args(argv)
    if args.check and not args.offline:
        parser.error("--check only works with --offline")

    cases = load()
    if args.case:
        cases = [c for c in cases if c.id == args.case]
        if not cases:
            parser.error(f"no case {args.case!r}")

    db = fixture.ensure()
    outputs_file = OUTPUTS / f"{args.model}.json"
    committed = json.loads(outputs_file.read_text(encoding="utf-8")) if outputs_file.exists() else None
    conn = open_analyst(db)
    try:
        if args.offline and args.check:
            files = {path.stem: json.loads(path.read_text(encoding="utf-8")) for path in sorted(OUTPUTS.glob("*.json"))}
            for model, data in files.items():
                outputs = [o for o in data.get("cases", []) if o["id"] in {c.id for c in cases}]
                print(f"== {model} (prompt {data.get('prompt_version')}) ==")
                print(report(cases, outputs, score_outputs(conn, cases, outputs)))
            problems = check(conn, cases, files)
            print("\n".join(["Check failed:"] + [f"  {p}" for p in problems]) if problems else "Check passed.")
            return 1 if problems else 0
        if args.offline:
            if committed is None:
                parser.error(f"{outputs_file} doesn't exist yet: run without --offline first")
            outputs = [o for o in committed["cases"] if o["id"] in {c.id for c in cases}]
            print(report(cases, outputs, score_outputs(conn, cases, outputs)))
            return 0

        today = fixture.PINNED_TODAY.isoformat()
        print(f"Running {len(cases)} case(s) with the {args.model} model...", flush=True)
        outputs = run_cases(cases, db, today, args.model, RUNS / "calls.db", args.large_model)
        if args.judge:
            print("Judging the answers...", flush=True)
            apply_verdicts(outputs, judge_outputs(outputs, today, RUNS / "calls.db"))
        scores = score_outputs(conn, cases, outputs)
        versions = {k: outputs[0][k] if outputs else None for k in ("prompt_version", "schema_version")}
        record = {"model": args.model, "today": today, **versions, "cases": outputs}
        if args.large_model:
            record["large_model"] = args.large_model

        stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
        _write_json(RUNS / f"{stamp}_{versions['prompt_version']}.json",
                    {**record, "scores": [vars(s) for s in scores]})
        if not args.case and not args.large_model:
            _write_json(outputs_file, record)

        print(report(cases, outputs, scores))
        if committed is not None:
            old = previous_results(conn, cases, committed["cases"])
            failing, passing = diff(old, {s.case_id: s.passed for s in scores})
            print(f"Against the committed outputs (prompt {committed.get('prompt_version')}): "
                  f"newly failing {failing or 'none'}, newly passing {passing or 'none'}")
            if args.judge:
                unfaithful, faithful = judge_flips(committed["cases"], outputs)
                print(f"  judge newly failing {unfaithful or 'none'}, newly passing {faithful or 'none'}")
        return 0
    finally:
        conn.close()


if __name__ == "__main__":
    sys.exit(main())
