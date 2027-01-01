@echo off
rem Starts prfl as it was last built with build.cmd. Add the path of a recording to open it.
setlocal
if not exist "%~dp0src\Prfl.App\bin\Debug\net10.0\prfl.exe" (
  echo prfl hasn't been built yet. Run build.cmd first.
  pause
  exit /b 1
)
dotnet run --no-build --project "%~dp0src\Prfl.App" -- %*
rem Keeps the window open to show what went wrong, if this was started with a double-click.
if errorlevel 1 (
  pause
  exit /b 1
)
