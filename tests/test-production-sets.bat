@echo off

REM Resolve the Zipper binary once. Sets %ZIPPER_CMD%.
call "%~dp0_zipper-cli.bat"
setlocal enabledelayedexpansion

:: --- Test Configuration ---

set TEST_OUTPUT_DIR=.\results\production-sets
set PROJECT=src\Zipper.csproj

:: --- Test Setup ---

echo [ INFO ] Running Production Sets E2E Test

:: Clean up previous test results
if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"
mkdir "%TEST_OUTPUT_DIR%"

:: --- Test Case 1: Basic Production Set ---

echo [ INFO ] Test Case 1: Basic production set generation

%ZIPPER_CMD% ^
  --production-set ^
  --count 10 ^
  --output-path "%TEST_OUTPUT_DIR%\test1" ^
  --bates-prefix "PROD" ^
  --volume-size 3

if errorlevel 1 (
  echo [ ERROR ] Test 1 failed during execution
  exit /b 1
)

:: Find production dir
for /d %%d in ("%TEST_OUTPUT_DIR%\test1\PRODUCTION_*") do set PROD_DIR=%%d
if not defined PROD_DIR (
  echo [ ERROR ] Test 1: No production directory found.
  exit /b 1
)

:: Verify structure
if not exist "%PROD_DIR%\DATA\" ( echo [ ERROR ] Missing DATA dir & exit /b 1 )
if not exist "%PROD_DIR%\NATIVES\" ( echo [ ERROR ] Missing NATIVES dir & exit /b 1 )
if not exist "%PROD_DIR%\IMAGES\" ( echo [ ERROR ] Missing IMAGES dir & exit /b 1 )
if not exist "%PROD_DIR%\TEXT\" ( echo [ ERROR ] Missing TEXT dir & exit /b 1 )

:: Verify load files exist
if not exist "%PROD_DIR%\DATA\loadfile.dat" ( echo [ ERROR ] Missing DAT load file & exit /b 1 )
if not exist "%PROD_DIR%\DATA\loadfile.opt" ( echo [ ERROR ] Missing OPT load file & exit /b 1 )
if not exist "%PROD_DIR%\_manifest.json" ( echo [ ERROR ] Missing manifest JSON & exit /b 1 )
if not exist "%PROD_DIR%\_validation_report.json" ( echo [ ERROR ] Missing validation report & exit /b 1 )

:: Verify volumes (10 docs / 3 = 4 volumes)
if not exist "%PROD_DIR%\NATIVES\VOL001\" ( echo [ ERROR ] Missing VOL001 & exit /b 1 )
if not exist "%PROD_DIR%\NATIVES\VOL004\" ( echo [ ERROR ] Missing VOL004 & exit /b 1 )

:: Verify DAT contents
findstr /C:"PROD00000001" "%PROD_DIR%\DATA\loadfile.dat" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1: Bates start not found in DAT
  exit /b 1
)

:: Production Metadata limits
set "MAX_BATES_PREFIX_BYTES=200"
set "MAX_PRODUCTION_ID_BYTES=250"

:: Verify manifest metadata block (Azure-safe contract, REQ-225)
powershell -NoProfile -Command ^
  "$report = Get-Content (Join-Path '%PROD_DIR%' '_validation_report.json') -Raw | ConvertFrom-Json;" ^
  "if ($report.status -ne 'passed' -or $report.errorCount -ne 0) { throw 'Production Set validation report did not pass' }" ^
  "if ($report.checks.'production.dat-opt' -ne 'checked') { throw 'Production Set DAT/OPT check did not run' }" ^
  "if ($report.aggregateCounts.datParents.expected -ne 10 -or $report.aggregateCounts.datParents.observed -ne 10) { throw 'Production Set DAT parent counts differ from the request' }" ^
  "$metadata = (Get-Content (Join-Path '%PROD_DIR%' '_manifest.json') -Raw | ConvertFrom-Json).metadata;" ^
  "if (-not $metadata) { throw 'manifest metadata block missing' }" ^
  "foreach ($key in @('production_id','bates_number_start','bates_number_end','volume_count'))" ^
  "{ if (-not $metadata.PSObject.Properties[$key]) { throw \"manifest metadata missing key: $key\" } }" ^
  "$total = 0;" ^
  "foreach ($pair in $metadata.PSObject.Properties)" ^
  "{" ^
  "  if ($pair.Value -isnot [string]) { throw \"metadata value for '$($pair.Name)' must be a string\" }" ^
  "  $total += [Text.Encoding]::UTF8.GetByteCount($pair.Name) + [Text.Encoding]::UTF8.GetByteCount($pair.Value);" ^
  "  foreach ($c in $pair.Name.ToCharArray())" ^
  "  {" ^
  "    if ([int]$c -gt 127) { throw \"metadata key '$($pair.Name)' contains a non-ASCII character\" }" ^
  "  }" ^
  "  foreach ($c in $pair.Value.ToCharArray())" ^
  "  {" ^
  "    if (([int]$c -ne 9) -and (([int]$c -lt 32) -or ([int]$c -gt 126))) { throw \"metadata value for '$($pair.Name)' contains a character outside tab or 0x20-0x7E\" }" ^
  "  }" ^
  "}" ^
  "if ($total -gt 8192) { throw \"metadata block exceeds 8,192 bytes: $total\" }"
