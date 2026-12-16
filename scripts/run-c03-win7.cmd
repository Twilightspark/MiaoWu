@echo off
setlocal
set "source=%~dp0"
set "local=%PUBLIC%\MiaoWu-C03-%RANDOM%-%RANDOM%"
xcopy "%source%*" "%local%\" /E /I /Y >nul
if errorlevel 1 exit /b 1
call "%local%\run-c03.cmd"
set "contract_status=%errorlevel%"
powershell -Sta -NoProfile -ExecutionPolicy Bypass -File "%local%\run-c03-native.ps1" > "%local%\C03-native.txt" 2>&1
set "native_status=%errorlevel%"
copy /Y "%local%\C03-*.txt" "%source%" >nul
>> "%source%C03-native.txt" echo contract_exit=%contract_status% native_exit=%native_status%
if not "%contract_status%"=="0" exit /b 1
exit /b %native_status%
