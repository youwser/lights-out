@echo off
rem Builds LightsOut.exe with the C# compiler that is already part of Windows.
cd /d "%~dp0"
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FW%\csc.exe" set FW=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
"%FW%\csc.exe" /nologo /target:winexe /optimize /win32icon:LightsOut.ico /out:LightsOut.exe ^
 /lib:"%FW%","%FW%\WPF" /r:PresentationFramework.dll,PresentationCore.dll,WindowsBase.dll,UIAutomationTypes.dll,System.Xaml.dll,System.Xml.dll,System.Xml.Linq.dll,System.Web.Extensions.dll,System.Core.dll,System.dll ^
 LightsOut.cs
if errorlevel 1 (echo. & echo Build failed. & pause) else echo Built LightsOut.exe
