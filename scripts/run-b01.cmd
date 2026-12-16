@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-w04.cmd --auto >nul
set "arc=%errorlevel%"
type W04-result.txt >B01-result.txt
echo B01-r3>>B01-result.txt
set "SCRATCH=%TEMP%\mw-b01-%RANDOM%-%RANDOM%"
if not defined TEMP goto setup_failed
mkdir "%SCRATCH%" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_storage_session.exe test_session.exe test_session_resilience.exe) do (
    copy /b "%ROOT%\b01\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
set "QT_QPA_PLATFORM=offscreen"
echo B01 workspace volume=%SCRATCH:~0,2%>>B01-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_session.exe -o session.txt,txt >>"%ROOT%\B01-result.txt" 2>&1
set "src=%errorlevel%"
type session.txt >>"%ROOT%\B01-result.txt"
findstr /L /C:"Totals: 8 passed, 0 failed, 0 skipped, 0 blacklisted" session.txt >nul || set "src=1"
test_session_resilience.exe -o resilience.txt,txt >>"%ROOT%\B01-result.txt" 2>&1
set "rrc=%errorlevel%"
type resilience.txt >>"%ROOT%\B01-result.txt"
findstr /L /C:"Totals: 5 passed, 0 failed, 0 skipped, 0 blacklisted" resilience.txt >nul || set "rrc=1"
popd
set "rc=1"
if "%arc%-%src%-%rrc%"=="0-0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B01 scratch setup failed>>B01-result.txt
:report
if "%rc%"=="0" (echo B01=PASS>>B01-result.txt) else (echo B01=FAIL>>B01-result.txt)
type B01-result.txt
echo Please return B01-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
