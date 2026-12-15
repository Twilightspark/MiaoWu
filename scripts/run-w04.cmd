@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "PATH=%SystemRoot%\System32;%SystemRoot%"
set "MW_TEST_BUS=%CD%\mw_system_bus.exe"
set "MW_TEST_GUARD="
ver >W04-result.txt
echo Architecture=%PROCESSOR_ARCHITECTURE%>>W04-result.txt
reg query "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion" /v CSDVersion >>W04-result.txt 2>nul
if exist "%SystemRoot%\System32\wbem\wmic.exe" "%SystemRoot%\System32\wbem\wmic.exe" qfe get HotFixID | findstr "KB" >>W04-result.txt
.\verify_w04.exe >>W04-result.txt 2>&1
set "rc=%errorlevel%"
if "%rc%"=="0" (echo RESULT=PASS>>W04-result.txt) else (echo RESULT=FAIL>>W04-result.txt)
type W04-result.txt
echo Please return W04-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
