#!/usr/bin/env python3
"""Conditional-HTTP ETag front door for zipper-runner timers.

Avoids cold-starting runner.py, spawning gh CLI subprocesses, running git fetch,
or touching log files when GitHub has not changed. Uses HTTP If-None-Match
(304 Not Modified costs zero GitHub REST API rate-limit quota) and fails open on
any network, auth, or parsing error so the runner never wedges.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
import re
import subprocess
import time
import urllib.error
import urllib.request
from pathlib import Path

DEFAULT_REPO = "dwojtaszek/zipper"
API_BASE = "https://api.github.com"
HTTP_TIMEOUT = 15


def _read_gh_token() -> str | None:
    for env_key in ("GH_TOKEN", "GITHUB_TOKEN"):
        val = os.environ.get(env_key, "").strip()
        if val:
            return val
    hosts_path = Path.home() / ".config" / "gh" / "hosts.yml"
    if hosts_path.is_file():
        try:
            in_github = False
            for raw in hosts_path.read_text(encoding="utf-8", errors="ignore").splitlines():
                if not raw.startswith(" ") and raw.strip().endswith(":"):
                    in_github = raw.strip().startswith("github.com:")
                elif in_github:
                    m = re.match(r"^\s+oauth_token:\s*(\S+)\s*$", raw)
                    if m:
                        return m.group(1).strip("'\"")
        except OSError:
            pass
    try:
        res = subprocess.run(
            ["gh", "auth", "token"],
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )
        if res.returncode == 0 and res.stdout.strip():
            return res.stdout.strip()
    except (OSError, subprocess.SubprocessError):
        pass
    return None


def _resolve_git_dir(repo_path: Path) -> Path | None:
    dot_git = repo_path / ".git"
    if dot_git.is_dir():
        return dot_git
    if dot_git.is_file():
        try:
            text = dot_git.read_text(encoding="utf-8", errors="ignore").strip()
            if text.startswith("gitdir:"):
                raw = text.split(":", 1)[1].strip()
                p = Path(raw)
                return p if p.is_absolute() else (repo_path / p).resolve()
        except OSError:
            return None
    return None


def _resolve_common_git_dir(git_dir: Path) -> Path:
    commondir = git_dir / "commondir"
    if commondir.is_file():
        try:
            rel = commondir.read_text(encoding="utf-8", errors="ignore").strip()
            p = Path(rel)
            return p if p.is_absolute() else (git_dir / p).resolve()
        except OSError:
            pass
    return git_dir


def read_local_head_sha(repo_path: Path) -> str | None:
    """Read HEAD commit SHA directly from .git metadata with zero git forks."""
    git_dir = _resolve_git_dir(repo_path)
    if git_dir is None:
        return None
    head_file = git_dir / "HEAD"
    if not head_file.is_file():
        return None
    try:
        head_text = head_file.read_text(encoding="utf-8", errors="ignore").strip()
    except OSError:
        return None
    if re.fullmatch(r"[0-9a-f]{40}", head_text):
        return head_text
    if not head_text.startswith("ref:"):
        return None
    ref_name = head_text.split(":", 1)[1].strip()
    common_dir = _resolve_common_git_dir(git_dir)
    for base in (git_dir, common_dir):
        ref_path = base / ref_name
        if ref_path.is_file():
            try:
                sha = ref_path.read_text(encoding="utf-8", errors="ignore").strip()
                if re.fullmatch(r"[0-9a-f]{40}", sha):
                    return sha
            except OSError:
                pass
    packed = common_dir / "packed-refs"
    if packed.is_file():
        try:
            for line in packed.read_text(encoding="utf-8", errors="ignore").splitlines():
                if not line or line.startswith(("#", "^")):
                    continue
                parts = line.split()
                if len(parts) >= 2 and parts[1] == ref_name and re.fullmatch(r"[0-9a-f]{40}", parts[0]):
                    return parts[0]
        except OSError:
            pass
    return None


def _conditional_get(url: str, etag: str | None, token: str | None) -> tuple[int, str | None, object]:
    headers = {
        "Accept": "application/vnd.github+json",
        "User-Agent": "zipper-runner-etag-gate",
        "X-GitHub-Api-Version": "2022-11-28",
    }
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if etag:
        headers["If-None-Match"] = etag
    req = urllib.request.Request(url, headers=headers, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=HTTP_TIMEOUT) as resp:
            new_etag = resp.headers.get("ETag")
            raw = resp.read().decode("utf-8", errors="replace")
            try:
                body = json.loads(raw)
            except ValueError:
                body = None
            return resp.status, new_etag, body
    except urllib.error.HTTPError as exc:
        if exc.code == 304:
            return 304, exc.headers.get("ETag") or etag, None
        return exc.code, etag, None
    except (urllib.error.URLError, http.client.HTTPException, TimeoutError, OSError):
        return 0, etag, None


def _load_state(path: Path) -> dict:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def _save_state(path: Path, state: dict) -> None:
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        tmp = path.with_suffix(f".tmp.{os.getpid()}")
        tmp.write_text(json.dumps(state, sort_keys=True), encoding="utf-8")
        tmp.replace(path)
    except OSError:
        pass


def _active_worktree_info(repo_path: Path, state_dir: Path) -> tuple[list[tuple[str, str | None]], bool]:
    """Return ([(issue_num, pr_head_sha)], force_run_due_to_local_state)."""
    wt_base = repo_path / ".worktrees"
    if not wt_base.is_dir():
        return [], False
    entries: list[tuple[str, str | None]] = []
    force_run = False
    try:
        names = sorted(os.listdir(wt_base))
    except OSError:
        return [], True
    for name in names:
        if not name.startswith("issue-"):
            continue
        wt_path = wt_base / name
        if not wt_path.is_dir():
            continue
        issue_num = name[len("issue-"):]
        pr_state_path = state_dir / f"issue-{issue_num}.json"
        if not pr_state_path.is_file():
            force_run = True
            entries.append((issue_num, None))
            continue
        try:
            pr_state = json.loads(pr_state_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            force_run = True
            entries.append((issue_num, None))
            continue
        auth_head = pr_state.get("authorized_head") if isinstance(pr_state, dict) else None
        local_head = read_local_head_sha(wt_path)
        if not auth_head or (local_head and local_head != auth_head):
            force_run = True
        entries.append((issue_num, auth_head or local_head))
    return entries, force_run


def evaluate_gate(
    mode: str,
    *,
    repo: str,
    repo_path: Path,
    state_dir: Path,
    fallback_seconds: int,
    fetcher=None,
    token: str | None = None,
    now: float | None = None,
) -> tuple[bool, str, dict]:
    """Return (should_run_target, reason, updated_state)."""
    if fetcher is None:
        fetcher = _conditional_get
    now = time.time() if now is None else now
    state_path = state_dir / f"etag-gate-{mode}.json"
    state = _load_state(state_path)
    etags = dict(state.get("etags") or {})
    new_state = {
        "etags": etags,
        "main_sha": state.get("main_sha"),
        "last_run": float(state.get("last_run") or 0.0),
    }

    main_url = f"{API_BASE}/repos/{repo}/commits/main"
    status, new_etag, body = fetcher(main_url, etags.get(main_url), token)
    if new_etag:
        etags[main_url] = new_etag

    if mode == "deploy":
        if status == 304:
            local_head = read_local_head_sha(repo_path)
            cached_sha = new_state.get("main_sha")
            if local_head and cached_sha and local_head == cached_sha:
                return False, "304 main unchanged and local HEAD matches", new_state
            return True, "local HEAD differs from cached main SHA", new_state
        if status == 200 and isinstance(body, dict):
            remote_sha = body.get("sha")
            if isinstance(remote_sha, str) and remote_sha:
                new_state["main_sha"] = remote_sha
                local_head = read_local_head_sha(repo_path)
                if local_head and local_head == remote_sha:
                    return False, "main SHA already matches local HEAD", new_state
            return True, "main commit changed (200)", new_state
        return True, f"fail-open on commits/main status={status}", new_state

    # babysit or intake mode
    changed_reasons: list[str] = []
    if status == 200:
        if isinstance(body, dict) and isinstance(body.get("sha"), str):
            new_state["main_sha"] = body["sha"]
        changed_reasons.append("commits/main=200")
    elif status != 304:
        changed_reasons.append(f"commits/main={status}")

    events_url = f"{API_BASE}/repos/{repo}/events?per_page=10"
    ev_status, ev_etag, _ = fetcher(events_url, etags.get(events_url), token)
    if ev_etag:
        etags[events_url] = ev_etag
    if ev_status != 304:
        changed_reasons.append(f"events={ev_status}")

    worktrees, local_force = _active_worktree_info(repo_path, state_dir)
    if local_force:
        changed_reasons.append("local-worktree-pending")

    # /events omits check_run/check_suite completions, so probe active PR heads directly.
    active_check_urls: set[str] = set()
    for _, head_sha in worktrees:
        if head_sha and re.fullmatch(r"[0-9a-f]{40}", head_sha):
            cr_url = f"{API_BASE}/repos/{repo}/commits/{head_sha}/check-runs?per_page=50"
            active_check_urls.add(cr_url)
            cr_status, cr_etag, _ = fetcher(cr_url, etags.get(cr_url), token)
            if cr_etag:
                etags[cr_url] = cr_etag
            if cr_status != 304:
                changed_reasons.append(f"check-runs({head_sha[:7]})={cr_status}")

    # Prune stale check-run ETags for old worktree SHAs so state stays small.
    for key in list(etags):
        if "/check-runs" in key and key not in active_check_urls:
            del etags[key]

    if fallback_seconds > 0 and (now - new_state["last_run"]) >= fallback_seconds:
        changed_reasons.append(f"fallback({fallback_seconds}s)")

    if mode == "intake" and not worktrees and (now - new_state["last_run"]) >= min(fallback_seconds or 1800, 1800):
        if not any(r.startswith("fallback") for r in changed_reasons):
            changed_reasons.append("idle-intake-sweep")

    if changed_reasons:
        return True, ",".join(changed_reasons), new_state
    return False, "all endpoints 304 Not Modified", new_state


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Conditional-HTTP ETag front door for zipper-runner.")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--deploy", action="store_true")
    group.add_argument("--babysit", action="store_true")
    group.add_argument("--intake", action="store_true")
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", DEFAULT_REPO))
    parser.add_argument("--repo-path", default=os.environ.get("REPO_PATH", str(Path(__file__).resolve().parents[1])))
    parser.add_argument("--state-dir", default=None)
    parser.add_argument("--fallback-seconds", type=int, default=None)
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--target", nargs=argparse.REMAINDER, help="Command to execute when gate opens.")
    args = parser.parse_args(argv)

    mode = "deploy" if args.deploy else ("babysit" if args.babysit else "intake")
    repo_path = Path(args.repo_path).resolve()
    runner_base = repo_path / ".zipper-runner"
    state_dir = Path(args.state_dir) if args.state_dir else (runner_base / "state")
    default_fallback = 0 if mode == "deploy" else int(os.environ.get("ETAG_GATE_FALLBACK_SECONDS", "3600"))
    fallback = default_fallback if args.fallback_seconds is None else args.fallback_seconds

    token = _read_gh_token()
    now = time.time()
    should_run, reason, new_state = evaluate_gate(
        mode,
        repo=args.repo,
        repo_path=repo_path,
        state_dir=state_dir,
        fallback_seconds=fallback,
        token=token,
        now=now,
    )
    state_path = state_dir / f"etag-gate-{mode}.json"

    if not should_run:
        _save_state(state_path, new_state)
        if args.dry_run:
            print(f"[etag-gate:{mode}] SKIP ({reason})")
        return 0

    if args.dry_run:
        print(f"[etag-gate:{mode}] RUN ({reason})")
        return 0

    target = [t for t in (args.target or []) if t != "--"]
    if not target:
        if mode == "deploy":
            deploy_bin = os.environ.get("DEPLOY_SCRIPT_PATH") or str(Path.home() / ".local" / "bin" / "zipper-deploy-main.sh")
            if not os.path.exists(deploy_bin):
                deploy_bin = str(runner_base / "deploy-main.sh")
            target = [deploy_bin]
        elif mode == "babysit":
            target = [str(runner_base / "cron-wrapper.sh"), "--babysit-only"]
        else:
            target = [str(runner_base / "cron-wrapper.sh")]

    rc = subprocess.run(target, cwd=str(repo_path), check=False).returncode
    if rc == 0:
        new_state["last_run"] = time.time()
        # Preserve the remote main_sha obtained from GitHub: deploy-main.sh exits
        # 0 when it skips (lock busy, dirty tree, fetch timeout), so overwriting
        # main_sha with unchanged local HEAD would make subsequent 304 responses
        # suppress retries until another remote commit arrives.
        _save_state(state_path, new_state)
    return rc


if __name__ == "__main__":
    raise SystemExit(main())
