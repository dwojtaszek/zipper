@echo off
setlocal enabledelayedexpansion

REM Basic E2E smoke suite — fast subset of tests for pre-push validation.
REM Builds the binary ONCE and reuses it, eliminating per-test dotnet-run overhead.
REM
REM Covers: PDF, EML, TIFF, Bates numbering, load-file-in-zip
REM Full suite: run-tests.bat (17 cases + 8 standalone suites)

REM --- Configuration ---

set TEST_OUTPUT_DIR=.\results\e2e-basic
set PROJECT=src\Zipper.csproj
set BUILD_DIR=src\bin\Release\net10.0

REM --- Build Once ---

call "%~dp0_zipper-cli.bat"
if errorlevel 1 exit /b 1
set "BINARY=!ZIPPER_CMD!"
echo [ INFO ] Using binary: %BINARY%

REM --- Setup ---

if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"
mkdir "%TEST_OUTPUT_DIR%"

%BINARY% --type eml --count 1 --output-path "%TEST_OUTPUT_DIR%\explain" --explain-request > "%TEST_OUTPUT_DIR%\explanation.txt"
if errorlevel 1 exit /b 1
findstr /L /C:"Metadata Columns: enabled (implied by EML)" "%TEST_OUTPUT_DIR%\explanation.txt" >nul || exit /b 1
if exist "%TEST_OUTPUT_DIR%\explain" exit /b 1

%BINARY% --conformance-suite smoke --output-path "%TEST_OUTPUT_DIR%\conformance"
if errorlevel 1 exit /b 1
if not exist "%TEST_OUTPUT_DIR%\conformance\cfc-*.json" exit /b 1
for %%S in (metamorphic paradox containers rsmf cloud genai) do (
    %BINARY% --conformance-suite %%S --output-path "%TEST_OUTPUT_DIR%\%%S"
    if errorlevel 1 exit /b 1
)

set TESTS_PASSED=0
set TESTS_TOTAL=9

REM ─────────────────────────────────────────────
REM Test 1: Basic PDF generation (core happy path)
REM ─────────────────────────────────────────────
echo [ INFO ] Test 1: Basic PDF generation
%BINARY% --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_basic"
if errorlevel 1 (
    echo [ ERROR ] Test 1 failed: PDF generation
    goto echo [ INFO ] Test 9: Raw Collection
%BINARY% --raw-matter corporate-discovery --count 4 --custodian-count 2 --types eml:1,xlsx:1 --attachment-rate 100 --seed 42 --output-path "%TEST_OUTPUT_DIR%\raw"
if errorlevel 1 goto :cleanup
set "raw_zip=%TEST_OUTPUT_DIR%\raw\raw_corporate-discovery_42.zip"
powershell -NoProfile -Command "Add-Type -Assembly System.IO.Compression.FileSystem; $zip = [System.IO.Compression.ZipFile]::OpenRead($env:raw_zip); try { $names = @($zip.Entries | ForEach-Object { $_.FullName }); if ($names.Count -ne 4 -or @($names -match '^[^/]+@[^/]+/.+\.(eml|xlsx)$').Count -ne 4) { exit 1 } } finally { $zip.Dispose() }"
if errorlevel 1 goto :cleanup
echo [ SUCCESS ] Test 9: Raw Collection
set /a TESTS_PASSED+=1

:cleanup
)

REM Verify zip and dat exist
set "zip_file="
set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_basic\*.zip") do set "zip_file=%%F"
for %%F in ("%TEST_OUTPUT_DIR%\pdf_basic\*.dat") do set "dat_file=%%F"
if not defined zip_file (
    echo [ ERROR ] Test 1: No .zip file found
    goto :cleanup
)
if not defined dat_file (
    echo [ ERROR ] Test 1: No .dat file found
    goto :cleanup
)

REM Verify line count
powershell -Command "(Get-Content -Path '%dat_file%').Count" > "%temp%\line_count.txt"
set /p line_count=<"%temp%\line_count.txt"
if "!line_count!" neq "11" (
    echo [ ERROR ] Test 1: Expected 11 lines, got !line_count!
    goto :cleanup
)

REM Verify header
powershell -Command "(Get-Content -Path '%dat_file%' -TotalCount 1)" > "%temp%\header.txt"
set /p header=<"%temp%\header.txt"
echo "%header%" | findstr /c:"Control Number" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 1: Header missing 'Control Number'
    goto :cleanup
)

REM Verify PDF count in zip
powershell -Command "Add-Type -Assembly System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::OpenRead('%zip_file%').Entries.Where({$_.Name -like '*.pdf'}).Count" > "%temp%\zip_count.txt"
set /p zip_count=<"%temp%\zip_count.txt"
if "!zip_count!" neq "10" (
    echo [ ERROR ] Test 1: Expected 10 PDFs in zip, got !zip_count!
    goto :cleanup
)

echo [ SUCCESS ] Test 1: Basic PDF — PASSED
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────
REM Test 2: EML with attachments
REM ─────────────────────────────────────────────
echo [ INFO ] Test 2: EML with attachments
%BINARY% --type eml --count 10 --output-path "%TEST_OUTPUT_DIR%\eml_attach" --attachment-rate 50
if errorlevel 1 (
    echo [ ERROR ] Test 2 failed: EML generation
    goto :cleanup
)

