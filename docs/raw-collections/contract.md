# Raw Collection request contract

This is the implementation contract for [#1832](https://github.com/dwojtaszek/zipper/issues/1832). Parsing, validation, explanation, dispatch and generation, including date ranges and custodian gaps, are implemented (FR-46 onward). Every supported language has a localization pack and is generated (FR-62). `doc`, `xls` and `ppt` need LibreOffice (FR-56).

## Dispatch and diagnostics

1. Reject combinations of raw-only arguments with `--benchmark`, `--zip-workload`, `--chaos-list` or any Bisect option in either order. Never start the other command or its target. Preserve all existing standalone conflicts, including explanation versus comparison.
2. Respect [ADR-0011](../adr/ADR-0011-raw-collection-dispatch.md) and REQ-179. With the comparison trigger, consume registered generation flags without validating their values. Preserve strict comparison, Archive Test, Overlay Sequence and Shape Capture validation. Unknown flags still fail. Compare both argument orders against comparison alone, including missing and invalid values.
3. Otherwise route a Raw Matter before the ordinary pipeline. Reject raw-exclusive flags without the selector. Direct calls into either ordinary builder reject raw arguments even with the selector. A failed request names the offending flag and reason, exits nonzero and leaves destinations unchanged.
4. Explain the validated plan without invoking writers or creating files. Distinguish exact counts from estimates for physical attachments, ZIP bytes and peak staging space. Cite the calibration revision and label unavailable estimates. Echo the effective Seed, including automatically chosen values, outside the ZIP.

## Registered option matrix

Each case below applies to every option in its row, including aliases. The final column gives the required observation or diagnostic. An error is evaluated when raw generation owns dispatch. Test each rejected option against an otherwise valid seeded request and a pre-existing sentinel. The case names are planned CLI checks. The inventory test only checks alignment with registered flags.

| Case | Options | Decision | Check |
|---|---|---|---|
| single | --type | applies | One supported type only. Reject together with a mix. |
| mix | --types | applies | Allocate exact weighted counts. Warn when explicitly requested PSTs exceed owners. Reject unavailable writers and nonpositive or duplicate weights. |
| count | --count | applies | Accept 1 through 1,000,000 Loose Files. Reject adjacent values. |
| roots | --folders --custodian-count | applies | Require equality when both appear. Reject shorthand above 100 and owners above 1,000. Default to one owner. Warn about empty roots. |
| placement | --distribution | applies | Proportional, Gaussian and exponential allocation preserve every active owner and stratify file types. |
| location | --output-path | applies | Publish one ZIP safely. Reject unsafe paths or overwrite before rendering. |
| compression | --compression | applies | Accept store, deflate and bzip2. Reject deflate64. |
| replay | --seed | applies | Same Seed and revision preserve evidence across worker counts. A changed Seed changes the matter without changing counts. |
| explain | --explain-request | applies | Compare planned counts with readback. Require no filesystem changes during explanation. |
| threading | --with-threading --with-email-threading --thread-realism | scoped | Apply to EML and PST only. Require threading for default or forks realism. Do not invent messages to satisfy a fork: authored threads have none, so forks only warns. |
| attachments | --attachment-rate | scoped | Decide once per eligible logical email. Compare both copies at zero and 100 percent. |
| mime | --mime-realism --email-mime-realism --with-mime-realism | scoped | RFC-compliant presets affect EML only. Boolean alias selects standard. Reject non-rfc. Warn without EML. |
| padding | --target-zip-size | error | Padding corrupts structured evidence. Use count and mix. |
| dates | --time-zone-spread | error | Use the raw display zone distribution. |
| metadata | --with-metadata --with-collection-metadata --with-families --column-profile --date-format --duplicate-rate --empty-percentage --round-trip-identity --record-indexes --with-text --answer-key | error | Raw intake excludes derived rows, extracted files and answer material. |
| load | --encoding --include-load-file --load-file-format --load-file-formats --loadfile-format --loadfile-only | error | Load File options have no output in raw intake. |
| delimiter | --col-delim --dat-delimiters --delimiter-column --delimiter-newline --delimiter-quote --eol --multi-delim --nested-delim --newline-delim --quote-delim | error | Delimiters require a Load File. |
| bates | --bates-digits --bates-page-suffix --bates-prefix --bates-start | error | Raw evidence has no Bates numbering. |
| hashes | --hash-algorithms --hash-mode | error | Hash columns are outside raw intake. |
| tiff | --realistic-tiff --tiff-byte-order --tiff-compression --tiff-pages --tiff-realism --with-tiff-realism | error | No TIFF writer in this workflow. |
| chaos | --chaos-amount --chaos-cluster --chaos-mode --chaos-scenario --chaos-types | error | Chaos and its sidecars are unavailable. |
| production | --esi-protocol --esi-protocol-file --plant-redaction-leaks --prior-manifest --production-id --production-set --production-zip --real-redaction --redacted-production --rolling-bates-mode --rolling-count --source-path-mode --supplemental-gap-policy --supplemental-production --volume-size --withheld-native-policy | error | Production Set options require a separate request. |
| import | --directory-template --input-csv | error | A Raw Matter supplies its own activities. |
| archive | --archive-test-cases --archive-test-suite | error | Archive Test is standalone. |
| overlay | --overlay-sequence | error | Overlay Sequence is standalone. |
| shape | --capture-shape --regenerate-from-shape --shape-output --shape-reviewed | error | Shape Capture and regeneration are standalone. |
| compare | --compare-production-manifests --comparison-mode --comparison-output | scoped | Comparison owns dispatch with its trigger. Reject comparison modifiers alone. |
| raw | --raw-matter --languages --default-language --mixed-language-rate --timezone --timezones --start-date --end-date --custodian-gap --expected-gap-report | scoped | Require --raw-matter. The Standard builder, Bisect, benchmark, workload and scenario listing reject them. |

## Raw-exclusive options

- `--raw-matter corporate-discovery` selects the first matter. Add `criminal-prosecution` and `drug-discovery` in M2. One ZIP contains the selected matter. Create, revise, send, forward, discuss and approve activities determine what each participant knows. Earlier copies retain their original bytes. External correspondents create no additional Custodian Roots.
- `--languages` allocates fixed counts and percentages of all Loose Files. Validate canonical tags and unrounded totals first. Merge any implicit remainder with the explicit `--default-language` quota (English by default) before largest-remainder rounding. `--mixed-language-rate` selects floor(eligible × rate / 100 + 0.5) files once. Positive rates require at least two allocated primary languages.
- `--timezone` sets the reporting calendar and fallback (UTC by default). `--timezones` assigns display zones across custodians by quota or auto. Preserve the instant and use pinned zone data. No host-local fallback.
- `--start-date` and `--end-date` take paired inclusive YYYY-MM-DD values. Resolve civil midnights independently. Without dates retain seeded chronology. Repeat `--custodian-gap OWNER[/SOURCE]:PATTERN` with a one-based active owner or all, optional mail, chat or documents scope, and an inclusive interval, random percentage or block percentage. Round days half up. Require at least one affected and one remaining day for percentage gaps. Resolve conflicts before sampling. Reject insufficient permitted activity before rendering.
- `--expected-gap-report` requires the date pair and a safe location outside intake. Reject destination aliases and never overwrite unrelated files.

## Hand checks

For 56 files with PST, ODT, ODS, ODP, DOC, DOCX, PDF, PPT, PPTX, XLS and XLSX each weighted one and RSMF weighted three, each share is four files. Four PSTs hold 2,000 messages and 12 bundles hold 600 events. Embedded records do not consume additional slots. With German 25%, Japanese 15% and Simplified Chinese 10%, the primary counts are 14, 8 and 6 plus 28 English. A 25% mixed rate gives 14 if all are eligible. With four files, one fixed and another language at 80%, reject 4.2 before rounding.

At one million files with PST enabled, 1,000 owners reserve 1,000 mailboxes. The other 999,000 slots give exactly 1,000 times each REQ-295 weight. One owner reserves one mailbox and gives 1,001 times each weight. The counts describe planned inputs. Processor expansion, deduplication and indexing require independent observation.

## M0 unit execution evidence

The product unit jobs in ci.yml and pr.yml compare the TRX report against
[the required cases](../../tests/raw-collections/m0-cases.txt). Maintain one
exact xUnit display name per line, including each theory row. Review additions
and renames alongside the tests. Generating this list from the current run
would hide missing cases. Each job reports its OS and job name.

Run from the repository root with a Release build available.

```sh
dotnet test src/Zipper.Tests/Zipper.Tests.csproj -c Release --no-build \
  --logger "trx;LogFileName=unit.trx" --results-directory ./TestResults
python3 .github/scripts/execution_evidence.py raw-unit TestResults/unit.trx
```

This selection covers file planning, quota arithmetic, option inventory and architecture isolation (M0),
plus archive readback, knowledge paths, the corporate fixtures and the March calendar (M1 to M3). The
56-file readback is left out because it skips without LibreOffice.
Compiled CLI smoke, external readers and release certification need separate evidence.

## Activities and causal rules

The minimal activities are `create`, `revise`, `send`, `forward`, `discuss` and `approve`. Each has an actor, a UTC instant and the revision it uses. They are available actions, not a fixed order.

- Nobody sends, forwards, discusses or approves a revision before it exists and before they created or received it.
- `revise` makes a new revision. Earlier revisions and sent copies keep their bytes.
- An exact duplicate is a copy of one revision with identical bytes. A near duplicate is a different revision of the same document.
- Every topic states a question, the expected answer and the chain of activities that proves it.

## Boundary results

Counts assume the selector and defaults unless stated. All are exact Loose Files.

| Request | Result |
|---|---|
| `--count 1 --type pdf` | One PDF under one Custodian Root. No answer chain is promised. |
| `--count 1` with no type | One EML. EML wins the three-way weight tie. |
| `--count 7 --type rsmf` | Seven Bundles and 350 events. |
| `--count 3 --custodian-count 5` | Owners 1 to 3 hold one file each. Roots 4 and 5 are empty and reported. |
| No owner flag | One owner. External correspondents appear in mail and chat without roots. |
| `--types eml:1,pst:1 --count 4` | Two loose EML and two PSTs with 1,000 physical messages, reported separately. |
| `--type pdf --types eml:1` | Error naming both flags. Nothing is written. |
| `--raw-matter` with `--production-set` | Error. Nothing is written. |

## Focused checks

A case counts as coverage only after its named test runs. `tests/req-traceability.tsv` maps each requirement to its test. Run one case with:

```sh
dotnet test src/Zipper.Tests/Zipper.Tests.csproj -c Release --filter 'FullyQualifiedName~<filter>'
```

| Case | Observable result | Issue | Filter or command |
|---|---|---|---|
| RAW-DISPATCH, RAW-EXPLAIN | Flag routing, explanation writes nothing, replay | #1835 | `RawCollectionCliTests`, `tests/test-cli-coverage-gaps.sh` |
| RAW-MATTER | Broken references, missing provenance and non-NFC text fail | #1833 | `python3 -m unittest test_raw_matter` in `tests/conformance` |
| RAW-PLAN | Same Seed gives one plan, and a wrong total fails | #1834 | `RawFilePlan`, `RawQuotas`, `RawAllocation`, `RawStory` |
| RAW-RENDER | Facts in each format match the plan | #1836, #1837 | `RawRendererTests`, `RawOfficeWriterTests`, `RawPdfWriterTests`, `RawEmlWriterTests` |
| RAW-PACKAGE | Member count equals Loose Files plus explicit empty directories | #1841 | `RawZipPackagerTests` |
| RAW-VERIFY | A separate reader detects altered bytes, parents and dates | #1842 | `RawReadbackTests`, `RawKnowledgePathTests` |
| RAW-PST | 500 messages per store read back | #1839 | `RawPstWriterTests`, `tests/raw-pst/README.md`. Desktop Outlook is unchecked. |
| RAW-RSMF | 50 events per Bundle | #1840 | `RawRsmfWriterTests` |
| RAW-LEGACY | Missing converter fails before output | #1838 | `RawLegacyConverterTests` |
| RAW-SCALE | One million files within recorded limits | #1844 | Manual run, recorded in the guide |

Processing counts such as messages, attachments and events are never ZIP member counts.

## Adding or changing a language pack

A language has two kinds of file in `src/RawCollections/Packs`:

- `<matter>.<language>.json`, one per Raw Matter: the same facts as the matter in that language (`documents`, `revisions`, `activities`, `routine`, `weekdays`, `labels`, `appendix`). Ids, people and times come from the matter.
- `chat.<language>.json`, one per language: the office filler, with the same keys as `chat.en.json`.

Keep amounts such as `92,000`, percentages and `{placeholders}` exactly as in English. Text is Unicode NFC. Set `review` in a matter pack to say who has read it. Then:

1. `cd tests/conformance && python3 -m unittest test_raw_matter` checks shape and facts.
2. Rebuild the PDF fonts with the command at the top of `tests/raw-pdf/build_fonts.py`. The PDF writer only has the glyphs of the packed text.
3. Run the raw tests: `--filter 'FullyQualifiedName~Zipper.Tests.Raw'`.

A script without a font face in `build_fonts.py` needs that face added first. No check can tell whether a translation reads naturally; that needs a fluent reader.

## Platform support and open risks

Only Linux x64 has run the probes natively. Windows x64 and macOS arm64 are cross-published only. Script support is proved for reviewed samples, not for arbitrary text. Open risks are desktop PST acceptance, general PDF shaping, legacy Office conversion on all hosts and unmeasured attachment limits. See [the feasibility record](feasibility.md).
