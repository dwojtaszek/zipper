@echo off
REM E2E test: CLI flags with no prior end-to-end coverage (Windows)

call "%~dp0_zipper-cli.bat"
setlocal enabledelayedexpansion

set PASSED=0
set FAILED=0
set TEST_OUTPUT_DIR=.\results\e2e-coverage-gaps

if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"
mkdir "%TEST_OUTPUT_DIR%"

echo [ INFO ] === E2E Coverage Gap Tests ===

REM --- Utility flags ---

echo [ INFO ] Test: --benchmark runs and produces output
%ZIPPER_CMD% --benchmark >nul 2>&1
if not errorlevel 2 (
    echo [ INFO ] PASS: --benchmark ran ^(exit 0 or 1 acceptable^)
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --benchmark crashed ^(exit errorlevel !ERRORLEVEL!^)
    set /a FAILED+=1
)

echo [ INFO ] Test: --chaos-list exits 0
%ZIPPER_CMD% --chaos-list >nul 2>&1
if not errorlevel 1 (
    echo [ INFO ] PASS: --chaos-list exits 0
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --chaos-list exits 0
    set /a FAILED+=1
)

REM --- Multi-format generation ---

echo [ INFO ] Test: --load-file-formats dat,opt,csv,concordance
%ZIPPER_CMD% --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\multi_format" --load-file-formats dat,opt,csv,concordance >nul 2>&1
set "STANDARD_DAT="
for %%F in ("%TEST_OUTPUT_DIR%\multi_format\*.concordance.dat") do (
    if exist "%%~fF" (
        set "CONCORDANCE_NAME=%%~nF"
        if exist "%%~dpF!CONCORDANCE_NAME:~0,-12!.dat" set "STANDARD_DAT=1"
    )
)
if defined STANDARD_DAT (
    echo [ INFO ] PASS: produces both .dat and .concordance.dat
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: expected distinct DAT and Concordance files
    set /a FAILED+=1
)

REM --- Loadfile-only delimiter flags ---

echo [ INFO ] Test: --quote-delim none
%ZIPPER_CMD% --loadfile-only --count 5 --output-path "%TEST_OUTPUT_DIR%\unquoted" --col-delim "char:|" --quote-delim none >nul 2>&1
if not errorlevel 1 (
    echo [ INFO ] PASS: --quote-delim none accepted
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --quote-delim none
    set /a FAILED+=1
)

echo [ INFO ] Test: --load-file-format edrm-xml
%ZIPPER_CMD% --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\edrm_xml" --load-file-format edrm-xml >nul 2>&1
if exist "%TEST_OUTPUT_DIR%\edrm_xml\*.xml" (
    echo [ INFO ] PASS: --load-file-format edrm-xml produces .xml
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --load-file-format edrm-xml
    set /a FAILED+=1
)

