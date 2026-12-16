@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b07.cmd --auto >nul
set "baseline=%errorlevel%"
type B07-result.txt >B08-result.txt
echo B08-r1>>B08-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b08-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%" || goto setup_failed
for %%F in (mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_system_bus.exe test_sdk.exe) do (
    copy /b "%ROOT%\b08\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
echo B08 workspace volume=%SCRATCH:~0,2%>>B08-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_sdk.exe statelessSwap -o swap.txt,txt >>"%ROOT%\B08-result.txt" 2>&1
set "swapRc=%errorlevel%"
type swap.txt >>"%ROOT%\B08-result.txt"
findstr /L /C:"Totals: 7 passed, 0 failed, 0 skipped, 0 blacklisted" swap.txt >nul || set "swapRc=1"
popd
set "rc=1"
if "%baseline%-%swapRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B08 scratch setup failed>>B08-result.txt
:report
if "%rc%"=="0" (echo B08=PASS>>B08-result.txt) else (echo B08=FAIL>>B08-result.txt)
type B08-result.txt
echo Please return B08-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
