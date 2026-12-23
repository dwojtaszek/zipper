"""Integrity checks and deterministic change context for the knowledge CLI."""

import argparse
import io
import os
import json
import re
import subprocess
import sys
import tempfile
import zipfile
from collections import defaultdict
from pathlib import Path


def validate(root, edges):
    links = defaultdict(set)
    nodes = defaultdict(set)
    paths = set()
    for subject, relation, target, source in edges:
        links[subject, relation].add(target)
        links[target, "inverse_" + relation].add(subject)
        paths.add(source)
        for node in (subject, target):
            nodes[node.partition(":")[0]].add(node)
    paths.update(n[5:] for n in nodes["file"])
    errors = [f"missing file {p}" for p in sorted(paths) if not (root / p).is_file()]
    errors.extend(classifications(nodes, links))
    errors.extend(references(root, nodes, links))
    if errors:
        raise ValueError("\n".join(sorted(errors)))


def classifications(nodes, links):
    required = {
        "component": ("inverse_contains",),
        "area": ("contains",),
        "layer": ("checks", "example"),
        "rule": ("has_kind", "has_level"),
        "workflow": ("declares",),
        "model": ("models", "checks", "negative_control"),
        "test": ("in_file",),
    }
    for kind, relations in required.items():
        if not nodes[kind]:
            yield f"empty {kind} inventory"
        for node in nodes[kind]:
            for relation in relations:
                if not links[node, relation]:
                    yield f"{node} missing {relation}"
    if "area:unclassified" in nodes["area"]:
        yield "component outside an architecture area"
    yield from mappings(nodes, links)


def mappings(nodes, links):
    for action in nodes["action"]:
        if action.startswith("action:./") and not links[action, "definition"]:
            yield f"{action} missing definition"
    for node in nodes["component"]:
        # The diagram also contains conceptual nodes without a C# namesake.
        if (
            node
            not in {
                "component:Domain Modules",
                "component:LoadfileOnly flag",
                "component:Archive Test Fixtures + Expectation Files",
                "component:Shape File (no values)",
                "component:Synthetic delivery",
            }
            and not links[node, "name_match"]
        ):
            yield f"{node} missing source mapping"
    for job in nodes["job"]:
        if not (links[job, "declares"] or links[job, "calls"]):
            yield f"{job} missing steps or workflow call"


def references(root, nodes, links):
    requirements = (root / "Requirements.md").read_text(encoding="utf-8")
    defined = {
        "requirement:" + name
        for name in re.findall(r"^\s*-\s+\*\*(REQ(?:_E)?-\d+)\*\*", requirements, re.M)
    }
    for node in defined ^ nodes["requirement"]:
        yield f"{node} mismatch between Requirements.md and tests/req-traceability.tsv"
    for cfg in (root / "specs/formal").glob("*.cfg"):
        if "model:" + cfg.stem.removesuffix("_mutant") not in nodes["model"]:
            yield f"orphan formal configuration {cfg.name}"
    for kind in ("invariant", "property"):
        prefix_len = len(kind) + 1
        for node in nodes[kind]:
            model, name = node[prefix_len:].split("/")
            if not invariant_defined(root, model, name):
                yield f"{node} missing definition"
    for node in nodes["rule"]:
        for field, allowed in (
            ("kind", {"kind:action", "kind:artifact", "kind:freshness"}),
            ("level", {"level:enforce", "level:warn", "level:ask"}),
        ):
            values = links[node, "has_" + field]
            if len(values) != 1 or values.isdisjoint(allowed):
                yield f"{node} invalid {field}"


def invariant_defined(root, model, name):
    tla = root / f"specs/formal/{model}.tla"
    if tla.is_file() and re.search(
        rf"^{re.escape(name)}\s*==", tla.read_text(encoding="utf-8"), re.M
    ):
        return True
    spock = root / f"specs/formal/{model}.spock"
    return spock.is_file() and bool(
        re.search(rf"fn {re.escape(name)}\b", spock.read_text(encoding="utf-8"))
    )


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root)


