#!/usr/bin/env python3
"""Advisory test effectiveness summary from existing CI job evidence. Read-only, no reruns."""
import argparse
from collections import Counter, defaultdict
from datetime import datetime
import json
from pathlib import Path
import re
from statistics import median
import subprocess
import time
import unittest

REPO = "dwojtaszek/zipper"
BACKLOG_ISSUE = 1456
PLATFORM_RE = re.compile(r"(?:build-and-test|e2e-unix) \(([^,]+),\s*([^,)]+)")
SHARD_RE = re.compile(r"quality-audit \((shard \d+)\)")
BACKLOG_COMMIT_RE = re.compile(r"\*\*Commit:\*\*\s*`([0-9a-f]+)`")
BACKLOG_RUN_RE = re.compile(r"\*\*Workflow run:\*\*\s*(\S+)")
BACKLOG_TOTAL_RE = re.compile(r"\*\*Showing:\*\*\s*top\s+\d+\s+of\s+(\d+)\s+unique candidates")
INFRA_CONCLUSIONS = frozenset({"startup_failure", "timed_out", "action_required"})
PR_FAST_PATH_STEPS = ("Run DocsDriftTests", "Validate requirement traceability")
GOLDEN_PR_STEP = "Run golden scenarios"  # Historical standalone PR jobs
GOLDEN_BUILD_STEP = "Golden parity against shipped Linux candidate"
AUDIT_NEUTRAL_SKIP_STEP = "Neutral skip summary"
AUDIT_MUTATION_STEP = "Mutation testing shard (Phase 2)"
OUTCOME_RANK = {
    "failure": 6,
    "infrastructure": 5,
    "required skip": 4,
    "missing": 3,
    "unknown": 2,
    "permitted skip": 1,
    "success": 0,
}


def api(path, counter=None):
    if counter is not None:
        counter["api_calls"] += 1
    output = subprocess.check_output(
        ["gh", "api", f"repos/{REPO}/actions/{path}"],
        text=True,
    )
    return json.loads(output)


def parse_backlog_snapshot(body, url="unavailable"):
    """Parse read-only metadata from the pinned quality backlog issue body."""
    if not body:
        return None
    commit = BACKLOG_COMMIT_RE.search(body)
    run_url = BACKLOG_RUN_RE.search(body)
    total = BACKLOG_TOTAL_RE.search(body)
    if not (commit and run_url and total):
        return None
    return {
        "commit": commit.group(1),
        "run_url": run_url.group(1),
        "unique_candidates": int(total.group(1)),
        "issue_url": url,
    }


def fetch_backlog_snapshot(counter=None):
    """Read pinned #1456 metadata without editing the bot-managed issue."""
    if counter is not None:
        counter["api_calls"] += 1
    try:
        output = subprocess.check_output(
            ["gh", "issue", "view", str(BACKLOG_ISSUE), "--repo", REPO, "--json", "body,url"],
            text=True,
        )
        payload = json.loads(output)
    except (OSError, subprocess.CalledProcessError, json.JSONDecodeError):
        return None
    return parse_backlog_snapshot(payload.get("body", ""), payload.get("url", "unavailable"))


def count_verifier_controls(conformance_dir=None):
    """Count registered conformance verifier tests statically (zero execution)."""
    root = Path(conformance_dir) if conformance_dir else Path(__file__).resolve().parents[2] / "tests" / "conformance"
    if not root.is_dir():
        return None
    suite = unittest.TestLoader().discover(str(root), pattern="test_*.py", top_level_dir=str(root))
    return suite.countTestCases()


