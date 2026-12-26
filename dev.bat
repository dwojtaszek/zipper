@echo off
setlocal DisableDelayedExpansion

REM Smart local developer CLI wrapper for Zipper (Windows).
REM Delegates to Git Bash + dev.sh when available for diff-aware check/mutation/all/options,
REM and provides native Windows execution for build, test, lint, hooks, and E2E.

set "REPO_ROOT=%~dp0"
pushd "%REPO_ROOT%"

set "COMMAND=%~1"
set "_SHIFT_CMD=1"
if "%COMMAND%"=="" (
    set "COMMAND=check"
    set "_SHIFT_CMD=0"
)

if "%COMMAND%"=="-h" goto :usage_ok
if "%COMMAND%"=="--help" goto :usage_ok
if "%COMMAND%"=="help" goto :usage_ok

set "_FIRST_CHAR=%COMMAND:~0,1%"
if "%_FIRST_CHAR%"=="-" (
    set "COMMAND=check"
    set "_SHIFT_CMD=0"
)

set "_KNOWN_CMD=0"
for %%C in (check test e2e mutation formal lint sonar hooks all help) do (
    if "%COMMAND%"=="%%C" set "_KNOWN_CMD=1"
)
if "%_KNOWN_CMD%"=="0" (
    echo Error: Unknown command '%COMMAND%'. 1>&2
    call :print_usage 1>&2
    popd
    exit /b 1
)

REM Delegate check/mutation/formal/all/lint/sonar only to a Bash that can open dev.sh (e.g. Git Bash, not WSL).
for %%B in (check mutation formal all lint sonar) do (
    if "%COMMAND%"=="%%B" goto :try_delegate_bash
)
goto :after_bash_check

:try_delegate_bash
set "_BASH_BIN="
for /f "eol=? delims=" %%I in ('where bash 2^>nul') do (
    if not defined _BASH_BIN (
        if /i not "%%~fI"=="%SystemRoot%\System32\bash.exe" call :probe_bash "%%~fI"
    )
)
if not defined _BASH_BIN (
    for %%G in ("%ProgramFiles%\Git\bin\bash.exe" "%ProgramFiles(x86)%\Git\bin\bash.exe" "%LocalAppData%\Programs\Git\bin\bash.exe") do (
        if not defined _BASH_BIN (
            if exist "%%~G" call :probe_bash "%%~G"
        )
    )
)
if defined _BASH_BIN goto :delegate_bash
goto :after_bash_check

:probe_bash
"%~1" -c "test -f \"$1\"" _ "%REPO_ROOT%dev.sh" >nul 2>&1
if %ERRORLEVEL% equ 0 set "_BASH_BIN=%~1"
exit /b 0

:after_bash_check

REM Parse options for native Windows commands and fallback paths
set "BASE_REF=main"
if defined DEV_BASE_REF set "BASE_REF=%DEV_BASE_REF%"
set "EXPLICIT_BASE=0"
if defined DEV_BASE_REF set "EXPLICIT_BASE=1"
set "DRY_RUN=0"
set "FULL_E2E=0"
set "ALL_TESTS=0"
set "FILES_OVERRIDE="
set "EXTRA_ARGS="
set "_STEP_EXTRA="
set "_COMMIT_SUFFIX=^{commit}"

if "%_SHIFT_CMD%"=="1" shift

:parse_args
if "%~1"=="" goto :args_done
if "%~1"=="-h" goto :usage_ok
if "%~1"=="--help" goto :usage_ok
if "%~1"=="--base" goto :take_base
if "%~1"=="--files" goto :take_files
if "%~1"=="--dry-run" (
    set "DRY_RUN=1"
    shift
    goto :parse_args
)
if "%~1"=="--full" (
    set "FULL_E2E=1"
    shift
    goto :parse_args
)
if "%~1"=="--all" (
    set "ALL_TESTS=1"
    shift
    goto :parse_args
)
REM Capture args with delayed expansion off so `!` in values like
REM VSTest's --filter "FullyQualifiedName!~Slow" survives without setlocal nesting.
if defined EXTRA_ARGS goto :append_extra_arg
set EXTRA_ARGS=%1
shift
goto :parse_args

:append_extra_arg
set EXTRA_ARGS=%EXTRA_ARGS% %1
shift
goto :parse_args

