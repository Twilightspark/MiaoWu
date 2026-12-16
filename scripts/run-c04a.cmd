@echo off
setlocal
set "source=%~dp0"
set "local=%PUBLIC%\MiaoWu-C04a-%RANDOM%-%RANDOM%"
xcopy "%source%*" "%local%\" /E /I /Y >nul
if errorlevel 1 exit /b 1
cd /d "%local%"
if errorlevel 1 exit /b 1
set "PATH=%CD%;%SystemRoot%\System32;%SystemRoot%"
set "MW_TEST_BUS=%CD%\mw_system_bus.exe"
set "MW_TEST_GUARD=%CD%\mw_process_guard.exe"
ver > C04a-platform.txt
test_model.exe -o C04a-qt.txt,txt > C04a-console.txt 2>&1
set "test_status=%errorlevel%"
>> C04a-platform.txt echo test_exit=%test_status%
copy /Y C04a-*.txt "%source%" >nul
if errorlevel 1 exit /b 1
exit /b %test_status%
