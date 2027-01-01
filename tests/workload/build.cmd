@echo off
rem Builds the test workload on Windows and prints the path of the program.
rem Needs the C++ build tools from Visual Studio or Visual Studio Build Tools.
setlocal
set "folder=%~dp0"
where cl >nul 2>nul
if not errorlevel 1 goto build

set "installer=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
if not exist "%installer%\vswhere.exe" goto missing
pushd "%installer%"
for /f "delims=" %%i in ('vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath') do set "vs=%%i"
popd
if not defined vs goto missing
call "%vs%\VC\Auxiliary\Build\vcvars64.bat" >nul
if errorlevel 1 exit /b 1

:build
if not exist "%folder%bin" mkdir "%folder%bin"
rem NOICF stops the linker from merging the test functions, which have identical code.
cl /nologo /O1 /Zi "%folder%workload.c" /Fe"%folder%bin\workload.exe" /Fo"%folder%bin\workload.obj" /Fd"%folder%bin\compiler.pdb" /link /DEBUG /OPT:NOICF 1>&2
if errorlevel 1 exit /b 1
echo %folder%bin\workload.exe
exit /b 0

:missing
echo Couldn't find the Visual C++ compiler. Install "Desktop development with C++" in the Visual Studio Installer. 1>&2
exit /b 1
