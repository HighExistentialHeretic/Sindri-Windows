@echo off
setlocal EnableExtensions DisableDelayedExpansion
title Sindri - Compile and Run
cd /d "%~dp0" || goto failed
if exist "Sindri files\Source\Sindri.cs" cd "Sindri files"
if not exist "Source\Sindri.cs" (
    echo Extract the entire ZIP first, then open Compile and Run again.
    goto failed
)
set "compiler=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%compiler%" (
    echo Sindri needs 64-bit Windows with .NET Framework 4.8.
    goto failed
)
echo Compiling Sindri...
set "output=Sindri-%RANDOM%-%RANDOM%.exe"
"%compiler%" /nologo /target:winexe /optimize+ /define:PORTABLE /codepage:65001 /win32icon:Sindri.ico /out:"%output%" ^
 /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll ^
 /resource:Source\Stone.png,Sindri.Stone.png /resource:"Source\Tool Icons.png",Sindri.ToolIcons.png /resource:"Source\Color Swap.png",Sindri.ColorSwap.png /resource:Source\Christmas.png,Sindri.Christmas.png ^
 Source\Sindri.cs Source\WindowsRelease.cs Source\BuildNumber.cs
if errorlevel 1 goto failed
move /y "%output%" "Sindri.exe" >nul
if errorlevel 1 (
    echo Close any running copy of Sindri and try again in a writable folder.
    goto failed
)
if /i "%~1"=="--build-only" exit /b 0
echo Opening Sindri...
start "" "%CD%\Sindri.exe"
if errorlevel 1 goto failed
exit /b 0

:failed
echo Sindri could not start. See the message above.
if /i not "%~1"=="--build-only" pause
exit /b 1