:take_base
if "%~2"=="" goto :missing_base
call :is_switch "%~2"
if %ERRORLEVEL% equ 0 goto :missing_base
set "BASE_REF=%~2"
set "EXPLICIT_BASE=1"
shift
shift
goto :parse_args

:missing_base
echo Error: --base requires a Git ref argument 1>&2
popd
exit /b 1

:take_files
if "%~2"=="" goto :missing_files
call :is_switch "%~2"
if %ERRORLEVEL% equ 0 goto :missing_files
set "FILES_OVERRIDE=%~2"
shift
shift
goto :parse_args

:missing_files
echo Error: --files requires a comma-separated file list 1>&2
popd
exit /b 1

:args_done
setlocal EnableDelayedExpansion

if "%COMMAND%"=="hooks" (
    set "_STEP_LABEL=Sync local Git hooks"
    call :run_step call "%REPO_ROOT%setup-hook.bat"
    set "EXIT_CODE=!ERRORLEVEL!"
    popd
    exit /b !EXIT_CODE!
)

if "%COMMAND%"=="mutation" (
    echo Warning: 'mutation' smoke requires Git Bash ^(bash on PATH^); skipping mutation smoke on Windows without bash. 1>&2
    popd
    exit /b 0
)

if "%COMMAND%"=="formal" (
    echo Warning: 'formal' checks require Git Bash ^(bash on PATH^); skipping formal checks on Windows without bash. 1>&2
    popd
    exit /b 0
)

if "%COMMAND%"=="sonar" (
    set "_STEP_LABEL=Query SonarCloud quality gate"
    set "_STEP_EXTRA=!EXTRA_ARGS!"
    call :run_step python "%REPO_ROOT%.github\scripts\check-sonar.py"
    set "EXIT_CODE=!ERRORLEVEL!"
    set "_STEP_EXTRA="
    popd
    exit /b !EXIT_CODE!
)

if "%COMMAND%"=="check" (
    echo Warning: Git Bash not found; falling back to native Windows verification gates. 1>&2
    goto :run_check_native
)

if "%COMMAND%"=="all" (
    echo Warning: Git Bash not found; falling back to native Windows verification gates. 1>&2
    goto :run_all_native
)

if "%COMMAND%"=="test" (
    set "_STEP_LABEL=Build solution (Release)"
    call :run_step dotnet build zipper.sln -c Release
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    set "_STEP_LABEL=Run unit + property tests"
    set "_STEP_EXTRA=!EXTRA_ARGS!"
    call :run_step dotnet test src\Zipper.Tests\Zipper.Tests.csproj --no-build -c Release
    set "EXIT_CODE=!ERRORLEVEL!"
    set "_STEP_EXTRA="
    if !EXIT_CODE! neq 0 ( popd & exit /b !EXIT_CODE! )
    if "!ALL_TESTS!"=="1" (
        set "_STEP_LABEL=Run Roslyn analyzer tests"
        call :run_step dotnet test src\Zipper.Analyzers.Tests\Zipper.Analyzers.Tests.csproj --no-build -c Release
        if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    )
    popd
    exit /b 0
)

if "%COMMAND%"=="e2e" (
    set "_STEP_LABEL=Build solution (Release)"
    call :run_step dotnet build zipper.sln -c Release
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    if not "!DRY_RUN!"=="1" (
        call "%REPO_ROOT%tests\_zipper-cli.bat"
        if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    )
    if "!FULL_E2E!"=="1" (
        set "_STEP_LABEL=Run full E2E suite"
        call :run_step call "%REPO_ROOT%tests\run-tests.bat"
    ) else (
        set "_STEP_LABEL=Run basic E2E smoke"
        call :run_step call "%REPO_ROOT%tests\run-e2e-basic.bat"
    )
    set "EXIT_CODE=!ERRORLEVEL!"
    popd
    exit /b !EXIT_CODE!
)

if "%COMMAND%"=="lint" (
    echo Warning: Git Bash not found; running dotnet format only ^(skipping ruff and shellcheck^). 1>&2
    set "_STEP_LABEL=Verify code formatting"
    call :run_step dotnet format --verify-no-changes zipper.sln
    set "EXIT_CODE=!ERRORLEVEL!"
    popd
    exit /b !EXIT_CODE!
)

