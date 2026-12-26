# Zipper Stress Test Suite

## ⚠️ IMPORTANT WARNING

**These stress tests are for MANUAL INVOCATION ONLY.**

- ❌ NOT part of CI/CD pipelines
- ❌ NOT part of pre-commit hooks
- ❌ NOT automated in any way
- ✅ MUST be run manually by developers
- ✅ REQUIRE explicit confirmation before execution

These tests consume significant system resources and are designed to push the application to its limits.

## 🎯 Purpose

The stress test suite is designed to test failure modes and edge cases that are not covered in regular E2E tests or performance regression tests. Each stress test focuses on specific aspects of the application's performance and stability under extreme conditions.

### Relationship to Performance Testing

The Zipper project includes multiple layers of performance testing:

- **Performance Regression Guard** (`../perf/measure.sh` + `.github/workflows/perf-guard.yml`): Automated RSS and wall-time measurement on PRs touching `src/**`; median of 5 runs compared against `baselines.json`
- **In-Process Benchmarks** (`src/PerformanceBenchmarkRunner.cs`): Custom benchmark runner for REQ-104/REQ-105 scalability validation (no external benchmark framework)
- **Stress Tests** (this suite): Manual testing of system limits under extreme conditions

Stress tests complement the automated performance testing by:
- Testing beyond normal operational limits (multi-million files, multi-gigabyte archives)
- Validating system behavior under resource exhaustion scenarios
- Identifying edge cases that don't appear in typical performance tests
- Providing real-world validation of architectural improvements

## 🔧 Available Stress Tests

### 1. 10GB Maximum File Count Challenge
**Script:** `stress-10gb-filecount.sh`

**Focus:** Tests absolute limits of file count handling and Zip64 functionality

**Configuration:**
- Target Size: ~10GB compressed archive
- File Count: 5 million PDF files
- Distribution: Exponential across 100 folders
- Features: Metadata + Text extraction enabled

**Unique Aspect:** Tests the relationship between maximum file count vs archive size

**Requirements:**
- Disk Space: ~12GB+ (20% overhead)
- Runtime: 5-10 minutes
- Memory: Up to 2GB
- CPU: High usage

### 2. 30GB Attachment-Heavy EML Focus
**Script:** `stress-30gb-attachments.sh`

**Focus:** Tests attachment handling, nested file processing, and archive size limits

**Configuration:**
- Target Size: ~30GB compressed archive
- Primary: 1 million EML files with 80% attachment rate
- Attachments: Internal placeholder PDF/JPG/TIFF content padded via `--target-zip-size` to reach the target archive size
- Distribution: Proportional across 100 folders
- Features: Metadata + Text extraction for all files and attachments

**Unique Aspect:** Tests attachment-heavy generation with nested content processing

**Requirements:**
- Disk Space: ~36GB+ (20% overhead)
- Runtime: 15-30 minutes
- Memory: Up to 6GB+
- CPU: Extremely high usage

### 3. Large Load File Performance
**Script:** `stress-large-loadfile.sh`

**Focus:** Tests large data handling scenarios focused on load file performance

**Configuration:**
- File Count: 10,000 files
- Target Load File Size: ~500MB
- Features: Maximum metadata (all columns enabled)
- Variations: External vs embedded load files, multiple encodings

**Unique Aspect:** Focuses specifically on load file generation bottlenecks

**Requirements:**
- Disk Space: ~2GB
- Runtime: 5-10 minutes
- Memory: Under 1GB
- CPU: Moderate usage

### 4. 100M Record Load File Contract
**Script:** `stress-100m-loadfile.sh`

