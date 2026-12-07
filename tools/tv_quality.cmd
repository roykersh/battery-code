@echo off
rem ONE small real-TV session for the 1080p60 picture (Roy's OK needed; takes over the TV for about 1.5 minutes, one cast at a time, nothing keeps running afterwards).
rem Three runs of 20 s each. Every run casts a synthetic 1920x1080 picture at 60 fps through the SAME mirroring path a real screen cast uses:
rem a bar sweeping across at speed, a frame counter, and a white strip across the top that flashes for 0.1 s every second together with a beep.
rem   run 1 =  8 Mbit/s, beep 440 Hz     run 2 = 14 Mbit/s, beep 880 Hz     run 3 = 20 Mbit/s, beep 1320 Hz
rem Judge on the TV (tell the pitch of the run you mean): smooth motion (60 fps looks fluid, 30 fps steps)? sharp text/numbers? any blocks, stutter, freezes?
rem Results: %TEMP%\tvq_1.txt .. tvq_3.txt: the line "RESULT" says how many frames the TV really played per second (its own event log), how many it had to ask for again.
rem   tv_quality.cmd hevc   also plays a 10 s HEVC (H.265) clip as a file (direct) to see if the TV takes it (cast_hevc=try): one more 15 s.
setlocal
cd /d "%~dp0.."
set EXE=bin\batteryfloat.cast14.exe
set BF_FPS=60
del "%TEMP%\tvq_*.txt" 2>nul
call :run 1 8000 440
call :run 2 14000 880
call :run 3 20000 1320
if /i "%~1"=="hevc" call :hevc
echo === done ===
for %%F in ("%TEMP%\tvq_*.txt") do (echo --- %%~nxF & findstr /b /c:"RESULT" /c:"quality run" /c:"reached" /c:"HEVC" "%%F")
exit /b 0

:run
echo === run %1 of 3: 1080p60 at %2 kbps, beep %3 Hz, 20 s ===
cmd /c "set BF_KBPS=%2&& set BF_TONE=%3&& %EXE% --cast-test %TEMP%\tvq_%1.txt basement 20 mirror-q"
ping -n 5 127.0.0.1 >nul
exit /b 0

:hevc
for %%X in (ffmpeg.exe) do set "FFMPEG=%%~$PATH:X"
if not defined FFMPEG for /f "delims=" %%X in ('dir /b /s "%LOCALAPPDATA%\Microsoft\WinGet\Packages\Gyan.FFmpeg*\ffmpeg.exe" 2^>nul') do set "FFMPEG=%%X"
"%FFMPEG%" -y -loglevel error -f lavfi -i testsrc2=size=1920x1080:rate=30 -f lavfi -i sine=frequency=660:sample_rate=48000 -t 10 -c:v libx265 -preset ultrafast -pix_fmt yuv420p -tag:v hvc1 -c:a aac -movflags +faststart "%TEMP%\tvq_hevc.mp4"
echo === HEVC file, 10 s: does the picture appear (and the beep)? ===
cmd /c "set BF_HEVC=1&& %EXE% --cast-test %TEMP%\tvq_hevc.txt basement 10 file %TEMP%\tvq_hevc.mp4"
exit /b 0
