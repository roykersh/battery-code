@echo off
rem ONE consolidated real-TV session for the built-in Cast Streaming engine (Roy's OK needed; takes over the TV for about 9 minutes, one cast at a time).
rem Results land in %TEMP%\tvc_*.txt and a summary in %TEMP%\tvc_summary.txt. Nothing keeps running afterwards (each test stops its own ffmpeg and tells the TV to quit).
rem   1-3  LIP SYNC  12 s each: white flash on the whole picture for 0.1 s at the start of every second, a 50 ms beep at the same instant.
rem        Look/listen: is the beep BEFORE, WITH or AFTER the flash?  Run 1 = 700 Hz (low, audio stamped 60 ms earlier), run 2 = 1000 Hz (as is),
rem        run 3 = 1500 Hz (high, audio stamped 60 ms later). Tell which run (low / mid / high) was most together.
rem   4    REAL SOUND PATH  15 s: your PC plays the music clip itself (no window, your speakers too) while your screen is cast: does the TV play the music with the picture?
rem   5    PLAY A FILE  15 s clip with music (the TV pulls it and plays it itself): picture and sound OK?
rem   6    TEN STARTS   10 x (start, 3 s, stop): your screen shows on the TV for a moment each time; nothing to judge, the log times the first picture.
rem   7    DRIFT        5 minutes of flash+beep (1000 Hz). Judge the flash/beep gap in the first seconds and again in the last ones: same or drifting?
setlocal EnableDelayedExpansion
cd /d "%~dp0.."
set EXE=bin\batteryfloat.cast8.exe
set CLIP=C:\Users\Roy\Videos\gta6\fx-preview\fx-preview-2026-11-12.mp4
set BF_CL=3
del "%TEMP%\tvc_*.txt" 2>nul
echo === 1 of 7: LIP SYNC, LOW tone 700 Hz (12 s): beep before / with / after the flash? ===
cmd /c "set BF_TONE=700&& set BF_ASHIFT=-60&& %EXE% --cast-test %TEMP%\tvc_sync1.txt basement 12 mirror-sync 200"
ping -n 6 127.0.0.1 >nul
echo === 2 of 7: LIP SYNC, MID tone 1000 Hz (12 s) ===
cmd /c "set BF_TONE=1000&& set BF_ASHIFT=0&& %EXE% --cast-test %TEMP%\tvc_sync2.txt basement 12 mirror-sync 200"
ping -n 6 127.0.0.1 >nul
echo === 3 of 7: LIP SYNC, HIGH tone 1500 Hz (12 s) ===
cmd /c "set BF_TONE=1500&& set BF_ASHIFT=60&& %EXE% --cast-test %TEMP%\tvc_sync3.txt basement 12 mirror-sync 200"
ping -n 6 127.0.0.1 >nul
echo === 4 of 7: REAL SOUND PATH (15 s): your PC plays the music clip (no window) and your screen is cast; the TV should play the same music with your screen ===
for %%X in (ffplay.exe) do set "FFPLAY=%%~$PATH:X"
if defined FFPLAY start "" /b "%FFPLAY%" -nodisp -autoexit -loglevel quiet -t 17 "%CLIP%"
%EXE% --cast-test "%TEMP%\tvc_real.txt" basement 15 mirror-screen 200
ping -n 6 127.0.0.1 >nul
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
cmd /c "set BF_TONE=1000&& set BF_ASHIFT=0&& %EXE% --cast-test %TEMP%\tvc_drift.txt basement 300 mirror-sync 200"
echo === done; summary ===
(
  for %%f in ("%TEMP%\tvc_start*.txt") do findstr /c:"reached" "%%f"
  findstr /c:"sync stamps" /c:"reached" /c:"stopped:" /c:"ffmpeg processes left" "%TEMP%\tvc_sync1.txt" "%TEMP%\tvc_sync2.txt" "%TEMP%\tvc_sync3.txt" "%TEMP%\tvc_real.txt" "%TEMP%\tvc_file.txt" "%TEMP%\tvc_drift.txt"
) > "%TEMP%\tvc_summary.txt"
type "%TEMP%\tvc_summary.txt"
