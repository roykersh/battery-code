@echo off
rem Builds the self-test (the widget + tools\selftest.cs) into bin\batteryfloat.selftest.exe and runs it.
rem   test.cmd          unit tests, the stream, and whole sessions against tools\cast_fake_receiver.py (loopback only)
rem   test.cmd --live   also captures this PC's screen for 2 s into a null sink and opens WASAPI loopback
rem It opens no window, and it never contacts a real TV: CastLink refuses any host but 127.0.0.1 while it runs.
rem Needs ffmpeg (for the session tests), Python 3 and an openssl (Git for Windows has one) for the fake receiver's certificate;
rem without them those tests are skipped, not failed.
setlocal
set "BIN=%~dp0..\bin\batteryfloat.selftest.exe"
call "%~dp0build.cmd" "%BIN%" "%~dp0selftest.cs" BatteryFloat.SelfTest || exit /b 1
set "OPENSSL="
for %%X in (openssl.exe) do set "OPENSSL=%%~$PATH:X"
if not defined OPENSSL if exist "%ProgramFiles%\Git\usr\bin\openssl.exe" set "OPENSSL=%ProgramFiles%\Git\usr\bin\openssl.exe"
set "CERTDIR=%TEMP%\bf-cast-cert"
if defined OPENSSL (
  if not exist "%CERTDIR%\c.pem" (
    mkdir "%CERTDIR%" 2>nul
    "%OPENSSL%" req -x509 -newkey rsa:2048 -nodes -keyout "%CERTDIR%\k.pem" -out "%CERTDIR%\c.pem" -days 3 -subj "/CN=fake-cast" >nul 2>&1
  )
  set "BF_CAST_CERT=%CERTDIR%"
)
set "RESULT=%TEMP%\batteryfloat-selftest.txt"
"%BIN%" "%RESULT%" %*
set RC=%ERRORLEVEL%
type "%RESULT%"
exit /b %RC%