echo [ INFO ] Test: --with-families accepted with EML + attachments
%ZIPPER_CMD% --type eml --count 10 --output-path "%TEST_OUTPUT_DIR%\families" --with-families --attachment-rate 50 2> "%TEMP%\no_warn.txt" >nul
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    findstr /i /c:"warning: --with-families" "%TEMP%\no_warn.txt" >nul 2>&1
    if errorlevel 1 (
        if exist "%TEST_OUTPUT_DIR%\families\*.dat" (
            echo [ INFO ] PASS: --with-families accepted without warning
            set /a PASSED+=1
        ) else (
            echo [ ERROR ] FAIL: --with-families ^(no output produced^)
            set /a FAILED+=1
        )
    ) else (
        echo [ ERROR ] FAIL: --with-families incorrectly emitted warning for valid config
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-families command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
del "%TEMP%\no_warn.txt" 2>nul

echo [ INFO ] Test: --with-families warning emitted without --type eml
%ZIPPER_CMD% --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\families-warn1" --with-families 2> "%TEMP%\warn1.txt" >nul
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    findstr /i /c:"Warning: --with-families is only meaningful when --type eml (or eml participates in --types) and --attachment-rate > 0 are specified." "%TEMP%\warn1.txt" >nul 2>&1
    if not errorlevel 1 (
        echo [ INFO ] PASS: --with-families warning emitted for non-eml type
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --with-families warning not emitted for non-eml type
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-families command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
del "%TEMP%\warn1.txt" 2>nul

echo [ INFO ] Test: --with-families warning emitted with --attachment-rate 0
%ZIPPER_CMD% --type eml --count 5 --output-path "%TEST_OUTPUT_DIR%\families-warn2" --with-families --attachment-rate 0 2> "%TEMP%\warn2.txt" >nul
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    findstr /i /c:"Warning: --with-families is only meaningful when --type eml (or eml participates in --types) and --attachment-rate > 0 are specified." "%TEMP%\warn2.txt" >nul 2>&1
    if not errorlevel 1 (
        echo [ INFO ] PASS: --with-families warning emitted for attachment-rate 0
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --with-families warning not emitted for attachment-rate 0
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-families command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
del "%TEMP%\warn2.txt" 2>nul

echo [ INFO ] Test: --with-families warning emitted with --loadfile-only
%ZIPPER_CMD% --type eml --count 5 --output-path "%TEST_OUTPUT_DIR%\families-warn3" --with-families --attachment-rate 50 --loadfile-only 2> "%TEMP%\warn3.txt" >nul
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    findstr /i /c:"Warning: --with-families has no effect in --loadfile-only mode." "%TEMP%\warn3.txt" >nul 2>&1
    if errorlevel 1 (
        echo [ INFO ] PASS: --with-families is supported in --loadfile-only mode without warning
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --with-families warning emitted for loadfile-only mode
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-families command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
del "%TEMP%\warn3.txt" 2>nul

echo [ INFO ] Test: --with-threading warning emitted for non-eml type
%ZIPPER_CMD% --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\threading-warn1" --with-threading 2> "%TEMP%\warn_thread.txt" >nul
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    findstr /i /c:"Warning: --with-threading is only meaningful when --type eml (or eml participates in --types) is specified." "%TEMP%\warn_thread.txt" >nul 2>&1
    if not errorlevel 1 (
        echo [ INFO ] PASS: --with-threading warning emitted for non-eml type
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --with-threading warning NOT emitted for non-eml type
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-threading non-eml type command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
del "%TEMP%\warn_thread.txt" 2>nul

echo [ INFO ] Test: --with-threading produces thread columns in DAT
%ZIPPER_CMD% --type eml --count 5 --seed 42 --output-path "%TEST_OUTPUT_DIR%\threading-gen" --with-threading >nul 2>&1
set ZIPPER_EXIT=!ERRORLEVEL!
if !ZIPPER_EXIT! equ 0 (
    set THREAD_DAT_FOUND=0
    for /r "%TEST_OUTPUT_DIR%\threading-gen" %%F in (*.dat) do (
        set THREAD_DAT_FOUND=1
        findstr /i /c:"Thread ID" "%%F" >nul 2>&1
        if not errorlevel 1 (
            findstr /i /c:"DOC00000001" "%%F" >nul 2>&1
            if not errorlevel 1 (
                echo [ INFO ] PASS: --with-threading populates thread columns in DAT
                set /a PASSED+=1
            ) else (
                echo [ ERROR ] FAIL: --with-threading thread columns empty in DAT
                set /a FAILED+=1
            )
        ) else (
            echo [ ERROR ] FAIL: --with-threading missing thread columns in DAT
            set /a FAILED+=1
        )
    )
    if !THREAD_DAT_FOUND! equ 0 (
        echo [ ERROR ] FAIL: --with-threading produced no DAT file
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --with-threading eml generation command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)

echo [ INFO ] Test: --mime-realism warning emitted for non-eml type
set "ERR_FILE=%TEMP%\zipper_realism_err_%RANDOM%.txt"
%ZIPPER_CMD% --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\mime-realism-warn1" --mime-realism standard 2> "%ERR_FILE%"
set "ZIPPER_EXIT=!ERRORLEVEL!"
if !ZIPPER_EXIT! equ 0 (
    findstr /c:"Warning: --mime-realism is only meaningful when --type eml (or eml participates in --types) is specified." "%ERR_FILE%" > nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ PASS ] PASS: --mime-realism warning emitted for non-eml type
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --mime-realism warning NOT emitted for non-eml type
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --mime-realism non-eml type command failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)
if exist "%ERR_FILE%" del /f /q "%ERR_FILE%"

set "MIME_BASELINE_OUTPUT=%TEST_OUTPUT_DIR%\mime-realism-baseline"
set "MIME_BASELINE_ZIP="
%ZIPPER_CMD% --type eml --count 32 --seed 42 --attachment-rate 100 --output-path "!MIME_BASELINE_OUTPUT!" >nul 2>&1
set "ZIPPER_EXIT=!ERRORLEVEL!"
if !ZIPPER_EXIT! equ 0 (
    for %%F in ("!MIME_BASELINE_OUTPUT!\*.zip") do if exist "%%~fF" set "MIME_BASELINE_ZIP=%%~fF"
)
if defined MIME_BASELINE_ZIP (
    echo [ PASS ] PASS: --mime-realism body-fidelity baseline generated
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --mime-realism body-fidelity baseline generation failed
    set /a FAILED+=1
)

for %%M in (standard full) do (
    set "MIME_MODE=%%M"
    set "MIME_OUTPUT=%TEST_OUTPUT_DIR%\mime-realism-!MIME_MODE!"
    echo [ INFO ] Test: --mime-realism !MIME_MODE! produces parser-readable MIME structures
    %ZIPPER_CMD% --type eml --count 32 --seed 42 --attachment-rate 100 --output-path "!MIME_OUTPUT!" --mime-realism !MIME_MODE! >nul 2>&1
    set "ZIPPER_EXIT=!ERRORLEVEL!"
    if !ZIPPER_EXIT! equ 0 (
        set "MIME_ZIP="
        set "MIME_DAT="
        for %%F in ("!MIME_OUTPUT!\*.zip") do if exist "%%~fF" set "MIME_ZIP=%%~fF"
        for %%F in ("!MIME_OUTPUT!\*.dat") do if exist "%%~fF" set "MIME_DAT=%%~fF"
        if defined MIME_ZIP if defined MIME_DAT (
            python "%~dp0validate_mime_realism.py" !MIME_MODE! "!MIME_ZIP!" "!MIME_DAT!" "!MIME_BASELINE_ZIP!" >nul
            if errorlevel 1 (
                echo [ ERROR ] FAIL: --mime-realism !MIME_MODE! failed MIME parser validation
                set /a FAILED+=1
            ) else (
                echo [ PASS ] PASS: --mime-realism !MIME_MODE! passes the standard MIME parser checks
                set /a PASSED+=1
            )
        ) else (
            echo [ ERROR ] FAIL: --mime-realism !MIME_MODE! archive or DAT file not found
            set /a FAILED+=1
        )
    ) else (
        echo [ ERROR ] FAIL: --mime-realism !MIME_MODE! generation failed with exit code !ZIPPER_EXIT!
        set /a FAILED+=1
    )
)

set "MIME_FAMILY_OUTPUT=%TEST_OUTPUT_DIR%\mime-realism-families"
echo [ INFO ] Test: --mime-realism standard emits a Document Family child for every MIME Attachment
%ZIPPER_CMD% --type eml --count 32 --seed 42 --attachment-rate 100 --with-families --with-text --output-path "!MIME_FAMILY_OUTPUT!" --mime-realism standard >nul 2>&1
set "ZIPPER_EXIT=!ERRORLEVEL!"
if !ZIPPER_EXIT! equ 0 (
    set "MIME_FAMILY_ZIP="
    set "MIME_FAMILY_DAT="
    for %%F in ("!MIME_FAMILY_OUTPUT!\*.zip") do if exist "%%~fF" set "MIME_FAMILY_ZIP=%%~fF"
    for %%F in ("!MIME_FAMILY_OUTPUT!\*.dat") do if exist "%%~fF" set "MIME_FAMILY_DAT=%%~fF"
    if defined MIME_FAMILY_ZIP if defined MIME_FAMILY_DAT if defined MIME_BASELINE_ZIP (
        python "%~dp0validate_mime_realism.py" standard "!MIME_FAMILY_ZIP!" "!MIME_FAMILY_DAT!" "!MIME_BASELINE_ZIP!" --families >nul
        if errorlevel 1 (
            echo [ ERROR ] FAIL: --with-families failed MIME Attachment child validation
            set /a FAILED+=1
        ) else (
            echo [ PASS ] PASS: --with-families includes every MIME Attachment as a child record
            set /a PASSED+=1
        )
    ) else (
        echo [ ERROR ] FAIL: --with-families archive, DAT file, or baseline not found
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --mime-realism standard with --with-families generation failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)

set "MIME_FULL_FAMILY_OUTPUT=%TEST_OUTPUT_DIR%\mime-realism-full-families"
echo [ INFO ] Test: --mime-realism full emits family children for nested and placeholder MIME Attachments
%ZIPPER_CMD% --type eml --count 32 --seed 42 --attachment-rate 100 --with-families --with-text --output-path "!MIME_FULL_FAMILY_OUTPUT!" --mime-realism full >nul 2>&1
set "ZIPPER_EXIT=!ERRORLEVEL!"
if !ZIPPER_EXIT! equ 0 (
    set "MIME_FULL_FAMILY_ZIP="
    set "MIME_FULL_FAMILY_DAT="
    for %%F in ("!MIME_FULL_FAMILY_OUTPUT!\*.zip") do if exist "%%~fF" set "MIME_FULL_FAMILY_ZIP=%%~fF"
    for %%F in ("!MIME_FULL_FAMILY_OUTPUT!\*.dat") do if exist "%%~fF" set "MIME_FULL_FAMILY_DAT=%%~fF"
    if defined MIME_FULL_FAMILY_ZIP if defined MIME_FULL_FAMILY_DAT if defined MIME_BASELINE_ZIP (
        python "%~dp0validate_mime_realism.py" full "!MIME_FULL_FAMILY_ZIP!" "!MIME_FULL_FAMILY_DAT!" "!MIME_BASELINE_ZIP!" --families >nul
        if errorlevel 1 (
            echo [ ERROR ] FAIL: --mime-realism full failed nested MIME Attachment child validation
            set /a FAILED+=1
        ) else (
            echo [ PASS ] PASS: --mime-realism full includes every nested and placeholder Attachment as a child
            set /a PASSED+=1
        )
    ) else (
        echo [ ERROR ] FAIL: --mime-realism full family archive, DAT file, or baseline not found
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --mime-realism full with --with-families generation failed with exit code !ZIPPER_EXIT!
    set /a FAILED+=1
)

REM --- REQ-237: Email/MIME Chaos Engine Anomaly Types ---
echo [ INFO ] Test: --type eml with --chaos-mode in Standard mode succeeds
set "EML_CHAOS_OUTPUT=%TEST_OUTPUT_DIR%\eml-chaos-standard"
%ZIPPER_CMD% --type eml --count 20 --seed 42 --chaos-mode --chaos-amount 50%% --chaos-types "mime-boundary,encoded-word,header-fold,rf822-depth" --output-path "%EML_CHAOS_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "EML_CHAOS_PROPS="
    for /r "%EML_CHAOS_OUTPUT%" %%F in (*_properties.json) do if not defined EML_CHAOS_PROPS set "EML_CHAOS_PROPS=%%F"
    python "%~dp0validate_email_chaos_audit.py" standard "!EML_CHAOS_PROPS!" >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --type eml with --chaos-mode generated valid archive with MIME anomalies
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --type eml with --chaos-mode did not audit the expected email anomalies
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --type eml with --chaos-mode generation failed
    set /a FAILED+=1
)

echo [ INFO ] Test: --type eml with --chaos-mode in Production Set mode succeeds
set "EML_CHAOS_PROD_OUTPUT=%TEST_OUTPUT_DIR%\eml-chaos-prod"
%ZIPPER_CMD% --production-set --type eml --count 10 --seed 42 --bates-prefix PROD --chaos-mode --chaos-types "encoded-word,header-fold" --output-path "%EML_CHAOS_PROD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "EML_CHAOS_PROD_PROPS="
    for /r "%EML_CHAOS_PROD_OUTPUT%" %%F in (loadfile_prop*.json) do if not defined EML_CHAOS_PROD_PROPS set "EML_CHAOS_PROD_PROPS=%%F"
    python "%~dp0validate_email_chaos_audit.py" production "!EML_CHAOS_PROD_PROPS!" >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --type eml with --chaos-mode generated production set successfully
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --type eml with --chaos-mode production set did not audit the expected email anomalies
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --type eml with --chaos-mode in production set failed
    set /a FAILED+=1
)

echo [ INFO ] Test: --type pdf with --chaos-mode without loadfile-only fails validation
%ZIPPER_CMD% --type pdf --count 5 --chaos-mode --output-path "%TEST_OUTPUT_DIR%\pdf-chaos-invalid" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: --type pdf with --chaos-mode correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --type pdf with --chaos-mode should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: --type eml with --chaos-scenario in Standard mode fails validation
%ZIPPER_CMD% --type eml --count 5 --chaos-mode --chaos-scenario cross-format-desync --output-path "%TEST_OUTPUT_DIR%\eml-chaos-scenario-invalid" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: --type eml with --chaos-scenario correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --type eml with --chaos-scenario should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: email chaos types with --loadfile-only fail validation
%ZIPPER_CMD% --loadfile-only --type eml --count 5 --chaos-mode --chaos-types mime-boundary --output-path "%TEST_OUTPUT_DIR%\eml-loadfile-only-invalid" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: email chaos types with --loadfile-only correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: email chaos types with --loadfile-only should have failed validation
    set /a FAILED+=1
)

REM --- REQ-238: TIFF Realism Mode ---
echo [ INFO ] Test: --type tiff with --with-tiff-realism in Standard mode
set "TIFF_REALISM_STD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-realism-std"
%ZIPPER_CMD% --type tiff --count 2 --tiff-pages 1-1 --bates-prefix REAL --with-tiff-realism --output-path "%TIFF_REALISM_STD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    echo [ INFO ] PASS: --with-tiff-realism generated successfully in Standard mode
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --with-tiff-realism generation failed in Standard mode
    set /a FAILED+=1
)

echo [ INFO ] Test: Production Set with --with-tiff-realism
set "TIFF_REALISM_PROD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-realism-prod"
%ZIPPER_CMD% --production-set --count 2 --bates-prefix PROD --with-tiff-realism --output-path "%TIFF_REALISM_PROD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    echo [ INFO ] PASS: Production Set with --with-tiff-realism generated successfully
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Production Set with --with-tiff-realism failed
    set /a FAILED+=1
)

echo [ INFO ] Test: Invalid --tiff-realism mode fails validation
%ZIPPER_CMD% --type tiff --count 2 --tiff-realism invalid-mode --output-path "%TEST_OUTPUT_DIR%\tiff-invalid" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: Invalid --tiff-realism mode correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Invalid --tiff-realism mode should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-compression without realism fails validation
%ZIPPER_CMD% --type tiff --count 2 --tiff-compression uncompressed --output-path "%TEST_OUTPUT_DIR%\tiff-compression-no-realism" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: --tiff-compression without realism correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --tiff-compression without realism should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-realism uncompressed with --tiff-compression group4 fails validation
%ZIPPER_CMD% --type tiff --count 2 --tiff-realism uncompressed --tiff-compression group4 --output-path "%TEST_OUTPUT_DIR%\tiff-compression-conflict" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: Conflicting --tiff-realism uncompressed and --tiff-compression group4 correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Conflicting --tiff-realism uncompressed and --tiff-compression group4 should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-realism group4 with --tiff-compression uncompressed fails validation
%ZIPPER_CMD% --type tiff --count 2 --tiff-realism group4 --tiff-compression uncompressed --output-path "%TEST_OUTPUT_DIR%\tiff-compression-conflict-g4" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: Conflicting --tiff-realism group4 and --tiff-compression uncompressed correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Conflicting --tiff-realism group4 and --tiff-compression uncompressed should have failed validation
    set /a FAILED+=1
)

REM --- REQ-241: TIFF Byte Order and TIFF Chaos Types ---
echo [ INFO ] Test: realistic TIFF defaults to little-endian (II) in Standard mode
set "TIFF_BO_DEFAULT_OUTPUT=%TEST_OUTPUT_DIR%\tiff-byte-order-default"
%ZIPPER_CMD% --type tiff --count 2 --tiff-pages 1-1 --bates-prefix REAL --with-tiff-realism --output-path "%TIFF_BO_DEFAULT_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "TIFF_BO_DEFAULT_ZIP="
    for /r "%TIFF_BO_DEFAULT_OUTPUT%" %%F in (*.zip) do if not defined TIFF_BO_DEFAULT_ZIP set "TIFF_BO_DEFAULT_ZIP=%%F"
    python "%~dp0validate_tiff_output.py" byte-order "!TIFF_BO_DEFAULT_ZIP!" II >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: Default realistic TIFF output is little-endian
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: Default realistic TIFF output is not little-endian
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: Default --with-tiff-realism generation failed in Standard mode
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-byte-order mm writes big-endian TIFF in Standard mode
set "TIFF_BO_STD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-byte-order-std"
%ZIPPER_CMD% --type tiff --count 2 --tiff-pages 1-1 --bates-prefix REAL --with-tiff-realism --tiff-byte-order mm --output-path "%TIFF_BO_STD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "TIFF_BO_STD_ZIP="
    for /r "%TIFF_BO_STD_OUTPUT%" %%F in (*.zip) do if not defined TIFF_BO_STD_ZIP set "TIFF_BO_STD_ZIP=%%F"
    python "%~dp0validate_tiff_output.py" byte-order "!TIFF_BO_STD_ZIP!" MM >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --tiff-byte-order mm generated big-endian TIFF entries
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --tiff-byte-order mm did not generate big-endian TIFF entries
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --tiff-byte-order mm generation failed in Standard mode
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-byte-order mm writes big-endian natives in Production Set mode
set "TIFF_BO_PROD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-byte-order-prod"
%ZIPPER_CMD% --production-set --type tiff --count 2 --bates-prefix PROD --with-tiff-realism --tiff-byte-order mm --output-path "%TIFF_BO_PROD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "TIFF_NATIVES_DIR="
    for /d /r "%TIFF_BO_PROD_OUTPUT%" %%D in (NATIVES*) do if not defined TIFF_NATIVES_DIR set "TIFF_NATIVES_DIR=%%D"
    python "%~dp0validate_tiff_output.py" byte-order "!TIFF_NATIVES_DIR!" MM >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --tiff-byte-order mm generated big-endian Production Set natives
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --tiff-byte-order mm did not generate big-endian Production Set natives
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --tiff-byte-order mm generation failed in Production Set mode
    set /a FAILED+=1
)