def sample(limit=5, fetcher=api):
    """Fetch bounded completed runs from existing PR, main, and weekly audit workflows."""
    stats = {"api_calls": 0}
    records = []
    workflows = (
        ("pr", "PR", "event=pull_request"),
        ("build-and-test", "main", "branch=main&event=push"),
        ("typesafe-quality-audit", "quality-audit", "branch=main&event=schedule"),
    )
    for workflow, scope, query in workflows:
        runs = fetcher(f"workflows/{workflow}.yml/runs?status=completed&per_page={limit}&{query}", stats)
        for run in runs.get("workflow_runs", []):
            if run.get("conclusion") == "cancelled":
                records.append((scope, run, [], 0))
                continue
            jobs_payload = fetcher(f"runs/{run['id']}/jobs?filter=all&per_page=100", stats)
            jobs = jobs_payload.get("jobs", [])
            raw_total = jobs_payload.get("total_count")
            total_count = len(jobs) if raw_total is None else int(raw_total)
            records.append((scope, run, jobs, total_count))
    return records, stats


def suites(scope, platform):
    """Return (layer, step_name, required) tuples for build-and-test jobs."""
    if platform == "linux-x64":
        items = [
            ("unit", "Unit tests + coverage (Linux)", True),
            ("property", "Property-based test gate & summary (Linux)", True),
            ("timing", "Test timing report (Linux)", True),
            ("e2e", "Run full E2E suite (Unix)", True),
            ("conformance", "Verify Conformance Suites (Linux)", True),
            ("artifact-mutation", "Run Conformance Verifier Tests (Linux)", True),
            ("acceptance", "Accept exact self-contained executable (Unix)", True),
        ]
        return items

    items = [
        ("unit", "Unit tests (non-Linux)", True),
        ("unit", "Analyzer unit tests (non-Linux)", True),
    ]
    if platform == "win-x64":
        items.append(("e2e", "Run full E2E suite (Windows)", scope == "main"))
        if scope == "PR":
            items.append(("e2e", "Run Windows CLI batch smoke (PR)", True))
        items.append(("acceptance", "Accept exact self-contained executable (Windows)", scope == "main"))
        return items

    items.append(("e2e", "Run full E2E suite (macOS)", scope == "main"))
    items.append(("acceptance", "Accept exact self-contained executable (Unix)", scope == "main"))
    return items


def _parse_elapsed(started, completed):
    if not (started and completed):
        return None
    try:
        start = datetime.fromisoformat(started.replace("Z", "+00:00"))
        end = datetime.fromisoformat(completed.replace("Z", "+00:00"))
    except ValueError:
        return None
    elapsed = (end - start).total_seconds()
    return elapsed if elapsed >= 0 else None


def _fallback_outcome(job_conclusion, default_outcome):
    return ("infrastructure" if job_conclusion in INFRA_CONCLUSIONS else default_outcome), None


def observe(step, required, job_conclusion=None):
    if not step:
        return _fallback_outcome(job_conclusion, "missing")
    status = step.get("conclusion")
    if status == "success":
        return "success", _parse_elapsed(step.get("started_at"), step.get("completed_at"))
    if status == "failure":
        return "failure", None
    if status in INFRA_CONCLUSIONS:
        return "infrastructure", None
    if status == "skipped":
        return _fallback_outcome(job_conclusion, "required skip" if required else "permitted skip")
    return _fallback_outcome(job_conclusion, "unknown")


def _record_attempt(bucket, attempt_key, outcome, excluded):
    if attempt_key in bucket:
        excluded["duplicate_attempts"] += 1
        existing = bucket[attempt_key]
        if OUTCOME_RANK.get(outcome[0], -1) > OUTCOME_RANK.get(existing[0], -1):
            bucket[attempt_key] = outcome
        return
    bucket[attempt_key] = outcome


def _platform_from_job(name):
    if name.endswith("linux-candidate"):
        return "linux-x64"
    match = PLATFORM_RE.search(name)
    return match.group(2).strip() if match else None


def _steps_map(job):
    return {step.get("name"): step for step in job.get("steps", []) if isinstance(step, dict)}


def _is_verified_pr_fast_path(jobs):
    for job in jobs:
        if job.get("name") != "docs-only" or job.get("conclusion") != "success":
            continue
        steps = _steps_map(job)
        if any(steps.get(step_name, {}).get("conclusion") == "success" for step_name in PR_FAST_PATH_STEPS):
            return True
    return False