if errorlevel 1 (
  echo [ ERROR ] Test 1: manifest metadata block validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 1: Basic production set passed

:: --- Test Case 1a: --bates-prefix maximum length ---

echo [ INFO ] Test Case 1a: --bates-prefix over %MAX_BATES_PREFIX_BYTES% UTF-8 bytes is rejected

set "LONG_BATES_PREFIX="
set /a MAX_BATES_PREFIX_BYTES_PLUS_ONE=MAX_BATES_PREFIX_BYTES + 1
for /l %%i in (1,1,%MAX_BATES_PREFIX_BYTES_PLUS_ONE%) do set "LONG_BATES_PREFIX=!LONG_BATES_PREFIX!X"

%ZIPPER_CMD% ^
  --production-set ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1a" ^
  --bates-prefix "!LONG_BATES_PREFIX!" 2>"%TEST_OUTPUT_DIR%\test1a.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1a: --bates-prefix over %MAX_BATES_PREFIX_BYTES% UTF-8 bytes succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --bates-prefix must not exceed %MAX_BATES_PREFIX_BYTES% UTF-8 bytes" "%TEST_OUTPUT_DIR%\test1a.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1a: rejection message does not contain the %MAX_BATES_PREFIX_BYTES%-UTF-8-byte limit
  exit /b 1
)

echo [ SUCCESS ] Test Case 1a: --bates-prefix over %MAX_BATES_PREFIX_BYTES% UTF-8 bytes rejected

:: --- Test Case 1b: --production-id maximum length ---

echo [ INFO ] Test Case 1b: --production-id over %MAX_PRODUCTION_ID_BYTES% UTF-8 bytes is rejected

set "LONG_PRODUCTION_ID="
set /a MAX_PRODUCTION_ID_BYTES_PLUS_ONE=MAX_PRODUCTION_ID_BYTES + 1
for /l %%i in (1,1,%MAX_PRODUCTION_ID_BYTES_PLUS_ONE%) do set "LONG_PRODUCTION_ID=!LONG_PRODUCTION_ID!X"

%ZIPPER_CMD% ^
  --production-set ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1b" ^
  --bates-prefix PROD ^
  --production-id "!LONG_PRODUCTION_ID!" 2>"%TEST_OUTPUT_DIR%\test1b.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1b: --production-id over %MAX_PRODUCTION_ID_BYTES% UTF-8 bytes succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --production-id must not exceed %MAX_PRODUCTION_ID_BYTES% UTF-8 bytes" "%TEST_OUTPUT_DIR%\test1b.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1b: rejection message does not contain the %MAX_PRODUCTION_ID_BYTES%-UTF-8-byte limit
  exit /b 1
)

echo [ SUCCESS ] Test Case 1b: --production-id over %MAX_PRODUCTION_ID_BYTES% UTF-8 bytes rejected

:: --- Test Case 1c: --production-id must be a single safe path segment ---

echo [ INFO ] Test Case 1c: --production-id rejects path separators, dot segments, and empty values

:: Each value is a Production ID that must be rejected before any output is written.
for %%I in ("../escape" "nested/id" "..\escape" "id with:colon" "id/../.." "." ".." ".. " "PROD " "PROD." "CON" "nul" "COM1" "AUX" "CON.txt") do (
  set "UNSAFE_PRODUCTION_ID=%%~I"
  del /q "%TEST_OUTPUT_DIR%\test1c" 2>nul
  rd /s /q "%TEST_OUTPUT_DIR%\test1c" 2>nul

  %ZIPPER_CMD% ^
    --production-set ^
    --count 1 ^
    --output-path "%TEST_OUTPUT_DIR%\test1c" ^
    --bates-prefix PROD ^
    --production-id "!UNSAFE_PRODUCTION_ID!" 2>"%TEST_OUTPUT_DIR%\test1c.err"

  if not errorlevel 1 (
    echo [ ERROR ] Test 1c: --production-id "!UNSAFE_PRODUCTION_ID!" succeeded but should have failed.
    exit /b 1
  )

  findstr /C:"Error: --production-id must be a Safe Path Segment" "%TEST_OUTPUT_DIR%\test1c.err" >nul
  if errorlevel 1 (
    echo [ ERROR ] Test 1c: --production-id "!UNSAFE_PRODUCTION_ID!" did not report the Safe Path Segment error.
    type "%TEST_OUTPUT_DIR%\test1c.err"
    exit /b 1
  )

  if exist "%TEST_OUTPUT_DIR%\test1c" (
    echo [ ERROR ] Test 1c: --production-id "!UNSAFE_PRODUCTION_ID!" created output under --output-path despite failing validation.
    exit /b 1
  )
)

%ZIPPER_CMD% ^
  --production-set ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1c-empty" ^
  --bates-prefix PROD ^
  --production-id "" 2>"%TEST_OUTPUT_DIR%\test1c-empty.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1c: --production-id with an empty value succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --production-id cannot be empty" "%TEST_OUTPUT_DIR%\test1c-empty.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1c: empty --production-id did not report the empty-value error.
  type "%TEST_OUTPUT_DIR%\test1c-empty.err"
  exit /b 1
)

%ZIPPER_CMD% ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1c-noset" ^
  --bates-prefix PROD ^
  --type pdf ^
  --production-id PROD_001 2>"%TEST_OUTPUT_DIR%\test1c-noset.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1c: --production-id without --production-set succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --production-id requires --production-set" "%TEST_OUTPUT_DIR%\test1c-noset.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1c: --production-id without --production-set did not report the requires error.
  type "%TEST_OUTPUT_DIR%\test1c-noset.err"
  exit /b 1
)

echo [ SUCCESS ] Test Case 1c: --production-id rejects unsafe path segments, dot segments, and empty values

