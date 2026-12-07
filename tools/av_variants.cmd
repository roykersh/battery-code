@echo off
rem Three back-to-back test casts to the TV (picture + a steady tone each), one at a time, for finding which sender setting makes the TV play
rem the sound together with the picture. Only run with Roy's OK: it takes over the TV for about 1.5 minutes.
rem   run 1: 440 Hz  (low tone)   = sender imitates Chrome's app launch + capabilities request
rem   run 2: 660 Hz  (mid tone)   = run 1 + Chrome's offer fields (h264 profile string, frame rate, bit rate, delay)
rem   run 3: 880 Hz  (high tone)  = run 2 + Chrome's audio (10 ms Opus, VBR) and video level 4.0 / 5 Mbit
setlocal
cd /d "%~dp0.."
set EXE=bin\batteryfloat.cast6.exe
echo === RUN 1 of 3: LOW tone 440 Hz (12 s) ===
cmd /c "set BF_CL=1&& set BF_TONE=440&& %EXE% --cast-test %TEMP%\av1.txt basement 12 mirror 200"
timeout /t 6 /nobreak >nul
echo === RUN 2 of 3: MID tone 660 Hz (12 s) ===
cmd /c "set BF_CL=2&& set BF_TONE=660&& %EXE% --cast-test %TEMP%\av2.txt basement 12 mirror 200"
timeout /t 6 /nobreak >nul
echo === RUN 3 of 3: HIGH tone 880 Hz (12 s) ===
cmd /c "set BF_CL=3&& set BF_TONE=880&& %EXE% --cast-test %TEMP%\av3.txt basement 12 mirror 200"
echo === done ===
