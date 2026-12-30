@echo off
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
"%CSC%" /nologo /target:winexe /codepage:65001 /out:MicBoost.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll MicBoost.cs
if errorlevel 1 (
  echo BUILD FAILED. Copy the text above and send it to the author.
  pause
  exit /b 1
)
start "" MicBoost.exe