set "zip_file="
set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\eml_attach\*.zip") do set "zip_file=%%F"
for %%F in ("%TEST_OUTPUT_DIR%\eml_attach\*.dat") do set "dat_file=%%F"
if not defined zip_file (
    echo [ ERROR ] Test 2: No .zip file found
    goto :cleanup
)
if not defined dat_file (
    echo [ ERROR ] Test 2: No .dat file found
    goto :cleanup
)

REM Verify line count
powershell -Command "(Get-Content -Path '%dat_file%').Count" > "%temp%\line_count.txt"
set /p line_count=<"%temp%\line_count.txt"
if "!line_count!" neq "11" (
    echo [ ERROR ] Test 2: Expected 11 lines, got !line_count!
    goto :cleanup
)

REM Verify header
powershell -Command "(Get-Content -Path '%dat_file%' -TotalCount 1)" > "%temp%\header.txt"
set /p header=<"%temp%\header.txt"
echo "%header%" | findstr /c:"To" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 2: Header missing 'To'
    goto :cleanup
)

REM Verify EML count in zip
powershell -Command "Add-Type -Assembly System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::OpenRead('%zip_file%').Entries.Where({$_.Name -like '*.eml'}).Count" > "%temp%\zip_count.txt"
set /p zip_count=<"%temp%\zip_count.txt"
if "!zip_count!" neq "10" (
    echo [ ERROR ] Test 2: Expected 10 EMLs in zip, got !zip_count!
    goto :cleanup
)

echo [ SUCCESS ] Test 2: EML with attachments — PASSED
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────
REM Test 3: TIFF with folders
REM ─────────────────────────────────────────────
echo [ INFO ] Test 3: TIFF with folders
%BINARY% --type tiff --count 10 --output-path "%TEST_OUTPUT_DIR%\tiff_folders" --folders 3
if errorlevel 1 (
    echo [ ERROR ] Test 3 failed: TIFF generation
    goto :cleanup
)

set "zip_file="
set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\tiff_folders\*.zip") do set "zip_file=%%F"
for %%F in ("%TEST_OUTPUT_DIR%\tiff_folders\*.dat") do set "dat_file=%%F"
if not defined zip_file (
    echo [ ERROR ] Test 3: No .zip file found
    goto :cleanup
)
if not defined dat_file (
    echo [ ERROR ] Test 3: No .dat file found
    goto :cleanup
)

REM Verify line count
powershell -Command "(Get-Content -Path '%dat_file%').Count" > "%temp%\line_count.txt"
set /p line_count=<"%temp%\line_count.txt"
if "!line_count!" neq "11" (
    echo [ ERROR ] Test 3: Expected 11 lines, got !line_count!
    goto :cleanup
)

REM Verify header
powershell -Command "(Get-Content -Path '%dat_file%' -TotalCount 1)" > "%temp%\header.txt"
set /p header=<"%temp%\header.txt"
echo "%header%" | findstr /c:"Control Number" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 3: Header missing 'Control Number'
    goto :cleanup
)

powershell -Command "Add-Type -Assembly System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::OpenRead('%zip_file%').Entries.Where({$_.Name -like '*.tiff'}).Count" > "%temp%\zip_count.txt"
set /p zip_count=<"%temp%\zip_count.txt"
if "!zip_count!" neq "10" (
    echo [ ERROR ] Test 3: Expected 10 TIFFs in zip, got !zip_count!
    goto :cleanup
)

echo [ SUCCESS ] Test 3: TIFF with folders — PASSED
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────
REM Test 4: Load file included in zip
REM ─────────────────────────────────────────────
echo [ INFO ] Test 4: Include load file in zip
%BINARY% --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_include_load" --include-load-file
if errorlevel 1 (
    echo [ ERROR ] Test 4 failed: Include load file
    goto :cleanup
)

REM Verify NO separate .dat exists
set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_include_load\*.dat") do set "dat_file=%%F"
if defined dat_file (
    echo [ ERROR ] Test 4: Found separate .dat file — should be inside zip
    goto :cleanup
)

REM Verify .dat inside zip
set "zip_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_include_load\*.zip") do set "zip_file=%%F"
if not defined zip_file (
    echo [ ERROR ] Test 4: No .zip file found
    goto :cleanup
)
powershell -Command "Add-Type -Assembly System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::OpenRead('%zip_file%').Entries.Where({$_.Name -like '*.dat'}).Count" > "%temp%\zip_count.txt"
set /p zip_count=<"%temp%\zip_count.txt"
if "!zip_count!" neq "1" (
    echo [ ERROR ] Test 4: Expected 1 .dat in zip, got !zip_count!
    goto :cleanup
)

echo [ SUCCESS ] Test 4: Load file in zip — PASSED
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────
REM Test 5: Bates numbering
REM ─────────────────────────────────────────────
echo [ INFO ] Test 5: Bates numbering
%BINARY% --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_bates" --bates-prefix SMOKE --bates-start 1 --bates-digits 8
if errorlevel 1 (
    echo [ ERROR ] Test 5 failed: Bates numbering
    goto :cleanup
)

