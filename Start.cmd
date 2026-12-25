@echo off
setlocal
cd /d "%~dp0"
if not defined OpenPortal set "OpenPortal=true"
if not exist "LocateDesk.exe" goto source
"LocateDesk.exe" %*
goto done
:source
set "installed="
if not exist "release\LocateDesk\LocateDesk.exe" (
  call Build.cmd
  if errorlevel 1 exit /b 1
) else if exist "release\LocateDesk-win-x64.zip" (
  set "PATH=%LocalAppData%\Programs\nodejs;%PATH%"
  for /f "delims=" %%D in ('node.exe scripts\check-release.mjs --select') do set "installed=%%D"
  if not defined installed echo WARNING: Cannot verify the installed release. Starting the original folder, not the ZIP.
)
if not defined installed set "installed=LocateDesk"
echo Starting release\%installed%\LocateDesk.exe
"release\%installed%\LocateDesk.exe" %*
:done
if errorlevel 1 pause
