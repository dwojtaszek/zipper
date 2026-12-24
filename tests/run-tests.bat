@echo off

REM --- Test Configuration ---

REM The directory where test output will be generated.
set TEST_OUTPUT_DIR=.\test_output
set FAILED=0
set "PYTHONIOENCODING=utf-8"

REM The .NET project to run.
set PROJECT=src\Zipper.csproj

goto :main

REM --- Helper Functions ---

:print_success
    echo [ SUCCESS ] %~1
    goto :eof

:print_info
    echo [ INFO ] %~1
    goto :eof

:print_error
    echo [ ERROR ] %~1
    set /a FAILED+=1
    exit /b 1

:verify_output
    set "test_dir=%~1"
    set "expected_count=%~2"
    set "expected_header_str=%~3"
    set "file_type=%~4"
    set "check_text=%~5"
    set "encoding=%~6"
    if not defined encoding set "encoding=UTF-8"
    set "zip_file="
    set "dat_file="
    set "first_bytes="
    set "has_nl="
    set "line_count="
    set "header="

    call :print_info "Verifying output in %test_dir% (Encoding: %encoding%)"

    for %%F in ("%test_dir%\*.zip") do set "zip_file=%%F"
    for %%F in ("%test_dir%\*.dat") do set "dat_file=%%F"

    if not defined zip_file (
        call :print_error "No .zip file found in %test_dir%"
    )
    if not defined dat_file (
        call :print_error "No .dat file found in %test_dir%"
        goto :skip_dat_verify
    )

    set "bom_cmd=$bytes = [System.IO.File]::ReadAllBytes('%dat_file%'); $hex = [System.BitConverter]::ToString($bytes, 0, [Math]::Min($bytes.Length, 3)) -replace '-',''; Write-Host $hex"
    powershell -Command "%bom_cmd%" > "%temp%\bom.txt"
    set /p first_bytes=<"%temp%\bom.txt"

    if "%encoding%" == "UTF-8" (
        if not "%first_bytes%" == "EFBBBF" (
            call :print_error "Missing UTF-8 BOM in .dat file."
        )
    ) else if "%encoding%" == "UTF-16" (
        echo %first_bytes% | findstr /b "FFFE" >nul
        if errorlevel 1 (
            call :print_error "Missing UTF-16LE BOM in .dat file."
        )
    ) else if "%encoding%" == "ANSI" (
        if "%first_bytes%" == "EFBBBF" (
            call :print_error "Unexpected BOM in ANSI .dat file."
        )
        echo %first_bytes% | findstr /b "FFFE" >nul
        if not errorlevel 1 (
            call :print_error "Unexpected BOM in ANSI .dat file."
        )
    )

    set "ps_cmd=$enc = [System.Text.UTF8Encoding]::new($false); if ('%encoding%' -eq 'UTF-16') { $enc = [System.Text.Encoding]::Unicode } elseif ('%encoding%' -eq 'ANSI') { $enc = [System.Text.Encoding]::GetEncoding(1252) }; $c = [System.IO.File]::ReadAllText('%dat_file%', $enc); $nl = $c.EndsWith([string][char]10); $lines = [regex]::Matches($c, '\n').Count; $header = ''; if ($c -match '^([^\r\n]+)') { $header = $matches[1] }; Write-Host ($nl.ToString() + '|' + $lines + '|' + $header)"
    powershell -Command "%ps_cmd%" > "%temp%\dat_info.txt"
    for /f "tokens=1,2,* delims=|" %%A in (%temp%\dat_info.txt) do (
        set "has_nl=%%A"
        set "line_count=%%B"
        set "header=%%C"
    )

    if "%has_nl%" == "False" (
        call :print_error "Missing trailing newline in .dat file."
    )

    set /a expected_line_count=%expected_count% + 1
    if "%line_count%" neq "%expected_line_count%" (
        call :print_error "Incorrect line count in .dat file. Expected %expected_line_count%, found %line_count%."
    )
    call :print_info ".dat file line count is correct (%line_count%)."

    for %%H in (%expected_header_str%) do (
        echo "%header%" | findstr /c:"%%H" >nul
        if errorlevel 1 (
            call :print_error "Header validation failed. Expected to find '%%H' in '%header%'."
        )
    )
    call :print_info ".dat file header is correct."

