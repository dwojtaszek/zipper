"""Rolling PR Checks dashboard from GitHub Actions metadata."""
# Temporary full PR timing probe for merged CI changes. Do not merge.
from datetime import datetime, timedelta, timezone
from math import ceil
from statistics import median

from effectiveness import _parse_elapsed, api


def pages(path, field):
    page = 1
    while True:
        response = api(f"{path}&per_page=100&page={page}")
        yield from response[field]
        if page * 100 >= response["total_count"]:
            break
        page += 1


def records():
    since = datetime.now(timezone.utc) - timedelta(days=30)
    path = f"workflows/pr.yml/runs?event=pull_request&created=%3E%3D{since:%Y-%m-%dT%H:%M:%SZ}"
    # Reserve API calls for job pagination and other workflows sharing the token.
    runs = {}
    for run in pages(path, "workflow_runs"):
        runs[run["id"]] = run
        if len(runs) == 800:
            break
    if len(runs) == 800:
        print("> **Limited sample** — latest 800 PR checks only.\n")
    for run in runs.values():
        if run["status"] == "completed":
            yield run, list(pages(f"runs/{run['id']}/jobs?filter=all", "jobs"))


def dashboard(rows):
    wall = []
    seconds = 0
    completed = retries = recovered = 0
    for run, jobs in rows:
        completed += 1
        attempt = run["run_attempt"]
        retries += attempt - 1
        full = failed = False
        for job in jobs:
            if job["run_attempt"] > attempt or job["conclusion"] == "skipped":
                continue
            seconds += _parse_elapsed(job["started_at"], job["completed_at"]) or 0
            failed |= job["run_attempt"] < attempt and job["conclusion"] == "failure"
            full |= job["run_attempt"] == attempt and "build-and-test (ubuntu-latest, linux-x64, true)" in job["name"]
        if run["conclusion"] == "success":
            recovered += int(failed)
            elapsed = _parse_elapsed(run["run_started_at"], run["updated_at"])
            if full and elapsed is not None:
                wall.append(elapsed)

    timing = "No successful full runs"
    if wall:
        p95 = sorted(wall)[ceil(len(wall) * 0.95) - 1]
        timing = f"Median **{median(wall):g}s** · p95 **{p95:g}s**"
    return f"""## PR Checks over the last 30 days

{timing} across {len(wall)} successful Linux coverage runs, measured from final attempt start.

| All {completed} completed runs | Value |
| --- | ---: |
| Runner hours across all attempts including cancellations | {seconds / 3600:.2f} |
| Additional attempts | {retries} |
| Runs with failed jobs followed by green on the same SHA | {recovered} |

Recoveries can include infrastructure failures. They are a proxy for flakes.
"""


if __name__ == "__main__":
    print(dashboard(records()))
