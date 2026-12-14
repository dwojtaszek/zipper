"""Explore Zipper's structure and quality checks from the current checkout."""

import argparse
import json
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter
from importlib import import_module
from pathlib import Path

FILE_PREFIX = "file:"
MODEL_PREFIX = "model:"
LAYER_PREFIX = "layer:"
RATCHET = "tool:ratchet"
WORKFLOW_PREFIX = "workflow:"
ROSLYN = "tool:Roslyn"
ROOT = Path(__file__).resolve().parents[1]
trace = import_module("typesafe-audit.checks.traceability.parse")


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def flows(line, names, doc):
    chain = re.sub(r'\["[^"]+"\]|\|"[^"]+"\|', "", line).split("-->")
    for left, right in zip(chain, chain[1:]):
        yield names[left.strip()], "flows_to", names[right.strip()], doc


def component_stem(title):
    return {
        "Composer": "ILoadFileComposer",
        "Serializer": "ILoadFileSerializer",
        "SourceRecords": "SourceRecord",
    }.get(title, re.match(r"\w+", title)[0])


def architecture(files):
    doc = "docs/architecture.md"
    diagram = (
        read(doc)
        .split("## Component Map", 1)[1]
        .split("```mermaid", 1)[1]
        .split("```", 1)[0]
    )
    groups = re.findall(r"^ +subgraph (.+)", diagram, re.M)
    names = {name: "area:" + name for name in groups}
    group = None
    for line in diagram.splitlines():
        line = line.strip()
        if line.startswith("subgraph "):
            group = names[line[9:]]
        elif line == "end":
            group = None
        for key, label in re.findall(r'\b(\w+)\["([^"]+)"\]', line):
            title = label.split("<br")[0]
            names[key] = node = "component:" + title
            # Conformance dispatch is drawn inline at the CLI entry point.
            area = {"CFC": "area:CLI Layer"}.get(key, group or "area:unclassified")
            yield area, "contains", node, doc
            stem = component_stem(title)
            for path in files.get(stem, []):
                yield node, "name_match", FILE_PREFIX + path, doc
        if "-->" in line:
            yield from flows(line, names, doc)


def ratchet_rules():
    path = ".ratchet/checks.yaml"
    seen = set()
    for block in read(path).split("\n  - id: ")[1:]:
        rule = "rule:" + block.splitlines()[0]
        if rule in seen:
            raise ValueError(f"duplicate {rule}")
        seen.add(rule)
        yield RATCHET, "defines", rule, path
        for field in ("kind", "level", "scope"):
            match = re.search(rf"^    {field}: (.+)", block, re.M)
            if match:
                yield rule, "has_" + field, field + ":" + match[1], path


def _tla_models():
    for tla in sorted((ROOT / "specs/formal").glob("*.tla")):
        path = tla.relative_to(ROOT).as_posix()
        model = MODEL_PREFIX + tla.stem
        yield "tool:everystate", "checks", model, "specs/formal/run-formal-checks.sh"
        for source in re.findall(r"src/[\w/]+\.cs", read(path)):
            yield model, "models", FILE_PREFIX + source, path
        cfg = path[:-4] + ".cfg"
        for line in re.findall(r"^INVARIANTS? (.+)", read(cfg), re.M):
            for invariant in line.split():
                yield model, "checks", "invariant:" + tla.stem + "/" + invariant, cfg
        yield model, "negative_control", FILE_PREFIX + path[:-4] + "_mutant.cfg", path


def _spock_claim_names(kind, label, text, stem, path):
    for block in re.findall(rf"{kind}\s*=\s*\[([^\]]+)\]", text):
        for name in re.findall(r"(?:State::)?(\w+)", block):
            yield MODEL_PREFIX + stem, "checks", f"{label}:" + stem + "/" + name, path


