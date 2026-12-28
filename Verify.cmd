@echo off
setlocal
cd /d "%~dp0" || exit /b 1
set "PATH=%ProgramFiles%\dotnet;%LocalAppData%\Programs\nodejs;%PATH%"
call Build.cmd
if not "%ERRORLEVEL%"=="0" exit /b 1
call npm.cmd --prefix web run test:offline
if not "%ERRORLEVEL%"=="0" exit /b 1
dotnet run --project tests -c Release -- release\LocateDesk\LocateDesk.exe
rem An unhandled .NET exception can return a negative Windows exit code.
if not "%ERRORLEVEL%"=="0" exit /b 1
set "LD_TEST_RELEASE=1"
call npm.cmd --prefix web test
if not "%ERRORLEVEL%"=="0" exit /b 1
set "LD_TEST_PORTAL=1"
call npm.cmd --prefix web test -- --output=../.local/portal-results
if not "%ERRORLEVEL%"=="0" exit /b 1
set "LD_TEST_PORTAL="
set "LD_TEST_IP=127.0.0.1"
call npm.cmd --prefix web test
if not "%ERRORLEVEL%"=="0" exit /b 1
set "LD_TEST_SHARED=1"
call npm.cmd --prefix web test
if not "%ERRORLEVEL%"=="0" exit /b 1