:: --- Test Case 1d: Rolling flags require --production-set ---

echo [ INFO ] Test Case 1d: Rolling flags require --production-set

%ZIPPER_CMD% ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1d-rolling-count" ^
  --type pdf ^
  --rolling-count 2 2>"%TEST_OUTPUT_DIR%\test1d-rolling-count.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1d: --rolling-count without --production-set succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --rolling-count requires --production-set" "%TEST_OUTPUT_DIR%\test1d-rolling-count.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1d: --rolling-count without --production-set did not report the requires error.
  type "%TEST_OUTPUT_DIR%\test1d-rolling-count.err"
  exit /b 1
)

%ZIPPER_CMD% ^
  --count 1 ^
  --output-path "%TEST_OUTPUT_DIR%\test1d-rolling-mode" ^
  --type pdf ^
  --rolling-bates-mode restart 2>"%TEST_OUTPUT_DIR%\test1d-rolling-mode.err"

if not errorlevel 1 (
  echo [ ERROR ] Test 1d: --rolling-bates-mode without --production-set succeeded but should have failed.
  exit /b 1
)

findstr /C:"Error: --rolling-bates-mode requires --production-set" "%TEST_OUTPUT_DIR%\test1d-rolling-mode.err" >nul
if errorlevel 1 (
  echo [ ERROR ] Test 1d: --rolling-bates-mode without --production-set did not report the requires error.
  type "%TEST_OUTPUT_DIR%\test1d-rolling-mode.err"
  exit /b 1
)

echo [ SUCCESS ] Test Case 1d: Rolling flags require --production-set

:: --- Test Case 2: Production ZIP ---

echo [ INFO ] Test Case 2: Production set with --production-zip

%ZIPPER_CMD% ^
  --production-set ^
  --production-zip ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test2" ^
  --bates-prefix "ZIP"

if errorlevel 1 (
  echo [ ERROR ] Test 2 failed during execution
  exit /b 1
)

:: Verify output
dir /b /s "%TEST_OUTPUT_DIR%\test2\*.zip" >nul 2>&1
if errorlevel 1 (
  echo [ ERROR ] Test 2: No ZIP archive generated.
  exit /b 1
)

powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; try { $z = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path '%TEST_OUTPUT_DIR%\test2\*.zip').Path); foreach ($e in $z.Entries) { $s = $e.Open(); $nullStream = [System.IO.Stream]::Null; $s.CopyTo($nullStream); $s.Dispose(); } $z.Dispose(); exit 0 } catch { exit 1 }"
if errorlevel 1 ( echo [ ERROR ] Test 2: ZIP integrity check failed & exit /b 1 )

:: Make sure manifest exists and matches
set PROD_DIR2=
for /d %%d in ("%TEST_OUTPUT_DIR%\test2\PRODUCTION_*") do set PROD_DIR2=%%d
if not exist "%PROD_DIR2%\_manifest.json" ( echo [ ERROR ] Missing manifest JSON & exit /b 1 )

echo [ SUCCESS ] Test Case 2: Production ZIP passed

:: --- Test Case 3: Production Set Line Ending and manifest counts ---

echo [ INFO ] Test Case 3: Production set LF line endings and Attachment counts

%ZIPPER_CMD% ^
  --production-set ^
  --type eml ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test3" ^
  --bates-prefix "FAM" ^
  --attachment-rate 100 ^
  --with-families ^
  --seed 42 ^
  --eol LF

if errorlevel 1 (
  echo [ ERROR ] Test 3 failed during execution
  exit /b 1
)

set PROD_DIR3=
for /d %%d in ("%TEST_OUTPUT_DIR%\test3\PRODUCTION_*") do set PROD_DIR3=%%d
if not defined PROD_DIR3 (
  echo [ ERROR ] Test 3: No production directory found.
  exit /b 1
)

powershell -NoProfile -Command ^
  "$root = '%PROD_DIR3%';" ^
  "foreach ($rel in @('DATA/loadfile.dat','DATA/loadfile.opt')) { $bytes = [IO.File]::ReadAllBytes((Join-Path $root $rel)); if ($bytes -contains 13) { throw \"$rel contains CR bytes despite --eol LF\" } }" ^
  "foreach ($rel in @('DATA/loadfile_properties.json','DATA/loadfile.opt_properties.json')) { $doc = Get-Content (Join-Path $root $rel) -Raw | ConvertFrom-Json; if ($doc.properties.lineEnding -ne 'LF') { throw \"$rel did not report LF line ending\" } }" ^
  "$manifest = Get-Content (Join-Path $root '_manifest.json') -Raw | ConvertFrom-Json;" ^
  "$actual = (Get-ChildItem -Path (Join-Path $root 'NATIVES') -File -Recurse).Count;" ^
  "if ($manifest.nativeFileCount -ne $actual) { throw \"nativeFileCount mismatch\" }" ^
  "if ($manifest.parentNativeFileCount -ne 5) { throw \"parentNativeFileCount should be 5\" }" ^
  "if ($manifest.attachmentNativeFileCount -le 0) { throw \"attachmentNativeFileCount should be positive\" }" ^
  "if ($manifest.nativeFileCount -ne ($manifest.parentNativeFileCount + $manifest.attachmentNativeFileCount)) { throw \"manifest Native File counts do not add up\" }"
