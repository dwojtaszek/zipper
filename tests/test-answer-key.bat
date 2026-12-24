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

%PYCMD% "%REPO_ROOT%\tests\answer_key_matrix.py" "%TEST_DIR%" %ZIPPER_CMD%
if errorlevel 1 (
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Generating Answer Key archive...
%ZIPPER_CMD% --type eml --count 100 --seed 42 --answer-key --duplicate-rate 20 --attachment-rate 30 --with-collection-metadata --output-path "%TEST_DIR%"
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

echo Verifying duplicate groups, near misses, and search terms...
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

%PYCMD% -c "import json,sys; d=json.load(open(sys.argv[1],encoding='utf-8')); print(len(d['nearMisses']))" "%ANSWER_FILE%" > "%TEST_DIR%\near.txt"
set /p NEAR=<"%TEST_DIR%\near.txt"
if not "%NEAR%"=="6" (
    echo Expected 6 near misses, found %NEAR%
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

copy /y "%ANSWER_FILE%" "%TEST_DIR%\answer.orig.json" >nul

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
copy /y "%TEST_DIR%\answer.orig.json" "%ANSWER_FILE%" >nul

echo Fail check: adding a near miss to a duplicate group...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); d['duplicateGroups'][0]['copies'].append({'id':d['nearMisses'][0]['id'],'kind':'ExactCopy'}); json.dump(d, open(p,'w',encoding='utf-8'))" "%ANSWER_FILE%"
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if not errorlevel 1 (
    echo Checker accepted a near miss added to a duplicate group.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\answer.orig.json" "%ANSWER_FILE%" >nul

echo Fail check: deleting one document from a search-term list...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); d['searchTerms'][0]['documents'].pop(); json.dump(d, open(p,'w',encoding='utf-8'))" "%ANSWER_FILE%"
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if not errorlevel 1 (
    echo Checker accepted a truncated search-term list.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\answer.orig.json" "%ANSWER_FILE%" >nul

echo Fail check: swapping one member between two groups...
%PYCMD% -c "import json,sys; p=sys.argv[1]; d=json.load(open(p,encoding='utf-8')); g=[x for x in d['duplicateGroups'] if x['copies']]; a,b=g[0],g[1]; ac,bc=a['copies'].pop(),b['copies'].pop(); a['copies'].append(bc); b['copies'].append(ac); json.dump(d, open(p,'w',encoding='utf-8'))" "%ANSWER_FILE%"
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if not errorlevel 1 (
    echo Checker accepted swapped duplicate-group members.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\answer.orig.json" "%ANSWER_FILE%" >nul

set "DAT_FILE="
for %%F in ("%TEST_DIR%\*.dat") do set "DAT_FILE=%%F"
if not defined DAT_FILE (
    echo DAT Load File was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Fail check: blanking one grouped Dedupe Group ID in the DAT...
copy /y "%DAT_FILE%" "%TEST_DIR%\loadfile.orig.dat" >nul
%PYCMD% -c "from pathlib import Path; import sys; col,q='\x14','\xfe'; p=Path(sys.argv[1]); lines=p.read_text(encoding='utf-8').splitlines(); gi=[x.strip(q) for x in lines[0].split(col)].index('Dedupe Group ID'); rows=[l.split(col) for l in lines[1:]]; idx=next(i for i,r in enumerate(rows) if r[gi].strip(q)); rows[idx][gi]=q+q if rows[idx][gi].startswith(q) else ''; p.write_text('\n'.join([lines[0]]+[col.join(r) for r in rows])+'\n',encoding='utf-8')" "%DAT_FILE%"
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%ZIP_FILE%" "%ANSWER_FILE%"
if not errorlevel 1 (
    echo Checker accepted a DAT with a blank grouped Dedupe Group ID.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)
copy /y "%TEST_DIR%\loadfile.orig.dat" "%DAT_FILE%" >nul

echo Generating Answer Key PDF archive...
set "PDF_DIR=%TEST_DIR%\pdf"
mkdir "%PDF_DIR%" >nul 2>&1
%ZIPPER_CMD% --type pdf --count 1000 --seed 42 --answer-key --duplicate-rate 20 --with-text --output-path "%PDF_DIR%"
if errorlevel 1 (
    echo PDF generation failed.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

set "PDF_ZIP="
set "PDF_ANSWER="
for %%F in ("%PDF_DIR%\*.zip") do set "PDF_ZIP=%%F"
for %%F in ("%PDF_DIR%\*_answer_key.json") do set "PDF_ANSWER=%%F"
if not defined PDF_ZIP (
    echo PDF Archive was not written.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Verifying PDF duplicate groups and Extracted Text...
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%PDF_ZIP%" "%PDF_ANSWER%"
if errorlevel 1 (
    echo PDF checker rejected a valid Answer Key.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

%PYCMD% -c "import json,sys; d=json.load(open(sys.argv[1],encoding='utf-8')); print(sum(len(g['copies']) for g in d['duplicateGroups']))" "%PDF_ANSWER%" > "%TEST_DIR%\pdf-copies.txt"
set /p PDF_COPIES=<"%TEST_DIR%\pdf-copies.txt"
if not "%PDF_COPIES%"=="200" (
    echo Expected 200 extra PDF copies, found %PDF_COPIES%
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

echo Fail check: blanking one PDF Extracted Text entry...
%PYCMD% -c "import zipfile,sys; zin=zipfile.ZipFile(sys.argv[1]); zout=zipfile.ZipFile(sys.argv[2],'w'); infos=zin.infolist(); target=next(i.filename for i in infos if i.filename.replace('\\','/').lower().endswith('.txt') and '_attachment' not in i.filename.lower()); [zout.writestr(i, b'' if i.filename==target else zin.read(i)) for i in infos]; zin.close(); zout.close()" "%PDF_ZIP%" "%PDF_DIR%\blanked.zip"
%PYCMD% "%REPO_ROOT%\tests\verify_answer_key.py" "%PDF_DIR%\blanked.zip" "%PDF_ANSWER%"
if not errorlevel 1 (
    echo Checker accepted a PDF archive with blank Extracted Text.
    rmdir /s /q "%TEST_DIR%" 2>nul
    exit /b 1
)

rmdir /s /q "%TEST_DIR%" 2>nul
echo Answer Key tests passed.
exit /b 0