def _classify_non_build_run(scope, jobs):
    """Distinguish verified fast-path skips from blocked or missing builds."""
    if scope == "PR":
        return "docs_only_or_fast_path" if _is_verified_pr_fast_path(jobs) else "blocked_or_missing_builds"
    if scope == "main":
        prepare_ok = any(job.get("name") == "prepare" and job.get("conclusion") == "success" for job in jobs)
        return "stale_main_skip" if prepare_ok else "blocked_or_missing_builds"
    return None


def _run_exclusion_reason(scope, run, jobs, total_count):
    if run.get("conclusion") == "cancelled":
        return "cancelled"
    if total_count > len(jobs):
        return "incomplete_jobs"
    if scope in ("PR", "main"):
        active_build = any(
            _platform_from_job(job.get("name", "")) and job.get("conclusion") not in ("cancelled", "skipped")
            for job in jobs
            if not (scope == "PR" and _platform_from_job(job.get("name", "")) == "win-x64"
                    and _steps_map(job).get("Unit tests (non-Linux)", {}).get("conclusion") == "skipped"
                    and _is_verified_pr_fast_path(jobs))
        )
        if not active_build:
            return _classify_non_build_run(scope, jobs)
    elif scope == "quality-audit":
        active_shard = any(
            SHARD_RE.search(job.get("name", "")) and job.get("conclusion") not in ("cancelled", "skipped")
            for job in jobs
        )
        if not active_shard:
            return "blocked_or_missing_builds"
    return None


def _record_audit_job(groups, excluded, sha, attempt_key, job):
    name = job.get("name", "")
    conclusion = job.get("conclusion")
    shard = SHARD_RE.search(name)
    if not shard or conclusion in ("cancelled", "skipped"):
        return
    steps = _steps_map(job)
    neutral_skip = steps.get(AUDIT_NEUTRAL_SKIP_STEP, {}).get("conclusion") == "success"
    step = steps.get(AUDIT_MUTATION_STEP)
    outcome = observe(step, required=not neutral_skip, job_conclusion=conclusion)
    key = ("quality-audit", sha, "linux-x64", "implementation-mutation", f"{shard.group(1)}: {AUDIT_MUTATION_STEP}")
    _record_attempt(groups[key], attempt_key, outcome, excluded)


def _combined_job_conclusion(conclusions):
    for status in ("timed_out", "startup_failure", "action_required", "stale", "failure"):
        if status in conclusions:
            return status
    return "success" if "success" in conclusions else (conclusions[0] if conclusions else None)


def _record_platform_jobs(groups, excluded, scope, sha, attempt_key, platform, platform_jobs):
    job_entries = [(_steps_map(job), job.get("conclusion")) for job in platform_jobs]
    combined_conclusion = _combined_job_conclusion([c for _, c in job_entries])
    for layer, suite_name, required in suites(scope, platform):
        key = (scope, sha, platform, layer, suite_name)
        matching = [(steps[suite_name], conclusion) for steps, conclusion in job_entries if suite_name in steps]
        executed = [(step, conclusion) for step, conclusion in matching if step.get("conclusion") != "skipped"]
        selected = executed or matching
        if selected:
            for step, conclusion in selected:
                outcome = observe(step, required, job_conclusion=conclusion)
                _record_attempt(groups[key], attempt_key, outcome, excluded)
        else:
            outcome = observe(None, required, job_conclusion=combined_conclusion)
            _record_attempt(groups[key], attempt_key, outcome, excluded)


def _record_golden_job(groups, excluded, scope, sha, attempt_key, job):
    name = job.get("name", "")
    conclusion = job.get("conclusion")
    if conclusion == "cancelled" or scope != "PR" or name != "goldens":
        return
    steps = _steps_map(job)
    key = (scope, sha, "linux-x64", "golden", GOLDEN_PR_STEP)
    outcome = ("required skip", None) if conclusion == "skipped" else observe(
        steps.get(GOLDEN_PR_STEP), True, job_conclusion=conclusion
    )
    _record_attempt(groups[key], attempt_key, outcome, excluded)


