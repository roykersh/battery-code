@echo off
rem Three back-to-back test casts to the TV (picture + a steady tone each), one at a time. Only run with Roy's OK: it takes over the TV for
rem about 1.5 minutes. Hypothesis under test: the TV lines audio up with video by RTP time, and our two streams used independent random RTP origins.
rem   run 1: 440 Hz (low)   = both streams' RTP timestamps start at 0 (the new default)
rem   run 2: 660 Hz (mid)   = run 1 + Chrome's adaptive-latency header extension on the first frames
rem   run 3: 880 Hz (high)  = both streams share ONE random non-zero RTP origin
rem Results land in %TEMP%\av1.txt .. av3.txt
setlocal
cd /d "%~dp0.."
set EXE=bin\batteryfloat.cast7.exe
echo === RUN 1 of 3: LOW tone 440 Hz (12 s) ===
cmd /c "set BF_CL=3&& set BF_TONE=440&& %EXE% --cast-test %TEMP%\av1.txt basement 12 mirror 200"
timeout /t 6 /nobreak >nul
echo === RUN 2 of 3: MID tone 660 Hz (12 s) ===
cmd /c "set BF_CL=3&& set BF_TONE=660&& set BF_PDEXT=1&& %EXE% --cast-test %TEMP%\av2.txt basement 12 mirror 200"
timeout /t 6 /nobreak >nul
echo === RUN 3 of 3: HIGH tone 880 Hz (12 s) ===
cmd /c "set BF_CL=3&& set BF_TONE=880&& set BF_RTPBASE=shared&& %EXE% --cast-test %TEMP%\av3.txt basement 12 mirror 200"
echo === done ===
