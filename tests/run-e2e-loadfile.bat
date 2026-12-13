@echo off
setlocal enabledelayedexpansion

REM E2E tests for --loadfile-only and Chaos Engine features.
REM Builds the binary ONCE and reuses it.
REM
REM Covers: DAT loadfile-only, OPT loadfile-only, custom delimiters, EOL,
REM         chaos mode, properties JSON, dependency validation.

REM --- Configuration ---

set TEST_OUTPUT_DIR=.\results\e2e-loadfile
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

set TESTS_PASSED=0
set TESTS_TOTAL=8

REM ================================================================
REM Test 1: Basic DAT loadfile-only generation
REM ================================================================
echo [ INFO ] START: DAT loadfile-only
%BINARY% --loadfile-only --count 100 --output-path "%TEST_OUTPUT_DIR%\dat_basic"
if errorlevel 1 (
    echo [ ERROR ] Test 1 failed: DAT loadfile-only execution
    goto :cleanup
)

set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_basic\*.dat") do set "dat_file=%%F"
if not defined dat_file (
    echo [ ERROR ] No .dat file found
    goto :cleanup
)

REM Verify line count
powershell -Command "(Get-Content -Path '%dat_file%').Count" > "%temp%\line_count.txt"
set /p line_count=<"%temp%\line_count.txt"
if "!line_count!" neq "101" (
    echo [ ERROR ] DAT line count: expected 101, got !line_count!
    goto :cleanup
)
echo [ INFO ] DAT line count OK (!line_count!)

REM Verify no ZIP was created
set "zip_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_basic\*.zip") do set "zip_file=%%F"
if defined zip_file (
    echo [ ERROR ] Expected no .zip file in loadfile-only mode
    goto :cleanup
)
echo [ INFO ] No ZIP file created (correct)

REM Verify properties JSON
set "props_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_basic\*_properties.json") do set "props_file=%%F"
if not defined props_file (
    echo [ ERROR ] No _properties.json file found
    goto :cleanup
)
findstr /c:"\"format\"" "%props_file%" >nul || ( echo [ ERROR ] Properties JSON missing format field & goto :cleanup )
findstr /c:"\"totalRecords\"" "%props_file%" >nul || ( echo [ ERROR ] Properties JSON missing totalRecords field & goto :cleanup )
findstr /c:"\"delimiters\"" "%props_file%" >nul || ( echo [ ERROR ] Properties JSON missing delimiters field & goto :cleanup )
echo [ INFO ] Properties JSON structure OK

echo [ SUCCESS ] Test 1: Basic DAT loadfile-only — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 2: OPT loadfile-only (Opticon 7-column format)
REM ================================================================
echo [ INFO ] START: OPT loadfile-only
%BINARY% --loadfile-only --loadfile-format opt --count 50 --output-path "%TEST_OUTPUT_DIR%\opt_basic"
if errorlevel 1 (
    echo [ ERROR ] Test 2 failed: OPT loadfile-only execution
    goto :cleanup
)

set "opt_file="
for %%F in ("%TEST_OUTPUT_DIR%\opt_basic\*.opt") do set "opt_file=%%F"
if not defined opt_file (
    echo [ ERROR ] No .opt file found
    goto :cleanup
)

REM Verify line count (documents expand to page level, so should be at least 50)
powershell -NoProfile -Command "if ((Get-Content -Path '%opt_file%').Count -lt 50) { exit 1 }"
if errorlevel 1 (
    echo [ ERROR ] OPT line count: expected at least 50
    goto :cleanup
)

REM Check first line prefix
powershell -NoProfile -Command "$first = (Get-Content -Path '%opt_file%' -TotalCount 1).TrimStart([char]0xFEFF); if (-not $first.StartsWith('IMG')) { exit 1 }"
if errorlevel 1 (
    echo [ ERROR ] OPT first line doesn't start with IMG prefix
    goto :cleanup
)

powershell -NoProfile -Command "$bad = Get-Content -Path '%opt_file%' | Where-Object { (($_.ToCharArray() | Where-Object { $_ -eq ',' }).Count) -ne 6 }; if ($bad) { exit 1 }"
if errorlevel 1 (
    echo [ ERROR ] OPT lines don't have 6 commas / 7 columns
    goto :cleanup
)

