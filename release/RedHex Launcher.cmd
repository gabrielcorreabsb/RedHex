@echo off
rem Starts the launcher with its console hidden; a startup error is shown in a message box.
rem The WPF launcher is preferred when a release zip put one beside this file: it checks the
rem runtime folder, the title folder and the shipped files before a run. Without it, the
rem PowerShell launcher runs exactly as before, and --no-gui still reaches it.
setlocal
set "ROOT=%~dp0"
set "LAUNCHER="

rem --no-gui asks for the PowerShell launcher's console path: skip the WPF one then.
set "NOGUI="
echo(%*| findstr /i /c:"--no-gui" >nul && set "NOGUI=1"
if defined NOGUI goto powershell

if exist "%ROOT%RedHex Launcher.exe" set "LAUNCHER=%ROOT%RedHex Launcher.exe"

if defined LAUNCHER (
    start "RedHex launcher" "%LAUNCHER%"
    exit /b 0
)

:powershell
start "RedHex launcher" powershell -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "%ROOT%RedHex.ps1" %*