if errorlevel 1 (
  echo [ ERROR ] Test 3 validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 3: Production Set LF line endings and Attachment counts passed

:: --- Test Case 4: Rolling Production Sets - Continuous Mode ---

echo [ INFO ] Test Case 4: Rolling production sets continuous mode

%ZIPPER_CMD% ^
  --production-set ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test4" ^
  --bates-prefix "CONT" ^
  --bates-start 10 ^
  --production-id "CONT_001" ^
  --rolling-count 3 ^
  --rolling-bates-mode continuous

if errorlevel 1 (
  echo [ ERROR ] Test 4 failed during execution
  exit /b 1
)

if not exist "%TEST_OUTPUT_DIR%\test4\CONT_001\" ( echo [ ERROR ] Missing CONT_001 folder & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test4\CONT_002\" ( echo [ ERROR ] Missing CONT_002 folder & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test4\CONT_003\" ( echo [ ERROR ] Missing CONT_003 folder & exit /b 1 )

powershell -NoProfile -Command ^
  "$root = '%TEST_OUTPUT_DIR%\test4';" ^
  "$m1 = Get-Content (Join-Path $root 'CONT_001\_manifest.json') -Raw | ConvertFrom-Json;" ^
  "$m2 = Get-Content (Join-Path $root 'CONT_002\_manifest.json') -Raw | ConvertFrom-Json;" ^
  "$m3 = Get-Content (Join-Path $root 'CONT_003\_manifest.json') -Raw | ConvertFrom-Json;" ^
  "if ($m1.productionId -ne 'CONT_001') { throw 'm1 prod ID invalid' }" ^
  "if ($m2.productionId -ne 'CONT_002') { throw 'm2 prod ID invalid' }" ^
  "if ($m3.productionId -ne 'CONT_003') { throw 'm3 prod ID invalid' }" ^
  "if ($m1.rollingSequenceNumber -ne 1) { throw 'm1 rolling seq invalid' }" ^
  "if ($m2.rollingSequenceNumber -ne 2) { throw 'm2 rolling seq invalid' }" ^
  "if ($m3.rollingSequenceNumber -ne 3) { throw 'm3 rolling seq invalid' }" ^
  "if ($m1.batesNumberStart -ne 'CONT00000010') { throw 'm1 start invalid' }" ^
  "if ($m1.batesNumberEnd -ne 'CONT00000014') { throw 'm1 end invalid' }" ^
  "if ($m2.batesNumberStart -ne 'CONT00000015') { throw 'm2 start invalid' }" ^
  "if ($m2.batesNumberEnd -ne 'CONT00000019') { throw 'm2 end invalid' }" ^
  "if ($m3.batesNumberStart -ne 'CONT00000020') { throw 'm3 start invalid' }" ^
  "if ($m3.batesNumberEnd -ne 'CONT00000024') { throw 'm3 end invalid' }" ^
  "if ($m1.batesRangeMode -ne 'continuous') { throw 'm1 mode invalid' }" ^
  "$sets = @(('CONT_001', 10), ('CONT_002', 15), ('CONT_003', 20));" ^
  "foreach ($s in $sets) {" ^
  "  $f = $s[0]; $start = $s[1];" ^
  "  $dat = Get-Content (Join-Path $root (Join-Path $f 'DATA\loadfile.dat'));" ^
  "  $opt = Get-Content (Join-Path $root (Join-Path $f 'DATA\loadfile.opt'));" ^
  "  if ($dat.Count -ne 6) { throw ('DAT count invalid in ' + $f) };" ^
  "  if ($opt.Count -ne 5) { throw ('OPT count invalid in ' + $f) };" ^
  "  $headers = $dat[0] -split [char]0x14 | ForEach-Object { $_.Trim([char]0xFE) };" ^
  "  $docIdIdx = [array]::IndexOf($headers, 'DOCID');" ^
  "  $batesIdx = [array]::IndexOf($headers, 'BATES_NUMBER');" ^
  "  $nativeIdx = [array]::IndexOf($headers, 'NATIVE_PATH');" ^
  "  for ($i = 0; $i -lt 5; $i++) {" ^
  "    $expBates = 'CONT' + ($start + $i).ToString('D8');" ^
  "    $fields = $dat[$i + 1] -split [char]0x14 | ForEach-Object { $_.Trim([char]0xFE) };" ^
  "    if ($fields[$docIdIdx] -ne $expBates) { throw ('DOCID mismatch in ' + $f) };" ^
  "    if ($fields[$batesIdx] -ne $expBates) { throw ('BATES mismatch in ' + $f) };" ^
  "    $optRow = $opt[$i] -split ',';" ^
  "    if ($optRow[0] -ne $expBates) { throw ('OPT Bates mismatch in ' + $f) };" ^
  "    $nativeRel = $fields[$nativeIdx].Replace('\', [IO.Path]::DirectorySeparatorChar);" ^
  "    $nativePath = Join-Path (Join-Path $root $f) $nativeRel;" ^
  "    if (-not (Test-Path $nativePath)) { throw ('Missing native file in ' + $f) };" ^
  "  }" ^
  "}"
if errorlevel 1 (
  echo [ ERROR ] Test 4 validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 4: Rolling production sets continuous mode passed


:: --- Test Case 5: Rolling Production Sets - Restart Mode ---

echo [ INFO ] Test Case 5: Rolling production sets restart mode

%ZIPPER_CMD% ^
  --production-set ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test5" ^
  --bates-prefix "REST" ^
  --bates-start 100 ^
  --production-id "REST_A" ^
  --rolling-count 2 ^
  --rolling-bates-mode restart

if errorlevel 1 (
  echo [ ERROR ] Test 5 failed during execution
  exit /b 1
)

if not exist "%TEST_OUTPUT_DIR%\test5\REST_A\" ( echo [ ERROR ] Missing REST_A folder & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test5\REST_A_2\" ( echo [ ERROR ] Missing REST_A_2 folder & exit /b 1 )

powershell -NoProfile -Command ^
  "$root = '%TEST_OUTPUT_DIR%\test5';" ^
  "$m1 = Get-Content (Join-Path $root 'REST_A\_manifest.json') -Raw | ConvertFrom-Json;" ^
  "$m2 = Get-Content (Join-Path $root 'REST_A_2\_manifest.json') -Raw | ConvertFrom-Json;" ^
  "if ($m1.batesNumberStart -ne 'REST00000100' -or $m1.batesNumberEnd -ne 'REST00000104') { throw 'm1 range invalid' }" ^
  "if ($m2.batesNumberStart -ne 'REST00000100' -or $m2.batesNumberEnd -ne 'REST00000104') { throw 'm2 range invalid' }" ^
  "if ($m1.batesRangeMode -ne 'restart') { throw 'm1 mode invalid' }"
if errorlevel 1 (
  echo [ ERROR ] Test 5 validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 5: Rolling production sets restart mode passed


:: --- Test Case 6: Rolling Production Sets - Zip Packaging ---

echo [ INFO ] Test Case 6: Rolling production sets with zip packaging

%ZIPPER_CMD% ^
  --production-set ^
  --production-zip ^
  --count 3 ^
  --output-path "%TEST_OUTPUT_DIR%\test6" ^
  --bates-prefix "ROLLZIP" ^
  --production-id "ROLLZIP_01" ^
  --rolling-count 2

if errorlevel 1 (
  echo [ ERROR ] Test 6 failed during execution
  exit /b 1
)

if not exist "%TEST_OUTPUT_DIR%\test6\ROLLZIP_01.zip" ( echo [ ERROR ] Missing ROLLZIP_01.zip & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test6\ROLLZIP_02.zip" ( echo [ ERROR ] Missing ROLLZIP_02.zip & exit /b 1 )

powershell -NoProfile -Command "Add-Type -AssemblyName System.IO.Compression.FileSystem; try { foreach ($f in @('%TEST_OUTPUT_DIR%\test6\ROLLZIP_01.zip', '%TEST_OUTPUT_DIR%\test6\ROLLZIP_02.zip')) { $z = [System.IO.Compression.ZipFile]::OpenRead($f); foreach ($e in $z.Entries) { $s = $e.Open(); $nullStream = [System.IO.Stream]::Null; $s.CopyTo($nullStream); $s.Dispose(); } $z.Dispose(); } exit 0 } catch { exit 1 }"
if errorlevel 1 ( echo [ ERROR ] Test 6: ZIP integrity check failed & exit /b 1 )

echo [ SUCCESS ] Test Case 6: Rolling production sets zip packaging passed


:: --- Test Case 7: Successful supplemental Production Set after a prior manifest ---

echo [ INFO ] Test Case 7: Successful supplemental Production Set after a prior manifest

:: 1. Generate prior
%ZIPPER_CMD% ^
  --production-set ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test7_prior" ^
  --bates-prefix "SUPP" ^
  --bates-start 1

if errorlevel 1 (
  echo [ ERROR ] Test 7 prior generation failed
  exit /b 1
)

set PRIOR_DIR=
for /d %%d in ("%TEST_OUTPUT_DIR%\test7_prior\PRODUCTION_*") do set PRIOR_DIR=%%d
if not defined PRIOR_DIR (
  echo [ ERROR ] Test 7: Prior production directory not found.
  exit /b 1
)
set PRIOR_MANIFEST=%PRIOR_DIR%\_manifest.json

:: 2. Generate supplemental
%ZIPPER_CMD% ^
  --production-set ^
  --supplemental-production ^
  --prior-manifest "%PRIOR_MANIFEST%" ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test7_supp" ^
  --bates-prefix "SUPP" ^
  --bates-start 6

if errorlevel 1 (
  echo [ ERROR ] Test 7 supplemental generation failed
  exit /b 1
)

set SUPP_DIR=
for /d %%d in ("%TEST_OUTPUT_DIR%\test7_supp\PRODUCTION_*") do set SUPP_DIR=%%d
if not defined SUPP_DIR (
  echo [ ERROR ] Test 7: Supplemental production directory not found.
  exit /b 1
)
set SUPP_MANIFEST=%SUPP_DIR%\_manifest.json

powershell -NoProfile -Command ^
  "$supp = Get-Content '%SUPP_MANIFEST%' -Raw | ConvertFrom-Json;" ^
  "if (-not $supp.priorManifests) { throw 'priorManifests missing' };" ^
  "if ($supp.priorManifests -notcontains '%PRIOR_MANIFEST%') { throw 'prior path not found in priorManifests' };" ^
  "if (-not $supp.supplementalValidation) { throw 'supplementalValidation missing' };" ^
  "if ($supp.supplementalValidation.expectedNextBates -ne 'SUPP00000006') { throw 'expectedNextBates should be SUPP00000006' };" ^
  "if ($supp.supplementalValidation.actualStartingBates -ne 'SUPP00000006') { throw 'actualStartingBates should be SUPP00000006' };"
if errorlevel 1 (
  echo [ ERROR ] Test 7 validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 7: Successful supplemental Production Set passed


:: --- Test Case 8: Failing duplicate supplemental Bates range ---

echo [ INFO ] Test Case 8: Failing duplicate supplemental Bates range

%ZIPPER_CMD% ^
  --production-set ^
  --supplemental-production ^
  --prior-manifest "%PRIOR_MANIFEST%" ^
  --count 5 ^
  --output-path "%TEST_OUTPUT_DIR%\test8_supp" ^
  --bates-prefix "SUPP" ^
  --bates-start 4 >nul 2>&1

if not errorlevel 1 (
  echo [ ERROR ] Test 8: Supplemental generation succeeded but should have failed due to duplicate Bates numbers.
  exit /b 1
)

echo [ SUCCESS ] Test Case 8: Failing duplicate supplemental Bates range passed


:: --- Test Case 9: Production Manifest Comparison happy path ---

echo [ INFO ] Test Case 9: Production Manifest Comparison (replacement mode)

set COMP_REPORT=%TEST_OUTPUT_DIR%\test9_report.json
if exist "%COMP_REPORT%" del /q "%COMP_REPORT%"

:: Compare the prior manifest (test7_prior) against the supplemental manifest (test7_supp).
:: Both were generated above under the SUPP Bates prefix with disjoint Bates ranges
:: (prior SUPP00000001-005, supplemental SUPP00000006-010) and disjoint DOCIDs (DOCID
:: equals the Bates number in Production Sets). In replacement mode, all 5 new records
:: are Added and all 5 prior records are Removed (replacement mode computes removals
:: unlike supplemental mode).
%ZIPPER_CMD% ^
  --compare-production-manifests "%PRIOR_MANIFEST%,%SUPP_MANIFEST%" ^
  --comparison-mode replacement ^
  --comparison-output "%COMP_REPORT%"

if errorlevel 1 (
  echo [ ERROR ] Test 9: Comparison failed during execution
  exit /b 1
)

if not exist "%COMP_REPORT%" (
  echo [ ERROR ] Test 9: Comparison report was not written to %COMP_REPORT%
  exit /b 1
)

powershell -NoProfile -Command ^
  "$report = Get-Content '%COMP_REPORT%' -Raw | ConvertFrom-Json;" ^
  "if ($report.comparisonMode -ne 'replacement') { throw \"comparisonMode was $($report.comparisonMode), expected replacement\" };" ^
  "$s = $report.summary;" ^
  "if ($s.totalPriorRecords -ne 5) { throw \"totalPriorRecords was $($s.totalPriorRecords), expected 5\" };" ^
  "if ($s.totalNewRecords -ne 5) { throw \"totalNewRecords was $($s.totalNewRecords), expected 5\" };" ^
  "if ($s.addedCount -ne 5) { throw \"addedCount was $($s.addedCount), expected 5\" };" ^
  "if ($s.removedCount -ne 5) { throw \"removedCount was $($s.removedCount), expected 5 (replacement mode computes removals)\" };" ^
  "if ($s.unchangedCount -ne 0) { throw \"unchangedCount was $($s.unchangedCount), expected 0\" };"
if errorlevel 1 (
  echo [ ERROR ] Test 9 validation failed
  exit /b 1
)

echo [ SUCCESS ] Test Case 9: Production Manifest Comparison passed


:: --- Test Case 10: Production Manifest Comparison invalid mode fails early ---

echo [ INFO ] Test Case 10: Production Manifest Comparison invalid mode fails before output

set BAD_REPORT=%TEST_OUTPUT_DIR%\test10_report.json
if exist "%BAD_REPORT%" del /q "%BAD_REPORT%"

%ZIPPER_CMD% ^
  --compare-production-manifests "%PRIOR_MANIFEST%,%SUPP_MANIFEST%" ^
  --comparison-mode swap ^
  --comparison-output "%BAD_REPORT%" >nul 2>&1

if not errorlevel 1 (
  echo [ ERROR ] Test 10: Comparison with invalid --comparison-mode succeeded but should have failed.
  exit /b 1
)

if exist "%BAD_REPORT%" (
  echo [ ERROR ] Test 10: Report was written despite invalid --comparison-mode; should fail before output.
  exit /b 1
)

echo [ SUCCESS ] Test Case 10: Production Manifest Comparison invalid mode fails early passed


:: --- Test Case 10b: REQ-179 — comparison ignores generation/Production args ---

echo [ INFO ] Test Case 10b: Comparison short-circuits generation/Production argument validation

set REQ179_REPORT=%TEST_OUTPUT_DIR%\test10b_report.json
if exist "%REQ179_REPORT%" del /q "%REQ179_REPORT%"

:: Invalid generation/Production values must not be evaluated in comparison mode.
%ZIPPER_CMD% ^
  --count not-a-number ^
  --rolling-count not-a-number ^
  --supplemental-gap-policy bogus-policy ^
  --compare-production-manifests "%PRIOR_MANIFEST%,%SUPP_MANIFEST%" ^
  --comparison-mode supplemental ^
  --comparison-output "%REQ179_REPORT%"

if errorlevel 1 (
  echo [ ERROR ] Test 10b: Comparison with ignored invalid generation args failed
  exit /b 1
)

if not exist "%REQ179_REPORT%" (
  echo [ ERROR ] Test 10b: Comparison report was not written to %REQ179_REPORT%
  exit /b 1
)

echo [ SUCCESS ] Test Case 10b (ignored invalid generation args): passed

set REQ179_ORDER_REPORT=%TEST_OUTPUT_DIR%\test10b_order_report.json
if exist "%REQ179_ORDER_REPORT%" del /q "%REQ179_ORDER_REPORT%"

%ZIPPER_CMD% ^
  --compare-production-manifests "%PRIOR_MANIFEST%,%SUPP_MANIFEST%" ^
  --count not-a-number ^
  --type pdf ^
  --output-path "%TEST_OUTPUT_DIR%\test10b_never_generated" ^
  --comparison-mode replacement ^
  --comparison-output "%REQ179_ORDER_REPORT%"

if errorlevel 1 (
  echo [ ERROR ] Test 10b: Order-independent comparison failed
  exit /b 1
)

if not exist "%REQ179_ORDER_REPORT%" (
  echo [ ERROR ] Test 10b: Order-independent comparison report was not written
  exit /b 1
)

if exist "%TEST_OUTPUT_DIR%\test10b_never_generated" (
  echo [ ERROR ] Test 10b: Comparison must not generate output
  exit /b 1
)

echo [ SUCCESS ] Test Case 10b (flag order independence): passed

set REQ179_BAD_MODE_REPORT=%TEST_OUTPUT_DIR%\test10b_bad_mode.json
if exist "%REQ179_BAD_MODE_REPORT%" del /q "%REQ179_BAD_MODE_REPORT%"

%ZIPPER_CMD% ^
  --count not-a-number ^
  --compare-production-manifests "%PRIOR_MANIFEST%,%SUPP_MANIFEST%" ^
  --comparison-mode swap ^
  --comparison-output "%REQ179_BAD_MODE_REPORT%" >nul 2>&1

if not errorlevel 1 (
  echo [ ERROR ] Test 10b: Invalid comparison mode must still fail when generation args are ignored.
  exit /b 1
)

if exist "%REQ179_BAD_MODE_REPORT%" (
  echo [ ERROR ] Test 10b: Report was written despite invalid --comparison-mode.
  exit /b 1
)

echo [ SUCCESS ] Test Case 10b (comparison validation stays strict): passed


:: --- Test Case 11: Source-driven production set with source path modes ---

echo [ INFO ] Test Case 11: Source-driven production set with source path modes

> "%TEST_OUTPUT_DIR%\source-prod.csv" echo FilePath,FileType
>> "%TEST_OUTPUT_DIR%\source-prod.csv" echo clients/acme/scan.pdf,pdf
>> "%TEST_OUTPUT_DIR%\source-prod.csv" echo root.docx,docx
>> "%TEST_OUTPUT_DIR%\source-prod.csv" echo clients/beta/mail.eml,eml

:: 11a: default bates mode keeps standard volume-rooted layout
%ZIPPER_CMD% ^
  --production-set ^
  --input-csv "%TEST_OUTPUT_DIR%\source-prod.csv" ^
  --production-id "SPRODA" ^
  --output-path "%TEST_OUTPUT_DIR%\test11a" ^
  --bates-prefix "SPROD" ^
  --volume-size 10
if errorlevel 1 ( echo [ ERROR ] Test 11a: generation failed & exit /b 1 )

if not exist "%TEST_OUTPUT_DIR%\test11a\SPRODA\NATIVES\VOL001\SPROD00000001.pdf" ( echo [ ERROR ] Test 11a: bates-named native missing & exit /b 1 )
if exist "%TEST_OUTPUT_DIR%\test11a\SPRODA\ORIGINALS\" ( echo [ ERROR ] Test 11a: ORIGINALS dir present in bates mode & exit /b 1 )
findstr /C:"NATIVES\VOL001\SPROD00000001.pdf" "%TEST_OUTPUT_DIR%\test11a\SPRODA\DATA\loadfile.dat" >nul
if errorlevel 1 ( echo [ ERROR ] Test 11a: native path missing from DAT & exit /b 1 )

:: 11b: preserve mode keeps source subdirectories under the volume
%ZIPPER_CMD% ^
  --production-set ^
  --input-csv "%TEST_OUTPUT_DIR%\source-prod.csv" ^
  --source-path-mode preserve ^
  --production-id "SPRODB" ^
  --output-path "%TEST_OUTPUT_DIR%\test11b" ^
  --bates-prefix "SPROD" ^
  --volume-size 10
if errorlevel 1 ( echo [ ERROR ] Test 11b: generation failed & exit /b 1 )

if not exist "%TEST_OUTPUT_DIR%\test11b\SPRODB\NATIVES\VOL001\clients\acme\SPROD00000001.pdf" ( echo [ ERROR ] Test 11b: preserved-subdir native missing & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test11b\SPRODB\NATIVES\VOL001\SPROD00000002.docx" ( echo [ ERROR ] Test 11b: root-level native missing from volume root & exit /b 1 )

:: 11c: originals mode mirrors full source paths under ORIGINALS
%ZIPPER_CMD% ^
  --production-set ^
  --input-csv "%TEST_OUTPUT_DIR%\source-prod.csv" ^
  --source-path-mode originals ^
  --production-id "SPRODC" ^
  --output-path "%TEST_OUTPUT_DIR%\test11c" ^
  --bates-prefix "SPROD" ^
  --volume-size 10
if errorlevel 1 ( echo [ ERROR ] Test 11c: generation failed & exit /b 1 )

if not exist "%TEST_OUTPUT_DIR%\test11c\SPRODC\ORIGINALS\clients\acme\scan.pdf" ( echo [ ERROR ] Test 11c: originals native missing & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test11c\SPRODC\ORIGINALS\root.docx" ( echo [ ERROR ] Test 11c: root-level originals native missing & exit /b 1 )
if not exist "%TEST_OUTPUT_DIR%\test11c\SPRODC\TEXT\VOL001\SPROD00000001.txt" ( echo [ ERROR ] Test 11c: volume-rooted text file missing & exit /b 1 )
findstr /C:"\"originals\": \"ORIGINALS\"" "%TEST_OUTPUT_DIR%\test11c\SPRODC\_manifest.json" >nul
if errorlevel 1 ( echo [ ERROR ] Test 11c: manifest missing originals directory entry & exit /b 1 )
findstr /C:"ORIGINALS\clients\acme\scan.pdf" "%TEST_OUTPUT_DIR%\test11c\SPRODC\DATA\loadfile.dat" >nul
if errorlevel 1 ( echo [ ERROR ] Test 11c: originals path missing from DAT & exit /b 1 )

:: 11d: source BatesNumber overrides are rejected with --production-set
> "%TEST_OUTPUT_DIR%\bates-prod.csv" echo FilePath,FileType,BatesNumber
>> "%TEST_OUTPUT_DIR%\bates-prod.csv" echo a.pdf,pdf,ABC_00000001

%ZIPPER_CMD% ^
  --production-set ^
  --input-csv "%TEST_OUTPUT_DIR%\bates-prod.csv" ^
  --output-path "%TEST_OUTPUT_DIR%\test11d" ^
  --bates-prefix "ABC" 2>"%TEST_OUTPUT_DIR%\test11d.err"
if not errorlevel 1 ( echo [ ERROR ] Test 11d: BatesNumber override with --production-set succeeded but should have failed. & exit /b 1 )
findstr /C:"BatesNumber" "%TEST_OUTPUT_DIR%\test11d.err" >nul
if errorlevel 1 ( echo [ ERROR ] Test 11d: rejection message does not name the BatesNumber column & exit /b 1 )

echo [ SUCCESS ] Test Case 11: Source-driven production set with source path modes passed

:: --- Test Case 12: Active subprocess cancellation ---

echo [ INFO ] Test Case 12: Active subprocess cancellation in Production Set mode
set "CANCEL_OUT=%TEST_OUTPUT_DIR%\cancel_prod"
if not exist "%CANCEL_OUT%" mkdir "%CANCEL_OUT%"
echo sentinel data> "%CANCEL_OUT%\sentinel.txt"

set "CANCEL_WORKER_SCRIPT=%~dp0_generation-cancellation.ps1"
set "CANCEL_WORKER_PID_FILE=%TEST_OUTPUT_DIR%\cancel_prod_worker.pid"
set "CANCEL_PID_FILE=%TEST_OUTPUT_DIR%\cancel_prod.pid"
set "CANCEL_DONE_FILE=%TEST_OUTPUT_DIR%\cancel_prod.done"
set "CANCEL_RESULT_FILE=%TEST_OUTPUT_DIR%\cancel_prod.result"
set "CANCEL_ERROR_FILE=%TEST_OUTPUT_DIR%\cancel_prod.err"
set "CANCEL_WORKDIR=%CD%"
set "CANCEL_STAGING_TIMEOUT_SECONDS=15"
set "CANCEL_POLL_INTERVAL_MS=20"
set "CANCEL_CLEANUP_TIMEOUT_SECONDS=10"
set "CANCEL_EVIDENCE_PATH=%CANCEL_OUT%"
set "CANCEL_EVIDENCE_FILTER=*.pdf"

if exist "%ZIPPER_CMD%" (
    set "CANCEL_EXE=%ZIPPER_CMD%"
    set CANCEL_ARGS=--production-set --count 500 --output-path "%CANCEL_OUT%" --bates-prefix "PROD" --volume-size 100
) else (
    for /f "tokens=1,* delims= " %%E in ("%ZIPPER_CMD%") do (
        set "CANCEL_EXE=%%E"
        set CANCEL_ARGS=%%F
    )
    set CANCEL_ARGS=!CANCEL_ARGS! --production-set --count 500 --output-path "%CANCEL_OUT%" --bates-prefix "PROD" --volume-size 100
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%CANCEL_WORKER_SCRIPT%"
if errorlevel 1 (
    echo [ ERROR ] Test 12: PowerShell cancellation worker failed
    if exist "%CANCEL_ERROR_FILE%" type "%CANCEL_ERROR_FILE%"
    exit /b 1
)

if not exist "%CANCEL_RESULT_FILE%" (
    echo [ ERROR ] Test 12: Cancellation result file missing
    exit /b 1
)

set "CANCEL_RES="
set /p CANCEL_RES=<"%CANCEL_RESULT_FILE%"
for /f "tokens=1,2 delims=," %%A in ("!CANCEL_RES!") do (
    set "CANCEL_SIGNAL_SENT=%%A"
    set "CANCEL_EXIT_CODE=%%B"
)

if "!CANCEL_SIGNAL_SENT!" NEQ "1" (
    echo [ ERROR ] Test 12: Signal was not sent before exit
    exit /b 1
)

if "!CANCEL_EXIT_CODE!" NEQ "130" (
    echo [ ERROR ] Test 12: Expected exit code 130, got !CANCEL_EXIT_CODE!
    exit /b 1
)

for /d %%d in ("%CANCEL_OUT%\PRODUCTION_*") do (
    echo [ ERROR ] Test 12: Leftover production directory found after cancellation
    exit /b 1
)

if not exist "%CANCEL_OUT%\sentinel.txt" (
    echo [ ERROR ] Test 12: Sentinel file was deleted
    exit /b 1
)

echo [ SUCCESS ] Test Case 12: Active subprocess cancellation in Production Set mode passed

:: --- All Tests Passed ---

echo [ SUCCESS ] All Production Sets E2E tests passed!
