@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b05.cmd --auto >nul
set "baseline=%errorlevel%"
type B05-result.txt >B06-result.txt
echo B06-r1>>B06-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b06-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%\platforms" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll Qt5Gui.dll Qt5Widgets.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll platforms\qwindows.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
copy /b "%ROOT%\b01\mw_storage_session.exe" "%SCRATCH%\mw_storage_session.exe" >nul || goto setup_failed
for %%F in (mw_skill_local.exe mw_agent_default.exe test_skill.exe) do (
    copy /b "%ROOT%\b06\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
echo B06 workspace volume=%SCRATCH:~0,2%>>B06-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_skill.exe -o skill.txt,txt >>"%ROOT%\B06-result.txt" 2>&1
set "skillRc=%errorlevel%"
type skill.txt >>"%ROOT%\B06-result.txt"
findstr /L /C:"Totals: 3 passed, 0 failed, 0 skipped, 0 blacklisted" skill.txt >nul || set "skillRc=1"
popd
set "rc=1"
if "%baseline%-%skillRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B06 scratch setup failed>>B06-result.txt
:report
if "%rc%"=="0" (echo B06=PASS>>B06-result.txt) else (echo B06=FAIL>>B06-result.txt)
type B06-result.txt
echo Please return B06-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