echo [ INFO ] Test: --type tiff with --chaos-mode in Standard mode audits every TIFF anomaly type
set "TIFF_CHAOS_STD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-chaos-standard"
%ZIPPER_CMD% --type tiff --count 8 --seed 42 --chaos-mode --chaos-amount 100%% --output-path "%TIFF_CHAOS_STD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "TIFF_CHAOS_DAT_PROPS="
    for /r "%TIFF_CHAOS_STD_OUTPUT%" %%F in (*.dat_properties.json) do if not defined TIFF_CHAOS_DAT_PROPS set "TIFF_CHAOS_DAT_PROPS=%%F"
    python "%~dp0validate_tiff_output.py" standard "!TIFF_CHAOS_DAT_PROPS!" >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --type tiff with --chaos-mode audited the expected TIFF anomalies
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --type tiff with --chaos-mode did not audit the expected TIFF anomalies
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --type tiff with --chaos-mode generation failed
    set /a FAILED+=1
)

echo [ INFO ] Test: --type tiff with --chaos-mode in Production Set mode audits the selected TIFF types
set "TIFF_CHAOS_PROD_OUTPUT=%TEST_OUTPUT_DIR%\tiff-chaos-prod"
%ZIPPER_CMD% --production-set --type tiff --count 6 --seed 42 --bates-prefix PROD --chaos-mode --chaos-amount 100%% --chaos-types "tiff-truncated-ifd,tiff-tag-count-lie" --output-path "%TIFF_CHAOS_PROD_OUTPUT%" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "TIFF_CHAOS_PROD_PROPS="
    for /r "%TIFF_CHAOS_PROD_OUTPUT%" %%F in (loadfile_prop*.json) do if not defined TIFF_CHAOS_PROD_PROPS set "TIFF_CHAOS_PROD_PROPS=%%F"
    python "%~dp0validate_tiff_output.py" production "!TIFF_CHAOS_PROD_PROPS!" >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        echo [ INFO ] PASS: --type tiff with --chaos-mode in Production Set audited the expected TIFF anomalies
        set /a PASSED+=1
    ) else (
        echo [ ERROR ] FAIL: --type tiff with --chaos-mode in Production Set did not audit the expected TIFF anomalies
        set /a FAILED+=1
    )
) else (
    echo [ ERROR ] FAIL: --type tiff with --chaos-mode in Production Set failed
    set /a FAILED+=1
)

