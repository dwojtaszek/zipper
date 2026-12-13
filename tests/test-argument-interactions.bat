@echo off
REM E2E test: CLI argument-interaction conflict rejection (Windows)

call "%~dp0_zipper-cli.bat"
setlocal enabledelayedexpansion

set PASSED=0
set FAILED=0
set "SESSION_DIR=.\results\test-interactions-%RANDOM%-%RANDOM%"
mkdir "%SESSION_DIR%" 2>nul

echo [ INFO ] === CLI Argument Interaction Tests ===

call :assert_rejected "--loadfile-only + --include-load-file" --loadfile-only --count 5 --output-path ".\results\zi_test" --include-load-file
call :assert_rejected "--loadfile-only + --target-zip-size" --loadfile-only --count 5 --output-path ".\results\zi_test" --target-zip-size 10MB
call :assert_rejected "--production-set + --loadfile-only" --production-set --loadfile-only --count 5 --output-path ".\results\zi_test" --bates-prefix TEST
call :assert_rejected "--chaos-scenario + --chaos-types" --loadfile-only --count 5 --output-path ".\results\zi_test" --chaos-mode --chaos-scenario full-chaos --chaos-types quotes
call :assert_rejected "--chaos-mode without --loadfile-only or native type" --type pdf --count 5 --output-path ".\results\zi_test" --chaos-mode
call :assert_rejected "--chaos-mode with cross-format scenario in Standard mode" --type eml --count 5 --output-path ".\results\zi_test" --chaos-mode --chaos-scenario cross-format-desync
call :assert_rejected "--production-set + --chaos-mode without cross-format scenario or native type" --production-set --bates-prefix TEST --type pdf --count 5 --output-path ".\results\zi_test" --chaos-mode
call :assert_rejected "--chaos-amount without --chaos-mode" --loadfile-only --count 5 --output-path ".\results\zi_test" --chaos-amount "5%%"
call :assert_rejected "--chaos-types without --chaos-mode" --loadfile-only --count 5 --output-path ".\results\zi_test" --chaos-types quotes
call :assert_rejected "--chaos-scenario without --chaos-mode" --loadfile-only --count 5 --output-path ".\results\zi_test" --chaos-scenario full-chaos
call :assert_accepted "--col-delim in standard mode" --type pdf --count 5 --output-path ".\results\zi_test" --col-delim "char:|"
call :assert_accepted "--quote-delim in standard mode" --type pdf --count 5 --output-path ".\results\zi_test" --quote-delim "char:~"
call :assert_accepted "--newline-delim in standard mode" --type pdf --count 5 --output-path ".\results\zi_test" --newline-delim "char:^"
call :assert_accepted "--multi-delim in standard mode" --type pdf --count 5 --output-path ".\results\zi_test" --multi-delim "char:;"
call :assert_accepted "--nested-delim in standard mode" --type pdf --count 5 --output-path ".\results\zi_test" --nested-delim "char:\\"
call :assert_accepted "--col-delim in production-set mode" --production-set --count 5 --bates-prefix PS --type pdf --output-path ".\results\zi_test" --col-delim "char:|"
call :assert_accepted "--quote-delim in production-set mode" --production-set --count 5 --bates-prefix PS --type pdf --output-path ".\results\zi_test" --quote-delim "char:~"
call :assert_rejected "--production-set without --bates-prefix" --production-set --count 5 --output-path ".\results\zi_test"
call :assert_rejected "--production-zip without --production-set" --type pdf --count 5 --output-path ".\results\zi_test" --production-zip
call :assert_rejected "--volume-size without --production-set" --type pdf --count 5 --output-path ".\results\zi_test" --volume-size 100
call :assert_rejected "--target-zip-size without --count" --type pdf --output-path ".\results\zi_test" --target-zip-size 10MB

call :assert_accepted "valid standard --loadfile-only" --loadfile-only --count 5 --output-path ".\results\zi_test"
call :assert_accepted "valid standard --loadfile-only with --col-delim" --loadfile-only --count 5 --output-path ".\results\zi_test" --col-delim "char:|"
call :assert_accepted "valid standard --production-set" --production-set --count 5 --bates-prefix TEST --type pdf --output-path ".\results\zi_test"
call :assert_accepted "--loadfile-only + --chaos-mode + --chaos-amount" --loadfile-only --count 5 --chaos-mode --chaos-amount "5%%" --output-path ".\results\zi_test"
call :assert_accepted "--chaos-mode + email" --type eml --count 5 --chaos-mode --output-path ".\results\zi_test"
call :assert_accepted "--chaos-mode + EML/TIFF mix with combined chaos types" --types "eml:50,tiff:50" --count 5 --chaos-mode --chaos-types mime-boundary,tiff-strip-offset --output-path ".\results\zi_test"
call :assert_accepted "--production-set + --chaos-mode + email" --production-set --count 5 --bates-prefix TEST --type eml --chaos-mode --output-path ".\results\zi_test"
call :assert_accepted "--production-set + --chaos-mode + cross-format scenario" --production-set --count 5 --bates-prefix TEST --chaos-mode --chaos-scenario cross-format-desync --output-path ".\results\zi_test"
call :assert_accepted "--production-set + --bates-prefix + --volume-size" --production-set --count 5 --bates-prefix TEST --volume-size 100 --output-path ".\results\zi_test"
call :assert_accepted "--loadfile-only + --col-delim + --quote-delim" --loadfile-only --count 5 --col-delim "char:|" --quote-delim "char:'" --output-path ".\results\zi_test"

