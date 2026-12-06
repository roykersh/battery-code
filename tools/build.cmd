@echo off
rem Builds the widget with the C# compiler that ships with Windows (.NET Framework 4).
rem   build.cmd                                     -> bin\batteryfloat.exe
rem   build.cmd bin\batteryfloat.new.exe            -> another output path (the running exe is locked: build beside it)
rem   build.cmd out.exe extra.cs BatteryFloat.Main  -> also compile extra.cs and use that class's Main (tools\test.cmd)
rem winexe: no console window. The .winmd files give it the Windows Bluetooth LE advert API.
set NET=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set WM=%WINDIR%\System32\WinMetadata
set "OUT=%~dp0..\bin\batteryfloat.exe"
if not "%~1"=="" set "OUT=%~f1"
set "EXTRA="
if not "%~2"=="" set "EXTRA="%~f2""
set "MAIN="
if not "%~3"=="" set "MAIN=/main:%~3"
for %%D in ("%OUT%") do if not exist "%%~dpD" mkdir "%%~dpD"
"%NET%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ %MAIN% /win32icon:"%~dp0..\assets\icon.ico" /resource:"%~dp0..\assets\icon.ico",app.ico /out:"%OUT%" ^
  /r:"%WM%\Windows.Devices.winmd" /r:"%WM%\Windows.Foundation.winmd" /r:"%WM%\Windows.Storage.winmd" ^
  /r:"%NET%\System.Runtime.dll" /r:"%NET%\System.Runtime.WindowsRuntime.dll" /r:"%NET%\System.Runtime.InteropServices.WindowsRuntime.dll" ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:System.Web.Extensions.dll ^
  "%~dp0batteryfloat.cs" %EXTRA%