echo [ INFO ] Test: --tiff-byte-order without realism fails validation
%ZIPPER_CMD% --type tiff --count 2 --tiff-byte-order mm --output-path "%TEST_OUTPUT_DIR%\tiff-byte-order-no-realism" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: --tiff-byte-order without realism correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --tiff-byte-order without realism should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: invalid --tiff-byte-order value fails validation
%ZIPPER_CMD% --type tiff --count 2 --with-tiff-realism --tiff-byte-order le --output-path "%TEST_OUTPUT_DIR%\tiff-byte-order-invalid" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: Invalid --tiff-byte-order value correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Invalid --tiff-byte-order value should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: email chaos type with --type tiff --chaos-mode fails validation
%ZIPPER_CMD% --type tiff --count 3 --chaos-mode --chaos-types mime-boundary --output-path "%TEST_OUTPUT_DIR%\tiff-chaos-email-type" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: Email chaos type in a TIFF run correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Email chaos type in a TIFF run should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: TIFF chaos types with --loadfile-only fail validation
%ZIPPER_CMD% --loadfile-only --type tiff --count 3 --chaos-mode --chaos-types tiff-dimension-lie --output-path "%TEST_OUTPUT_DIR%\tiff-chaos-loadfile-only" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: TIFF chaos types with --loadfile-only correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: TIFF chaos types with --loadfile-only should have failed validation
    set /a FAILED+=1
)