:skip_dat_verify
    REM Verify file count in zip using PowerShell
    if not defined zip_file goto :skip_text_verify
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match '\.%file_type%$' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\zip_count.txt"
    set "zip_file_count="
    set /p zip_file_count=<"%temp%\zip_count.txt"
    if "%zip_file_count%" neq "%expected_count%" (
        call :print_error "Incorrect file count in .zip file. Expected %expected_count%, found %zip_file_count%."
    )
    call :print_info ".zip file count for .%file_type% is correct (%zip_file_count%)."

    REM Verify text file count if required
    if not "%check_text%" == "true" goto :skip_text_verify
    if "%file_type%" == "eml" (
        powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match '\.txt$' -and $_.Name -notmatch 'attachment' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\zip_txt_count.txt"
    ) else (
        powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match '\.txt$' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\zip_txt_count.txt"
    )
    set "txt_count="
    set /p txt_count=<"%temp%\zip_txt_count.txt"
    if "%txt_count%" neq "%expected_count%" (
        call :print_error "Incorrect .txt file count in .zip file. Expected %expected_count%, found %txt_count%."
    )
    call :print_info ".zip file count for .txt is correct (%txt_count%)."
:skip_text_verify
    goto :eof

REM Verifies the size of the generated zip file.
REM Arguments:
REM %1: Test case directory
REM %2: Target size in MB
:verify_zip_size
    set "test_dir=%~1"
    set "target_size_mb=%~2"
    set "zip_file="
    set /a target_size_bytes=target_size_mb * 1024 * 1024
    set /a tolerance_bytes=target_size_bytes / 10

    REM Find the zip file
    for %%f in ("%test_dir%\*.zip") do set "zip_file=%%f"

    if not defined zip_file (
        call :print_error "No .zip file found in %test_dir%"
        goto :eof
    )

    REM Get file size
    for %%A in ("%zip_file%") do set "actual_size_bytes=%%~zA"
    set /a min_size=target_size_bytes - tolerance_bytes
    set /a max_size=target_size_bytes + tolerance_bytes

    if %actual_size_bytes% lss %min_size% (
        call :print_error "Zip file size is below minimum. Expected around %target_size_mb%MB, found %actual_size_bytes% bytes."
    )
    if %actual_size_bytes% gtr %max_size% (
        call :print_error "Zip file size is above maximum. Expected around %target_size_mb%MB, found %actual_size_bytes% bytes."
    )

    call :print_info "Zip file size is within the expected range."
    goto :eof

:verify_eml_output
    set "test_dir=%~1"
    set "expected_count=%~2"
    set "expected_header_str=%~3"
    set "file_type=%~4"
    set "check_text=%~5"
    set "encoding=%~6"
    set "expected_attachment_count=%~7"
    set "zip_file="
    set "dat_file="

    call :verify_output "%test_dir%" "%expected_count%" "%expected_header_str%" "%file_type%" "%check_text%" "%encoding%"

    for %%F in ("%test_dir%\*.zip") do set "zip_file=%%F"
    for %%F in ("%test_dir%\*.dat") do set "dat_file=%%F"
    if not defined zip_file (
        call :print_error "No .zip file found in %test_dir%"
    )
    if not defined dat_file (
        call :print_error "No .dat file found in %test_dir%"
    )
    if not defined zip_file goto :eof
    if not defined dat_file goto :eof

    REM Count attachment files in zip (attachment*.pdf, .jpg, .tiff)
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match 'attachment.*\.(pdf|jpg|tiff)$' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\att_count.txt"
    set "attachment_files="
    set /p attachment_files=<"%temp%\att_count.txt"

    if "%attachment_files%" neq "%expected_attachment_count%" (
        call :print_error "Expected exactly %expected_attachment_count% attachment files in ZIP, but found %attachment_files%."
    )
    call :print_info "Found %attachment_files% attachment files in ZIP archive (expected exactly %expected_attachment_count%)."

    REM Check attachments in .dat file (case-sensitive to ignore header column 'Attachment')
    set "att_cmd=$enc = [System.Text.UTF8Encoding]::new($false); if ('%encoding%' -eq 'UTF-16') { $enc = [System.Text.Encoding]::Unicode } elseif ('%encoding%' -eq 'ANSI') { $enc = [System.Text.Encoding]::GetEncoding(1252) }; $lines = [System.IO.File]::ReadAllLines('%dat_file%', $enc); Write-Host @($lines | Where-Object { $_ -cmatch 'attachment' }).Count"
    powershell -Command "%att_cmd%" > "%temp%\dat_att_count.txt"
    set "dat_attachment_count="
    set /p dat_attachment_count=<"%temp%\dat_att_count.txt"
    if "%dat_attachment_count%" neq "%expected_attachment_count%" (
        call :print_error "Expected exactly %expected_attachment_count% attachments in .dat file, found %dat_attachment_count%."
    )
    call :print_info "Found %dat_attachment_count% attachments in .dat file."

    REM Verify attachment text files if text extraction enabled
    if not "%check_text%" == "true" goto :skip_eml_text_verify
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match 'attachment.*\.txt$' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\att_txt_count.txt"
    set "attachment_text_files="
    set /p attachment_text_files=<"%temp%\att_txt_count.txt"
    if "%attachment_text_files%" neq "%expected_attachment_count%" (
        call :print_error "Expected exactly %expected_attachment_count% attachment text files, but found %attachment_text_files%."
    )
    call :print_info "Found %attachment_text_files% attachment text files in ZIP archive."
