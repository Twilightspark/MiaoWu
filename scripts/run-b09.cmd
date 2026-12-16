@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b08.cmd --auto >nul
set "baseline=%errorlevel%"
type B08-result.txt >B09-result.txt
echo B09-r1>>B09-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b09-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%\platforms" || goto setup_failed
for %%F in (mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll Qt5Gui.dll Qt5Widgets.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll platforms\qwindows.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_system_bus.exe mw_desktop.exe mw_demo_page.exe mw_demo_echo.exe test_surface.exe) do (
    copy /b "%ROOT%\b09\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set  "QT_QPA_PLATFORM=windows"
set "QT_PLUGIN_PATH="
set "QT_QPA_PLATFORM_PLUGIN_PATH="
echo B09 workspace volume=%SCRATCH:~0,2%>>B09-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_surface.exe -o surface.txt,txt >>"%ROOT%\B09-result.txt" 2>&1
set "surfaceRc=%errorlevel%"
type surface.txt >>"%ROOT%\B09-result.txt"
findstr /L /C:"Totals: 7 passed, 0 failed, 0 skipped, 0 blacklisted" surface.txt >nul || set "surfaceRc=1"
mw_desktop.exe --check-surface >>"%ROOT%\B09-result.txt" 2>&1
if errorlevel 1 set "surfaceRc=1"
popd
set "rc=1"
if "%baseline%-%surfaceRc%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B09 scratch setup failed>>B09-result.txt
:report
if "%rc%"=="0" (echo B09=PASS>>B09-result.txt) else (echo B09=FAIL>>B09-result.txt)
type B09-result.txt
echo Please return B09-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
