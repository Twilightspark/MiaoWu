@echo off
setlocal
set "source=%~dp0"
set "local=%PUBLIC%\MiaoWu-C04-%RANDOM%-%RANDOM%"
xcopy "%source%*" "%local%\" /E /I /Y >nul
if errorlevel 1 exit /b 1
cd /d "%local%"
set "PATH=%CD%;%SystemRoot%\System32;%SystemRoot%"
wmic cpu get Name,NumberOfLogicalProcessors > C04-hardware.txt 2>&1
mw_model_local.exe --probe qwen2.5-0.5b-instruct-q4_k_m.gguf > C04-probe.txt 2>&1
set "probe_status=%errorlevel%"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -Sta -NoProfile -ExecutionPolicy Bypass -File run-c03-native.ps1 -LocalModel > C04-native.txt 2>&1
set "native_status=%errorlevel%"
copy /Y C04-* "%source%" >nul
>> "%source%C04-native.txt" echo probe_exit=%probe_status% native_exit=%native_status%
if not "%probe_status%"=="0" exit /b 1
exit /b %native_status%