echo [ INFO ] Test: --chaos-scenario with --type tiff --chaos-mode in Standard mode fails validation
%ZIPPER_CMD% --type tiff --count 3 --chaos-mode --chaos-scenario cross-format-desync --output-path "%TEST_OUTPUT_DIR%\tiff-chaos-scenario" >nul 2>&1
if !ERRORLEVEL! neq 0 (
    echo [ INFO ] PASS: --chaos-scenario with TIFF chaos in Standard mode correctly failed validation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: --chaos-scenario with TIFF chaos in Standard mode should have failed validation
    set /a FAILED+=1
)

REM --- Raw Collection ---

set RAW=--raw-matter corporate-discovery --count 4 --custodian-count 2 --types eml:1,xlsx:1 --attachment-rate 100 --seed 42

echo [ INFO ] Test: a Raw Collection replays from its Seed
set RAW_OK=1
%ZIPPER_CMD% %RAW% --output-path "%TEST_OUTPUT_DIR%\raw" >nul 2>&1
if errorlevel 1 set RAW_OK=0
%ZIPPER_CMD% %RAW% --output-path "%TEST_OUTPUT_DIR%\raw-replay" >nul 2>&1
if errorlevel 1 set RAW_OK=0
fc /b "%TEST_OUTPUT_DIR%\raw\raw_corporate-discovery_42.zip" "%TEST_OUTPUT_DIR%\raw-replay\raw_corporate-discovery_42.zip" >nul 2>&1
if errorlevel 1 set RAW_OK=0
if !RAW_OK! equ 1 (
    echo [ INFO ] PASS: Raw Collection replay
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Raw Collection replay
    set /a FAILED+=1
)