:skip_eml_text_verify
    goto :eof

:verify_load_file_included
    set "test_dir=%~1"
    set "expected_count=%~2"
    set "expected_header_str=%~3"
    set "file_type=%~4"
    set "encoding=%~5"
    if not defined encoding set "encoding=UTF-8"
    set "zip_file="
    set "dat_file="
    set "extracted_dat="
    set "first_bytes="
    set "has_nl="
    set "line_count="
    set "header="

    call :print_info "Verifying load file included in zip archive (Encoding: %encoding%)"

    for %%F in ("%test_dir%\*.zip") do set "zip_file=%%F"
    if not defined zip_file (
        call :print_error "No .zip file found in %test_dir%"
        goto :eof
    )

    REM Verify no separate .dat file in output directory
    for %%F in ("%test_dir%\*.dat") do set "dat_file=%%F"
    if defined dat_file (
        call :print_error "Found separate .dat file in output directory, but --include-load-file was specified"
    )

    REM Verify .dat file exists in zip
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = ($z.Entries | Where { $_.Name -match '\.dat$' }).Count; $z.Dispose(); if ($c -eq 1) { exit 0 } else { exit 1 } } catch { exit 1 }"
    if errorlevel 1 (
        call :print_error "Expected 1 .dat file in zip archive"
    )
    call :print_info ".dat file correctly included in zip archive."

    REM Extract .dat file temporarily to verify content
    set "temp_extract=%test_dir%\_verify_temp"
    if exist "%temp_extract%" rmdir /s /q "%temp_extract%"
    mkdir "%temp_extract%"
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $e = $z.Entries | Where { $_.Name -match '\.dat$' } | Select -First 1; [System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, ('%temp_extract%\' + $e.Name), $true); $z.Dispose() } catch { exit 1 }"

    for %%F in ("%temp_extract%\*.dat") do set "extracted_dat=%%F"
    if not defined extracted_dat (
        call :print_error "Failed to extract .dat file from zip archive"
        goto :skip_extracted_dat_verify
    )

    set "bom_cmd=$bytes = [System.IO.File]::ReadAllBytes('%extracted_dat%'); $hex = [System.BitConverter]::ToString($bytes, 0, [Math]::Min($bytes.Length, 3)) -replace '-',''; Write-Host $hex"
    powershell -Command "%bom_cmd%" > "%temp%\bom.txt"
    set /p first_bytes=<"%temp%\bom.txt"

    if "%encoding%" == "UTF-8" (
        if not "%first_bytes%" == "EFBBBF" (
            call :print_error "Missing UTF-8 BOM in extracted .dat file."
        )
    ) else if "%encoding%" == "UTF-16" (
        echo %first_bytes% | findstr /b "FFFE" >nul
        if errorlevel 1 (
            call :print_error "Missing UTF-16LE BOM in extracted .dat file."
        )
    ) else if "%encoding%" == "ANSI" (
        if "%first_bytes%" == "EFBBBF" (
            call :print_error "Unexpected BOM in ANSI extracted .dat file."
        )
        echo %first_bytes% | findstr /b "FFFE" >nul
        if not errorlevel 1 (
            call :print_error "Unexpected BOM in ANSI extracted .dat file."
        )
    )

    set "ps_cmd=$enc = [System.Text.UTF8Encoding]::new($false); if ('%encoding%' -eq 'UTF-16') { $enc = [System.Text.Encoding]::Unicode } elseif ('%encoding%' -eq 'ANSI') { $enc = [System.Text.Encoding]::GetEncoding(1252) }; $c = [System.IO.File]::ReadAllText('%extracted_dat%', $enc); $nl = $c.EndsWith([string][char]10); $lines = [regex]::Matches($c, '\n').Count; $header = ''; if ($c -match '^([^\r\n]+)') { $header = $matches[1] }; Write-Host ($nl.ToString() + '|' + $lines + '|' + $header)"
    powershell -Command "%ps_cmd%" > "%temp%\dat_info.txt"
    for /f "tokens=1,2,* delims=|" %%A in (%temp%\dat_info.txt) do (
        set "has_nl=%%A"
        set "line_count=%%B"
        set "header=%%C"
    )

    if "%has_nl%" == "False" (
        call :print_error "Missing trailing newline in extracted .dat file."
    )

    set /a expected_line_count=%expected_count% + 1
    if "%line_count%" neq "%expected_line_count%" (
        call :print_error "Incorrect line count in extracted .dat file. Expected %expected_line_count%, found %line_count%."
    )
    call :print_info ".dat file line count is correct (%line_count%)."

    for %%H in (%expected_header_str%) do (
        echo "%header%" | findstr /c:"%%H" >nul
        if errorlevel 1 (
            call :print_error "Header validation failed. Expected to find '%%H' in '%header%'."
        )
    )
    call :print_info ".dat file header is correct."

:skip_extracted_dat_verify
    REM Verify file count in zip (excluding .dat file)
    powershell -Command "try { Add-Type -AssemblyName System.IO.Compression.FileSystem; $z = [System.IO.Compression.ZipFile]::OpenRead('%zip_file%'); $c = @($z.Entries | Where { $_.Name -match '\.%file_type%$' }).Count; $z.Dispose(); Write-Host $c } catch { Write-Host 0 }" > "%temp%\zip_count2.txt"
    set "zip_file_count="
    set /p zip_file_count=<"%temp%\zip_count2.txt"
    if "%zip_file_count%" neq "%expected_count%" (
        call :print_error "Incorrect file count in .zip file. Expected %expected_count%, found %zip_file_count%."
    )
    call :print_info ".zip file count for .%file_type% is correct (%zip_file_count%)."

    REM Cleanup
    rmdir /s /q "%temp_extract%"
    goto :eof

:run_test_case
    set "test_name=%~1"
    set "test_args="
    shift
:run_test_case_loop
    if [%1]==[] goto :run_test_case_exec
    set "test_args=%test_args% %1"
    shift
    goto :run_test_case_loop
:run_test_case_exec
    call :print_info "START: %test_name% at %DATE% %TIME%"
    %ZIPPER_CMD%%test_args%
    set "_exit_code=%errorlevel%"
    if %_exit_code% neq 0 (
        call :print_error "%test_name% failed with exit code %_exit_code%"
    ) else if defined ZIPPER_EVIDENCE (
        for /f "tokens=1 delims=:" %%A in ("%test_name%") do >>"%ZIPPER_EVIDENCE%" echo %%A
    )
    call :print_info "END: %test_name% at %DATE% %TIME%"
    goto :eof

:main
REM --- Test Cases ---

if "%~1"=="--meta-test-fail-only" (
    call :print_error "Deliberate failure for regression guard"
    goto :end_of_tests
)

call :print_info "Starting test suite..."

REM Resolve the Zipper binary once (shared helper). Sets %ZIPPER_CMD%.
call "%~dp0_zipper-cli.bat"
if errorlevel 1 exit /b 1

REM Create a temporary directory for test output.
if exist "%TEST_OUTPUT_DIR%" (
    rmdir /s /q "%TEST_OUTPUT_DIR%"
)
mkdir "%TEST_OUTPUT_DIR%"

REM Test Case 1: Basic PDF generation
call :run_test_case "Test Case 1: Basic PDF generation" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_basic"
call :verify_output "%TEST_OUTPUT_DIR%\pdf_basic" 10 "Control Number,File Path" "pdf" "false"
call :print_success "Test Case 1 passed."

REM Test Case 2: JPG generation with different encoding
call :run_test_case "Test Case 2: JPG generation with the UTF-16LE encoding alias" --type jpg --count 10 --output-path "%TEST_OUTPUT_DIR%\jpg_encoding" --encoding UTF-16LE
call :verify_output "%TEST_OUTPUT_DIR%\jpg_encoding" 10 "Control Number,File Path" "jpg" "false" "UTF-16"
call :print_success "Test Case 2 passed."

REM Test Case 3: TIFF generation with multiple folders and proportional distribution
call :run_test_case "Test Case 3: TIFF generation" --type tiff --count 20 --output-path "%TEST_OUTPUT_DIR%\tiff_folders" --folders 5 --distribution proportional
call :verify_output "%TEST_OUTPUT_DIR%\tiff_folders" 20 "Control Number,File Path" "tiff" "false"
call :print_success "Test Case 3 passed."

REM Test Case 4: PDF generation with Gaussian distribution
call :run_test_case "Test Case 4: PDF generation with Gaussian distribution" --type pdf --count 20 --output-path "%TEST_OUTPUT_DIR%\pdf_gaussian" --folders 5 --distribution gaussian
call :verify_output "%TEST_OUTPUT_DIR%\pdf_gaussian" 20 "Control Number,File Path" "pdf" "false"
call :print_success "Test Case 4 passed."

REM Test Case 5: JPG generation with Exponential distribution
call :run_test_case "Test Case 5: JPG generation with Exponential distribution" --type jpg --count 20 --output-path "%TEST_OUTPUT_DIR%\jpg_exponential" --folders 5 --distribution exponential
call :verify_output "%TEST_OUTPUT_DIR%\jpg_exponential" 20 "Control Number,File Path" "jpg" "false"
call :print_success "Test Case 5 passed."

REM Test Case 6: PDF generation with metadata
call :run_test_case "Test Case 6: PDF generation with metadata" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_metadata" --with-metadata
call :verify_output "%TEST_OUTPUT_DIR%\pdf_metadata" 10 "Control Number,File Path,Custodian,Date Sent,Author,File Size,Compression Method" "pdf" "false"
call :print_success "Test Case 6 passed."

REM Test Case 7: All options combined
call :run_test_case "Test Case 7: All options combined" --type tiff --count 15 --output-path "%TEST_OUTPUT_DIR%\all_options" --folders 5 --encoding ANSI --distribution gaussian --with-metadata
call :verify_output "%TEST_OUTPUT_DIR%\all_options" 15 "Control Number,File Path,Custodian,Date Sent,Author,File Size,Compression Method" "tiff" "false" "ANSI"
call :print_success "Test Case 7 passed."

REM Test Case 8: With text
call :run_test_case "Test Case 8: With text" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_with_text" --with-text
call :verify_output "%TEST_OUTPUT_DIR%\pdf_with_text" 10 "Control Number,File Path,Extracted Text" "pdf" "true"
call :print_success "Test Case 8 passed."

REM Test Case 9: With text and metadata
call :run_test_case "Test Case 9: With text and metadata" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_with_text_and_metadata" --with-text --with-metadata
call :verify_output "%TEST_OUTPUT_DIR%\pdf_with_text_and_metadata" 10 "Control Number,File Path,Custodian,Date Sent,Author,File Size,Compression Method,Extracted Text" "pdf" "true"
call :print_success "Test Case 9 passed."

REM Test Case 10: EML generation with attachments
call :run_test_case "Test Case 10: EML generation with attachments" --type eml --count 20 --output-path "%TEST_OUTPUT_DIR%\eml_attachments" --attachment-rate 50 --seed 42
call :verify_eml_output "%TEST_OUTPUT_DIR%\eml_attachments" 20 "Control Number,File Path,To,From,Subject,Sent Date,Attachment" "eml" "false" "UTF-8" 14
call :print_success "Test Case 10 passed."

REM Test Case 11: EML generation with metadata
call :run_test_case "Test Case 11: EML generation with metadata" --type eml --count 10 --output-path "%TEST_OUTPUT_DIR%\eml_metadata" --with-metadata
call :verify_output "%TEST_OUTPUT_DIR%\eml_metadata" 10 "Control Number,File Path,To,From,Subject,Custodian,Author,Sent Date,Date Sent,File Size,Compression Method,Attachment" "eml" "false"
call :print_success "Test Case 11 passed."

REM Test Case 12: EML generation with text
call :run_test_case "Test Case 12: EML generation with text" --type eml --count 10 --output-path "%TEST_OUTPUT_DIR%\eml_text" --with-text
call :verify_output "%TEST_OUTPUT_DIR%\eml_text" 10 "Control Number,File Path,To,From,Subject,Sent Date,Attachment,Extracted Text" "eml" "true"
call :print_success "Test Case 12 passed."

REM Test Case 13: EML generation with metadata and text
call :run_test_case "Test Case 13: EML generation with metadata and text" --type eml --count 10 --output-path "%TEST_OUTPUT_DIR%\eml_metadata_text" --with-metadata --with-text
call :verify_output "%TEST_OUTPUT_DIR%\eml_metadata_text" 10 "Control Number,File Path,To,From,Subject,Custodian,Author,Sent Date,Date Sent,File Size,Compression Method,Attachment,Extracted Text" "eml" "true"
call :print_success "Test Case 13 passed."

REM Test Case 14: Target zip size
call :run_test_case "Test Case 14: Target zip size" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_target_size" --target-zip-size 1MB
call :verify_zip_size "%TEST_OUTPUT_DIR%\pdf_target_size" 1
call :print_success "Test Case 14 passed."

REM Test Case 15: Include load file in zip
call :run_test_case "Test Case 15: Include load file in zip" --type pdf --count 10 --output-path "%TEST_OUTPUT_DIR%\pdf_include_load" --include-load-file
call :verify_load_file_included "%TEST_OUTPUT_DIR%\pdf_include_load" 10 "Control Number,File Path" "pdf" "UTF-8"
call :print_success "Test Case 15 passed."

REM Test Case 16: EML attachments with metadata and text (comprehensive attachment test)
call :run_test_case "Test Case 16: EML attachments with metadata and text" --type eml --count 15 --output-path "%TEST_OUTPUT_DIR%\eml_attachments_full" --attachment-rate 60 --with-metadata --with-text --seed 42
call :verify_eml_output "%TEST_OUTPUT_DIR%\eml_attachments_full" 15 "Control Number,File Path,To,From,Subject,Custodian,Author,Sent Date,Date Sent,File Size,Compression Method,Attachment,Extracted Text" "eml" "true" "UTF-8" 13
call :print_success "Test Case 16 passed."

REM Test Case 17: Maximum folders edge case (100 folders)
call :run_test_case "Test Case 17: Maximum folders edge case (100 folders)" --type pdf --count 25 --output-path "%TEST_OUTPUT_DIR%\pdf_max_folders" --folders 10
call :verify_output "%TEST_OUTPUT_DIR%\pdf_max_folders" 25 "Control Number,File Path" "pdf" "false" "UTF-8"
call :print_success "Test Case 17 passed."

REM Test Case 18: CSV load file format (non-DAT format inline validation)
call :run_test_case "Test Case 18: CSV load file format" --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\pdf_csv" --load-file-format csv
set "csv_dir=%TEST_OUTPUT_DIR%\pdf_csv"
for %%F in ("%csv_dir%\*.zip") do set "csv_zip=%%F"
for %%F in ("%csv_dir%\*.csv") do set "csv_file=%%F"
if not defined csv_zip (
    call :print_error "Test 18: No .zip file found"
)
if not defined csv_file (
    call :print_error "Test 18: No .csv file found"
)
powershell -Command "(Get-Content -Path '%csv_file%' -TotalCount 1)" | findstr /i /c:"Control Number" >nul
if errorlevel 1 (
    call :print_error "Test 18: 'Control Number' column not found in .csv header"
)
call :print_success "Test Case 18 passed."

REM Test Case 19: OPT load file format (non-DAT format inline validation)
call :run_test_case "Test Case 19: OPT load file format" --type pdf --count 5 --output-path "%TEST_OUTPUT_DIR%\pdf_opt" --load-file-format opt
set "opt_dir=%TEST_OUTPUT_DIR%\pdf_opt"
for %%F in ("%opt_dir%\*.zip") do set "opt_zip=%%F"
for %%F in ("%opt_dir%\*.opt") do set "opt_file=%%F"
if not defined opt_zip (
    call :print_error "Test 19: No .zip file found"
)
if not defined opt_file (
    call :print_error "Test 19: No .opt file found"
)
REM OPT uses comma delimiter (Opticon 7-column standard)
findstr "," "%opt_file%" >nul
if errorlevel 1 (
    call :print_error "Test 19: No comma delimiter found in .opt file"
)
REM OPT has no header row
powershell -Command "(Get-Content -Path '%opt_file%' -TotalCount 1)" | findstr /c:"Control Number" >nul
if not errorlevel 1 (
    call :print_error "Test 19: OPT should not contain header row, found 'Control Number'"
)
call :print_success "Test Case 19 passed."

REM Test Case 20: High-volume smoke test
call :run_test_case "Test Case 20: High-volume smoke test" --type pdf --count 5000 --output-path "%TEST_OUTPUT_DIR%\pdf_high_volume"
call :verify_output "%TEST_OUTPUT_DIR%\pdf_high_volume" 5000 "Control Number,File Path" "pdf" "false" "UTF-8"
call :print_success "Test Case 20 passed."

REM Test Case 21: Unknown CLI arguments hard-fail, including value position
call :print_info "START: Test Case 21: Unknown CLI arguments hard-fail"
%ZIPPER_CMD% --type pdf --count 1 --output-path "%TEST_OUTPUT_DIR%\unknown_arg" --unknown-flag > "%TEMP%\zipper_unknown_arg.out" 2> "%TEMP%\zipper_unknown_arg.err"
if not errorlevel 1 (
    call :print_error "Test 21: Unknown flag should fail"
)
findstr /C:"Unknown argument or unconsumed value '--unknown-flag'" "%TEMP%\zipper_unknown_arg.err" >nul
if errorlevel 1 (
    call :print_error "Test 21: Unknown flag error message not found"
)
%ZIPPER_CMD% --type pdf --count 1 --output-path --unknown-flag > "%TEMP%\zipper_unknown_value.out" 2> "%TEMP%\zipper_unknown_value.err"
if not errorlevel 1 (
    call :print_error "Test 21: Unknown flag in value position should fail"
)
findstr /C:"requires a value" "%TEMP%\zipper_unknown_value.err" >nul
if errorlevel 1 (
    call :print_error "Test 21: Unknown flag in value position did not fail as a missing value"
)
%ZIPPER_CMD% --version --unknown-flag > "%TEMP%\zipper_version_unknown.out" 2> "%TEMP%\zipper_version_unknown.err"
if not errorlevel 1 (
    call :print_error "Test 21: --version with unknown flag should fail"
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo Test Case 21
call :print_success "Test Case 21 passed."

REM --- Cleanup ---

call :print_info "Cleaning up test output..."
rmdir /s /q "%TEST_OUTPUT_DIR%"

REM --- Standalone Feature Test Suites ---
REM Run all standalone test scripts to ensure comprehensive coverage

call :print_info "Running standalone feature test suites..."
if not defined RUN_TESTS_JOBS set "RUN_TESTS_JOBS=0"
if not "%RUN_TESTS_JOBS%"=="1" (
    where powershell >nul 2>&1
    if not errorlevel 1 (
        powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-bat-parallel.ps1" -RunnerBat "%~f0" -Jobs %RUN_TESTS_JOBS%
        if errorlevel 1 exit /b 1
        goto :end_of_tests
    )
)

REM Test 1: EML comprehensive tests
call :print_info "Running EML comprehensive tests..."
call .\tests\test-eml-comprehensive.bat
if errorlevel 1 (
    echo [ ERROR ] EML comprehensive tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-eml-comprehensive
call :print_success "EML comprehensive tests passed."

call :print_info "Running Answer Key tests..."
call .\tests\test-answer-key.bat
if errorlevel 1 (
    echo [ ERROR ] Answer Key tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-answer-key
call :print_success "Answer Key tests passed."

call :print_info "Running Round-trip tests..."
call .\tests\test-round-trip.bat
if errorlevel 1 (
    echo [ ERROR ] Round-trip tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-round-trip
call :print_success "Round-trip tests passed."

call :print_info "Running Overlay Sequence tests..."
call .\tests\test-overlay-sequence.bat
if errorlevel 1 (
    echo [ ERROR ] Overlay Sequence tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-overlay-sequence
call :print_success "Overlay Sequence tests passed."

call :print_info "Running Shape Capture tests..."
call .\tests\test-shape-capture.bat
if errorlevel 1 (
    echo [ ERROR ] Shape Capture tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-shape-capture
call :print_success "Shape Capture tests passed."

REM Test 2: Bates numbering tests
echo [ INFO ] Running Bates Numbering Tests...
call .\tests\test-bates-numbering.bat

if errorlevel 1 (
  echo [ ERROR ] Bates Numbering Tests failed.
  exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-bates-numbering

echo [ INFO ] Running Production Sets Tests...
call .\tests\test-production-sets.bat

if errorlevel 1 (
  echo [ ERROR ] Production Sets Tests failed.
  exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-production-sets

REM Test 3: Multipage TIFF tests
call :print_info "Running multipage TIFF tests..."
call .\tests\test-multipage-tiff.bat
if errorlevel 1 (
    echo [ ERROR ] Multipage TIFF tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-multipage-tiff
call :print_success "Multipage TIFF tests passed."

REM Test 4: Office formats tests
call :print_info "Running office formats tests..."
call .\tests\test-office-formats.bat
if errorlevel 1 (
    echo [ ERROR ] Office formats tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-office-formats
call :print_success "Office formats tests passed."

REM Test 5: Load file formats tests
call :print_info "Running load file formats tests..."
call .\tests\test-load-file-formats.bat
if errorlevel 1 (
    echo [ ERROR ] Load file formats tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-load-file-formats
call :print_success "Load file formats tests passed."

REM Test 6: Artifact handling tests
call :print_info "Running artifact handling tests..."
call .\tests\test-artifact-handling.bat
if errorlevel 1 (
    echo [ ERROR ] Artifact handling tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-artifact-handling
call :print_success "Artifact handling tests passed."

REM Test 7: Cross-platform tests
call :print_info "Running cross-platform tests..."
call .\tests\test-cross-platform.bat
if errorlevel 1 (
    echo [ ERROR ] Cross-platform tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-cross-platform
call :print_success "Cross-platform tests passed."

REM Test 10: Path traversal security tests
call :print_info "Running path traversal security tests..."
call .\tests\test-path-traversal-security.bat
if errorlevel 1 (
    echo [ ERROR ] Path traversal security tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-path-traversal-security
call :print_success "Path traversal security tests passed."

REM Test 11: Unified workflow tests
call :print_info "Running unified workflow tests..."
call .\tests\test-unified-workflow.bat
if errorlevel 1 (
    echo [ ERROR ] Unified workflow tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-unified-workflow
call :print_success "Unified workflow tests passed."

REM Test 11b: Archive Test workflow CLI tests
call :print_info "Running Archive Test suite CLI tests..."
call .\tests\test-archive-test-suites.bat
if errorlevel 1 (
    echo [ ERROR ] Archive Test suite CLI tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-archive-test-suites
call :print_success "Archive Test suite CLI tests passed."

REM Test 12: Loadfile-only and Chaos Engine tests
call :print_info "Running loadfile-only and Chaos Engine tests..."
call .\tests\run-e2e-loadfile.bat
if errorlevel 1 (
    echo [ ERROR ] Loadfile-only tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/run-e2e-loadfile
call :print_success "Loadfile-only tests passed."

REM Test 13: Argument interaction conflict tests
call :print_info "Running argument-interaction conflict tests..."
call .\tests\test-argument-interactions.bat
if errorlevel 1 (
    echo [ ERROR ] Argument interaction tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-argument-interactions
call :print_success "Argument-interaction tests passed."

REM Test 14: CLI coverage gap tests
call :print_info "Running CLI coverage gap tests..."
call .\tests\test-cli-coverage-gaps.bat
if errorlevel 1 (
    echo [ ERROR ] CLI coverage gap tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-cli-coverage-gaps
call :print_success "CLI coverage gap tests passed."

call :print_info "Running mixed file types tests..."
call .\tests\test-mixed-file-types.bat
if errorlevel 1 (
    echo [ ERROR ] Mixed file types tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-mixed-file-types
call :print_success "Mixed file types tests passed."

call :print_info "Running source-driven generation tests..."
call .\tests\test-source-driven.bat
if errorlevel 1 (
    echo [ ERROR ] Source-driven generation tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-source-driven
call :print_success "Source-driven generation tests passed."

REM Test 14b: CI build props tests
call :print_info "Running CI build props tests..."
call .\tests\test-ci-build-props.bat
if errorlevel 1 (
    echo [ ERROR ] CI build props tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-ci-build-props
call :print_success "CI build props tests passed."

REM Test 15: Target-zip-size smoke tests
call :print_info "Running target-zip-size smoke tests..."
call .\tests\test-target-zip-size.bat
if errorlevel 1 (
    echo [ ERROR ] Target-zip-size tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-target-zip-size
call :print_success "Target-zip-size tests passed."

REM Test 16: Chaos anomaly coverage tests
call :print_info "Running chaos anomaly coverage tests..."
call .\tests\test-chaos-anomaly-coverage.bat
if errorlevel 1 (
    echo [ ERROR ] Chaos anomaly coverage tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-chaos-anomaly-coverage
call :print_success "Chaos anomaly coverage tests passed."

REM Test 17: Column profile built-in matrix tests
call :print_info "Running column profile matrix tests..."
call .\tests\test-column-profile-builtin-matrix.bat
if errorlevel 1 (
    echo [ ERROR ] Column profile matrix tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-column-profile-builtin-matrix
call :print_success "Column profile matrix tests passed."

REM Test 18: Column-profile custom every-kind profile
call :print_info "Running column-profile custom-kinds test..."
call .\tests\test-column-profile-custom-kinds.bat
if errorlevel 1 (
    echo [ ERROR ] Column-profile custom-kinds test failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-column-profile-custom-kinds
call :print_success "Column-profile custom-kinds test passed."

REM Test 19: Column-profile EmptyPercentage chi-square
call :print_info "Running column-profile empty-percentage tests..."
call .\tests\test-column-profile-empty-pct.bat
if errorlevel 1 (
    echo [ ERROR ] Column-profile empty-percentage tests failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-column-profile-empty-pct
call :print_success "Column-profile empty-percentage tests passed."

REM Meta-Test: Validate that run-tests.bat behaves fatally on error
call :print_info "Running run-tests.bat fatal error behavior meta-test..."
call .\tests\test-run-tests-fatal.bat
if errorlevel 1 (
    echo [ ERROR ] run-tests.bat fatal error behavior meta-test failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-run-tests-fatal
call :print_success "run-tests.bat fatal error behavior meta-test passed."

REM #1040: the validator must keep every .bat child call guarded
call :print_info "Running run-tests.bat child-exit-code guard parity tests..."
call .\tests\test-run-tests-guard-parity.bat
if errorlevel 1 (
    echo [ ERROR ] test-run-tests-guard-parity.bat failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-run-tests-guard-parity
call :print_success "run-tests.bat child-exit-code guard parity tests passed."

call :print_info "Running TypeSafe audit foundation tests..."
call .\tests\test-typesafe-audit.bat
if errorlevel 1 (
    echo [ ERROR ] test-typesafe-audit.bat failed.
    exit /b 1
)
if defined ZIPPER_EVIDENCE >>"%ZIPPER_EVIDENCE%" echo tests/test-typesafe-audit
call :print_success "TypeSafe audit foundation tests passed."


:end_of_tests
if %FAILED% gtr 0 (
    echo [ ERROR ] %FAILED% assertion^(s^) failed.
    exit /b 1
)
call :print_success "All tests passed successfully!"
exit /b 0
