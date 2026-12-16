@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b06.cmd --auto >nul
set "baseline=%errorlevel%"
type B06-result.txt >B07-result.txt
echo B07-r1>>B07-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b07-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%" || goto setup_failed
for %%F in (mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_system_bus.exe test_sdk.exe) do (
    copy /b "%ROOT%\b07\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
echo B07 workspace volume=%SCRATCH:~0,2%>>B07-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_sdk.exe handoverRuns -o handover.txt,txt >>"%ROOT%\B07-result.txt" 2>&1
set "handoverRc=%errorlevel%"
type handover.txt >>"%ROOT%\B07-result.txt"
findstr /L /C:"Totals: 11 passed, 0 failed, 0 skipped, 0 blacklisted" handover.txt >nul || set "handoverRc=1"
popd
set "rc=1"
if "%baseline%-%handoverRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B07 scratch setup failed>>B07-result.txt
:report
if "%rc%"=="0" (echo B07=PASS>>B07-result.txt) else (echo B07=FAIL>>B07-result.txt)
type B07-result.txt
echo Please return B07-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
