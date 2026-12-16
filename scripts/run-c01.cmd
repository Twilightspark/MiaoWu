@echo off
setlocal
cd /d "%~dp0"
set "MW_C01_FIXTURE=%CD%\fixture"
set "PATH=%CD%;%SystemRoot%\System32;%SystemRoot%"
(
    ver
    echo PROCESSOR_ARCHITECTURE=%PROCESSOR_ARCHITECTURE%
    type package-id.txt
) > C01-result.txt
test_catalog.exe -o C01-catalog.txt,txt

set "test_status=%errorlevel%"
type C01-catalog.txt >> C01-result.txt
>> C01-result.txt echo exit=%test_status%
type C01-result.txt
exit /b %test_status%