:run_check_native
set "NEED_BUILD=0"
set "NEED_FORMAT=0"
set "NEED_UNIT_TESTS=0"
set "NEED_DOCS_DRIFT=0"
set "NEED_ANALYZER_TESTS=0"
set "NEED_E2E_SMOKE=0"
set "NEED_CI_TESTS=0"
set "NEED_PYTHON_LINT=0"
set "NEED_COMPLEXITY=0"
set "NEED_RUNNER_TESTS=0"
set "NEED_FORMAL=0"
set "_FILE_COUNT=0"
set "_NORMALIZED_FILES="
set "_HAS_RUNNER_FILE=0"
set "_HAS_NON_RUNNER_OR_DOC=0"

if defined FILES_OVERRIDE (
    set "_REM=!FILES_OVERRIDE!"
    goto :split_files_loop
)

git rev-parse --is-inside-work-tree >nul 2>&1
if !ERRORLEVEL! neq 0 (
    if exist "%REPO_ROOT%.git" (
        git rev-parse --is-inside-work-tree
        popd
        exit /b 1
    )
    goto :run_all_native
)

set "_BASE_COMMIT="
git rev-parse --verify "!BASE_REF!!_COMMIT_SUFFIX!" >nul 2>&1
if !ERRORLEVEL! equ 0 (
    set "_BASE_COMMIT=!BASE_REF!"
) else (
    git rev-parse --verify "origin/!BASE_REF!!_COMMIT_SUFFIX!" >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        set "_BASE_COMMIT=origin/!BASE_REF!"
    ) else if "!EXPLICIT_BASE!"=="0" (
        git rev-parse --verify "HEAD~1!_COMMIT_SUFFIX!" >nul 2>&1
        if !ERRORLEVEL! equ 0 (
            echo Warning: Default base ref '!BASE_REF!' not found; falling back to 'HEAD~1'. 1>&2
            set "_BASE_COMMIT=HEAD~1"
        ) else (
            git rev-parse --verify "HEAD!_COMMIT_SUFFIX!" >nul 2>&1
            if !ERRORLEVEL! equ 0 (
                echo Warning: Default base ref '!BASE_REF!' not found; falling back to 'HEAD'. 1>&2
                set "_BASE_COMMIT=HEAD"
            )
        )
    )
)

if not defined _BASE_COMMIT (
    echo Error: Cannot resolve base ref '!BASE_REF!' ^(checked '!BASE_REF!' and 'origin/!BASE_REF!'^). 1>&2
    popd
    exit /b 1
)

set "_CHANGED_TMP=%TEMP%\zipper-dev-files-%RANDOM%-%TIME:~6,2%.tmp"
git diff --name-only --no-renames "!_BASE_COMMIT!...HEAD" > "!_CHANGED_TMP!"
if !ERRORLEVEL! neq 0 ( del /q "!_CHANGED_TMP!" >nul 2>&1 & popd & exit /b 1 )
git diff --cached --name-only --no-renames >> "!_CHANGED_TMP!"
if !ERRORLEVEL! neq 0 ( del /q "!_CHANGED_TMP!" >nul 2>&1 & popd & exit /b 1 )
git diff --name-only --no-renames >> "!_CHANGED_TMP!"
if !ERRORLEVEL! neq 0 ( del /q "!_CHANGED_TMP!" >nul 2>&1 & popd & exit /b 1 )
git ls-files --others --exclude-standard >> "!_CHANGED_TMP!"
if !ERRORLEVEL! neq 0 ( del /q "!_CHANGED_TMP!" >nul 2>&1 & popd & exit /b 1 )

setlocal DisableDelayedExpansion
for /f "usebackq eol=? delims=" %%F in ("%_CHANGED_TMP%") do (
    set "_RAW_F=%%~F"
    call :classify_file
)
del /q "%_CHANGED_TMP%" >nul 2>&1
goto :finish_classify_loop

:split_files_loop
setlocal DisableDelayedExpansion
set "_REM=%FILES_OVERRIDE%"
:split_files_next
if not defined _REM goto :finish_classify_loop
set "_NEXT_REM="
for /f "eol=? tokens=1* delims=," %%A in ("%_REM%") do (
    set "_RAW_F="
    for /f "eol=? tokens=* delims= " %%S in ("%%~A") do set "_RAW_F=%%S"
    if defined _RAW_F call :classify_file
    set "_NEXT_REM=%%B"
)
set "_REM=%_NEXT_REM%"
goto :split_files_next

