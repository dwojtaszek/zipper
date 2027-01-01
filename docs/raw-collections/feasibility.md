# Raw Collection feasibility evidence

M0 remains open under [#1848](https://github.com/dwojtaszek/zipper/issues/1848).
[ADR-0011](../adr/ADR-0011-raw-collection-dispatch.md) records the approved
dispatch boundary. The [planning contract](contract.md) and isolated probes
do not enable a product command. Each linked experiment includes commands
and reader prerequisites.

## Results by host

| Probe | Linux x64 | Windows x64 | macOS arm64 |
|---|---|---|---|
| [Unicode PST](../../tests/raw-pst/README.md) | libpff 20261030 read paired threads, attachment digests and disabled reminders. Three batches of 100 stores passed. | Published only | Published only |
| [Calendar and paths](../../tests/raw-calendar/README.md) | TZDB 2026f passed under two host settings. Runtime NFC failed. Precomposed titles extracted separately. | Published only | Published only |
| [PDF](../../tests/raw-pdf/README.md) | Four positioned words matched HarfBuzz and both extraction engines. Direct PDF output failed replay and two glyph counts. | Published only | Published only |
| [Tier 2 Office](../../tests/raw-office/README.md) | Two concurrent LibreOffice 26.8.3.1 jobs reopened DOC, XLS and PPT with fixed metadata. Isolated interruption cleanup passed. Peak child RSS reached 393,348 KiB. | Untested | Untested |

### Remaining decisions

* Keep the managed PST candidate experimental until a desktop client opens
  both mailboxes without repair and confirms reminder state and threading.
  libpff rejected the empty named-property map. The [alternative pair](../../tests/raw-pst/README.md#alternative-writer-comparison)
  passed Linux readback with 500-message stores and 100-store batches.
  PstBuilder varied across replays. Test larger attachments before selecting limits.
* Keep legacy binary Office conversion separate from managed Tier 1.
  Confirm editable content in another client and exercise worker failure,
  cancellation and cleanup before selecting concurrency.
* The four Noto subsets total 36,924 bytes. The sample uses reviewed cluster
  mappings. Before generalizing, check the entire corpus, mixed-script
  wrapping, regional CJK forms, missing glyphs, visual review and OFL notices.
  The font set has no size cap (maintainer decision, 2027-01-01).
  A [repertoire measurement](../../tests/raw-pdf/README.md#font-budget-measurement)
  came to 23,225,780 bytes (13,166,174 deflated).
* Validate normalization across composed template boundaries and filenames
  on all hosts. Run published binaries without host zone data. Independently
  verify the [March key](../../tests/conformance/raw_march.py) against both
  the eventual report and collected EMLs.
* The shared parser retained single and mixed values for independent planning. Standard rejected PST and comparison ignored invalid generation values in both orders. Complete raw flag routing tests and payload limits before enabling generation.
  The [50-event RSMF control](../../tests/conformance/test_raw_rsmf_size.py)
  measured 12,832 MIME bytes. One 500-message PST occupied 779,264 bytes.
  Neither fixture bounds real attachments.

## Dependency evidence

Published self-contained Release executables in bytes with SDK 11.0.101,
excluding PDBs. Deltas use the empty invariant host in the calendar probe.
The PDF probe reads test fonts separately. The probes include test code and
share dependencies with Zipper, so their deltas cannot be summed to predict
product growth.

| Target | Empty host | PST (delta) | Calendar (delta) | PDF (delta) |
|---|---:|---:|---:|---:|
| linux-x64 | 73,677,700 | 74,745,622 (+1,067,922) | 74,216,340 (+538,640) | 80,532,183 (+6,854,483) |
| win-x64 | 73,544,659 | 74,656,834 (+1,112,175) | 74,085,003 (+540,344) | 80,411,086 (+6,866,427) |
| osx-arm64 | 79,618,884 | 80,670,583 (+1,051,699) | 80,160,284 (+541,400) | 86,498,711 (+6,879,827) |

Runtime library licenses from the locked packages' NuGet metadata follow.
No package below contained files under `runtimes/*/native/`.

| Probe | Direct | Transitive |
|---|---|---|
| PST | Meziantou.Framework.Email 1.0.8 (MIT) | System.Formats.Asn1 and System.Security.Cryptography.Pkcs 11.0.1 (MIT) |
| Calendar | NodaTime 3.3.9 (Apache-2.0) | None |
| PDF | PdfPig 0.1.15 and SixLabors.Fonts 1.0.0 (Apache-2.0) | None |

The separate combined candidate project published 80,100,942 bytes for
Linux x64, 79,978,821 for Windows x64 and 86,065,601 for macOS arm64.
Only Linux ran natively. PstBuilder 1.3.0 declares MIT. RecursiveAI.OneMail
1.0.5 and its dependencies OneMail.Calendar 1.0.5, OneArchive 1.3.2,
OneCompress 1.3.2 and OneHtml 1.14.0 declare MIT OR Apache-2.0.

NuGet.org reported no known vulnerabilities for these four projects on
2027-01-01. Repeat after locked restore. Review the output for findings
and feed failures even when the command succeeds.

```sh
for project in tests/raw-pst tests/raw-pst-candidates tests/raw-calendar tests/raw-pdf; do
  dotnet list "$project" package --vulnerable --include-transitive --no-restore || exit 1
done
```

[#1858](https://github.com/dwojtaszek/zipper/issues/1858) still requires
matched production builds, notices, growth review and native offline runs.
External test readers and converters require separate review.

## Release evidence still required

Run [#1844](https://github.com/dwojtaszek/zipper/issues/1844) with physical
Tier 1 payloads and independent streaming verification at one million files
for both one and 1,000 custodians. Count planning and fixed-payload packaging
cannot establish these results. For [#1845](https://github.com/dwojtaszek/zipper/issues/1845),
keep the independent chronology outside the delivery and withhold it until
blind reviewers reconstruct the investigation across three evidence types.

## Repeatable publication inventory

Use [the inventory reader](../../tests/publication_inventory.py) on trusted,
freshly published single-file executables from the same SDK and publish
settings. Keep each release in a dedicated directory and write reports
outside it. Keep the matching restored package cache available or specify
`--cache`. Repeat for each target, using Zipper.exe on Windows.

```sh
python3 tests/publication_inventory.py base/Zipper > base.json
python3 tests/publication_inventory.py candidate/Zipper --baseline base.json > candidate.json
python3 -m unittest discover -s tests/ci -p test_publication_inventory.py
```

The reader extracts bundled runtime and dependency manifests without
executing the target. It reports package relationships, license declarations,
managed and native asset names, executable SHA-256 and bytes, and companion
file sizes excluding PDBs. A missing license, missing declared license file,
external framework requirement or unmatched runtime, executable name or
target fails the check. Growth of any file raises an advisory for review
even when another file shrinks. No size threshold has been approved.

Keep SDK, locked restore, revision, vulnerability scan and native offline
readback logs with the inventories. The reader cannot infer host compatibility
or redistribution rights from package metadata.
