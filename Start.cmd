@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if not defined OpenPortal set "OpenPortal=true"
if not exist "LocateDesk.exe" goto source
".\LocateDesk.exe" %*
if "%ERRORLEVEL%"=="0" exit /b 0
goto failed
:source
if not exist "Build.cmd" goto incomplete
set "installed="
if not exist "release\LocateDesk\LocateDesk.exe" (
  call Build.cmd
  if errorlevel 1 exit /b 1
  if not errorlevel 0 exit /b 1
) else if exist "release\LocateDesk-win-x64.zip" (
  set "PATH=%LocalAppData%\Programs\nodejs;%PATH%"
  for /f "delims=" %%D in ('node.exe scripts\check-release.mjs --select') do set "installed=%%D"
  if not defined installed (
    echo Cannot verify a matching LocateDesk installation. No server was started.
    echo Check Node.js and tar.exe, or stop the old server and rebuild with Build.cmd.
    goto incomplete
  )
)
if not defined installed set "installed=LocateDesk"
echo Starting release\%installed%\LocateDesk.exe
"release\%installed%\LocateDesk.exe" %*
if "%ERRORLEVEL%"=="0" exit /b 0
:failed
echo LocateDesk stopped with an error. Check the startup messages above.
pause
exit /b 1

:incomplete
echo To run the ZIP, extract it completely into a new folder and run Start.cmd there.
pause
exit /b 1