:finish_classify_loop
REM Escape `!` before returning to the delayed-expansion scope, otherwise the
REM transfer below consumes it and paths like `src/Cash!Flow.cs` are corrupted.
set "_NORMALIZED_FILES_ESC=%_NORMALIZED_FILES%"
set "_NORMALIZED_FILES_ESC=%_NORMALIZED_FILES_ESC:!=^^!%"
endlocal & (
    set "NEED_BUILD=%NEED_BUILD%"
    set "NEED_FORMAT=%NEED_FORMAT%"
    set "NEED_UNIT_TESTS=%NEED_UNIT_TESTS%"
    set "NEED_DOCS_DRIFT=%NEED_DOCS_DRIFT%"
    set "NEED_ANALYZER_TESTS=%NEED_ANALYZER_TESTS%"
    set "NEED_E2E_SMOKE=%NEED_E2E_SMOKE%"
    set "NEED_CI_TESTS=%NEED_CI_TESTS%"
    set "NEED_PYTHON_LINT=%NEED_PYTHON_LINT%"
    set "NEED_COMPLEXITY=%NEED_COMPLEXITY%"
    set "NEED_RUNNER_TESTS=%NEED_RUNNER_TESTS%"
    set "NEED_FORMAL=%NEED_FORMAL%"
    set "_HAS_RUNNER_FILE=%_HAS_RUNNER_FILE%"
    set "_HAS_NON_RUNNER_OR_DOC=%_HAS_NON_RUNNER_OR_DOC%"
    set "_FILE_COUNT=%_FILE_COUNT%"
    set "_NORMALIZED_FILES=%_NORMALIZED_FILES_ESC%"
)

:execute_check_native
set "_STEP_LABEL=Validate knowledge graph and show change impact"
call :run_step python "%REPO_ROOT%tools\knowledge.py" --check --paths <nul
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
if "!_FILE_COUNT!"=="0" (
    echo [dev] No changed files detected relative to '!BASE_REF!'. Nothing to run.
    popd
    exit /b 0
)

