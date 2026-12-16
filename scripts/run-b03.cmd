@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b02.cmd --auto >nul
set "baseline=%errorlevel%"
type B02-result.txt >B03-result.txt
echo B03-r1>>B03-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b03-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%\platforms" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll Qt5Gui.dll Qt5Widgets.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll platforms\qwindows.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
copy /b "%ROOT%\b01\mw_storage_session.exe" "%SCRATCH%\mw_storage_session.exe" >nul || goto setup_failed
for %%F in (mw_agent_default.exe mw_ui_chat.exe test_chat.exe) do (
    copy /b "%ROOT%\b03\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
set "QT_QPA_PLATFORM=windows"
echo B03 workspace volume=%SCRATCH:~0,2%>>B03-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_chat.exe -o chat.txt,txt >>"%ROOT%\B03-result.txt" 2>&1
set "chat=%errorlevel%"
type chat.txt >>"%ROOT%\B03-result.txt"
findstr /L /C:"Totals: 4 passed, 0 failed, 0 skipped, 0 blacklisted" chat.txt >nul || set "chat=1"
popd
set "rc=1"
if "%baseline%-%chat%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B03 scratch setup failed>>B03-result.txt
:report
if "%rc%"=="0" (echo B03=PASS>>B03-result.txt) else (echo B03=FAIL>>B03-result.txt)
type B03-result.txt
echo Please return B03-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