def _spock_models():
    for spec in sorted((ROOT / "specs/formal").glob("*.spock")):
        path = spec.relative_to(ROOT).as_posix()
        model = MODEL_PREFIX + spec.stem
        text = read(path)
        yield "tool:spock", "checks", model, "specs/formal/run-formal-checks.sh"
        mapped = re.findall(r"Source map:\s+(\S+)", text)
        mapped += re.findall(r"src/[\w/]+\.cs", text)
        for source in dict.fromkeys(mapped):
            yield model, "models", FILE_PREFIX + source, path
        yield from _spock_claim_names("invariants", "invariant", text, spec.stem, path)
        yield from _spock_claim_names("properties", "property", text, spec.stem, path)
        if re.search(r"expect\s*=\s*(?:invariant|property)\(", text):
            yield model, "negative_control", FILE_PREFIX + path, path


def formal_models():
    yield from _tla_models()
    yield from _spock_models()


def quality():
    doc = "docs/contributing.md"
    table = (
        read(doc)
        .split("| Layer | Responsibility | Zipper example |", 1)[1]
        .split("\n\n", 1)[0]
    )
    for row in table.strip().splitlines()[1:]:
        layer, purpose, examples = map(str.strip, row.strip("|").split("|"))
        yield LAYER_PREFIX + layer, "checks", "purpose:" + purpose, doc
        for path in re.findall(r"\(\.\./([^)]+)\)", examples):
            yield LAYER_PREFIX + layer, "example", FILE_PREFIX + path, doc

    path = "tests/req-traceability.tsv"
    tests = ROOT / "src/Zipper.Tests"
    index = trace.SourceIndex(tests)
    for row in trace.parse_tsv(ROOT / path):
        kind, ref = row["coverage"], row["reference"]
        if kind == "unit":
            target = "test:" + ref
            resolved = trace.resolve_unit_reference(tests, ref, index)
            file = "src/" + Path(resolved["source"]).as_posix()
            yield target, "in_file", FILE_PREFIX + file, file
        elif kind == "e2e":
            file = trace.resolve_e2e_reference(ROOT, ref, index)["source"]
            target = FILE_PREFIX + file
            if " " in ref:
                target = "case:" + ref
                yield target, "in_file", FILE_PREFIX + file, path
        elif kind == "exemption" and row["notes"].strip():
            target = "reason:" + row["notes"]
        else:
            raise ValueError(f"invalid coverage for {row['req_id']}")
        yield "requirement:" + row["req_id"], kind, target, path

    yield from ratchet_rules()

    yield from formal_models()


# Job and step declarations in the repository's block-style workflows.
def scripts(node, step, source):
    for script in re.findall(r"[.\w/-]+", step):
        if not script.endswith((".sh", ".bat", ".py")):
            continue
        script = script.removeprefix("./")
        if (
            ".." not in script
            and not script.startswith("/")
            and (
                script.startswith(
                    ("tools/", "tests/", "specs/", ".github/", ".zipper-runner/")
                )
                or (ROOT / script).is_file()
            )
        ):
            yield node, "mentions", FILE_PREFIX + script, source


def workflow_steps(job, body, source):
    steps = body.partition("\n    steps:")[2]
    for index, step in enumerate(steps.split("\n      - ")[1:], 1):
        label = re.search(r"^(?: {8})?(?:name|id): (.+)", step, re.M)
        action = re.search(r"^(?: {8})?uses: ([^@\s]+)", step, re.M)
        title = (label or action)[1] if label or action else "run"
        node = f"step:{job[4:]}/{index} {title}"
        yield job, "declares", node, source
        if action:
            yield node, "uses", "action:" + action[1], source
            if action[1].startswith("./"):
                yield (
                    "action:" + action[1],
                    "definition",
                    FILE_PREFIX + action[1][2:] + "/action.yml",
                    source,
                )
        for tool in (
            "shellcheck",
            "dotnet format",
            "ratchet",
            "everystate",
            "spock",
            "ruff",
            "actionlint",
        ):
            if tool in step:
                yield node, "uses", "tool:" + tool, source
        yield from scripts(node, step, source)