powershell -NoProfile -Command "$first = Get-Content -Path '%opt_file%' -TotalCount 1; if (($first -split ',')[3] -ne 'Y') { exit 1 }"
if errorlevel 1 (
    echo [ ERROR ] OPT first line missing Y for doc-break
    goto :cleanup
)

echo [ SUCCESS ] Test 2: OPT loadfile-only — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 3: Custom delimiters with strict prefix
REM ================================================================
echo [ INFO ] START: Custom delimiters
%BINARY% --loadfile-only --count 20 --output-path "%TEST_OUTPUT_DIR%\dat_custom_delim" --col-delim "char:|" --quote-delim "char:'" --eol LF
if errorlevel 1 (
    echo [ ERROR ] Test 3 failed: Custom delimiters execution
    goto :cleanup
)

set "dat_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_custom_delim\*.dat") do set "dat_file=%%F"
if not defined dat_file (
    echo [ ERROR ] No .dat file found
    goto :cleanup
)

findstr /L "|" "%dat_file%" >nul || ( echo [ ERROR ] Pipe delimiter not found & goto :cleanup )
echo [ INFO ] Pipe delimiter found OK

echo [ SUCCESS ] Test 3: Custom delimiters — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 4: Chaos mode generates anomalies
REM ================================================================
echo [ INFO ] START: Chaos mode
%BINARY% --loadfile-only --count 200 --output-path "%TEST_OUTPUT_DIR%\dat_chaos" --chaos-mode --chaos-amount "5%%" --seed 12345
if errorlevel 1 (
    echo [ ERROR ] Test 4 failed: Chaos mode execution
    goto :cleanup
)

set "props_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_chaos\*_properties.json") do set "props_file=%%F"
if not defined props_file (
    echo [ ERROR ] No _properties.json file found for chaos test
    goto :cleanup
)

findstr /c:"\"enabled\": true" "%props_file%" >nul || ( echo [ ERROR ] ChaosMode.Enabled not true & goto :cleanup )
findstr /c:"\"totalAnomalies\"" "%props_file%" >nul || ( echo [ ERROR ] ChaosMode.TotalAnomalies missing & goto :cleanup )
findstr /c:"\"injectedAnomalies\"" "%props_file%" >nul || ( echo [ ERROR ] Missing InjectedAnomalies array & goto :cleanup )
powershell -NoProfile -Command "$json = Get-Content -Raw -Path '%props_file%' | ConvertFrom-Json; if ($json.chaosMode.totalAnomalies -le 0 -or @($json.chaosMode.injectedAnomalies).Count -le 0) { exit 1 }"
if errorlevel 1 (
    echo [ ERROR ] Chaos Engine did not inject any anomalies
    goto :cleanup
)

REM Verify the Chaos Expectation Sidecar is emitted next to the Audit File (REQ-242)
set "sidecar_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_chaos\*_chaos_expectations.json") do set "sidecar_file=%%F"
if not defined sidecar_file ( echo [ ERROR ] No _chaos_expectations.json sidecar found for chaos test & goto :cleanup )
powershell -NoProfile -Command "$j = Get-Content -Raw -Path '%sidecar_file%' | ConvertFrom-Json; if ($j.schemaVersion -ne 1) { exit 1 }; if (@($j.anomalies).Count -le 0) { exit 1 }; if (@($j.anomalies | Where-Object { $_.outcomeClass -notin @('parse-fails','parse-succeeds-with-loss','silent-pass') }).Count -ne 0) { exit 1 }; if ($null -eq $j.invariants.expectedDataRecords) { exit 1 }"
if errorlevel 1 ( echo [ ERROR ] Chaos expectation sidecar assertion failed & goto :cleanup )

echo [ SUCCESS ] Test 4: Chaos mode — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 5: Chaos with specific types filter
REM ================================================================
echo [ INFO ] START: Chaos with type filter
%BINARY% --loadfile-only --count 100 --output-path "%TEST_OUTPUT_DIR%\dat_chaos_typed" --chaos-mode --chaos-amount "10" --chaos-types "quotes,columns" --seed 12345
if errorlevel 1 (
    echo [ ERROR ] Test 5 failed: Chaos typed execution
    goto :cleanup
)