set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_bates\*.dat") do set "dat_file=%%F"
if not defined dat_file (
    echo [ ERROR ] Test 5: No .dat file found
    goto :cleanup
)

findstr /c:"SMOKE00000001" "%dat_file%" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 5: Bates number SMOKE00000001 not found
    goto :cleanup
)
findstr /c:"SMOKE00000010" "%dat_file%" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 5: Bates number SMOKE00000010 not found
    goto :cleanup
)

echo [ SUCCESS ] Test 5: Bates numbering — PASSED
set /a TESTS_PASSED+=1


REM ─────────────────────────────────────────────
REM Test 6: High-volume smoke test
REM ─────────────────────────────────────────────
echo [ INFO ] Test 6: High-volume smoke test
%BINARY% --type pdf --count 5000 --output-path "%TEST_OUTPUT_DIR%\pdf_high_volume"
if errorlevel 1 (
    echo [ ERROR ] Test 6 failed: High-volume smoke test
    goto :cleanup
)

set "zip_file="
set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_high_volume\*.zip") do set "zip_file=%%F"
for %%F in ("%TEST_OUTPUT_DIR%\pdf_high_volume\*.dat") do set "dat_file=%%F"
if not defined zip_file (
    echo [ ERROR ] Test 6: No .zip file found
    goto :cleanup
)
if not defined dat_file (
    echo [ ERROR ] Test 6: No .dat file found
    goto :cleanup
)

REM Verify line count
powershell -Command "(Get-Content -Path '%dat_file%').Count" > "%temp%\line_count.txt"
set /p line_count=<"%temp%\line_count.txt"
if "!line_count!" neq "5001" (
    echo [ ERROR ] Test 6: Expected 5001 lines, got !line_count!
    goto :cleanup
)

REM Verify header
powershell -Command "(Get-Content -Path '%dat_file%' -TotalCount 1)" > "%temp%\header.txt"
set /p header=<"%temp%\header.txt"
echo "%header%" | findstr /c:"Control Number" >nul
if errorlevel 1 (
    echo [ ERROR ] Test 6: Header missing 'Control Number'
    goto :cleanup
)

powershell -Command "Add-Type -Assembly System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::OpenRead('%zip_file%').Entries.Where({$_.Name -like '*.pdf'}).Count" > "%temp%\zip_count.txt"
set /p zip_count=<"%temp%\zip_count.txt"
if "!zip_count!" neq "5000" (
    echo [ ERROR ] Test 6: Expected 5000 PDFs in zip, got !zip_count!
    goto :cleanup
)

echo [ SUCCESS ] Test 6: High-volume smoke test — PASSED
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────

echo [ INFO ] Test 7: Exact-size ZIP workload
set "workload=%TEST_OUTPUT_DIR%\workload.zip"
%BINARY% --zip-workload "%workload%" 42 2:65537:binary:store 1:3:repeat:deflate 1:0:repeat:store
if errorlevel 1 goto :cleanup
powershell -NoProfile -Command "Add-Type -Assembly System.IO.Compression.FileSystem; $zip = [System.IO.Compression.ZipFile]::OpenRead($env:workload); try { if ((($zip.Entries | ForEach-Object { $_.Length }) -join ',') -ne '65537,65537,3,0') { exit 1 } } finally { $zip.Dispose() }"
if errorlevel 1 goto :cleanup
echo [ SUCCESS ] Test 7: Exact-size ZIP workload
set /a TESTS_PASSED+=1

REM ─────────────────────────────────────────────
REM Test 8: DAT hash columns (REQ-167 without a Column Profile)
REM ─────────────────────────────────────────────
echo [ INFO ] Test 8: DAT hash columns
%BINARY% --type pdf --count 3 --output-path "%TEST_OUTPUT_DIR%\pdf_hash" --hash-mode actual --hash-algorithms md5,sha1,sha256
if errorlevel 1 (
    echo [ ERROR ] Test 8 failed: DAT hash columns
    goto :cleanup
)

set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\pdf_hash\*.dat") do set "dat_file=%%F"
if not defined dat_file (
    echo [ ERROR ] Test 8: No .dat file found
    goto :cleanup
)

for %%C in (MD5HASH SHA1HASH SHA256HASH) do (
    findstr /c:"%%C" "%dat_file%" >nul
    if errorlevel 1 (
        echo [ ERROR ] Test 8: Hash header missing: %%C
        goto :cleanup
    )
)

echo [ SUCCESS ] Test 8: DAT hash columns — PASSED
set /a TESTS_PASSED+=1

:cleanup
echo [ INFO ] Cleaning up...
if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"

if %TESTS_PASSED% equ %TESTS_TOTAL% (
    echo [ SUCCESS ] All basic E2E smoke tests passed^! ^(%TESTS_PASSED%/%TESTS_TOTAL%^)
    exit /b 0
) else (
    echo [ ERROR ] E2E smoke tests failed: %TESTS_PASSED%/%TESTS_TOTAL% passed
    exit /b 1
)
