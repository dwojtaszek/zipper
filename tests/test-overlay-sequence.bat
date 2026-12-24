@echo off
setlocal enabledelayedexpansion

echo ========================================
echo Overlay Sequence tests
echo ========================================
echo.

set "TEST_DIR=.\results\zipper-overlay-sequence-%RANDOM%"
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
    echo Python is required for Overlay Sequence verification.
    exit /b 1
)

if not exist ".\results" mkdir ".\results"

echo Generating Overlay Sequence...
%ZIPPER_CMD% --overlay-sequence --seed 42 --output-path "%TEST_DIR%"
if errorlevel 1 (
    echo Generation failed.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

if not exist "%TEST_DIR%\expected-end-states.json" (
    echo Overlay Sequence files were not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
if not exist "%TEST_DIR%\00-first-load.dat" (
    echo Overlay Sequence load file was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Pass check: SQLite oracle matches every field and rejects planted errors...
%PYCMD% "%REPO_ROOT%\tests\verify_overlay_oracle.py" "%TEST_DIR%"
if errorlevel 1 (
    echo Oracle rejected a valid Overlay Sequence.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

copy /y "%TEST_DIR%\expected-end-states.json" "%TEST_DIR%\expected-end-states.json.orig" >nul

echo Fail check: one field differs without being a planted bad record...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); d['steps'][-1]['documents']['DOC00000001']['Subject']='TAMPERED'; json.dump(d, open(p,'w',encoding='utf-8'))" "%TEST_DIR%\expected-end-states.json"
%PYCMD% "%REPO_ROOT%\tests\verify_overlay_oracle.py" "%TEST_DIR%"
if not errorlevel 1 (
    echo Oracle accepted a tampered expected end state.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\expected-end-states.json.orig" "%TEST_DIR%\expected-end-states.json" >nul

echo Fail check: planted shared Overlay Identifier silently treated as a load...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); d['errorProbes'][0]['overlayIdentifier']='Control Number'; d['errorProbes'][0]['identifier']='DOC00000004'; json.dump(d, open(p,'w',encoding='utf-8'))" "%TEST_DIR%\expected-end-states.json"
%PYCMD% "%REPO_ROOT%\tests\verify_overlay_oracle.py" "%TEST_DIR%"
if not errorlevel 1 (
    echo Oracle accepted a planted bad record as a successful overlay.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\expected-end-states.json.orig" "%TEST_DIR%\expected-end-states.json" >nul

echo Closed flag set: --answer-key is rejected...
%ZIPPER_CMD% --overlay-sequence --seed 42 --answer-key --output-path "%TEST_DIR%\with-ak"
if not errorlevel 1 (
    echo --overlay-sequence accepted --answer-key.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Default generation without --overlay-sequence still requires --type...
%ZIPPER_CMD% --count 1 --output-path "%TEST_DIR%\default-run"
if not errorlevel 1 (
    echo Default generation omitted --type unexpectedly.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

rmdir /s /q "%TEST_DIR%" 2>nul
echo Overlay Sequence tests passed.
exit /b 0