set "props_file="
for %%F in ("%TEST_OUTPUT_DIR%\dat_chaos_typed\*_properties.json") do set "props_file=%%F"

if not defined props_file ( echo [ ERROR ] Properties file not found & goto :cleanup )
if not exist "%props_file%" ( echo [ ERROR ] Properties file missing: %props_file% & goto :cleanup )

REM Parse JSON and assert anomalies were actually injected
powershell -NoProfile -Command "$j = Get-Content '%props_file%' -Raw | ConvertFrom-Json; if ($j.chaosMode.totalAnomalies -le 0) { exit 1 }; if (-not $j.chaosMode.injectedAnomalies -or $j.chaosMode.injectedAnomalies.Count -eq 0) { exit 1 }; $types = @($j.chaosMode.injectedAnomalies | ForEach-Object { $_.errorType } | Sort-Object -Unique); if (-not ($types -contains 'quotes' -or $types -contains 'columns')) { exit 1 }; if ($types -contains 'encoding' -or $types -contains 'eol') { exit 1 }"
if errorlevel 1 ( echo [ ERROR ] Chaos type filter assertion failed & goto :cleanup )
echo [ INFO ] Chaos type filtering OK

echo [ SUCCESS ] Test 5: Chaos type filter — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 6: Rejection tests (dependency validation)
REM ================================================================
echo [ INFO ] START: Rejection tests

%BINARY% --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\accept_col_delim" --col-delim "char:|" 2>nul
if errorlevel 1 ( echo [ ERROR ] Should have accepted --col-delim in standard mode & goto :cleanup )

%BINARY% --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\reject_2" --chaos-mode 2>nul
if not errorlevel 1 ( echo [ ERROR ] Should have rejected --chaos-mode without --loadfile-only & goto :cleanup )

%BINARY% --loadfile-only --count 10 --output-path "%TEST_OUTPUT_DIR%\reject_3" --chaos-amount "5%%" 2>nul
if not errorlevel 1 ( echo [ ERROR ] Should have rejected --chaos-amount without --chaos-mode & goto :cleanup )

%BINARY% --loadfile-only --count 10 --output-path "%TEST_OUTPUT_DIR%\reject_4" --target-zip-size 100MB 2>nul
if not errorlevel 1 ( echo [ ERROR ] Should have rejected --loadfile-only with --target-zip-size & goto :cleanup )

%BINARY% --loadfile-only --count 10 --output-path "%TEST_OUTPUT_DIR%\reject_5" --col-delim "20" 2>nul
if not errorlevel 1 ( echo [ ERROR ] Should have rejected --col-delim without prefix & goto :cleanup )

%BINARY% --loadfile-only --loadfile-format csv --count 10 --output-path "%TEST_OUTPUT_DIR%\accept_6" --chaos-mode --chaos-types csv-quote-escape --chaos-amount "100%%" --seed 42
if errorlevel 1 ( echo [ ERROR ] CSV chaos mode should be supported & goto :cleanup )
set "props_file="
for %%F in ("%TEST_OUTPUT_DIR%\accept_6\*_properties.json") do set "props_file=%%F"
if not defined props_file ( echo [ ERROR ] No _properties.json file found for CSV chaos test & goto :cleanup )
powershell -NoProfile -Command "$j = Get-Content -Raw '%props_file%' | ConvertFrom-Json; $types = @($j.chaosMode.injectedAnomalies | ForEach-Object { $_.errorType } | Sort-Object -Unique); if ($j.chaosMode.totalAnomalies -le 0 -or $types.Count -ne 1 -or $types[0] -ne 'csv-quote-escape') { exit 1 }"
if errorlevel 1 ( echo [ ERROR ] CSV Chaos Engine did not record only the requested csv-quote-escape anomaly & goto :cleanup )

%BINARY% --loadfile-only --count 10 --output-path "%TEST_OUTPUT_DIR%\reject_7" --chaos-mode --chaos-amount "abc" 2>nul
if not errorlevel 1 ( echo [ ERROR ] Should have rejected invalid --chaos-amount abc & goto :cleanup )

