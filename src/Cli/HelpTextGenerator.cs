using System.Diagnostics;
using Zipper.ArchiveTests;

namespace Zipper.Cli;

internal static class HelpTextGenerator
{
    public static void Show()
    {
        var exeName = Process.GetCurrentProcess().ProcessName;
        // CLI help text is display-only output, not deterministic Load File content.
#pragma warning disable MA0136
        var help = $"""
            Error: Missing required arguments.
            Usage: {exeName} --type <pdf|jpg|tiff|eml|docx|xlsx> --count <number> --output-path <directory> [options]
                   {exeName} (--types <type:weight,...> | --input-csv <path> | --directory-template <path>) --output-path <directory> [options]

            Required Arguments:
              --type <string>          File type: pdf, jpg, tiff, eml, docx, xlsx
              --count <number>         Number of files to generate
              --output-path <path>     Output directory path

            Optional Arguments:
              --explain-request        Print effective generation settings and their origins without generating files
              --types <list>           File Type Mix alternative to --type (e.g., "pdf:50,eml:30,tiff:20")
              --folders <number>       Number of folders (1-100, default: 1)
              --encoding <string>      Encoding: {EncodingHelper.SupportedNames} (default: UTF-8, OPT: ANSI when omitted)
              --distribution <string>  Distribution: proportional, gaussian, exponential
              --with-metadata          Include metadata columns in load file
              --with-collection-metadata Include collection metadata columns in load file
              --with-text              Generate extracted text files
              --attachment-rate <n>    EML attachment percentage (0-100, default: 0)
              --target-zip-size <size> Target ZIP size (e.g., 500MB, 10GB)
              --include-load-file      Include load file in ZIP archive
              --compression <method>   ZIP compression method: store, deflate, bzip2 (default: deflate; deflate64 not yet supported)

            Source-Driven Generation Options:
              --input-csv <path>       Drive records from a Source CSV (FilePath and FileType columns required;
                                       ControlNumber, BatesNumber (requires --bates-prefix), and extra
                                       Source Metadata columns optional)
              --directory-template <path>
                                       Mirror a directory structure; File Types inferred from extensions
                                       (source bytes are never copied; placeholder content is generated)

            Load File Options:
              --load-file-format <fmt> Load file format: dat, opt, csv, edrm-xml, xml, concordance (default: dat)
              --load-file-formats <f>  Multiple formats comma-separated (e.g., dat,opt,csv)
              --dat-delimiters <type>  DAT delimiter style: standard, csv (default: standard)
              --delimiter-column <c>   Custom column delimiter (char or ASCII code)
              --delimiter-quote <c>    Custom quote delimiter (char or ASCII code)
              --delimiter-newline <c>  Custom newline replacement (char or ASCII code)
              --eol <CRLF|LF|CR>      Line Ending for Loadfile-Only or Production Set (default: CRLF)
              --hash-mode <mode>       Cryptographic hash mode: actual, simulated, none (default: none)
              --hash-algorithms <list> Hash algorithms: md5, sha1, sha256 (default: md5 when hashes are enabled)

            Loadfile-Only Options:
              --loadfile-only          Skip ZIP/native generation, stream directly to load file
              --loadfile-format <f>    Load file schema: dat, opt, csv, edrm-xml, xml, concordance (default: dat)
              --col-delim <value>      Column delimiter (ascii:<N> or char:<c>)
              --quote-delim <value>    Quote delimiter (ascii:<N>, char:<c>, or none)
              --newline-delim <value>  In-cell newline replacement (ascii:<N> or char:<c>)
              --multi-delim <value>    Multi-value delimiter (ascii:<N> or char:<c>)
              --nested-delim <value>   Nested-value delimiter (ascii:<N> or char:<c>)

            Chaos Engine Options:
              --chaos-mode             Enable Chaos Engine processing
              --chaos-amount <value>   Target count: percentage (1%) or exact (500)
              --chaos-types <list>     DAT: mixed-delimiters,quotes,columns,eol,encoding,path-pointer,field-length,date-format,null-byte,trailing-empties
                                       OPT: opt-boundary,opt-columns,opt-pagecount,opt-path,opt-batesnumber,opt-encoding
                                       CSV: csv-quote-escape,csv-embedded-newline,csv-bom
                                       Concordance: concordance-delimiter,concordance-quote-escape
                                       EDRM-XML: xml-unclosed-tag,xml-bad-entity,xml-encoding-lie
                                       EML (--type eml): mime-boundary,encoded-word,header-fold,rf822-depth
                                       TIFF (--type tiff): tiff-dimension-lie,tiff-truncated-ifd,tiff-tag-count-lie,tiff-strip-offset
                                       DAT record anomalies are opt-in; full-chaos enables all types for the selected format
                                       OPT opt-encoding is opt-in; full-chaos enables it
              --chaos-scenario <name>  Predefined scenario; conflicts with --chaos-types; adversarial-values emits valid DAT values
              --chaos-cluster <mode>   Cluster anomalies: uniform (default), tail:<1-100>, custodian:<n> (Production DAT Custodian or Standard Folder Number), or volume:<n> (--production-set)
              --chaos-list             List available chaos scenarios and exit

            Production Set Options:
              --production-set         Generate structured production with DATA/IMAGES/NATIVES/TEXT
              --production-id <string> Configurable production ID (requires --production-set; non-empty; supports lists, defaults to auto-incrementing/timestamp), max 250 UTF-8 bytes per generated element, single safe path segment per element
              --rolling-count <number> Generate multiple rolling production sets (requires --production-set; default: 1)
              --rolling-bates-mode <continuous|restart> Bates numbering mode across rolling sets (requires --production-set; default: continuous)
              --source-path-mode <bates|preserve|originals> Source Path Mode for Source-Driven Production Sets (default: bates)
              --production-zip         Wrap production set output in a ZIP archive
              --volume-size <number>   Max files per volume subfolder (default: 5000)
              --redacted-production    Generate redacted image/text placeholders
              --real-redaction         Remove per-document secret tokens from redacted text/images (requires --redacted-production)
              --plant-redaction-leaks  Plant three known redaction leak kinds with an external answer-key sidecar (requires --real-redaction)
              --withheld-native-policy <keep-native|omit-native-path|replace-with-placeholder> Native path policy for redacted productions (default: keep-native)
              --supplemental-production Enable supplemental production set generation mode
              --prior-manifest <paths>  Comma-separated list of paths to prior production manifest files
              --supplemental-gap-policy <reject|allow> Gap policy for supplemental mode: reject or allow (default: reject)

            Production Manifest Comparison Options:
              --compare-production-manifests <paths> Compare two or more production manifests (bypasses file generation)
              --comparison-mode <replacement|supplemental|reproduction> Comparison ruleset mode (required with --compare-production-manifests)
              --comparison-output <path> Output path for the comparison JSON report (required with --compare-production-manifests)

            Bates Numbering:
              --bates-prefix <string>  Bates Number prefix, max 200 UTF-8 bytes per list element (e.g., CLIENT001)
              --bates-start <number>   Bates start number (default: 1)
              --bates-digits <number>  Bates digit count (default: 8)
              --bates-page-suffix      Page-level Bates numbers (<prefix><number>_NNN) for every document, including one-page

            TIFF Options:
              --tiff-pages <min-max>   TIFF page range (e.g., 1-20, default: 1-1)
              --tiff-realism <mode>    Enable realistic TIFF emission (standard, group4, uncompressed, none)
              --with-tiff-realism      Enable standard realistic TIFF emission with Bates endorsement band (Group 4 unless --tiff-compression uncompressed)
              --realistic-tiff         Alias for --with-tiff-realism
              --tiff-compression <cmp> Compression scheme for realistic TIFFs (group4, uncompressed; requires realism)
              --tiff-byte-order <ii|mm> Byte order for realistic TIFFs: ii (little-endian, default) or mm (big-endian); requires realism

            Column Profile Options:
              --column-profile <name>  Built-in profile: minimal, standard, litigation, full
                                       Or path to custom JSON profile file (within working directory)
              --seed <number>          Random seed for reproducible output
              --answer-key             Write an Answer Key sidecar (requires --seed; Standard eml/pdf only)
              --round-trip-identity    Stamp per-document identity (requires --answer-key --seed --production-set)
              --duplicate-rate <n>     Percentage of extra duplicate copies (0-100, default: 0)
              --time-zone-spread       Express Email Date headers with a fixed table of UTC offsets (compatible with --answer-key)
              --date-format <fmt>      Override date format (e.g., yyyy-MM-dd)
              --empty-percentage <n>   Override empty value percentage (0-100)
              --custodian-count <n>    Override custodian count (max: 1000)
              --with-families          Generate parent-child document relationships
              --with-threading         Add RFC 5322 Message-ID, In-Reply-To, and References headers plus thread metadata Columns
              --with-email-threading   Alias for --with-threading
              --thread-realism <mode>  Email threading realism: default or forks (requires --with-threading)
              --mime-realism <level>   Enable MIME realism emission modes (standard, full, or comma-separated tokens)
              --email-mime-realism <level> Alias for --mime-realism
              --with-mime-realism      Enable standard MIME realism

            Bisection Options:
              --bisect-cmd <cmd>       Shrink a failing run via ddmin (passes candidate dir via ZIPPER_BISECT_PATH)
              --bisect-timeout <sec>   Per-probe timeout in seconds (default: 30)
              --bisect-max-steps <n>   Maximum ddmin probe steps (default: 64)
              --record-indexes <list>  Emit the original 1-based record indexes (comma-separated) without renumbering Bates Numbers

            ESI Protocol & Audit Options:
              --esi-protocol <id>        Apply regulatory ESI protocol profile (sec-2026, doj-atr) with --production-set
              --esi-protocol-file <path> Load custom declarative ESI protocol JSON file
              --audit-production <dir>   Audit an external Production Set directory (including sec-2026 field contract compliance) and emit Validation Report v2 JSON (optional --oracle-report <path>)
              --check-export <dir>       Compare a platform export with the generation (requires Round-Trip Identity; optional --oracle-report <path>)
              --score-answer-key <path>  Score --results <path> against an Answer Key JSON sidecar (optional --search-term, --redaction-key + --export-dir, --output) and emit Oracle Report JSON

            Conformance Options:
              --conformance-suite <s>  Publish smoke, metamorphic, paradox, containers, rsmf, cloud, or genai fixtures to a new --output-path.
                                       Optional: --conformance-cases <comma-separated Case Keys> and --seed <integer>.

            Archive Test Options:
              --archive-test-suite <s>  Generate Archive Test Fixture pairs for one suite:
                                       {string.Join(", ", ArchiveTestCatalog.SupportedSuites)}
              --archive-test-cases <k>  Comma-separated Case Keys from the selected suite
                                       (default: all members of the suite)
              --seed <number>           Fixture Seed (non-negative integer, default: 42)
              --output-path <path>      New output directory for the fixture pairs (required)
                                       Only these flags may be combined with --archive-test-suite.

            Overlay Sequence Options:
              --overlay-sequence        Publish a first Concordance DAT Load File plus Relativity
                                       Append, Overlay, and Append/Overlay corrections with
                                       expected-end-states.json (requires --seed and a new --output-path).
                                       Closed flag set: only --overlay-sequence, --seed, --output-path.

            Raw Collection Options (native-file intake ZIP, see docs/raw-collections/guide.md):
              --raw-matter <id>         Plan one matter: corporate-discovery, criminal-prosecution or drug-discovery
              --explain-request         Print the Raw Collection plan without writing files
              --languages <spec>        Primary language quotas, e.g. de:25%,ja:10
              --default-language <tag>  Language of the remainder (default: en)
              --mixed-language-rate <n> Percentage of mixed-language files (0-100)
              --timezone <zone>         Reporting calendar: IANA name, UTC or +HH:mm (default: UTC)
              --timezones <spec>        Custodian display zones: zone:quota,... or auto
              --start-date <date>       First day (YYYY-MM-DD, with --end-date)
              --end-date <date>         Last day, inclusive
              --custodian-gap <rule>    OWNER[/mail|chat|documents]:FROM..TO, random=N% or block=N%
              --expected-gap-report <f> Report file outside --output-path

            Shape Capture Options:
              --capture-shape <path>    Write a Shape File from a failing delivery (DAT/CSV/OPT/directory).
                                       Captures columns, encodings, delimiters, lengths, counts, error classes.
                                       Never writes source values. Prints a Shape Review reminder.
              --shape-output <path>     Shape File path (default: <stem>.shape.json in the working directory)
              --regenerate-from-shape <path>
                                       Write a synthetic delivery from a reviewed Shape File (requires --seed
                                       and --output-path). Cells are a pure function of Seed and record number.
              --shape-reviewed          Attest that Shape Review finished before regeneration.

            Utility Options:
              --benchmark              Run performance benchmark suite and exit
              {PerformanceBenchmarkRunner.ZipWorkloadUsage}
                                       Generate a deterministic benchmark ZIP and exit
              --version                Print the version string and exit
            """;
#pragma warning restore MA0136
        Console.Error.WriteLine(help.ReplaceLineEndings(Console.Error.NewLine));
    }
}
