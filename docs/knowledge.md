# Explore Zipper's software and quality checks

Run the following from the repository root with Python 3.9 or later. On Windows use
`py -3` in place of `python3`. Each invocation reads the working tree, including
uncommitted changes. No database, package installation, network or index refresh is required.

```sh
python3 tools/knowledge.py
python3 tools/knowledge.py src/LoadFiles/LoadFileEmitter.cs
python3 tools/knowledge.py REQ-170
python3 tools/knowledge.py "layer:Property-based"
python3 tools/knowledge.py no-skipped-tests
python3 tools/knowledge.py ZIP001
python3 tools/knowledge.py ruff
python3 tools/knowledge.py --json src/ParallelFileGenerator.cs
python3 tools/knowledge.py --json > knowledge.json
```

## During a change

1. **Plan** from a file or component. For example, the Load File emitter lookup
   shows the serializer upstream, the matching test file, and the bounded
   background writer model. Inspect the sources before relying on a match.
2. **Choose checks** using the requirement or diagnostic. REQ-170 leads to
   the Production Set script and its case number. For a writer concurrency
   change, inspect the model's invariants and run `./dev.sh formal`.
3. **Verify** with [the normal affected checks](agent-workflow.md#workflow-selection).
   The graph describes declared relationships. Workflow conditions, platform
   matrices, rule applicability and actual pass/fail results remain with their runners.
4. **Review** by querying the same path on the branch under review. Agents can
   read JSON from stdout and open the relative `source` paths for evidence.
   Keep exported snapshots outside the checkout or discard them after use.

## Deterministic gates

Run `python3 tools/knowledge.py --check` to validate the checkout. Before opening
a PR, run `python3 tools/knowledge.py --base main` for validation and a summary
of related components, test files, requirements, models and commands. The base
comparison includes committed, staged, unstaged and untracked paths. Add
`--json` for complete sorted lists. An empty impact list means the current
graph has no links for those paths. Deleted paths can lose their links.

| Entry point | Snapshot checked |
|---|---|
| `dev.sh check` / `dev.bat check` | Working tree with the script's selected paths, before scope shortcuts |
| `dev.sh all` / `dev.bat all` | Whole working tree |
| Pre-commit (`--staged`) | Temporary export of the index before stashing or running tests |
| Pre-push (`--committed`) | Temporary export of HEAD after outgoing tree verification, before cache reuse and thin-host deferral |
| Runner pre-PR review | Worktree against `origin/main`, including thin hosts |
| PR workflow | PR checkout against the base SHA, including docs-only changes |
| Push to main | Whole main checkout before release reservation |

Git snapshots require the tool to be present in the selected tree. Sync hooks
with `./dev.sh hooks` after switching to this branch if the SDK has not already
installed them. The initial empty runner lease reserves work before review.
The check exits nonzero for broken references, unclassified components, missing
test layer examples, missing model definitions or negative controls, and invalid
Ratchet classifications. It validates links visible in the current inventory.
Removing both a declaration and all of its references can escape detection.
The existing test, lint, traceability and model-checking gates still apply.

## Model and query contract

The **ontology** assigns each node a `type:value` ID. Split at the first colon.
The **taxonomy** groups software by architecture area and source directory,
tests by responsibility, CI by workflow and job, and Ratchet rules by kind,
enforcement level and declared scope. The **knowledge graph** serializes as
a sorted array of directed edges with `subject`, `relation`, `object` and `source`.
For example, the following edge comes from a model comment.

```json
{"subject":"model:LoadFileBackgroundWriter","relation":"models","object":"file:src/LoadFiles/LoadFileEmitter.cs","source":"specs/formal/LoadFileBackgroundWriter.tla"}
```

| Source | Relationships and interpretation |
|---|---|
| [Component Map](architecture.md#component-map), C# tree | Areas and directories `contain` nodes via `contains`. A component `flows_to` another as drawn. A `name_match` suggests a source or test by convention. |
| [Test layers](contributing.md#choosing-a-test-layer), [traceability](../tests/req-traceability.tsv) | A layer `checks` a purpose and has an `example`. A requirement has `unit`, `e2e` or `exemption` evidence. A test or case is located via `in_file`. The TSV's unit category spans multiple test layers. |
| [Workflows](../.github/workflows), [local commands](../dev.sh) | A workflow `declares` jobs and a job `declares` ordered steps or `calls` a workflow. Steps can have `uses`, `mentions` and `runs` links to tools, scripts and test layers. `local_check` suggests a related command. |
| [Ratchet](../.ratchet/checks.yaml), [Roslyn](../Directory.Build.props) | Ratchet `defines` rules with `has_kind`, `has_level` and `has_scope`. Roslyn `includes` packages and analyzer files. An analyzer `reports` diagnostics. |
| [Formal checks](../specs/formal/README.md) | Everystate `checks` TLA+ models. Spock `checks` `.spock` models. Each model `models` source files, `checks` configured invariants or properties and has a `negative_control` mutant configuration. |

The **semantic layer** is the lookup command. It prefers a case-insensitive
exact ID or value, then searches substrings. It follows selected links in both
directions, for example from source to tests to requirements and from a rule
to the CI steps that use Ratchet. An unknown query exits with status 2.
Without a query it prints counts or exports the complete graph with `--json`.

The readers target this repository's Markdown tables, Mermaid component map,
block-style YAML, C# declarations and TLA+ configs. They do not evaluate arbitrary
YAML, compile C#, or establish exhaustive test coverage. Update
[the reader](../tools/knowledge.py) and [its CI tests](../tests/ci/test_knowledge.py)
when changing those formats. The tests run through existing Python CI discovery.