def _coerce_int(value, default=None):
    if value is None or isinstance(value, bool):
        return default
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def aggregate(records):
    """Aggregate comparable completed runs into grouped attempts and explicit exclusions."""
    groups = defaultdict(dict)
    excluded = Counter()
    evidence_runs = []
    seen_runs = set()

    for entry in records:
        scope, run, jobs = entry[0], entry[1], entry[2]
        total_count = entry[3] if len(entry) == 4 else len(jobs)
        reason = _run_exclusion_reason(scope, run, jobs, total_count)
        if reason:
            excluded[reason] += 1
            continue

        run_id = _coerce_int(run.get("id"))
        if run_id is None:
            excluded["invalid_run"] += 1
            continue

        # Older PRs also have this step, skipped in favor of their standalone golden job.
        inline_goldens = scope == "main" or (
            scope == "PR" and not any(job.get("name") == "goldens" for job in jobs)
        )
        owner = "linux-candidate" if scope == "PR" and any(j.get("name", "").endswith("linux-candidate") for j in jobs) else "build-and-test ("
        if run_id not in seen_runs:
            seen_runs.add(run_id)
            evidence_runs.append((scope, run))

        sha = run.get("head_sha") or "unknown"
        platform_buckets = defaultdict(list)
        for job in jobs:
            attempt = _coerce_int(job.get("run_attempt"), default=1)
            attempt_key = (run_id, attempt if attempt and attempt > 0 else 1)
            if inline_goldens and owner in job.get("name", "") and (
                _platform_from_job(job["name"]) == "linux-x64" and job.get("conclusion") not in {"cancelled", "skipped"}
            ):
                key = (scope, sha, "linux-x64", "golden", GOLDEN_BUILD_STEP)
                outcome = observe(_steps_map(job).get(GOLDEN_BUILD_STEP), True, job_conclusion=job.get("conclusion"))
                _record_attempt(groups[key], attempt_key, outcome, excluded)
            if scope == "quality-audit":
                _record_audit_job(groups, excluded, sha, attempt_key, job)
                continue
            conclusion = job.get("conclusion")
            if conclusion == "cancelled":
                continue
            platform = _platform_from_job(job.get("name", ""))
            if platform:
                if conclusion != "skipped":
                    platform_buckets[(attempt_key, platform)].append(job)
            else:
                _record_golden_job(groups, excluded, scope, sha, attempt_key, job)

        for (attempt_key, platform), platform_jobs in platform_buckets.items():
            _record_platform_jobs(groups, excluded, scope, sha, attempt_key, platform, platform_jobs)

    return groups, excluded, evidence_runs


def summarize_attempts(attempts):
    counts = Counter()
    seconds = []
    previous_by_run = {}
    recovered = 0
    retried_failures = 0

    for (run_id, _), (status, elapsed) in sorted(attempts.items()):
        counts[status] += 1
        if elapsed is not None:
            seconds.append(elapsed)
        if status in ("success", "failure"):
            if previous_by_run.get(run_id) == "failure":
                retried_failures += 1
                recovered += status == "success"
            previous_by_run[run_id] = status

    return {
        "sample_size": len(attempts),
        "counts": dict(sorted(counts.items())),
        "timed_passes": len(seconds),
        "duration": f"{median(seconds):g} [{min(seconds):g}-{max(seconds):g}]" if seconds else "unavailable",
        "missing": counts["missing"],
        "required_skips": counts["required skip"],
        "permitted_skips": counts["permitted skip"],
        "infrastructure": counts["infrastructure"],
        "unknown": counts["unknown"],
        "fail_then_pass": f"{recovered}/{retried_failures}" if retried_failures else "unavailable",
    }


