@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "ROOT=%CD%"
set "PATH=%SystemRoot%\System32;%SystemRoot%"
call run-b01.cmd --auto >nul
set "baseline=%errorlevel%"
type B01-result.txt >B02-result.txt
echo B02-r1>>B02-result.txt
if not defined TEMP goto setup_failed
set "SCRATCH=%TEMP%\mw-b02-%RANDOM%-%RANDOM%"
mkdir "%SCRATCH%" || goto setup_failed
for %%F in (mw_system_bus.exe mw_process_guard.exe Qt5Core.dll Qt5Network.dll Qt5Test.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll) do (
    copy /b "%ROOT%\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
for %%F in (mw_model_provider.exe mw_model_gateway.exe test_model.exe) do (
    copy /b "%ROOT%\b02\%%F" "%SCRATCH%\%%F" >nul || goto setup_failed
)
set "MW_TEST_BUS=%SCRATCH%\mw_system_bus.exe"
set "MW_TEST_GUARD=%SCRATCH%\mw_process_guard.exe"
echo B02 workspace volume=%SCRATCH:~0,2%>>B02-result.txt
pushd "%SCRATCH%" || goto setup_failed
test_model.exe -o model.txt,txt >>"%ROOT%\B02-result.txt" 2>&1
set "model=%errorlevel%"
type model.txt >>"%ROOT%\B02-result.txt"
findstr /L /C:"Totals: 4 passed, 0 failed, 0 skipped, 0 blacklisted" model.txt >nul || set "model=1"
popd
set "rc=1"
if "%baseline%-%model%"=="0-0" set "rc=0"
goto report
:setup_failed
set "rc=1"
echo B02 scratch setup failed>>B02-result.txt
:report
if "%rc%"=="0" (echo B02=PASS>>B02-result.txt) else (echo B02=FAIL>>B02-result.txt)
type B02-result.txt
echo Please return B02-result.txt
if /i not "%~1"=="--auto" pause
popd
exit /b %rc%
