@echo off
setlocal enabledelayedexpansion

echo ========================================
echo Answer Key tests
echo ========================================
echo.

set "TEST_DIR=.\results\zipper-answer-key-%RANDOM%"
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
    echo Python is required for Answer Key verification.
    exit /b 1
)

echo Creating test directory: %TEST_DIR%
mkdir "%TEST_DIR%" >nul 2>&1

echo Generating Answer Key archive...
%ZIPPER_CMD% --type eml --count 100 --seed 42 --answer-key --duplicate-rate 20 --attachment-rate 30 --output-path "%TEST_DIR%"
if errorlevel 1 (
    echo Generation failed.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

set "ZIP_FILE="
set "ANSWER_FILE="
for %%F in ("%TEST_DIR%\*.zip") do set "ZIP_FILE=%%F"
for %%F in ("%TEST_DIR%\*_answer_key.json") do set "ANSWER_FILE=%%F"

if not defined ZIP_FILE (
    echo Archive was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
if not defined ANSWER_FILE (
    echo Answer Key sidecar was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Verifying duplicate groups...
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if errorlevel 1 (
    echo Checker rejected a valid Answer Key.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

%PYCMD% -c "import json,sys; d=json.load(open(sys.argv[1],encoding='utf-8')); print(sum(len(g['copies']) for g in d['duplicateGroups']))" "%ANSWER_FILE%" > "%TEST_DIR%\copies.txt"
set /p COPIES=<"%TEST_DIR%\copies.txt"
if not "%COPIES%"=="20" (
    echo Expected 20 extra copies, found %COPIES%
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Fail check: dropping one copy from the Answer Key...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); g=next(x for x in d['duplicateGroups'] if x['copies']); g['copies'].pop(); json.dump(d, open(p,'w',encoding='utf-8'))" "%ANSWER_FILE%"
if errorlevel 1 (
    echo Failed to tamper with the Answer Key.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if not errorlevel 1 (
    echo Checker accepted a tampered Answer Key.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

rmdir /s /q "%TEST_DIR%" 2>nul
echo Answer Key tests passed.
exit /b 0