def workflows():
    for path in sorted((ROOT / ".github/workflows").glob("*.y*ml")):
        source = path.relative_to(ROOT).as_posix()
        workflow = WORKFLOW_PREFIX + path.name
        jobs = read(source).split("\njobs:\n", 1)[1]
        sections = re.split(r"^ {2}([\w-]+): *$", jobs, flags=re.M)
        for name, body in zip(sections[1::2], sections[2::2]):
            job = "job:" + path.name + "/" + name
            yield workflow, "declares", job, source
            for called in re.findall(
                r"^ {4}uses: \./\.github/workflows/(\S+)", body, re.M
            ):
                yield job, "calls", WORKFLOW_PREFIX + called, source
            yield from workflow_steps(job, body, source)


def analyzer_packages():
    for package in ET.parse(ROOT / "Directory.Build.props").iter("PackageReference"):
        name = package.get("Include", "")
        if "Analyzer" in name:
            yield ROSLYN, "includes", "package:" + name, "Directory.Build.props"


def index_sources(files, classes, edges):
    for path in sorted((ROOT / "src").rglob("*.cs")):
        if {"obj", "bin"} & set(path.relative_to(ROOT).parts):
            continue
        name = path.relative_to(ROOT).as_posix()
        files.setdefault(path.stem, []).append(name)
        if ".Tests/" in name:
            for cls in re.findall(
                r"^public (?:sealed |partial )*class (\w+)", read(name), re.M
            ):
                classes.setdefault(cls, []).append(name)
        edges.add(
            (
                "directory:" + name.rsplit("/", 1)[0],
                "contains",
                FILE_PREFIX + name,
                name,
            )
        )
        if path.parent.name == "Zipper.Analyzers":
            for diagnostic in re.findall(r'DiagnosticId = "(\w+)"', read(name)):
                edges.add(
                    (FILE_PREFIX + name, "reports", "diagnostic:" + diagnostic, name)
                )
            edges.add((ROSLYN, "includes", FILE_PREFIX + name, "src/Zipper.csproj"))


def software():
    files = {}
    classes = {}
    yield from analyzer_packages()
    edges = set()
    index_sources(files, classes, edges)
    for stem, paths in files.items():
        for path in paths:
            for test in classes.get(stem + "Tests", []):
                edges.add((FILE_PREFIX + path, "name_match", FILE_PREFIX + test, test))
    edges.update(architecture(files))
    edges.update(quality())

    yield from edges


def graph():
    edges = set(software())
    for subject, relation, target, source in workflows():
        edges.add((subject, relation, target, source))
        if relation == "declares" and target.startswith(
            ("step:ci.yml/", "step:perf-guard.yml/")
        ):
            for prefix, layer in (
                ("Unit tests", "Unit"),
                ("Property-based test", "Property-based"),
                ("Run full E2E", "Process E2E"),
                ("Golden parity", "Golden"),
                ("Run Conformance Verifier", "Independent verifier"),
                (
                    "Accept exact self-contained executable",
                    "Published artifact acceptance",
                ),
                ("Run perf measurements", "Performance and stress"),
            ):
                if target.split(" ", 1)[1].startswith(prefix):
                    edges.add((target, "runs", LAYER_PREFIX + layer, source))
    for topic, command in (
        ("tool:everystate", "./dev.sh formal"),
        ("tool:spock", "./dev.sh formal"),
        (RATCHET, "ratchet test"),
        (RATCHET, "ratchet check --staged"),
        (ROSLYN, "dotnet build"),
        ("tool:SonarCloud", "./dev.sh sonar <PR>"),
        ("layer:Mutation", "./dev.sh mutation"),
        ("layer:Mutation", "./dev.sh stryker <src-relative-file>"),
        ("layer:Process E2E", "./dev.sh e2e"),
        ("job:ci.yml/lint", "./dev.sh lint"),
        ("layer:Unit", "./dev.sh test"),
    ):
        source = (
            "dev.sh" if command.startswith("./dev.sh") else "docs/agent-workflow.md"
        )
        edges.add((topic, "local_check", "command:" + command, source))
    return sorted(edges)


def graph_nodes(edges):
    return {node for left, _, right, _ in edges for node in (left, right)}


def resolve(edges, query):
    nodes = graph_nodes(edges)
    query = query.replace("\\", "/").removeprefix("./").casefold()
    matches = {
        n for n in nodes if query in (n.casefold(), n.partition(":")[2].casefold())
    }
    if not matches:
        matches = {n for n in nodes if query in n.casefold()}
    if query.startswith(".github/workflows/"):
        matches.update(
            n for n in nodes if n.casefold() == WORKFLOW_PREFIX + query.split("/")[-1]
        )
    return matches


