# Raw Collection dependencies and size

Measured on 2027-01-01, cross-published from Linux with `dotnet publish -c Release -r <rid> --self-contained -p:PublishSingleFile=true`. `main` is the base; the candidate is the Raw Collection branch. Only the Linux x64 candidate has been run.

| Target | Base bytes | Candidate bytes | Growth |
|---|---|---|---|
| linux-x64 | 85,940,671 | 89,721,567 | 3,780,896 |
| win-x64 | 85,826,998 | 89,654,859 | 3,827,861 |
| osx-arm64 | 91,925,191 | 95,697,895 | 3,772,704 |

Each publish has the executable and one more file. No size limit applies to fonts (maintainer decision, 2027-01-01), and no tolerance has been agreed for CI.

## Packages added

| Package | Version | Licence |
|---|---|---|
| Meziantou.Framework.Email | 1.0.8 | MIT |
| NodaTime | 3.3.9 | Apache-2.0 |

`dotnet list src/Zipper.csproj package --vulnerable --include-transitive` reported no vulnerable packages.

## Fonts

Subsets of Noto fonts under the SIL Open Font License, in `src/RawCollections/Fonts` with `OFL.txt` and the source hashes in `SOURCES.txt`. The licence text is not yet part of the published files; decide how to ship it before a release.

## Optional runtime

LibreOffice is needed only for `doc`, `xls` and `ppt`.
