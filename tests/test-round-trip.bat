@echo off
setlocal enabledelayedexpansion

echo ========================================
echo Round-trip damage matrix tests
echo ========================================
echo.

set "TEST_DIR=.\results\zipper-round-trip-%RANDOM%"
set "REPO_ROOT=%~dp0.."
set "ZIPPER_PROJECT=%REPO_ROOT%\src\Zipper.csproj"
pushd "%REPO_ROOT%"
call "%~dp0_zipper-cli.bat"
popd

if "%ZIPPER_CMD%"=="" (
    echo Zipper binary not resolved. Exiting.
    exit /b 1
)

python3 --version >nul 2>&1 && set "PYCMD=python3"
if not defined PYCMD python --version >nul 2>&1 && set "PYCMD=python"
if not defined PYCMD (
    echo Python is required for round-trip verification.
    exit /b 1
)

where zbarimg >nul 2>&1
if errorlevel 1 (
    if /I "%GITHUB_ACTIONS%"=="true" (
        echo zbarimg is required on Linux/Windows CI for page identity checks.
        exit /b 1
    )
    echo [ SKIP ] zbarimg is not installed; QR identities will not be decoded locally.
    set "ZBAR_ARGS=--skip-zbar"
) else (
    set "ZBAR_ARGS="
)

echo Creating test directory: %TEST_DIR%
mkdir "%TEST_DIR%" >nul 2>&1
mkdir "%TEST_DIR%\gen" >nul 2>&1

echo Generating round-trip Production Set...
%ZIPPER_CMD% --type eml --count 20 --seed 42 --answer-key --duplicate-rate 20 --attachment-rate 30 --production-set --round-trip-identity --with-families --with-text --bates-prefix RT --output-path "%TEST_DIR%\gen"
if errorlevel 1 (
    echo Generation failed.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

set "PROD_DIR="
for /d /r "%TEST_DIR%\gen" %%D in (PRODUCTION_*) do (
    if exist "%%D\DATA\loadfile.dat" set "PROD_DIR=%%D"
)
if not defined PROD_DIR (
    echo Production Set was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Verifying clean delivery...
%PYCMD% "%REPO_ROOT%\tests\verify_round_trip.py" "%PROD_DIR%" %ZBAR_ARGS% --report "%TEST_DIR%\clean.json"
if errorlevel 1 (
    echo Clean delivery failed the round-trip check.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

for %%C in (native-content-swapped extracted-text-swapped page-image-swapped extracted-text-emptied native-truncated sent-time-shifted custodian-blanked attachment-reparented native-deleted dat-row-dropped) do (
    echo Fail check: %%C...
    %PYCMD% "%REPO_ROOT%\tests\damage_export.py" --class %%C --src "%PROD_DIR%" --dst "%TEST_DIR%\damage-%%C"
    if errorlevel 1 (
        echo Damage script failed for %%C.
        rmdir /s /q "%TEST_DIR%" 2>nul
        exit /b 1
    )
    %PYCMD% "%REPO_ROOT%\tests\verify_round_trip.py" "%TEST_DIR%\damage-%%C" --expected-class %%C %ZBAR_ARGS% --report "%TEST_DIR%\%%C.json"
    if errorlevel 1 (
        echo Checker did not name %%C.
        rmdir /s /q "%TEST_DIR%" 2>nul
        exit /b 1
    )
)

rmdir /s /q "%TEST_DIR%" 2>nul
echo Round-trip damage matrix tests passed.
exit /b 0
