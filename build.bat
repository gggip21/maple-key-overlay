@echo off
rem Builds MapleKeyOverlay.exe with the C# compiler that ships with Windows (no install needed).
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /win32icon:icon.ico /win32manifest:helper\app.manifest /out:MapleKeyOverlay.exe /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll helper\Program.cs
if errorlevel 1 goto fail
echo.
echo Build OK: MapleKeyOverlay.exe
if not defined CI pause
exit /b 0
:fail
echo.
echo Build FAILED. If MapleKeyOverlay.exe is running, quit it from the tray icon and try again.
if not defined CI pause
exit /b 1