echo [ SUCCESS ] Test 6: Dependency validation — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 7: Deterministic output with --seed
REM ================================================================
echo [ INFO ] START: Deterministic output
%BINARY% --loadfile-only --count 20 --output-path "%TEST_OUTPUT_DIR%\seed_run1" --seed 999
%BINARY% --loadfile-only --count 20 --output-path "%TEST_OUTPUT_DIR%\seed_run2" --seed 999

set "dat1="
set "dat2="
for %%F in ("%TEST_OUTPUT_DIR%\seed_run1\*.dat") do set "dat1=%%F"
for %%F in ("%TEST_OUTPUT_DIR%\seed_run2\*.dat") do set "dat2=%%F"

fc /b "%dat1%" "%dat2%" >nul
if errorlevel 1 (
    echo [ ERROR ] Deterministic runs produced different output
    goto :cleanup
)

echo [ SUCCESS ] Test 7: Deterministic output — PASSED
set /a TESTS_PASSED+=1

REM ================================================================
REM Test 8: Active subprocess cancellation (DAT+OPT)
REM ================================================================
REM A fast DAT+OPT run can finish before Ctrl-Break lands (missed window must
REM not count as a pass). Retry with escalating counts so a miss widens the
REM next attempt's window. The retry loop only costs extra runs after a miss.
echo [ INFO ] START: Active subprocess cancellation (DAT+OPT)
set "CANCEL_OUT=%TEST_OUTPUT_DIR%\cancel_loadfile"

set "CANCEL_WORKER_SCRIPT=%~dp0_generation-cancellation.ps1"
set "CANCEL_WORKER_PID_FILE=%TEST_OUTPUT_DIR%\cancel_lfo_worker.pid"
set "CANCEL_PID_FILE=%TEST_OUTPUT_DIR%\cancel_lfo.pid"
set "CANCEL_DONE_FILE=%TEST_OUTPUT_DIR%\cancel_lfo.done"
set "CANCEL_RESULT_FILE=%TEST_OUTPUT_DIR%\cancel_lfo.result"
set "CANCEL_ERROR_FILE=%TEST_OUTPUT_DIR%\cancel_lfo.err"
set "CANCEL_WORKDIR=%CD%"
set "CANCEL_STAGING_TIMEOUT_SECONDS=15"
set "CANCEL_POLL_INTERVAL_MS=20"
set "CANCEL_CLEANUP_TIMEOUT_SECONDS=10"
set "CANCEL_EVIDENCE_PATH=%CANCEL_OUT%"
set "CANCEL_EVIDENCE_FILTER=*_properties.json"
set "CANCEL_ATTEMPTS=0"
set "CANCEL_MISSES=0"
set "CANCEL_PASSED=0"

