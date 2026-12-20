#!/usr/bin/env python3
"""Read-only dump of user turns from local OpenCode sessions for one repository."""

import argparse
import os
import re
import signal
import sqlite3
import subprocess
import sys
from datetime import datetime, timedelta, timezone

DB = os.environ.get(
    "OPENCODE_DB", os.path.expanduser("~/.local/share/opencode/opencode.db")
)

CUE = re.compile(
    r"\b(?:no|nope|don'?t|never|stop|instead|actually|wrong|again|still|why|"
    r"should|must|revert|undo|wait|remove|fix|not)\b",
    re.IGNORECASE,
)

SKIP = {
    "continue",
    "go on",
    "ok",
    "okay",
    "good job",
    "resume",
    "yes",
    "no",
}


def repo_root(path):
    try:
        common = subprocess.check_output(
            ["git", "-C", path, "rev-parse", "--path-format=absolute", "--git-common-dir"],
            text=True,
            stderr=subprocess.DEVNULL,
        ).strip()
    except (OSError, subprocess.CalledProcessError):
        return os.path.realpath(path)
    return os.path.dirname(common)


def main():
    if hasattr(signal, "SIGPIPE"):
        signal.signal(signal.SIGPIPE, signal.SIG_DFL)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", default=os.getcwd(), help="repository path")
    parser.add_argument("--days", type=int, default=30, help="lookback window")
    parser.add_argument(
        "--corrections",
        action="store_true",
        help="only user turns that look like a correction",
    )
    parser.add_argument("--full", action="store_true", help="do not truncate text")
    parser.add_argument(
        "--summary",
        action="store_true",
        help="group repeated turn prefixes with counts and date spans",
    )
    parser.add_argument("--limit", type=int, default=500)
    args = parser.parse_args()

    if not os.path.exists(DB):
        sys.exit(f"opencode db not found: {DB}")

    repo = repo_root(os.path.realpath(args.repo))
    since = int(
        (datetime.now(timezone.utc) - timedelta(days=args.days)).timestamp() * 1000
    )

    con = sqlite3.connect(f"file:{DB}?mode=ro", uri=True)
    rows = con.execute(
        """
        SELECT s.title, s.directory, m.time_created, json_extract(m.data, '$.text')
        FROM session_message m
        JOIN session_v2 s ON s.id = m.session_id
        JOIN project p ON p.id = s.project_id
        WHERE m.type = 'user'
          AND s.parent_id IS NULL
          AND p.worktree = ?
          AND m.time_created >= ?
        ORDER BY m.time_created DESC
        LIMIT ?
        """,
        (repo, since, args.limit),
    ).fetchall()

    turns = collect_turns(rows, args.corrections)
    if args.summary:
        for line in summarize_turns(turns):
            print(line)
        print(f"\n{len(turns)} user turns clustered from {repo} in the last {args.days} days.")
        return

    for title, created, text in turns:
        shown_text = text if args.full or len(text) <= 400 else text[:400] + "..."
        stamp = datetime.fromtimestamp(created / 1000).strftime("%Y-%m-%d %H:%M")
        print(f"{stamp} [{title[:50]}] {shown_text}")

    print(f"\n{len(turns)} user turns from {repo} in the last {args.days} days.")


def collect_turns(rows, corrections: bool) -> list[tuple[str, int, str]]:
    """Normalize and filter raw database rows into (title, created_ms, text) tuples."""
    turns: list[tuple[str, int, str]] = []
    for title, _directory, created, text in reversed(rows):
        normalized = " ".join((text or "").split())
        if not normalized or normalized.lower() in SKIP:
            continue
        if corrections and not CUE.search(normalized):
            continue
        turns.append((title or "untitled", created, normalized))
    return turns


from typing import TypedDict


class _Cluster(TypedDict):
    count: int
    first: str
    last: str
    sample: str


def summarize_turns(turns: list[tuple[str, int, str]], prefix_len: int = 72) -> list[str]:
    """Group turns by normalized prefix, sorted by descending frequency."""
    clusters: dict[str, _Cluster] = {}
    for _title, created, text in turns:
        key = text[:prefix_len].lower()
        stamp = datetime.fromtimestamp(created / 1000, tz=timezone.utc).strftime("%Y-%m-%d")
        bucket = clusters.get(key)
        if bucket is None:
            clusters[key] = {"count": 1, "first": stamp, "last": stamp, "sample": text[:120]}
        else:
            bucket["count"] += 1
            if stamp < bucket["first"]:
                bucket["first"] = stamp
            if stamp > bucket["last"]:
                bucket["last"] = stamp

    ordered = sorted(clusters.values(), key=lambda b: (-b["count"], b["last"]))
    return [
        f"{b['count']:>3}x [{b['first']}..{b['last']}] {b['sample']}"
        for b in ordered
    ]


if __name__ == "__main__":
    main()