if "!_HAS_RUNNER_FILE!"=="1" (
    if "!_HAS_NON_RUNNER_OR_DOC!"=="0" (
        set "NEED_RUNNER_TESTS=1"
        set "NEED_DOCS_DRIFT=1"
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
)

if "!NEED_UNIT_TESTS!"=="1" set "NEED_DOCS_DRIFT=0"

if "!NEED_CI_TESTS!"=="1" (
    call :run_ci_tests
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_PYTHON_LINT!"=="1" (
    call :run_python_lint
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_RUNNER_TESTS!"=="1" (
    call :run_runner_tests
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_COMPLEXITY!"=="1" (
    where python >nul 2>&1
    if !ERRORLEVEL! equ 0 (
        if exist "%REPO_ROOT%.github\scripts\check-complexity.py" (
            if defined FILES_OVERRIDE (
                set "_STEP_LABEL=Check diff complexity"
                call :run_step python "%REPO_ROOT%.github\scripts\check-complexity.py" --files "!_NORMALIZED_FILES!"
            ) else (
                set "_STEP_LABEL=Check diff complexity"
                call :run_step python "%REPO_ROOT%.github\scripts\check-complexity.py" --base "!_BASE_COMMIT!"
            )
            if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
        )
    ) else (
        echo Warning: python not found on PATH; skipping diff complexity. 1>&2
    )
)

set "_DO_BUILD=0"
if "!NEED_BUILD!"=="1" set "_DO_BUILD=1"
if "!NEED_UNIT_TESTS!"=="1" set "_DO_BUILD=1"
if "!NEED_DOCS_DRIFT!"=="1" set "_DO_BUILD=1"
if "!NEED_ANALYZER_TESTS!"=="1" set "_DO_BUILD=1"
if "!NEED_E2E_SMOKE!"=="1" set "_DO_BUILD=1"

if "!_DO_BUILD!"=="1" (
    set "_STEP_LABEL=Build solution (Release)"
    call :run_step dotnet build zipper.sln -c Release
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_FORMAT!"=="1" (
    set "_STEP_LABEL=Verify code formatting"
    call :run_step dotnet format --verify-no-changes zipper.sln --no-restore
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_DOCS_DRIFT!"=="1" (
    set "_STEP_LABEL=Run DocsDriftTests"
    call :run_step dotnet test src\Zipper.Tests\Zipper.Tests.csproj --no-build -c Release --filter "FullyQualifiedName~DocsDriftTests"
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_UNIT_TESTS!"=="1" (
    set "_STEP_LABEL=Run unit + property tests"
    call :run_step dotnet test src\Zipper.Tests\Zipper.Tests.csproj --no-build -c Release
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_ANALYZER_TESTS!"=="1" (
    set "_STEP_LABEL=Run Roslyn analyzer tests"
    call :run_step dotnet test src\Zipper.Analyzers.Tests\Zipper.Analyzers.Tests.csproj --no-build -c Release
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)

if "!NEED_FORMAL!"=="1" (
    echo Warning: 'formal' checks require Git Bash ^(bash on PATH^); skipping formal model checks. 1>&2
)

if "!NEED_E2E_SMOKE!"=="1" (
    if not "!DRY_RUN!"=="1" (
        call "%REPO_ROOT%tests\_zipper-cli.bat"
        if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    )
    set "_STEP_LABEL=Run basic E2E smoke"
    call :run_step call "%REPO_ROOT%tests\run-e2e-basic.bat"
    set "EXIT_CODE=!ERRORLEVEL!"
    popd
    exit /b !EXIT_CODE!
)

popd
exit /b 0

:run_all_native
set "_STEP_LABEL=Validate knowledge graph"
call :run_step python "%REPO_ROOT%tools\knowledge.py" --check
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
call :run_ci_tests
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
call :run_runner_tests
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
call :run_python_lint
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
where python >nul 2>&1
if !ERRORLEVEL! equ 0 (
    if exist "%REPO_ROOT%.github\scripts\check-complexity.py" (
        set "_STEP_LABEL=Check diff complexity"
        call :run_step python "%REPO_ROOT%.github\scripts\check-complexity.py" --base "!BASE_REF!"
        if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
    )
)
set "_STEP_LABEL=Build solution (Release)"
call :run_step dotnet build zipper.sln -c Release
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
set "_STEP_LABEL=Verify code formatting"
call :run_step dotnet format --verify-no-changes zipper.sln --no-restore
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
set "_STEP_LABEL=Run unit + property tests"
call :run_step dotnet test src\Zipper.Tests\Zipper.Tests.csproj --no-build -c Release
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
set "_STEP_LABEL=Run Roslyn analyzer tests"
call :run_step dotnet test src\Zipper.Analyzers.Tests\Zipper.Analyzers.Tests.csproj --no-build -c Release
if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
if not "!DRY_RUN!"=="1" (
    call "%REPO_ROOT%tests\_zipper-cli.bat"
    if !ERRORLEVEL! neq 0 ( popd & exit /b !ERRORLEVEL! )
)
set "_STEP_LABEL=Run basic E2E smoke"
call :run_step call "%REPO_ROOT%tests\run-e2e-basic.bat"
set "EXIT_CODE=!ERRORLEVEL!"
popd
exit /b !EXIT_CODE!

:delegate_bash
if "%_SHIFT_CMD%"=="1" (
    call :validate_delegated_args %*
) else (
    call :validate_delegated_args check %*
)
if %ERRORLEVEL% neq 0 ( popd & exit /b 1 )
"%_BASH_BIN%" "%REPO_ROOT%dev.sh" %*
set "EXIT_CODE=%ERRORLEVEL%"
popd
exit /b %EXIT_CODE%

:validate_delegated_args
shift
:validate_delegated_loop
if "%~1"=="" exit /b 0
if "%~1"=="--files" goto :validate_delegated_files
shift
goto :validate_delegated_loop

:validate_delegated_files
if "%~2"=="" goto :missing_files_sub
call :is_switch "%~2"
if %ERRORLEVEL% equ 0 goto :missing_files_sub
shift
shift
goto :validate_delegated_loop

:missing_files_sub
echo Error: --files requires a comma-separated file list 1>&2
exit /b 1

:classify_file
REM Path-to-gate map; bash-only gates are omitted on Windows, so over-running is safe.
if not "%~1"=="" set "_RAW_F=%~1"
setlocal EnableDelayedExpansion
set "_F=!_RAW_F!"
if not defined _F (
    endlocal
    exit /b 0
)
set "_F=!_F:\=/!"
:strip_dot_slash
if "!_F:~0,2!"=="./" (
    set "_F=!_F:~2!"
    if not defined _F (
        endlocal
        exit /b 0
    )
    goto :strip_dot_slash
)
set /a "_FILE_COUNT+=1"

set "_HAS_DOTDOT=0"
if "!_F!"==".." set "_HAS_DOTDOT=1"
if not "!_F:/../=!"=="!_F!" set "_HAS_DOTDOT=1"
if /i "!_F:~0,3!"=="../" set "_HAS_DOTDOT=1"
if /i "!_F:~-3!"=="/.." set "_HAS_DOTDOT=1"
if "!_HAS_DOTDOT!"=="1" (
    call :resolve_dotdot
    if !ERRORLEVEL! neq 0 (
        set "_HAS_NON_RUNNER_OR_DOC=1"
        set "NEED_BUILD=1"
        set "NEED_UNIT_TESTS=1"
        goto :classify_done
    )
    set "_F=!_RESOLVED_REL!"
)
if defined FILES_OVERRIDE (
    if defined _NORMALIZED_FILES (
        set "_NORMALIZED_FILES=!_NORMALIZED_FILES!,!_F!"
    ) else (
        set "_NORMALIZED_FILES=!_F!"
    )
)

set "_IS_DOC=0"
if /i "!_F:~0,5!"=="docs/" set "_IS_DOC=1"
if /i "!_F!"=="CHANGELOG" set "_IS_DOC=1"
if /i "!_F:~-3!"==".md" (
    if /i not "!_F!"==".zipper-runner/AGENT_PREFERENCES.md" set "_IS_DOC=1"
)
if /i "!_F:~-9!"==".markdown" set "_IS_DOC=1"
if "!_IS_DOC!"=="1" (
    set "NEED_DOCS_DRIFT=1"
    goto :classify_done
)

if /i "!_F:~0,15!"==".zipper-runner/" (
    set "_HAS_RUNNER_FILE=1"
    set "NEED_RUNNER_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".py" (
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)

set "_HAS_NON_RUNNER_OR_DOC=1"

if /i "!_F:~0,21!"=="src/Zipper.Analyzers/" (
    set "NEED_BUILD=1"
    set "NEED_FORMAT=1"
    set "NEED_ANALYZER_TESTS=1"
    if /i "!_F:~-3!"==".cs" set "NEED_COMPLEXITY=1"
    goto :classify_done
)
if /i "!_F:~0,27!"=="src/Zipper.Analyzers.Tests/" (
    set "NEED_BUILD=1"
    set "NEED_FORMAT=1"
    set "NEED_ANALYZER_TESTS=1"
    goto :classify_done
)
if /i "!_F:~0,17!"=="src/Zipper.Tests/" (
    set "NEED_BUILD=1"
    set "NEED_FORMAT=1"
    set "NEED_UNIT_TESTS=1"
    goto :classify_done
)
if /i "!_F:~0,4!"=="src/" (
    set "NEED_BUILD=1"
    set "NEED_FORMAT=1"
    set "NEED_UNIT_TESTS=1"
    if /i "!_F:~-3!"==".cs" (
        set "NEED_E2E_SMOKE=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)

for %%P in (Directory.Build.props .editorconfig zipper.sln BannedSymbols.txt BannedSyntaxes.txt global.json) do (
    if /i "!_F!"=="%%P" (
        set "NEED_BUILD=1"
        set "NEED_FORMAT=1"
        set "NEED_UNIT_TESTS=1"
        set "NEED_ANALYZER_TESTS=1"
        goto :classify_done
    )
)

if /i "!_F:~0,9!"=="tests/ci/" (
    set "NEED_CI_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".py" (
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)
if /i "!_F:~0,11!"=="tests/perf/" (
    set "NEED_CI_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".py" (
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)
if /i "!_F:~0,13!"=="specs/formal/" (
    set "NEED_FORMAL=1"
    goto :classify_done
)
if /i "!_F:~0,21!"=="tools/ephyra-harness/" (
    set "NEED_CI_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".rs" set "NEED_COMPLEXITY=1"
    if /i "!_F:~-5!"==".toml" set "NEED_COMPLEXITY=1"
    if /i "!_F!"=="tools/ephyra-harness/Cargo.lock" set "NEED_COMPLEXITY=1"
    goto :classify_done
)
if /i "!_F:~0,6!"=="tools/" (
    set "NEED_CI_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".py" (
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)
if /i "!_F:~0,8!"==".github/" (
    set "NEED_CI_TESTS=1"
    set "NEED_DOCS_DRIFT=1"
    if /i "!_F:~-3!"==".py" (
        set "NEED_PYTHON_LINT=1"
        set "NEED_COMPLEXITY=1"
    )
    goto :classify_done
)
for %%P in (dev.sh dev.bat setup-hook.sh setup-hook.bat) do (
    if /i "!_F!"=="%%P" (
        set "NEED_CI_TESTS=1"
        set "NEED_DOCS_DRIFT=1"
        goto :classify_done
    )
)
if /i "!_F:~0,6!"=="tests/" (
    set "NEED_DOCS_DRIFT=1"
    for %%T in (tests/wait-for-reviews.sh tests/test-unified-workflow.sh tests/test-unified-workflow.bat tests/test-artifact-handling.sh tests/test-ci-build-props.sh) do (
        if /i "!_F!"=="%%T" set "NEED_CI_TESTS=1"
    )
    if /i "!_F:~0,15!"=="tests/validate-" (
        if /i "!_F:~-3!"==".sh" set "NEED_CI_TESTS=1"
        if /i "!_F:~-4!"==".bat" set "NEED_CI_TESTS=1"
    )
    if /i "!_F:~-3!"==".py" set "NEED_PYTHON_LINT=1"
    goto :classify_done
)
if /i "!_F!"==".pi-lens.json" goto :classify_done
if /i "!_F!"=="ruff.toml" (
    set "NEED_PYTHON_LINT=1"
    goto :classify_done
)

set "NEED_BUILD=1"
set "NEED_UNIT_TESTS=1"

:classify_done
endlocal & (
    set "NEED_BUILD=%NEED_BUILD%"
    set "NEED_FORMAT=%NEED_FORMAT%"
    set "NEED_UNIT_TESTS=%NEED_UNIT_TESTS%"
    set "NEED_DOCS_DRIFT=%NEED_DOCS_DRIFT%"
    set "NEED_ANALYZER_TESTS=%NEED_ANALYZER_TESTS%"
    set "NEED_E2E_SMOKE=%NEED_E2E_SMOKE%"
    set "NEED_CI_TESTS=%NEED_CI_TESTS%"
    set "NEED_PYTHON_LINT=%NEED_PYTHON_LINT%"
    set "NEED_COMPLEXITY=%NEED_COMPLEXITY%"
    set "NEED_RUNNER_TESTS=%NEED_RUNNER_TESTS%"
    set "NEED_FORMAL=%NEED_FORMAL%"
    set "_HAS_RUNNER_FILE=%_HAS_RUNNER_FILE%"
    set "_HAS_NON_RUNNER_OR_DOC=%_HAS_NON_RUNNER_OR_DOC%"
    set "_FILE_COUNT=%_FILE_COUNT%"
    set "_NORMALIZED_FILES=%_NORMALIZED_FILES%"
)
exit /b 0

:run_ci_tests
where python >nul 2>&1
if %ERRORLEVEL% equ 0 (
    set "_STEP_LABEL=Run CI workflow contract tests"
    call :run_step python -m unittest discover -s tests\ci -p "test_*.py"
    exit /b !ERRORLEVEL!
) else (
    echo Warning: python not found on PATH; skipping CI workflow contract tests. 1>&2
)
exit /b 0

:run_python_lint
where ruff >nul 2>&1
if %ERRORLEVEL% equ 0 (
    set "_STEP_LABEL=Run Python lint (ruff)"
    call :run_step ruff check
    exit /b !ERRORLEVEL!
) else (
    echo Warning: ruff not found on PATH; skipping local Python lint. 1>&2
)
exit /b 0

:run_runner_tests
where python >nul 2>&1
if %ERRORLEVEL% equ 0 (
    set "_STEP_LABEL=Run zipper-runner tests"
    call :run_step python -m unittest discover -s .zipper-runner\tests -p "test_*.py"
    exit /b !ERRORLEVEL!
) else (
    echo Warning: python not found on PATH; skipping zipper-runner tests. 1>&2
)
exit /b 0

:resolve_dotdot
set "_RESOLVED_REL="
for /f "eol=? tokens=1* delims=*" %%A in ("x!_F!x") do if not "%%B"=="" exit /b 1
if not "!_F:?=!"=="!_F!" exit /b 1
for %%Z in ("%REPO_ROOT%.") do set "_REPO_ABS=%%~fZ"
set "_JOIN=%_REPO_ABS%\!_F!"
set "_ABS_F="
for %%R in ("!_JOIN!") do set "_ABS_F=%%~fR"
if not defined _ABS_F exit /b 1
set "_CHECK=|:|!_ABS_F!"
set "_PRE=|:|!_REPO_ABS!\"
set "_AFTER="
for /f "eol=? delims=" %%S in ("!_PRE!") do set "_AFTER=!_CHECK:%%S=!"
if not defined _AFTER exit /b 1
if /i "!_AFTER!"=="!_CHECK!" exit /b 1
set "_RESOLVED_REL=!_AFTER:\=/!"
exit /b 0

:is_switch
REM Succeeds when %1 is a recognized option, so option values are not
REM mistaken for a missing argument.
if "%~1"=="--base" exit /b 0
if "%~1"=="--files" exit /b 0
if "%~1"=="--dry-run" exit /b 0
if "%~1"=="--full" exit /b 0
if "%~1"=="--all" exit /b 0
if "%~1"=="-h" exit /b 0
if "%~1"=="--help" exit /b 0
exit /b 1

:run_step
REM `%*` re-expands the caller's arguments; with delayed expansion on, a
REM literal `!` in VSTest filters (FullyQualifiedName!~Slow) would be eaten.
setlocal DisableDelayedExpansion
if not "%DRY_RUN%"=="1" goto :run_step_execute
if defined _STEP_EXTRA goto :run_step_dry_extra
echo [dry-run] %_STEP_LABEL% -^> %*
endlocal
exit /b 0

:run_step_dry_extra
echo [dry-run] %_STEP_LABEL% -^> %* %_STEP_EXTRA%
endlocal
exit /b 0

:run_step_execute
echo ==^> [dev] %_STEP_LABEL%
set "_STEP_INVOKE_EXTRA="
if defined _STEP_EXTRA set "_STEP_INVOKE_EXTRA=%_STEP_EXTRA%"
REM Bare `%*` transfers control permanently to .cmd/.bat shims. Resolve the
REM command and use `call` for those so the dispatcher resumes afterward.
set "_STEP_TARGET=%~1"
if /i "%_STEP_TARGET%"=="call" goto :run_step_exec_direct
if /i "%~x1"==".cmd" goto :run_step_exec_call
if /i "%~x1"==".bat" goto :run_step_exec_call
set "_STEP_RESOLVED="
if not "%~x1"=="" set "_STEP_RESOLVED=%_STEP_TARGET%"
if not defined _STEP_RESOLVED for /f "delims=" %%P in ('where "%_STEP_TARGET%" 2^>nul') do if not defined _STEP_RESOLVED set "_STEP_RESOLVED=%%P"
if /i "%_STEP_RESOLVED:~-4%"==".cmd" goto :run_step_exec_call
if /i "%_STEP_RESOLVED:~-4%"==".bat" goto :run_step_exec_call

:run_step_exec_direct
%* %_STEP_INVOKE_EXTRA%
set "_STEP_EXIT=%ERRORLEVEL%"
endlocal & exit /b %_STEP_EXIT%

:run_step_exec_call
call %* %_STEP_INVOKE_EXTRA%
set "_STEP_EXIT=%ERRORLEVEL%"
endlocal & exit /b %_STEP_EXIT%

:print_usage
echo Usage: dev.bat [check^|test^|e2e^|mutation^|formal^|lint^|sonar^|hooks^|all^|help] [options]
echo Options: --base ^<ref^>  --files "<list>"  --dry-run  --full  --all  -h/--help
echo   Quote the comma-separated --files list on Windows: cmd splits unquoted commas into separate arguments.
exit /b 0

:usage_ok
call :print_usage
popd
exit /b 0