def changed(root, args):
    if args.paths:
        if os.name == "nt" and "_NORMALIZED_FILES" in os.environ:
            return set(os.environ["_NORMALIZED_FILES"].split(",")) - {""}
        return set(sys.stdin.read().splitlines()) - {""}
    if args.staged:
        return paths(root, "diff", "--cached", "--no-renames", "--name-only")
    if args.base:
        base = git(root, "merge-base", args.base, "HEAD").decode().strip()
        names = paths(
            root,
            "diff",
            "--name-only",
            "--no-renames",
            base,
            *(["HEAD"] if args.committed else []),
        )
        if not args.committed:
            names.update(paths(root, "ls-files", "--others", "--exclude-standard"))
        return names
    if args.committed:
        return paths(
            root,
            "diff-tree",
            "--root",
            "--no-commit-id",
            "--name-only",
            "--no-renames",
            "-r",
            "HEAD",
        )
    return set()


def paths(root, *args):
    return set(git(root, *args, "-z").decode("utf-8").strip("\0").split("\0")) - {""}


def snapshot(root, args, names):
    tree = git(root, "write-tree").decode().strip() if args.staged else "HEAD"
    with tempfile.TemporaryDirectory(prefix="zipper-knowledge-") as directory:
        with zipfile.ZipFile(
            io.BytesIO(git(root, "archive", "--format=zip", tree))
        ) as archive:
            archive.extractall(directory)
        command = [sys.executable, "-B", "tools/knowledge.py", "--check", "--paths"]
        if args.json:
            command.append("--json")
        return subprocess.run(
            command, cwd=directory, input="\n".join(sorted(names)), text=True
        ).returncode


def impact(edges, context, names):
    matches = {"file:" + path for path in names}
    matches.update(
        "workflow:" + Path(path).name
        for path in names
        if path.startswith(".github/workflows/")
    )
    matches.update(
        s
        for s, _, _, source in edges
        if source in names and s.startswith(("model:", "rule:", "step:"))
    )
    return summary(context(edges, matches))


def summary(related):
    groups = defaultdict(set)
    for left, _, right, _ in related:
        for node in (left, right):
            kind, _, value = node.partition(":")
            if kind in {
                "component",
                "requirement",
                "test",
                "model",
                "rule",
                "job",
                "command",
                "layer",
                "diagnostic",
            }:
                groups[kind].add(value)
            elif kind == "file" and ("Tests/" in value or value.startswith("tests/")):
                groups["test_file"].add(value)
    return {key: sorted(items) for key, items in sorted(groups.items())}


def run(args, root, graph, context):
    try:
        names = changed(root, args)
        if args.staged or args.committed:
            return snapshot(root, args, names)
    except (subprocess.CalledProcessError, zipfile.BadZipFile) as error:
        raise ValueError(f"unable to read Git snapshot: {error}") from error
    names = {path.replace("\\", "/").removeprefix("./") for path in names}
    edges = graph()
    validate(root, edges)
    groups = impact(edges, context, names)
    if args.json:
        print(
            json.dumps(
                {"changed": sorted(names), "impact": groups, "edges": len(edges)}
            )
        )
    else:
        print(
            f"Knowledge graph validated ({len(edges)} edges, {len(names)} changed paths)"
        )
        lines = []
        for kind, items in groups.items():
            extra = f" (+{len(items) - 5})" if len(items) > 5 else ""
            lines.append(f"{kind}: {', '.join(items[:5])}{extra}")
        if lines:
            print(" | ".join(lines))
    return 0


if __name__ == "__main__":
    # Hooks pipe this module from Git so unstaged Python files cannot affect validation.
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--staged", action="store_true")
    mode.add_argument("--committed", action="store_true")
    parser.add_argument("--base")
    parser.set_defaults(paths=False, json=False)
    options = parser.parse_args()
    root = Path.cwd()
    sys.exit(snapshot(root, options, changed(root, options)))
