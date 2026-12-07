@echo off
rem ONE consolidated real-TV session for the built-in Cast Streaming engine (Roy's OK needed; takes over the TV for about 9 minutes, one cast at a time).
rem Results land in %TEMP%\tvc_*.txt and a summary in %TEMP%\tvc_summary.txt. Nothing keeps running afterwards (each test stops its own ffmpeg and tells the TV to quit).
rem The laptop plays a looping flash + beep clip full screen (ffplay) while the REAL screen + REAL sound path casts it (the same code the widget runs).
rem   1-4  LIP SYNC / REAL PATH  14 s each. Every second the whole screen flashes white and a beep sounds at the same instant on the laptop.
rem        Judge on the TV: beep BEFORE, WITH or AFTER the flash? Runs differ by audio trim and pitch:
rem          run 1 = 700 Hz  trim -150 ms   run 2 = 1000 Hz trim -100 ms   run 3 = 1500 Hz trim -50 ms   run 4 = 2200 Hz trim 0 ms (today's setting)
rem        Tell which pitch was most together (and for that one: slightly early / late?). ALSO: was the LAPTOP silent while the cast ran,
rem        and does its sound come back by itself after each run?
rem   5    PLAY A FILE  15 s clip with music (the TV pulls it and plays it itself): picture and sound OK?
rem   6    TEN STARTS   10 x (start, 3 s, stop): your screen shows on the TV for a moment each time; nothing to judge, the log times the first picture.
rem   7    DRIFT        5 minutes of flash+beep (1000 Hz, trim 0). Judge the flash/beep gap in the first seconds and again in the last ones: same or drifting?
setlocal EnableDelayedExpansion
cd /d "%~dp0.."
set EXE=bin\batteryfloat.cast9.exe
set CLIP=C:\Users\Roy\Videos\gta6\fx-preview\fx-preview-2026-11-12.mp4
set BF_CL=3
for %%X in (ffmpeg.exe) do set "FFMPEG=%%~$PATH:X"
for %%X in (ffplay.exe) do set "FFPLAY=%%~$PATH:X"
del "%TEMP%\tvc_*.txt" 2>nul
call :sync 1 -150 700
call :sync 2 -100 1000
call :sync 3 -50 1500
call :sync 4 0 2200
echo === 5 of 7: PLAY A FILE (15 s, music): picture and sound? ===
%EXE% --cast-test "%TEMP%\tvc_file.txt" basement 15 file "%CLIP%"
ping -n 6 127.0.0.1 >nul
echo === 6 of 7: TEN STARTS (3 s each) ===
for /l %%i in (1,1,10) do (
  echo     start %%i of 10
  %EXE% --cast-test "%TEMP%\tvc_start%%i.txt" basement 3 mirror-screen 200
  ping -n 4 127.0.0.1 >nul
)
echo === 7 of 7: DRIFT, 5 minutes of flash+beep 1000 Hz: compare the gap now and at the end ===
call :clip 1000 330
start "" /b "%FFPLAY%" -fs -autoexit -loglevel quiet -t 320 "%TEMP%\tvc_clip1000.mp4"
cmd /c "set BF_ASHIFT=0&& %EXE% --cast-test %TEMP%\tvc_drift.txt basement 300 mirror-screen 200"
taskkill /f /im ffplay.exe >nul 2>&1
echo === done; summary ===
(
  for %%f in ("%TEMP%\tvc_start*.txt") do findstr /c:"reached" "%%f"
  findstr /c:"reached" /c:"stopped:" /c:"ffmpeg processes left" "%TEMP%\tvc_sync1.txt" "%TEMP%\tvc_sync2.txt" "%TEMP%\tvc_sync3.txt" "%TEMP%\tvc_sync4.txt" "%TEMP%\tvc_file.txt" "%TEMP%\tvc_drift.txt"
) > "%TEMP%\tvc_summary.txt"
type "%TEMP%\tvc_summary.txt"
del "%TEMP%\tvc_clip*.mp4" 2>nul
exit /b 0

:clip
rem %1 = beep pitch, %2 = seconds: a clip with a white flash (0.1 s) and a 50 ms beep at the start of every second
if exist "%TEMP%\tvc_clip%1.mp4" exit /b 0
"%FFMPEG%" -hide_banner -loglevel error -y -f lavfi -i "nullsrc=size=1280x720:rate=30,geq=lum='if(lt(mod(T,1),0.1),235,16)':cb=128:cr=128" -f lavfi -i "aevalsrc='if(lt(mod(t,1),0.05),0.8*sin(2*PI*%1*t),0)':s=48000:c=stereo" -t %2 -c:v libx264 -preset veryfast -pix_fmt yuv420p -c:a aac -b:a 128k "%TEMP%\tvc_clip%1.mp4"
exit /b 0

:sync
rem %1 = run number, %2 = audio trim in ms, %3 = pitch
echo === %1 of 7: LIP SYNC, real screen + real sound, pitch %3 Hz, audio trim %2 ms (14 s): beep before / with / after the flash? Laptop silent? ===
call :clip %3 20
start "" /b "%FFPLAY%" -fs -autoexit -loglevel quiet -t 19 "%TEMP%\tvc_clip%3.mp4"
cmd /c "set BF_ASHIFT=%2&& %EXE% --cast-test %TEMP%\tvc_sync%1.txt basement 14 mirror-screen 200"
taskkill /f /im ffplay.exe >nul 2>&1
ping -n 6 127.0.0.1 >nul
exit /b 0
