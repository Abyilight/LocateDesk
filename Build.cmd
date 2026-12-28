@echo off
setlocal
cd /d "%~dp0" || exit /b 1
set "PATH=%ProgramFiles%\dotnet;%LocalAppData%\Programs\nodejs;%PATH%"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
if exist "web\node_modules\.bin\tsc.cmd" goto frontend
call npm.cmd --prefix web ci --no-audit --no-fund
if not "%ERRORLEVEL%"=="0" exit /b 1
:frontend
call npm.cmd --prefix web run build
if not "%ERRORLEVEL%"=="0" exit /b 1
dotnet build Gateway -c Release
if not "%ERRORLEVEL%"=="0" exit /b 1
dotnet publish Gateway -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:IsTransformWebConfigDisabled=true -p:NuGetLockFilePath=packages.publish.lock.json -o .local\staging
if not "%ERRORLEVEL%"=="0" exit /b 1
node.exe scripts\package.mjs
if not "%ERRORLEVEL%"=="0" exit /b 1
node.exe scripts\check-release.mjs
if not "%ERRORLEVEL%"=="0" exit /b 1
echo LocateDesk: release\LocateDesk-win-x64.zip