for %%C in (20000 200000 1000000) do (
    if "!CANCEL_PASSED!" EQU "0" (
        set /a CANCEL_ATTEMPTS+=1
        if exist "%CANCEL_OUT%" rmdir /s /q "%CANCEL_OUT%"
        mkdir "%CANCEL_OUT%"
        echo sentinel data> "%CANCEL_OUT%\sentinel.txt"
        del /q "%CANCEL_RESULT_FILE%" "%CANCEL_ERROR_FILE%" "%CANCEL_DONE_FILE%" "%CANCEL_PID_FILE%" 2>nul

        if exist "%BUILD_DIR%\Zipper.exe" (
            set "CANCEL_EXE=%BUILD_DIR%\Zipper.exe"
            set CANCEL_ARGS=--loadfile-only --load-file-formats dat,opt --count %%C --output-path "%CANCEL_OUT%"
        ) else (
            set "CANCEL_EXE=dotnet"
            set CANCEL_ARGS=run --project %PROJECT% --no-build -c Release -- --loadfile-only --load-file-formats dat,opt --count %%C --output-path "%CANCEL_OUT%"
        )

        powershell.exe -NoProfile -ExecutionPolicy Bypass -File "!CANCEL_WORKER_SCRIPT!"
        if errorlevel 1 (
            echo [ ERROR ] Test 8: PowerShell cancellation worker failed ^(attempt !CANCEL_ATTEMPTS!, count %%C^)
            if exist "!CANCEL_ERROR_FILE!" type "!CANCEL_ERROR_FILE!"
            goto :cleanup
        )

        if not exist "!CANCEL_RESULT_FILE!" (
            echo [ ERROR ] Test 8: Cancellation result file missing ^(attempt !CANCEL_ATTEMPTS!^)
            goto :cleanup
        )

        set "CANCEL_RES="
        set /p CANCEL_RES=<"!CANCEL_RESULT_FILE!"
        for /f "tokens=1,2 delims=," %%A in ("!CANCEL_RES!") do (
            set "CANCEL_SIGNAL_SENT=%%A"
            set "CANCEL_EXIT_CODE=%%B"
        )

        if "!CANCEL_SIGNAL_SENT!" NEQ "1" (
            set /a CANCEL_MISSES+=1
            echo [ INFO ] Test 8: attempt !CANCEL_ATTEMPTS! missed ^(count %%C, exit !CANCEL_EXIT_CODE!^); retrying with a wider window
        ) else (
            if "!CANCEL_EXIT_CODE!" NEQ "130" (
                REM SIGINT sent but exit is not 130: finished-first (all outputs
                REM complete) counts as a miss, anything else is a failure.
                set "CANCEL_COMPLETE=1"
                dir /b /a-d "%CANCEL_OUT%\*.dat" 2>nul | findstr /r "." >nul || set "CANCEL_COMPLETE=0"
                dir /b /a-d "%CANCEL_OUT%\*.opt" 2>nul | findstr /r "." >nul || set "CANCEL_COMPLETE=0"
                dir /b /a-d "%CANCEL_OUT%\*_properties.json" 2>nul | findstr /r "." >nul || set "CANCEL_COMPLETE=0"
                if "!CANCEL_COMPLETE!" EQU "1" (
                    set /a CANCEL_MISSES+=1
                    echo [ INFO ] Test 8: attempt !CANCEL_ATTEMPTS! missed ^(count %%C: outputs completed before interrupt^); retrying with a wider window
                ) else (
                    echo [ ERROR ] Test 8: Expected exit code 130, got !CANCEL_EXIT_CODE! ^(attempt !CANCEL_ATTEMPTS!^)
                    goto :cleanup
                )
            ) else (
                set "CANCEL_PASSED=1"
                echo [ INFO ] Test 8: cancellation succeeded on attempt !CANCEL_ATTEMPTS! ^(count %%C, misses !CANCEL_MISSES!^)
            )
        )
    )
)

if "!CANCEL_PASSED!" NEQ "1" (
    echo [ ERROR ] Test 8: cancellation never landed in flight after !CANCEL_ATTEMPTS! attempts ^(!CANCEL_MISSES! misses^)
    goto :cleanup
)

if exist "%CANCEL_OUT%\*.dat" (
    echo [ ERROR ] Test 8: Leftover .dat files found after cancellation
    goto :cleanup
)
if exist "%CANCEL_OUT%\*.opt" (
    echo [ ERROR ] Test 8: Leftover .opt files found after cancellation
    goto :cleanup
)
if exist "%CANCEL_OUT%\*.json" (
    echo [ ERROR ] Test 8: Leftover .json files found after cancellation
    goto :cleanup
)

if not exist "%CANCEL_OUT%\sentinel.txt" (
    echo [ ERROR ] Test 8: Sentinel file was deleted
    goto :cleanup
)

echo [ SUCCESS ] Test 8: Active subprocess cancellation — PASSED ^(attempts !CANCEL_ATTEMPTS!, misses !CANCEL_MISSES!^)
set /a TESTS_PASSED+=1

REM --- Cleanup ---
:cleanup
echo [ INFO ] Cleaning up...
if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"

if %TESTS_PASSED% equ %TESTS_TOTAL% (
    echo [ SUCCESS ] All loadfile-only E2E tests passed^! ^(%TESTS_PASSED%/%TESTS_TOTAL%^)
    exit /b 0
) else (
    echo [ ERROR ] Loadfile-only E2E tests failed: %TESTS_PASSED%/%TESTS_TOTAL% passed
    exit /b 1
)
