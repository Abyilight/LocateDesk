@echo off
setlocal
cd /d "%~dp0" || exit /b 1
title LocateDesk Server
if not exist ".\LocateDesk.exe" goto missing
for %%F in (app.js app.css viewer.js display-worker.js) do if not exist ".\wwwroot\assets\%%F" goto missing

echo LocateDesk Server - trusted LAN only
echo Keep this window open. Press Ctrl+C to stop.
echo On this server, open the Admin URL below and set the admin password.
echo On other computers, open the LAN URL. Approve them under Devices.
echo.
if not defined OpenPortal set "OpenPortal=true"
set "lanPort=5180"
if not "%~1"=="" set "lanPort=%~1"
".\LocateDesk.exe" "%lanPort%"
if "%ERRORLEVEL%"=="0" exit /b 0
echo.
echo Check for another running copy, a busy port, or a missing private IPv4 gateway.
echo For a saved LAN or HTTPS configuration, use Start.cmd instead.
pause
exit /b 1

:missing
echo Extract the entire LocateDesk ZIP to a folder before starting the server.
pause
exit /b 1
