# ADR-0009: Conformance Catalog dispatch

The CLI routes Conformance Suite requests directly to a bounded fixture publisher before generation or other standalone actions. Only the suite, Case Keys, Seed and output directory belong to this workflow. It does not construct a Generation Request or add a generation mode.

Archive Test Fixtures bind one ZIP to one identity. Conformance Fixtures bind a directory of typed artifacts to one identity and record testable claims in a sibling Expectation File. The new contract leaves the Archive Test schema and its frozen vectors unchanged.

For each artifact, encode the relative path, type, decimal byte length and lowercase SHA-256 as a tab-separated UTF-8 line ending in LF. Sort lines by ordinal path and hash the concatenation. Hash the Case Key, case revision, expectation revision, Seed and manifest digest as five UTF-8 lines, each ending in LF. Prefix the lowercase result with `cfc-`. No destination path, timestamp or OS line ending enters the identity. The offline verifier recomputes both hashes from the delivered bytes.
