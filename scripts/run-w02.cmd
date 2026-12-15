@echo off
setlocal EnableExtensions
pushd "%~dp0" || exit /b 1
set "PATH=%SystemRoot%\System32;%SystemRoot%"
set "MW_TEST_BUS=%CD%\mw_system_bus.exe"
set "MW_TEST_GUARD="
set "failed=0"
call :suite > W02-result.txt 2>&1
if errorlevel 1 set "failed=1"
if "%failed%"=="0" echo RESULT=PASS>>W02-result.txt
if not "%failed%"=="0" echo RESULT=FAIL>>W02-result.txt
type W02-result.txt
echo Please return W02-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %failed%

:suite
echo W02 managed process acceptance
ver
echo Architecture=%PROCESSOR_ARCHITECTURE%
reg query "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion" /v CSDVersion 2>nul
type SHA256.txt
call :run MiaoWu.exe --smoke-test
call :run mw_kernel.exe --check-bus
call :run test_guard_win.exe mw_process_guard.exe
for %%t in (core protocol catalog supervisor bus sdk) do call :qt %%t
exit /b %failed%

:qt
echo Running test_%1
test_%1.exe -o W02-%1.txt,txt
set "rc=%errorlevel%"
if exist W02-%1.txt type W02-%1.txt
echo exit=%rc%
if not "%rc%"=="0" set "failed=1"
exit /b 0

:run
echo Running %*
%*
set "rc=%errorlevel%"
echo exit=%rc%
if not "%rc%"=="0" set "failed=1"
exit /b 0
