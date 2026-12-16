@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b03.cmd --auto >nul
set "baseline=%errorlevel%"
type B03-result.txt >B04-result.txt
echo B04-r1>>B04-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b04-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%\platforms" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll Qt5Gui.dll Qt5Widgets.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll platforms\qwindows.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_storage_audit.exe mw_ui_approval.exe test_approval.exe) do (
    copy /b "%ROOT%\b04\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
set "QT_QPA_PLATFORM=windows"
echo B04 workspace volume=%SCRATCH:~0,2%>>B04-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_approval.exe -o approval.txt,txt >>"%ROOT%\B04-result.txt" 2>&1
set "approvalRc=%errorlevel%"
type approval.txt >>"%ROOT%\B04-result.txt"
findstr /L /C:"Totals: 3 passed, 0 failed, 0 skipped, 0 blacklisted" approval.txt >nul || set "approvalRc=1"
popd
set "rc=1"
if "%baseline%-%approvalRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B04 scratch setup failed>>B04-result.txt
:report
if "%rc%"=="0" (echo B04=PASS>>B04-result.txt) else (echo B04=FAIL>>B04-result.txt)
type B04-result.txt
echo Please return B04-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
