@echo off
title NetMeter v1 - Build
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo [X] .NET Framework 4 compiler not found.
  pause
  exit /b 1
)
taskkill /im NetMeter.exe /f >nul 2>&1
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /win32icon:icon.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /out:NetMeter.exe NetMeter.cs
if errorlevel 1 (
  echo.
  echo [X] Build FAILED - send a screenshot of this window to Claude.
  pause
  exit /b 1
)
echo.
echo [OK] NetMeter.exe is ready. Starting it now...
start "" "%~dp0NetMeter.exe"
timeout /t 3 >nul
