@echo off
setlocal enabledelayedexpansion

echo ========================================
echo Shape Capture tests
echo ========================================
echo.

set "TEST_DIR=.\results\zipper-shape-capture-%RANDOM%"
set "REPO_ROOT=%~dp0.."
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
    echo Python is required for Shape Capture verification.
    exit /b 1
)

echo Creating test directory: %TEST_DIR%
mkdir "%TEST_DIR%" >nul 2>&1
pushd "%TEST_DIR%"

%PYCMD% -c "from pathlib import Path; col=chr(20); q=chr(254); row=lambda *f: col.join(q+x+q for x in f); Path('failing.dat').write_bytes((row('CONTROL NUMBER','FILE PATH')+'\r\n'+row('DOC00000001','AcmeCorpSecretClientName')+col+q+'PrivyWitnessExhibit'+q+'\r\n').encode('utf-8'))"
if errorlevel 1 (
    echo Failed to write fixture.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Capturing shape from failing delivery...
%ZIPPER_CMD% --capture-shape failing.dat --shape-output failing.shape.json
if errorlevel 1 (
    echo Capture failed.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
if not exist failing.shape.json (
    echo Shape File was not written.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

%ZIPPER_CMD% --capture-shape failing.dat --shape-output reminder.shape.json > capture-out.txt
findstr /C:"Shape Review" capture-out.txt >nul
if errorlevel 1 (
    echo Capture did not print the Shape Review reminder.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Checking Shape File for leaked source values...
%PYCMD% "%REPO_ROOT%\tests\check-shape-leaks.py" failing.dat failing.shape.json
if errorlevel 1 (
    echo Leak check failed on the Shape File.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Regeneration without Shape Review must fail...
%ZIPPER_CMD% --regenerate-from-shape failing.shape.json --seed 42 --output-path .\synthetic-denied
if not errorlevel 1 (
    echo Regeneration succeeded without Shape Review.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Regenerating synthetic delivery...
%ZIPPER_CMD% --regenerate-from-shape failing.shape.json --shape-reviewed --seed 42 --output-path .\synthetic
if errorlevel 1 (
    echo Regeneration failed.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

set "SYNTH="
for %%F in (.\synthetic\*) do set "SYNTH=%%F"
if not defined SYNTH (
    echo Synthetic delivery was not written.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

%PYCMD% "%REPO_ROOT%\tests\check-shape-leaks.py" failing.dat failing.shape.json "%SYNTH%"
if errorlevel 1 (
    echo Leak check failed on the regenerated delivery.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Default generation without shape flags still writes an Archive...
%ZIPPER_CMD% --type pdf --count 1 --seed 42 --output-path .\default-gen
if errorlevel 1 (
    echo Default generation failed.
    popd
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

popd
rmdir /s /q "%TEST_DIR%" 2>nul
echo Shape Capture tests passed.
exit /b 0