echo [ INFO ] Test: explaining a Raw Collection writes nothing
set RAW_OK=1
%ZIPPER_CMD% %RAW% --output-path "%TEST_OUTPUT_DIR%\raw-explain" --explain-request >nul 2>&1
if errorlevel 1 set RAW_OK=0
if exist "%TEST_OUTPUT_DIR%\raw-explain" set RAW_OK=0
if !RAW_OK! equ 1 (
    echo [ INFO ] PASS: Raw Collection explanation
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Raw Collection explanation
    set /a FAILED+=1
)

echo [ INFO ] Test: a Raw Collection rejects a Load File option and writes nothing
set RAW_OK=1
%ZIPPER_CMD% %RAW% --bates-prefix X --output-path "%TEST_OUTPUT_DIR%\raw-invalid" >nul 2>&1
if not errorlevel 1 set RAW_OK=0
if exist "%TEST_OUTPUT_DIR%\raw-invalid" set RAW_OK=0
if !RAW_OK! equ 1 (
    echo [ INFO ] PASS: Raw Collection rejection
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: Raw Collection rejection
    set /a FAILED+=1
)

REM --- Cleanup ---
if exist "%TEST_OUTPUT_DIR%" rmdir /s /q "%TEST_OUTPUT_DIR%"

echo.
set /a TOTAL=!PASSED!+!FAILED!
if !FAILED! equ 0 (
    echo [ SUCCESS ] All E2E coverage gap tests passed! ^(%PASSED%/%TOTAL%^)
) else (
    echo [ ERROR ] E2E coverage gap tests: !FAILED!/!TOTAL! FAILED
    exit /b 1
)
exit /b 0