def _render_table(rows):
    lines = [
        "| Scope | Revision | Platform | Layer | Suite | n | Outcomes | Timed passes | Median [range] s | Missing | Req/Perm skips | Infra/Unknown | Fail->Pass / retried |",
        "|---|---|---|---|---|---:|---|---:|---|---:|---|---|---|",
    ]
    if not rows:
        lines.append("| unavailable | - | - | - | No comparable evidence | 0 | {} | 0 | unavailable | 0 | 0/0 | 0/0 | unavailable |")
        return lines
    for (scope, sha, platform, layer, suite_name), attempts in rows:
        s = summarize_attempts(attempts)
        outcomes = ", ".join(f"{k}={v}" for k, v in s["counts"].items())
        lines.append(
            f"| {scope} | `{sha[:12]}` | {platform} | {layer} | {suite_name} "
            f"| {s['sample_size']} | {outcomes} | {s['timed_passes']} | {s['duration']} "
            f"| {s['missing']} | {s['required_skips']}/{s['permitted_skips']} "
            f"| {s['infrastructure']}/{s['unknown']} | {s['fail_then_pass']} |"
        )
    return lines


def _render_evidence_links(evidence_runs):
    if not evidence_runs:
        return []
    lines = ["### Evidence links"]
    for scope, run in evidence_runs:
        sha = (run.get("head_sha") or "unknown")[:12]
        url = run.get("html_url") or "unavailable"
        conclusion = run.get("conclusion") or "unknown"
        lines.append(f"- `{scope}` [{sha}]({url}) ({conclusion})")
    lines.append("")
    return lines


def _format_backlog_line(backlog_snapshot):
    if not backlog_snapshot:
        return "Latest synced TypeSafe/Stryker backlog snapshot: unavailable."
    return (
        f"Latest synced TypeSafe/Stryker backlog snapshot ([#{BACKLOG_ISSUE}]({backlog_snapshot['issue_url']})): "
        f"commit `{backlog_snapshot['commit']}`, {backlog_snapshot['unique_candidates']} unique ranked candidates "
        f"([run]({backlog_snapshot['run_url']}))."
    )


def render_markdown(
    groups,
    excluded,
    evidence_runs,
    elapsed_s=0.0,
    api_calls=0,
    verifier_controls=None,
    backlog_snapshot=None,
):
    excl_parts = [f"{k}={excluded[k]}" for k in sorted(excluded) if excluded[k]]
    lines = [
        "## Advisory Test Effectiveness Summary",
        "",
        f"Advisory only. Sampled {len(evidence_runs)} comparable completed runs via {api_calls} GitHub API calls "
        f"in {elapsed_s:.2f}s (0 reruns, 0 CLI calls, 0 stored payloads).",
        "Excluded from full-suite denominators: " + (", ".join(excl_parts) if excl_parts else "none") + ".",
        "",
    ]
    lines.extend(_render_evidence_links(evidence_runs))

    suite_rows = sorted(item for item in groups.items() if item[0][3] not in ("artifact-mutation", "implementation-mutation"))
    artifact_rows = sorted(item for item in groups.items() if item[0][3] == "artifact-mutation")
    impl_rows = sorted(item for item in groups.items() if item[0][3] == "implementation-mutation")

    controls_text = str(verifier_controls) if verifier_controls is not None else "unavailable"
    lines.extend(["### Full-suite layers", *_render_table(suite_rows), ""])
    lines.extend([
        "### Artifact mutation (conformance verifier negative controls)",
        f"Registered conformance verifier controls in checkout: {controls_text} (distinct from implementation mutation).",
        *_render_table(artifact_rows),
        "",
    ])
    lines.extend([
        "### Implementation mutation (Stryker weekly scheduled audit shards)",
        _format_backlog_line(backlog_snapshot),
        *_render_table(impl_rows),
    ])
    return "\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--limit", type=int, default=5, help="Completed runs to sample per workflow (default: 5)")
    args = parser.parse_args(argv)
    if args.limit < 1 or args.limit > 50:
        parser.error("--limit must be between 1 and 50")
    started = time.monotonic()
    records, stats = sample(limit=args.limit)
    backlog_snapshot = fetch_backlog_snapshot(counter=stats)
    verifier_controls = count_verifier_controls()
    groups, excluded, evidence_runs = aggregate(records)
    elapsed = time.monotonic() - started
    print(
        render_markdown(
            groups,
            excluded,
            evidence_runs,
            elapsed_s=elapsed,
            api_calls=stats["api_calls"],
            verifier_controls=verifier_controls,
            backlog_snapshot=backlog_snapshot,
        )
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
