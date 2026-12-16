@echo off
setlocal
set "source=%~dp0"
set "local=%PUBLIC%\MiaoWu-C05-%RANDOM%-%RANDOM%"
xcopy "%source%*" "%local%\" /E /I /Y >nul
if errorlevel 1 exit /b 1
cd /d "%local%"
if errorlevel 1 exit /b 1
set "PATH=%CD%;%SystemRoot%\System32;%SystemRoot%"
ver > C05-platform.txt
c05_verify.exe "%CD%" > C05-result.txt 2>&1
set "status=%errorlevel%"
>>C05-platform.txt echo test_exit=%status%
copy /Y C05-*.txt "%source%" >nul
if errorlevel 1 exit /b 1
exit /b %status%
