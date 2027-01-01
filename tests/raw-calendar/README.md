# Raw Collection calendar and title probe (#1848)

Run from the repository root with the pinned SDK and Python 3.11+. For other hosts substitute win-x64 or osx-arm64 and use RawCalendar.exe on Windows.

```sh
dotnet restore tests/raw-calendar --locked-mode
dotnet publish tests/raw-calendar -c Release -r linux-x64 --self-contained --no-restore
python3 tests/raw-calendar/verify.py tests/raw-calendar/bin/Release/net10.0/linux-x64/publish/RawCalendar
```

The embedded NodaTime 3.3.9 data (Apache-2.0, TZDB 2026f) matched all 14 fixed UTC transition and offset vectors on Linux x64. The six New York dates March 9–14, 2024 span 143 hours. The verifier also checks eight civil intervals against independent UTC boundaries, including both DST changes, leap day and the 1980 and 2038 limits. Four one-second boundary checks keep New York reporting dates separate from Tokyo display dates. The verifier requests two host timezones and points TZDIR at an absent directory. On Linux, append `--without-zone-data` (requires bubblewrap) to repeat the
run with an empty `/usr/share/zoneinfo`. That run produced identical output on
Linux x64. It still shares the host libraries, so a minimal container and
native Windows and macOS remain untested.

In the invariant .NET 10.0.16 publication, Normalize(FormC) returned 65CC81 for decomposed é and 65CC80 for the grave-accent control. **Runtime NFC is unavailable.** A passing probe checks the alternative: prepare complete titles with a Unicode-capable authoring tool, validate precomposed input and append distinct ASCII identifiers. Both equivalent titles extracted separately with matching payloads. Validate all assembled pack boundaries, including combining marks at placeholder edges, before extending this conclusion to production.

Published single-file bytes with SDK 11.0.101, excluding PDBs, compared with the same SDK's empty invariant self-contained host from the #1848 experiments. Deltas include the probe code. No production dependency was added.

| Target | Empty host | Probe | Delta | Execution |
|---|---:|---:|---:|---|
| linux-x64 | 73,677,700 | 74,216,340 | 538,640 | Passed via author-time NFC |
| win-x64 | 73,544,659 | 74,085,003 | 540,344 | Cross-published only |
| osx-arm64 | 79,618,884 | 80,160,284 | 541,400 | Cross-published only |

## Fragment boundaries

[The boundary test](../conformance/test_raw_nfc.py) states the pack rule:
each fragment is NFC, and its first decomposed character is a starter that
cannot compose with a preceding character. It runs with
`python3 -m unittest discover -s tests/conformance -p test_raw_nfc.py`.
Negative controls cover Latin accents, Hangul jamo, Bengali vowel signs and
kana voicing marks. The join sweep covers selected blocks of the registry
scripts, not all of Unicode. No production pack loader applies the rule yet.
