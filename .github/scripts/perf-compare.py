#!/usr/bin/env python3
"""Compare perf-measure medians against baselines (advisory RSS and wall_s).

Usage:
    perf-compare.py <results-dir> [--table-out PATH] [--measured-out PATH]

Reads run_1..run_5.json from <results-dir>, medians per scenario, compares to
tests/perf/baselines.json. High RSS produces a warning, not a failing exit
status. Measurement errors still fail. Prints the markdown table to stdout
and appends failed=/table outputs when GITHUB_OUTPUT is set (GitHub Actions).
"""

import json
import os
import sys
from pathlib import Path

# Add current script directory to sys.path so perf_utils can be imported
sys.path.insert(0, str(Path(__file__).resolve().parent))

from perf_utils import (
    compute_variability,
    format_context_section,
    format_variability_table,
    get_runtime_context,
    load_runs,
    median,
    workload_problem,
)

WALL_THRESHOLD = 1.25  # informational only — never fails the job
RSS_THRESHOLD = 1.20  # advisory warning threshold
WALL_WARN_RATIO = 1.5


def parse_args(argv):
    if len(argv) < 2:
        return None
    results_dir = argv[1]
    table_out = None
    measured_out = os.path.join(results_dir, "measured.json")
    args = argv[2:]
    i = 0
    while i < len(args):
        if args[i] == "--table-out" and i + 1 < len(args):
            table_out = args[i + 1]
            i += 2
        elif args[i] == "--measured-out" and i + 1 < len(args):
            measured_out = args[i + 1]
            i += 2
        else:
            return None
    return results_dir, table_out, measured_out


def warn_wall(sc, ratio, measured, baseline):
    if ratio > WALL_WARN_RATIO:
        print(
            f"::warning title=Perf Guard (wall_s)::{sc} wall_s is {ratio:.2f}× "
            f"baseline ({measured:.2f}s vs {baseline:.2f}s). Likely performance regression — review recommended."
        )


def scenario_rows(sc, baseline, measured):
    bw = baseline["wall_s"]
    br = baseline["rss_kb"]
    mw = measured["wall_s"]
    mr = measured["rss_kb"]
    rw = mw / bw if bw > 0 else 0
    rr = mr / br if br > 0 else 0
    warn_wall(sc, rw, mw, bw)
    sw = "ℹ️" if rw <= WALL_THRESHOLD else "⚠️"  # informational, never fails
    sr = "✅" if rr <= RSS_THRESHOLD else "⚠️"
    rows = [
        f"| {sc} | wall_s | {bw:.2f} | {mw:.2f} | {rw:.2f}× | {sw} |",
        f"| {sc} | rss_kb | {br} | {mr:.0f} | {rr:.2f}× | {sr} |",
    ]
    return rows, rr > RSS_THRESHOLD


def build_table(baselines, medians, scenarios, variability=None, context=None):
    rows = []
    failed = False
    for sc in scenarios:
        sc_rows, sc_failed = scenario_rows(sc, baselines[sc], medians[sc])
        rows.extend(sc_rows)
        failed = failed or sc_failed
    table = "| Scenario | Metric | Baseline | Measured | Ratio | Status |\n"
    table += "|----------|--------|----------|----------|-------|--------|\n"
    table += "\n".join(rows)
    if variability:
        table += "\n\n" + format_variability_table(variability, scenarios)
    if context:
        table += "\n\n" + format_context_section(context)
    return table, failed


def emit_outputs(table, failed, medians, table_out, measured_out):
    print(table)
    with open(measured_out, "w") as f:
        json.dump(medians, f, indent=2)
    if table_out is not None:
        with open(table_out, "w") as f:
            f.write(table + "\n")
    gh_out = os.environ.get("GITHUB_OUTPUT")
    if gh_out:
        with open(gh_out, "a") as f:
            f.write(f"failed={'true' if failed else 'false'}\n")
            f.write(f"table<<EOF\n{table}\nEOF\n")


def classify_workloads(baselines, runs, scenarios):
    comparable = []
    errors = []
    for sc in scenarios:
        baseline_workload = baselines[sc].get("workload")
        for index, run in enumerate(runs, 1):
            problem = workload_problem(baseline_workload, run[sc].get("workload"))
            if problem:
                errors.append(f"{sc} (run_{index}.json): {problem}")
                break
        else:
            comparable.append(sc)
    return comparable, errors


def main() -> int:
    parsed = parse_args(sys.argv)
    if parsed is None:
        print(
            "usage: perf-compare.py <results-dir> [--table-out PATH] [--measured-out PATH]",
            file=sys.stderr,
        )
        return 2
    results_dir, table_out, measured_out = parsed

    baseline_path = Path("tests/perf/baselines.json")
    for destination in (measured_out, table_out, os.environ.get("GITHUB_OUTPUT")):
        if destination and Path(destination).exists() and baseline_path.samefile(destination):
            print("perf-compare: cannot use the baseline file as output", file=sys.stderr)
            return 2

    with baseline_path.open() as f:
        baselines = json.load(f)
    scenarios = [k for k in baselines if not k.startswith("_")]

    try:
        runs = load_runs(results_dir, scenarios)
    except FileNotFoundError as e:
        print(f"perf-compare: missing run file: {e.filename}", file=sys.stderr)
        return 2
    except ValueError as e:
        print(f"perf-compare: {e}", file=sys.stderr)
        return 2

    comparable, errors = classify_workloads(baselines, runs, scenarios)

    medians = {
        sc: {
            "wall_s": median([r[sc]["wall_s"] for r in runs]),
            "rss_kb": median([r[sc]["rss_kb"] for r in runs]),
        }
        for sc in comparable
    }
    variability = compute_variability(runs, comparable)
    context = get_runtime_context()

    table, failed = build_table(
        baselines,
        medians,
        comparable,
        variability=variability,
        context=context,
    )
    if errors:
        guidance = "Rerun the measurements and capture a compatible baseline with the Performance Baseline Refresh workflow."
        for error in errors:
            print(f"perf-compare: {error}. {guidance}", file=sys.stderr)
        table += "\n\n### Non-comparable workloads\n\n"
        table += "\n".join(f"- {error}" for error in errors)
        table += f"\n\n{guidance}"
    emit_outputs(table, failed or bool(errors), medians, table_out, measured_out)

    if failed:
        print("::warning title=Perf Guard (rss_kb)::Peak RSS exceeds 1.20× baseline; review recommended.")
    elif not errors:
        print("✅ All scenarios within thresholds.")
    return 2 if errors else 0


if __name__ == "__main__":
    raise SystemExit(main())