def lookup(edges, query):
    return context(edges, resolve(edges, query))


def context(edges, matches):
    # Traverse only the requested context. A shared requirement or tool must
    # not pull unrelated tests or every rule into a file lookup.
    selected = {edge for edge in edges if edge[0] in matches or edge[2] in matches}

    def follow(nodes, relations, reverse=False):
        result = set()
        for edge in edges:
            left, relation, right, _ = edge
            if reverse:
                left, right = right, left
            if left in nodes and relation in relations:
                selected.add(edge)
                result.add(right)
        return result

    tests = follow(matches, {"unit", "e2e"})
    follow(tests, {"in_file"})
    files = {n for n in matches if n.startswith(FILE_PREFIX)}
    files.update(follow(matches, {"name_match", "models"}))
    files.update(follow(files, {"name_match"}))
    links = follow(files, {"name_match", "in_file"}, reverse=True)
    follow(links | files, {"unit", "e2e"}, reverse=True)
    if any(n.startswith("test:") for n in links | tests) or any(
        "Zipper.Tests/" in n for n in files
    ):
        follow({"layer:Unit"}, {"local_check"})
    components = {n for n in links if n.startswith("component:")}
    follow(components, {"contains", "flows_to"}, reverse=True)
    follow(components, {"flows_to"})
    models = follow(files, {"models"}, reverse=True)
    follow(models, {"checks", "negative_control"})
    analyzers = follow(matches, {"reports"}, reverse=True)
    layers = follow(files, {"example"}, reverse=True)
    tools = follow(
        models | matches | analyzers, {"checks", "defines", "includes"}, reverse=True
    )
    steps = follow(tools | matches | layers, {"uses", "runs", "mentions"}, reverse=True)
    jobs_for_workflow = follow(matches, {"declares"})
    follow(jobs_for_workflow, {"calls"})
    jobs = follow(steps | matches, {"declares"}, reverse=True)
    follow(tools | layers | jobs, {"local_check"})
    follow(follow(matches, {"defines"}), {"has_kind", "has_level", "has_scope"})
    return sorted(selected)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "query", nargs="?", help="file path, requirement, job, rule, or search text"
    )
    parser.add_argument(
        "--json", action="store_true", help="export matching edges or the whole graph"
    )
    parser.add_argument(
        "--check", action="store_true", help="validate all relationships"
    )
    parser.add_argument(
        "--base", help="report changes from the merge base with this ref"
    )
    snapshots = parser.add_mutually_exclusive_group()
    snapshots.add_argument("--staged", action="store_true", help="check the Git index")
    snapshots.add_argument("--committed", action="store_true", help="check HEAD")
    parser.add_argument(
        "--paths", action="store_true", help="read changed paths from stdin"
    )

    args = parser.parse_args()
    try:
        if any((args.check, args.base, args.committed, args.staged, args.paths)):
            from knowledge_checks import run

            return run(args, ROOT, graph, context)
        edges = graph()
    except (
        ValueError,
        KeyError,
        IndexError,
        OSError,
        trace.ParseError,
        ET.ParseError,
    ) as error:
        parser.error(f"knowledge graph: {error}")
    return display(parser, args, edges)


def display(parser, args, edges):
    if args.query:
        edges = lookup(edges, args.query)
        if not edges:
            parser.error("no matching nodes")
    if args.json:
        print(
            json.dumps(
                [
                    {"subject": s, "relation": r, "object": o, "source": p}
                    for s, r, o, p in edges
                ]
            )
        )
    elif args.query:
        for left, relation, right, _ in edges:
            print(f"{left}  {relation}  {right}")
    else:
        nodes = graph_nodes(edges)
        for kind, count in sorted(Counter(n.partition(":")[0] for n in nodes).items()):
            print(f"{kind:14} {count}")
        print('Try a file path, REQ-000, "Load File Seam", ratchet, or --json.')


if __name__ == "__main__":
    sys.exit(main())
