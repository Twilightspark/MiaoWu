@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b04.cmd --auto >nul
set "baseline=%errorlevel%"
type B04-result.txt >B05-result.txt
echo B05-r1>>B05-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b05-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%\platforms" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll Qt5Gui.dll Qt5Widgets.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll platforms\qwindows.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
copy /b "%ROOT%\b04\mw_storage_audit.exe" "%SCRATCH%\mw_storage_audit.exe" >nul || goto setup_failed
for %%F in (mw_tool_manager.exe mw_tool_echo.exe mw_ui_chat.exe test_tool.exe) do (
    copy /b "%ROOT%\b05\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
set "QT_QPA_PLATFORM=windows"
echo B05 workspace volume=%SCRATCH:~0,2%>>B05-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_tool.exe -o tool.txt,txt >>"%ROOT%\B05-result.txt" 2>&1
set "toolRc=%errorlevel%"
type tool.txt >>"%ROOT%\B05-result.txt"
findstr /L /C:"Totals: 3 passed, 0 failed, 0 skipped, 0 blacklisted" tool.txt >nul || set "toolRc=1"
popd
set "rc=1"
if "%baseline%-%toolRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B05 scratch setup failed>>B05-result.txt
:report
if "%rc%"=="0" (echo B05=PASS>>B05-result.txt) else (echo B05=FAIL>>B05-result.txt)
type B05-result.txt
echo Please return B05-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