**Focus:** Verifies 100 million DAT rows in Loadfile-Only mode. It generates no Native Files or Archive. The [REQ_E-009 capacity target](../../docs/cicd.md#native-file-capacity) remains unverified.

**Configuration:**
- Record Count: 100 million (override with `STRESS_FILE_COUNT` for smoke runs)
- Mode: Loadfile-Only, DAT format, fixed seed (`STRESS_SEED`, default 42)

**Unique Aspect:** Exercises the 100-million count path, which streams records lazily (bounded memory). Validates record cardinality (line count), boundary IDs (`DOC00000001` … `DOC100000000` — the D8 width overflow), and the header row. Reports elapsed time, throughput, and peak RSS (when GNU time is installed). Exit code 1 means runner/environment exhaustion; exit code 2 means a product contract violation.

**Requirements:**
- Disk Space: ~34GB+ (100M records ≈ 29GB DAT + overhead)
- Runtime: 15-45 minutes (~10-20 seconds per 1M records for smoke runs)
- Memory: Under 1GB (streaming; measured ~250MB peak RSS)
- CPU: Moderate (single-threaded compose/serialize/write)

**CI cadence:** not scheduled in CI (runner disk/time limits) — manual-only like the rest of this suite; recommended run once per release cycle or after changes to the load file pipeline. `STRESS_ASSUME_YES=1` skips the confirmation prompt for unattended local runs.

## 🚀 Running Stress Tests

### Prerequisites

1.  **System Requirements:**
    *   Linux/macOS (bash shell required)
    *   Sufficient disk space (check individual test requirements)
    *   Adequate memory (check individual test requirements)
    *   Multi-core CPU recommended

2.  **Software Requirements:**
    *   .NET 11.0 SDK (version pinned in `global.json`) and .NET 10.0 runtime
    *   Required utilities: `df`, `stat`, `unzip`, `file`, `grep`, `wc`, `find` (and optionally `bc` for floating-point calculations, with shell/awk fallback)
        *   **Ubuntu/Debian:** `sudo apt-get install unzip` (optional: `bc`)
        *   **macOS:** `brew install unzip` (optional: `bc`)

3.  **Application Build:**
    ```bash
    dotnet build -c Release
    ```

### Pre-run Validations

All stress tests include comprehensive pre-run validations:

- ✅ **Utility Check:** Verifies all required command-line utilities are installed
- ✅ **Disk Space Check:** Verifies sufficient available space (+20% overhead)
- ✅ **System Resources Check:** Validates memory and CPU capacity
- ✅ **Test Details Display:** Shows exact configuration and runtime estimates
- ✅ **Explicit Confirmation:** Requires manual confirmation before execution

### Execution Steps

1.  **Navigate to stress test directory:**
    ```bash
    cd tests/stress
    ```

2.  **Run the main test runner:**
    Specify the scenario to run, or pass `all` to run all tests sequentially. An exact or unique selector is required to prevent accidental execution of heavy workloads:

    ```bash
    # Run a specific test by selector
    ./run-stress-tests.sh 100m
    ./run-stress-tests.sh 10gb
    ./run-stress-tests.sh attachments
    ./run-stress-tests.sh large-loadfile

    # Run all stress tests sequentially
    ./run-stress-tests.sh all
    ```

3.  **Alternatively, run an individual test script:**
    ```bash
    ./stress-10gb-filecount.sh
    ```

4.  **Confirm execution when prompted:**
    *   Each test will display resource requirements
    *   Read the warnings carefully
    *   Press Enter to continue or Ctrl+C to cancel

## 📊 Test Results and Output

### Output Structure

All stress tests write their output to isolated run-scoped directories within `tests/stress/results/` (`<test_name>_<timestamp>_<pid>/`):

```
tests/stress/
└── results/
    └── stress_large_loadfile_20261007_062500_1234/
        ├── stress_large_loadfile_external_ansi.dat
        ├── stress_large_loadfile_external_utf16.dat
        └── stress_large_loadfile_external_utf8.dat
```

This isolates each invocation from prior runs, preventing stale file contamination while preserving historical outputs for inspection.

### Validation Performed

All stress tests include comprehensive post-execution validation:

- ✅ **File Count Verification:** Confirms exact number of files generated
- ✅ **Archive Size Validation:** Checks if target size achieved (±10% tolerance)
- ✅ **Load File Structure:** Validates line count and header columns
- ✅ **Encoding Verification:** Confirms correct text encoding
- ✅ **Content Integrity:** Validates file content and structure
- ✅ **Feature Verification:** Confirms all requested features are present

### Performance Metrics

Each test reports:
- **Generation Time:** Total time taken for file generation
- **Throughput:** Files per second generation rate
- **Memory Usage:** Peak memory consumption during execution
- **Disk Usage:** Final archive and load file sizes
- **Feature Performance:** Individual feature performance metrics

## 🧹 Cleanup

### Automatic Cleanup

Stress tests do **not** automatically clean up generated files to allow for manual inspection and analysis.

### Manual Cleanup

When you're finished with test results, clean up the `results` directory:

```bash
# Remove all stress test outputs
rm -rf results/

# Check current disk usage
du -sh results/
```

## 🐛 Troubleshooting

### Common Issues

1.  **Disk Space Insufficient:**
    ```
    Error: Insufficient disk space. Need X GB, have Y GB
    ```
    **Solution:** Free up disk space or run on a machine with more storage

2.  **Memory Issues:**
    ```
    System.OutOfMemoryException
    ```
    **Solution:** Run on a machine with more RAM or reduce test parameters

3.  **Permission Denied:**
    ```
    Error: Permission denied
    ```
    **Solution:** Ensure write permissions to the output directory

4.  **Missing Dependencies:**
    ```
    command not found: bc
    ```
    **Solution:** Install required utilities:
    ```bash
    # Ubuntu/Debian
    sudo apt-get install bc unzip

    # macOS
    brew install bc
    ```

### Getting Help

If you encounter issues with stress tests:

1.  Check system requirements for the specific test
2.  Ensure all dependencies are installed
3.  Verify sufficient disk space and memory
4.  Check that the application builds successfully
5.  Review test output for specific error messages

## 📝 Development Notes

### Adding New Stress Tests

When adding new stress tests:

1.  Follow the established naming convention: `stress-<description>.sh`
2.  Include comprehensive pre-run validations
3.  Add detailed warnings and resource requirements
4.  Implement thorough post-execution validation
5.  Provide clear performance metrics and summaries
6.  Update this README with new test details

### Test Design Principles

- **Manual Only:** Never automate stress tests
- **Resource Validation:** Always check system resources first
- **Clear Warnings:** Provide explicit warnings about resource usage
- **Comprehensive Validation:** Validate all aspects of generated output
- **Performance Metrics:** Report detailed performance information
- **Cleanup Guidance:** Provide clear cleanup instructions

## 🔗 Related Documentation

- [Main Test Suite](../README.md)
- [Regular E2E Tests](../run-tests.sh)
- [Application README](../../README.md)
- [Requirements](../../Requirements.md)

---

**Remember:** Stress tests are powerful tools for finding edge cases and performance bottlenecks, but they require careful manual execution and monitoring. Always run them on appropriate hardware with sufficient resources.
