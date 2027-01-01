@echo off
rem Builds prfl and its tests. Start it with run.cmd.
setlocal
where dotnet >nul 2>nul
if errorlevel 1 (
  echo Install the .NET 10 SDK first: https://dotnet.microsoft.com/download
  pause
  exit /b 1
)
dotnet build "%~dp0Prfl.slnx"
rem Keeps the window open to show what went wrong, if this was started with a double-click.
if errorlevel 1 (
  pause
  exit /b 1
)