REM --- Collection metadata interaction tests (REQ-181 through REQ-189) ---
call :assert_accepted "--with-collection-metadata in Standard mode" --type pdf --count 5 --with-collection-metadata --output-path ".\results\zi_test"
call :assert_accepted "--with-collection-metadata + --with-metadata" --type pdf --count 5 --with-metadata --with-collection-metadata --output-path ".\results\zi_test"
call :assert_accepted "--with-collection-metadata in Production Set (silently ignored)" --production-set --count 5 --bates-prefix TEST --type pdf --with-collection-metadata --output-path ".\results\zi_test"
call :assert_accepted "--with-collection-metadata in loadfile-only (silently ignored)" --loadfile-only --count 5 --with-collection-metadata --output-path ".\results\zi_test"

call :assert_rejected "invalid --hash-mode" --type pdf --count 5 --output-path ".\results\zi_test" --hash-mode invalid
call :assert_rejected "--hash-algorithms without --hash-mode" --type pdf --count 5 --output-path ".\results\zi_test" --hash-algorithms md5
call :assert_rejected "invalid --hash-algorithms" --type pdf --count 5 --output-path ".\results\zi_test" --hash-mode actual --hash-algorithms "md5,sha512"
call :assert_rejected "--hash-mode actual + --loadfile-only" --loadfile-only --count 5 --output-path ".\results\zi_test" --hash-mode actual
call :assert_accepted "valid --hash-mode actual" --type pdf --count 5 --output-path ".\results\zi_test" --hash-mode actual --hash-algorithms "md5,sha256"
call :assert_accepted "valid --hash-mode simulated" --loadfile-only --count 5 --output-path ".\results\zi_test" --hash-mode simulated
call :assert_accepted "--loadfile-only + --load-file-format csv" --loadfile-only --count 5 --output-path ".\results\zi_test" --load-file-format csv
call :assert_accepted "--loadfile-only + --load-file-format xml" --loadfile-only --count 5 --output-path ".\results\zi_test" --load-file-format xml
call :assert_accepted "--loadfile-only + --load-file-format edrm-xml" --loadfile-only --count 5 --output-path ".\results\zi_test" --load-file-format edrm-xml
call :assert_accepted "--loadfile-only + --load-file-format concordance" --loadfile-only --count 5 --output-path ".\results\zi_test" --load-file-format concordance

echo.
%ZIPPER_CMD% --types pdf:1,tiff:1,eml:1,jpg:1,docx:1,xlsx:1 --count 6 --seed 42 --with-text --with-metadata --include-load-file --compression BzIp2 --output-path "%SESSION_DIR%\bzip2" || exit /b 1
python "%~dp0verify-bzip2.py" "%SESSION_DIR%\bzip2" || exit /b 1

python "%~dp0verify_esi_archive.py" %ZIPPER_CMD% || exit /b 1

set /a TOTAL=!PASSED!+!FAILED!
if exist "%SESSION_DIR%" rmdir /s /q "%SESSION_DIR%" 2>nul
if exist ".\results\zi_test" rmdir /s /q ".\results\zi_test" 2>nul
if !FAILED! equ 0 (
    echo [ SUCCESS ] All argument interaction tests passed! ^(%PASSED%/%TOTAL%^)
) else (
    echo [ ERROR ] Argument interaction tests: !FAILED!/!TOTAL! FAILED
    exit /b 1
)
exit /b 0

:assert_rejected
set "DESC=%~1"
set ARGS=%*
set ARGS=!ARGS:%1 =!
set "OUT_DIR=%SESSION_DIR%\out_!PASSED!_!FAILED!"
set "STDERR_FILE=%SESSION_DIR%\err_!PASSED!_!FAILED!.txt"
set ARGS=!ARGS:.\results\zi_test=%OUT_DIR%!
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%" 2>nul
%ZIPPER_CMD% !ARGS! >nul 2>"!STDERR_FILE!"
if errorlevel 1 (
    findstr /i /c:"Unhandled exception" /c:"NullReferenceException" /c:"Exception:" "!STDERR_FILE!" >nul
    if not errorlevel 1 (
        echo [ ERROR ] FAIL: !DESC! ^(expected validation error, got crash^)
        type "!STDERR_FILE!"
        set /a FAILED+=1
    ) else (
        echo [ INFO ] PASS: !DESC!
        set /a PASSED+=1
    )
) else (
    echo [ ERROR ] FAIL: !DESC! ^(expected rejection^)
    set /a FAILED+=1
)
del /f /q "!STDERR_FILE!" 2>nul
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%" 2>nul
goto :eof

:assert_accepted
set "DESC=%~1"
set ARGS=%*
set ARGS=!ARGS:%1 =!
set "OUT_DIR=%SESSION_DIR%\out_!PASSED!_!FAILED!"
set "STDERR_FILE=%SESSION_DIR%\err_!PASSED!_!FAILED!.txt"
set ARGS=!ARGS:.\results\zi_test=%OUT_DIR%!
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%" 2>nul
%ZIPPER_CMD% !ARGS! >nul 2>"!STDERR_FILE!"
if not errorlevel 1 (
    echo [ INFO ] PASS: !DESC!
    set /a PASSED+=1
) else (
    echo [ ERROR ] FAIL: !DESC! ^(expected success^)
    type "!STDERR_FILE!"
    set /a FAILED+=1
)
del /f /q "!STDERR_FILE!" 2>nul
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%" 2>nul
goto :eof
