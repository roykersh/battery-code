# <img src="assets/icon.png" alt="" width="40" align="absmiddle"> Battery Code

A small tab under the laptop camera, at the top centre of the screen. It is always there (except during fullscreen apps).
Hover it and it slides open into an info bar. The top row holds the controls: your live **Claude account** with its usage,
**Keep awake**, **Cast** (to a smart TV, in two clicks) and **Taildrop** buttons for sending files. Below it, while anything is connected, a second row shows up to 4
battery devices and USB drives. Move the mouse away and it closes.

![The tab under the camera opens on hover into an info bar: batteries in green, amber and red with a charging bolt, then USB drives with free space in blue, amber and red, then both together](assets/showcase.gif)

*Made-up devices, drawn by the widget's own code (`batteryfloat.exe --demo`).*

## Install
Download `batteryfloat.exe` from the [latest release](https://github.com/roykersh/battery-code/releases/latest), put it
in a folder of your own (for example `C:\Tools\battery-float\bin`) and run it once. It adds itself to Windows startup.
For a desktop icon, right-click the exe > Show more options > Send to > Desktop (create shortcut): the exe carries the logo.
There is nothing else to install: Windows 10/11 already ships .NET Framework 4.8.

To build it yourself instead: `tools\build.cmd` (writes `bin\batteryfloat.exe`). `tools\build.cmd bin\batteryfloat.new.exe`
builds beside a running copy (a running exe is locked), and `tools\test.cmd` runs the self-test (see Files and commands).

Optional, for the extra features:
- **Drop to send** needs [Tailscale](https://tailscale.com) installed and signed in here and on the devices you send to
  (PCs, Android or iPhone). Without it the shelf still works, but there are no device buttons.
- **Cast** plays video files on the TV by itself (no extra tool). **Full screen / This app** use Google Chrome's own casting when
  Chrome is installed (lowest delay), else [ffmpeg](https://ffmpeg.org) (`winget install Gyan.FFmpeg`, found on PATH, then in
  winget's package folder). Converting a file the TV cannot play also needs ffmpeg. With neither, the Cast panel lists your TVs
  but shows *Screen and app casting need ffmpeg: winget install Gyan.FFmpeg (video files don't)*.
- **Claude accounts** needs [Claude Code](https://claude.com/claude-code) (the `claude` CLI) signed in at least once.
  Without it the account item just says *no saved login*.

## What the colours mean
| | Green / blue | Amber | Red |
|---|---|---|---|
| **Battery** (bar = charge left) | 50% and up (green) | under 50% | under 30% |
| **USB drive** (bar = free space) | 50% free and up (blue) | under 50% free | under 30% free |

- **Detail lines:**
  - AirPods with buds and a case show `L 70  R 80  Case 40`.
  - Drives show `free of 58 GB`.
  - AirPods that are connected but have not broadcast yet show `waiting for signal`.
- **Connected AirPods always show their last reading** in full colour, however old it is: AirPods go quiet for minutes
  while connected, so there is no grey "seen N min ago" state. When they disconnect (or the battery runs out) the item
  goes away after about 45 s, which rides out a quick reconnect.
- **Charging:** a bolt appears next to the value.
- **The closed tab** shows one short bar: the lowest battery, or the fullest drive when only drives are connected.
- **Up to 4 slots:** batteries come first, with room kept for up to 2 drives.

## Keep awake (lid closed keeps running)
- Click **Keep awake** in the open bar (or right-click > Keep awake). The laptop then keeps running with the lid closed.
- **ON:**
  - It reads the current lid-close action for plugged in and battery (`powercfg /qh SCHEME_CURRENT SUB_BUTTONS LIDACTION`;
    the setting is hidden, so `/query` does not show it).
  - It saves both values to `settings.ini` with `restore_pending=1`.
  - It also saves the plan's display-off, console-lock display-off, sleep and hibernate timeouts (`VIDEOIDLE`, `VIDEOCONLOCK`, `STANDBYIDLE`,
    `HIBERNATEIDLE`, AC and DC) as `ka_saved=` lines, then sets them all to *never* and the lid action to *Do nothing*.
  - It holds a Windows power request for as long as it is ON (`PowerCreateRequest`: system + execution + display required) and
    `SetThreadExecutionState(SYSTEM + DISPLAY)`. Why both: on Modern Standby laptops `SYSTEM_REQUIRED` alone does not stop the
    standby that starts when the screen times out (seen in the System log as Kernel-Power 506 "Reason: Idle Timeout" while it was ON).
  - **The screen stays on** (default). `keep_awake_screen=off` in `settings.ini` lets the display turn off; the sleep timeouts and the
    request still apply, but a Modern Standby laptop may then go to standby anyway.
  - No admin rights are needed.
- **Diagnostics while ON:** it listens for `WM_POWERBROADCAST` suspend / resume, display on / off and the Modern Standby low-power
  epoch, and notices a clock gap (the app was not running = the PC slept). Each line goes to `%LOCALAPPDATA%\BatteryFloat\keepawake-log.txt`
  and the last ones to the `keep awake diagnostics:` line of `live-status.txt`; if Windows slept anyway the hint says `Windows slept at HH:MM anyway`.
  To check after a night: Event Viewer > System > Kernel-Power 506 (entering Modern Standby), 507, 42 (sleep) and 187 (an app called
  SetSuspendState; its properties name the program).
- **What it cannot block:** an explicit sleep request (`SetSuspendState`, the power button, a vendor tool such as ASUS AsusOptimization.exe,
  a scheduled sleep script). Power requests only stop *idle* sleep. Those events show up in the log above as SUSPEND.
- **While ON:** a red glow surrounds the tab and the bar, and the hint line says
  "Stays on, screen too, lid closed too. Lower the brightness." (plus "Windows slept at HH:MM anyway." if it happened)
- **OFF:** puts the saved values back on the power plan they came from. Exit does the same.
- **It never survives a restart.** If the app crashed while it was ON, the next start sees `restore_pending=1` and restores.

## Cast to a TV (any Google Cast TV, no Chrome menu)
Two clicks: **Cast**, then **Play a file...**, **Full screen** or **This app** on the TV's row. The TVs are the ones Chrome's
cast menu shows (Chromecast, Google TV, Android TV and TVs with Cast built in).
- **Click 1: Cast** opens a panel under the top row. It lists the TVs on your Wi-Fi and asks the network only now (a background
  thread, at most a few seconds, never at start-up; **Rescan** asks again). Speakers and speaker groups are left out: only
  devices that can show video are listed. No answer shows *No TVs found - same Wi-Fi?*.
- **Click 2:** a TV row has three buttons. Pick the one that matches what you watch, because the delay is very different:

  | Button | What it casts | Delay |
  |---|---|---|
  | **Play a file...** (or drop a video file on the row) | a video file from this PC, played by the TV itself | none: the TV reads the file and you seek with its remote |
  | **Full screen** / **This app: Google Chrome** | the screen, or the window that had focus before you opened the bar, through the built-in Cast Streaming sender (the protocol Chrome's own Cast uses), no Chrome and no window | the TV's target delay (250 ms) plus about 0.1 s of encoding; picture and sound share one clock (see below) |
  | the same two, when the TV does not accept the mirroring app (or `cast_engine=stream`) | the built-in ffmpeg stream | about 2 s measured (1 s pieces plus the TV's buffer) |

- **Play a file.** The TV pulls the file from a small web server in the widget (HTTP with Range, so it can seek) and plays it
  with its own decoder: full quality, no encoding on the PC, no delay. A Cast TV plays MP4 / M4V / MOV / MKV / WebM with H.264
  (8 bit), VP8 or VP9 video and AAC, MP3, Opus, Vorbis or FLAC audio as they are. Anything else (AVI, WMV, HEVC, 10 bit, AC3...)
  is converted by ffmpeg while it plays, and a file the TV refuses is converted too; converted files play live, so they
  cannot be seeked from the TV's remote. Without ffmpeg an unplayable format says so and what to install. The file's own sound
  is the TV's: the PC stays silent.
- **Full screen / This app, built-in Cast Streaming (the default).** The widget talks to the TV the way Chrome does: it launches
  the TV's *Chrome Mirroring* app (0F5096E8), sends an OFFER (H.264 + Opus, 16:9 canvas, target delay 250 ms) and gets the TV's
  UDP port in the ANSWER. Then ffmpeg encodes the screen (`ddagrab` on the GPU, `h264_qsv` when the PC has Intel Quick Sync,
  else x264 ultrafast; letterbox bars are added on the GPU) and Opus, and the widget packetizes the frames itself: Cast packets
  (RTP + 7 byte Cast header) encrypted with AES-128-CTR, RTCP sender reports every 500 ms, retransmits on the TV's NACKs and a
  new key frame when it asks. No Chrome, no window, no web server: the TV is not reading anything from this PC.
  - *Sync.* Picture and sound are stamped from the same capture clock (a minimum filter over the arrival times of both
    streams, so the pipeline's own jitter does not move the stamps), and the TV plays each frame at its stamp + 250 ms. The
    constant ffmpeg delays (video 60 ms, sound 35 ms) are estimates, not measured on the TV: **no receiver gives a playout
    log, so the A/V offset on the real TV is not measured by an instrument**, only checked by eye.
  - *Sound* is taken with WASAPI per-process loopback (Windows 10 2004+): a **Full screen** cast carries everything the PC plays except
    Battery Code's own sound, a **This app** cast only that app's sound (its process tree). That capture keeps delivering while the PC's
    speakers are muted, so **the PC goes silent during a screen / window cast**: its default output is muted when the cast reaches
    "casting" and put back when it ends. Restore guarantees: a note file (`%LOCALAPPDATA%\BatteryFloat\cast-mute.txt`, the device and
    whether it was already muted) is written before muting; the mute is lifted in the cast's teardown (Stop, TV left, capture died,
    error), when the widget exits, on a crash or kill of the process (ProcessExit / UnhandledException), and by the next start of the
    widget or of `--cast-test`, which restores a note left by a process that died. A PC that was already muted is left alone. File
    casts and idle never touch the mute. If per-process loopback is unavailable the whole device loopback is used and the PC is
    **not** muted (it cannot be, that capture goes silent with it). `cast_mute_pc=off` in `settings.ini` keeps the PC's sound on.
    **Kept muted during the cast:** Windows' volume keys and slider clear the mute, so while the cast runs one guard thread (it exists only
    for the cast) listens to the endpoint's change notifications and puts the mute back at once (13 ms measured), puts the PC's volume back
    to what it was, and hands the change to the TV: a volume key on the PC moves the TV's volume 2.5 times as much (down or up). A new default
    playback device (headphones plugged in) is muted too, and both are restored at the end (the note file lists every device and volume).
    Selftested on the real device (mute and volume changed "from another process", crash restore).
  - *This app = the whole window, fitted.* The window's rectangle (DWM extended frame bounds: no invisible resize borders or shadow, physical
    pixels like ddagrab) is clamped to its monitor and captured as that exact crop (checked pixel for pixel against a full-screen grab), scaled to
    fit (never cropped, never stretched) into a fixed **1920x1080** canvas with black bars (before this build the canvas was the window's own
    16:9 box, e.g. 1920x1078, and the capture was fixed at the moment you pressed it: a window that was moved, resized or went full screen
    afterwards showed only part of itself, which looks like a zoom). The cast now **follows the window**: twice a second it re-reads the
    rectangle, and once the window has stopped moving (a drag is not chased) the capture restarts on the new rectangle into the same canvas
    (same stream and OFFER; a gap of about half a second, then a key frame). A minimized window keeps its last picture; a closed window ends
    the cast ("The captured window closed."). The log has `FOLLOW window ... -> ...` lines. Tests: `window geometry` (10 window cases incl.
    1280x720, 900x700, 600x900, maximized on a 125% display, off-screen, second monitor, run through the real ffmpeg filter chain) and `follow`.
  - *Picture quality (1080p60).* A screen / window cast is **1920x1080 at 60 fps, H.264 Main level 4.2, 8 Mbit/s** by default
    (`cast_quality=quality`; the TV's own answer says its display is 1920x1080 at 60 Hz). `cast_quality=balanced` is 30 fps / 8 Mbit/s,
    `safe` 30 fps / 5 Mbit/s level 4.0 (what it was before); `cast_fps` (15..60) and `cast_kbps` (1000..40000) override the preset's numbers,
    `cast_encoder` (auto, x264, qsv-hw, qsv-sw, nvenc, amf) pins the encoder. All read at every cast start. **It is not the source's pixels:**
    a screen is captured at its own resolution (2880x1800 here), scaled to fit 1920x1080 (bars where the shape differs) and encoded lossy;
    at 8 Mbit/s that is clean for video and games, text is slightly softer than on the laptop. A file the TV plays itself (*direct*) is the
    source untouched; *remux* copies the picture untouched (any size / frame rate); only *convert* re-encodes (see below).
    - *Encoder.* `CastMirrorEnc.Pick` probes the real screen for 3.5 s per candidate (nvenc, Quick Sync on the GPU, amf, Quick Sync through RAM)
      and takes the first that delivers the frame rate, else x264; the answer and what each candidate did are in `cast-encoder.txt` (14 days).
      The old probe had cached x264 on this laptop; the new one picks **Quick Sync (qsv-hw)**: measured here (Intel Arc 140T, Core Ultra 9 285H,
      real screen, 6 s at 1080p60 14 Mbit/s, measured before the default became 8): qsv-hw 362 frames, CPU 3.2 s = 54 % of one core; x264 ultrafast 362 frames, CPU 9.6 s = 160 %
      of one core (about 10 % of the whole CPU). Both keep 60 fps; `tools\enc_bench.py` repeats it (frame gaps p99 about 45 ms for both).
    - *Falls back by itself.* A TV that refuses the offer, a hardware encoder that fails, or a capture that does not start -> the same cast one
      step lower (hardware -> x264; 60 fps/8 -> 30 fps/8 -> 30 fps/5 Mbit/s level 4.0), the notice says what was dropped. While casting, every
      3 s the frames really coming out of the encoder and the share of packets the TV asked for again are looked at: below 80 % of 60 fps or
      over 12 % re-sent, twice in a row -> 30 fps, 8 Mbit/s (the video restarts, the stream goes on, the notice says why).
    - *At 60 fps:* RTP time stamps are on the 90 kHz clock from the capture time (the lag subtracted from a frame's arrival is now
      `0.0267 + 1/fps` s, = 60 ms at 30 fps as measured before, 43 ms at 60 fps, +5 ms for Quick Sync: `tools\lag_probe.py video 8 x264 60 14000`),
      one key frame a second, the send history keeps 120 frames (2 s), frame ids are 8 bit as before, the OFFER says maxFrameRate 60,
      level avc1.4d002a and the real bit rate. Tests: `1080p60:` (60 fps sent, acked, no stall, valid H.264 level 4.2 at the fake receiver),
      `step-down:`, `tiers:` (fake TV refusing 60 fps / above 6 Mbit/s).
    - *Files.* Direct play and remux are untouched. Re-encoding (a codec the TV cannot play) keeps the size (capped at 1080p, never enlarged) and the
      frame rate (no `-r`), x264 veryfast crf 18, up to 20 Mbit/s, High level 4.2; an HDR (PQ / HLG) picture is tone-mapped to SDR (zscale +
      hable). `cast_hevc=try` offers an 8-bit HEVC file to the TV as it is (a refusal falls back to converting; 10-bit is always converted).
      The TV's mirroring app lists aac, opus, h264, hevc, vp8 as media it can take (CAPABILITIES_RESPONSE, `remoting` 2); whether its media
      player (CC1AD845) does not play HEVC files: tried on Roy's TV (STI6110), it goes IDLE on the LOAD and cancels it, so `cast_hevc` stays off
      (HEVC files are converted to H.264). That refusal exposed a bug, now fixed: the TV reports each cancelled LOAD only when the next LOAD
      replaces it, and the late `LOAD_CANCELLED` of the file was taken for a failure of the converted stream (the cast died after 14 s). Answers
      are now matched to the LOAD they are about (`loadReq`), and an IDLE with no play for 3 s counts as a refusal at once instead of after 23 s.
      Test: `files: a TV that goes IDLE on the file and cancels each LOAD late` (fake receiver `--stale-cancel`).
    - *Real-TV result (Roy, 1080p60 test pattern):* 8 Mbit/s fluent and good, 14 and 20 Mbit/s no better (14 maybe slightly worse), so **8 Mbit/s
      is the default** (`quality` = 60 fps / 8 Mbit/s); higher rates only through `cast_kbps`.
    - *Real-TV check:* `tools\tv_quality.cmd` (Roy's OK first, ~1.5 min): three 20 s runs of a 1080p60 test picture at 8 / 14 / 20 Mbit/s through
      the same path; the log's `RESULT` line says how many frames the TV really played per second (its own event log), re-sent packets, acks.
  - *TV delay:* `cast_delay_ms` in `settings.ini` (default 200, 50..1000) is the target delay of both streams (`targetDelay` in the OFFER), read
    at every cast start (no widget restart); the cast log's first line shows it (`delay=`). Lower = less picture and sound delay, less
    buffer against Wi-Fi jitter (late packets are dropped, the picture stutters). Untested on the TV below 200. The widget's own `settings.ini`
    save now keeps the cast keys that differ from their default (`cast_engine`, `cast_mute_pc`, `cast_audio_offset_ms`, `cast_delay_ms`);
    before, saving the file dropped them.
  - *Sound delay trim:* `cast_audio_offset_ms` (default 0, -1000..1000, milliseconds added to the audio stamps; negative = sound earlier)
    for a lip-sync that is off by a constant: calibrate with `tools\tv_checks.cmd` (runs the same flash + beep at -150/-100/-50/0).
  - *Sound sync, live.* While a screen / window cast runs on the built-in engine the bar's card has a **Sound sync** row: **-** moves the
    sound 20 ms earlier against the picture (**Shift**: 100 ms), **+** 20 ms later, with a readout (*sound -80 ms*), range +-800 ms. It
    applies to the next audio frames at once (the setting `cast_audio_offset_ms` is rewritten on every press, so the next cast starts there).
    Later opens a gap of silence the size of the step; earlier leaves out the Opus frames (10 ms each) that would otherwise play on top of
    the frame before, so the sound carries on back to back (a click of a few 10 ms, once per press). Sound late after the picture: press -.
  - *What the stamps are made of (measured offline with `tools\lag_probe.py`, no TV):* a frame's stamp is its arrival time minus the chain's
    fixed delay. x264 1080p: a frame handed to ffmpeg is on the pipe 7-12 ms later and complete (the next frame's delimiter) 41-45 ms later;
    the stamp uses 60 ms. Opus 10 ms frames: 11 ms at best (one 10 ms chunk) plus ffmpeg's bursts of ~7 packets every 70 ms (the stamps
    use media time, so the bursts do not matter); the stamp uses 35 ms. Both constants are 18-24 ms generous in the same direction, so
    the picture and the sound are stamped within ~6 ms of each other: **the widget's own chain is not what makes the sound late**. What is
    still unknown is the TV's audio against its video path, and the PC's own sound path (the loopback is taken at the mixer, before the
    output device's buffer, which would make the sound EARLY on the TV, not late). Fixed: libopus' look-ahead (312 samples = 6.5 ms), which the
    OFFER cannot tell the receiver to skip, is taken off the audio stamps. The cast log (`AUDIO capture ...`) lists the loopback's
    reported stream latency and device period for the real device.
  - *This app's sound:* the window's process is resolved first (`AudioTarget.Resolve`): a Store / UWP window (owner ApplicationFrameHost.exe, e.g.
    Movies & TV `Video.UI.exe`) is captured through its CoreWindow child's process, a window owned by a child process goes up to the top
    process of the same program, and the other processes of the same package (helpers outside the tree) are logged. The capture takes that
    process and its children. If it hears only silence for 3 s while the rest of the PC is playing, the capture switches (without a gap) to
    the sound of the whole PC except the widget, and the notice says *(sound of the whole PC)*. The log has the window, its owner, the
    resolution, the capture and its non-silent frame count. Unit-tested with made-up process tables (Chrome child, reused pid, Store frame,
    packaged WinUI app with a helper) and live with a real other process playing a quiet tone while the PC was muted.
  - *Cast log:* every widget cast (never the tests) writes `%LOCALAPPDATA%\BatteryFloat\cast-last.txt` while it starts and runs
    (the last five casts are kept: `cast-last.txt` newest, then `cast-last-1.txt` .. `cast-last-4.txt`; 300 KB at most each): the TV, the target, the engine, the ffmpeg command lines, the TV's messages, the state
    changes and why it ended. A closed link says how long after the offer and what the capture was doing ("...before any picture was sent
    (it had sent nothing back)"), so a failure can be read afterwards.
  - *Start:* about 1.4 to 2.8 s to the first picture on the TV with the encoder cached; the very first cast after an install
    spends 3 to 6 s probing which encoder works (QSV or x264) and caches the answer in `%LOCALAPPDATA%\BatteryFloat\cast-encoder.txt`.
  - If the TV does not take the mirroring app, or the capture cannot start, the widget says why in the notice and carries on
    with the ffmpeg stream below.
  - `settings.ini`: `cast_engine=auto` (default: built-in Cast Streaming, then the ffmpeg stream; Chrome only when ffmpeg is
    missing), `mirror` (same as auto, never Chrome), `chrome` (Chrome's own Cast through DevTools, as below), `stream` (only the
    ffmpeg stream).
  - **Picture and sound together (fixed 2026-12-07):** the TV only plays the sound when the two streams' RTP timestamps are aligned, so both
    start at 0 (a shared or independent random origin left the TV's audio pipeline waiting: it took about 130 audio frames, stopped acking and
    stayed silent while the picture played). Verified on the real TV with a test tone: origin 0 plays, with or without Chrome's adaptive-latency
    header extension; one shared random origin does not. Debug switches (environment variables): `BF_CL` (0-3, how closely the offer imitates
    Chrome's, default 3), `BF_RTPBASE` (default 0; `rand`, `shared` reproduce the silent case), `BF_PDEXT=1` (the extension, off by default),
    `BF_ASHIFT` (ms added to the audio stamps, for lip-sync trim), `BF_FBDBG=1` (feedback timeline), `BF_TONE` (test tone Hz).
    Real-TV scripts (only with Roy's OK): `tools\av_variants.cmd`, `tools\tv_checks.cmd` (lip sync trims, real sound path, play a file, ten starts, 5-minute drift).
  - `batteryfloat.exe --cast-peek <file> <TV name part>` writes what app the TV runs (no cast is started).
- **Full screen / This app through Chrome** (`cast_engine=chrome`, older and slower to start). The widget starts a separate Chrome of its own (profile in
  `%LOCALAPPDATA%\BatteryFloat\cast-chrome`, none of your tabs, a minimized window that is hidden once casting starts) and presses
  Chrome's Cast for you through DevTools (`Cast.startDesktopMirroring`); the "which screen / window" question is answered with
  `--auto-select-desktop-capture-source`, so there is no dialog. *This app* picks the window by its title, so two windows with
  the same title are ambiguous. Chrome's discovery finds this TV on only about half of its starts, so the widget starts Chrome
  again up to three times (about 10 s each, usually the first or second works), then falls back to the ffmpeg stream and says
  why in the notice. `cast_engine=chrome` selects this engine. Not verified: the sound of a screen cast through
  Chrome, and several monitors (the screen is picked as *Entire screen*, or *Screen 1* with more than one).
- **The ffmpeg stream** (fallback). A window is cast as **its area of the screen** (a crop), not through the window itself:
  capturing the window directly gives black frames for Chrome, Edge and Electron apps. So what is on top of that area is what
  the TV shows. Sound is what the PC plays (WASAPI loopback, read through COM), AAC in the stream; if the playback device cannot
  be opened the notice says *(no sound)*. The PC's own volume and mute apply: a muted PC casts silence.
- **Playback controls.** While a cast runs the bar shows a card under the top row (and the tray menu has *Pause the cast* / *Resume the cast*
  for a file). A **file** the TV plays itself: a seek bar with the elapsed and total time (click or drag to jump, it follows the TV's own
  status), **-10 s**, **play / pause**, **+10 s**, the TV's **volume** slider with **mute**, and **Stop**. A **converted** file or a
  **screen / window** cast is live, so it has no seek bar: only the TV's volume, mute and Stop (the volume works on the native Cast
  Streaming and the ffmpeg stream, not through the Chrome engine). **A file the widget converts has the same controls**: a file the TV
  cannot play itself is planned by `CastFile.Plan`: *direct* (the TV plays it), *remux* (H.264 8 bit up to level 4.2 / 1920x1088, any container and
  sound, e.g. an mkv with AC3 or DTS: the picture is **copied**, only the sound becomes stereo AAC; no quality loss, starts at once, little CPU,
  a failure falls back to the re-encode) or *convert* (the picture is re-encoded). Subtitle streams are not carried. Pause is the TV's own and
  ffmpeg is suspended meanwhile (nothing is made or buffered); a pause longer than 25 s is resumed by restarting the stream at the same place
  (the TV's connection may have timed out); a jump (seek bar, -10 s / +10 s) restarts ffmpeg with `-ss` at the new place (the key frame before it
  when the picture is copied) and loads the stream again, usually well under 2 s; presses made meanwhile collapse into the last one. The position
  is the widget's own clock (start place + time played), the length comes from ffprobe. The widget asks the TV for its status every 3 s, only while a file
  is cast (a screen cast asks once); the position between answers is counted locally. The commands are the Cast media protocol
  (PAUSE, PLAY, SEEK to an absolute time) and the receiver's SET_VOLUME; `cast_fake_receiver.py` answers them for the tests
  (`--duration`), and `batteryfloat.exe --cast-demo <folder>` draws the card (cast-7 .. cast-9). Not done: a Space-bar shortcut
  (the bar never takes keyboard focus).
- **While casting** the button reads **Stop cast - <TV>**: one click stops it. So does the tray menu (right-click > *Stop cast*),
  which also works while the bar is hidden by a fullscreen app. While a cast runs the bar asks Windows to stay out of screen
  capture (Windows 10 2004 and later), so it should not show on the TV.
- **How the stream works.** `ffmpeg` captures (`ddagrab` on the GPU, `gdigrab` as the fallback, for example while the PC is locked)
  and encodes H.264 (x264 ultrafast, zerolatency, up to 1080p, 30 fps, a keyframe every second) and AAC into a fragmented MP4. A
  small web server inside the widget, bound to the PC's address on the network that reaches the TV and answering only the TV,
  serves it live. The widget then opens the TV's Cast connection (TLS on port 8009), starts the Default Media Receiver and tells
  it to play that address as a live stream (a file: as a normal buffered video). ffmpeg and Chrome run in a Job Object: if the
  widget dies, they die with it.
- **It ends cleanly** when you stop it, when the TV leaves the app or is switched off, when the picture source dies (the window
  closed, Chrome closed) or when the widget exits: ffmpeg / Chrome are killed, the server's port is closed and the TV is told to
  stop its player.
- **Limits.** One cast at a time. Windows asks once to let Battery Code through the firewall (for the TV list and because the TV
  pulls files and the stream from your PC): allow it for your private network. Protected video (Netflix and similar) shows
  black when the screen is captured: use the service's own Cast button for that.
- Right-click > **Cast to a TV...** opens the same panel, and `cast=off` in `settings.ini` hides the whole feature.

## Drop to send (Taildrop)
- **Drop files** on the tab or the bar and they land on a shelf (icon or thumbnail, name, status, x to remove). The shelf is
  kept in `settings.ini`, so it survives a restart. Right-click > **Clear the shelf** empties it.
- **Buttons:** one per Tailscale device you can send to, from `tailscale file cp --targets`.
  - The OS column of `tailscale status` names each one **PC** or **Phone**.
  - Offline devices are greyed. The list refreshes when the bar opens.
- **Click a device** to send every file on the shelf (`tailscale file cp "<file>" <device>:`, run hidden). Each file shows
  *queued*, *sending*, *sent to PC* or *failed*; hover a file to see the error. Folders can't be sent (zip them first).

## Claude accounts (terminal `claude` and headless jobs)
- **The bar shows only the live account:** one ring for the 5-hour limit, with the percent used and the time until it
  resets, and the 7-day limit in small text.
  - Click it for a dropdown of the other saved accounts, each with its 5h / 7d use or its status (*sign in again*,
    *rate limited*).
  - Pick one to switch. Esc or a click outside closes the dropdown; the bar stays open while it is up.
  - Rings use the battery thresholds on what is left: amber under 50% left, red under 30% left.
  - Usage comes from `GET https://api.anthropic.com/api/oauth/usage` every 5 min. The last numbers are kept in
    `accounts-status.txt`, so they survive a restart and a rate-limited poll.
- **Saving accounts.** The terminal login lives in `~/.claude/.credentials.json` (`claudeAiOauth`) and `~/.claude.json`
  (`oauthAccount`). Battery Code saves each login it sees as a slot, encrypted for your Windows user (DPAPI) under
  `%LOCALAPPDATA%\BatteryFloat\accounts`.
  - It saves on start, every 5 min, and whenever Claude Code rewrites those files, so refreshed tokens are always kept.
  - Right-click > Claude accounts > **Save current Claude login as a slot** saves on demand.
  - To add an account, run `claude /login` in a terminal with it (not `/logout`), then let it be saved.
- **Switching** works from the dropdown, from right-click > Claude accounts, with **Ctrl+Alt+Shift+C** (next account, the
  ring flashes), or from a terminal:

  ```powershell
  batteryfloat.exe --switch Max        # or Business, Ultra, next; exit 0 = switched, 1 = failed, 2 = no such slot
  batteryfloat.exe --accounts          # saved accounts, which one is live, 5h / 7d use (never a token)
  ```

  When the app is running, the command hands the request to it (`WM_COPYDATA`), so one process owns the files and the bar
  shows the notice. When it is not running, the command switches by itself and starts a hidden copy that runs the guard
  (below). Capture the output (`| Out-String`) to see the one-line answer: the exe has no console window.

  Optional PowerShell shortcuts (add to your `$PROFILE`; change the path to where your exe is):

  ```powershell
  function cswitch {
      param([Parameter(Position = 0)][string]$Name = 'next')
      (& 'C:\Tools\battery-float\bin\batteryfloat.exe' --switch $Name | Out-String).Trim()
  }
  function caccounts { (& 'C:\Tools\battery-float\bin\batteryfloat.exe' --accounts | Out-String).TrimEnd() }
  ```

  Then `cswitch` goes to the next account, `cswitch Ultra` to a named one, and `caccounts` lists them.
- **Forget a slot:** right-click > Claude accounts > Forget a slot deletes that saved login from Battery Code. It does
  not sign the account out of Claude Code.
- **What a switch does:**
  1. It copies the live login back into its own slot first (refresh tokens rotate).
  2. It writes the target into the two files.
     - Only `claudeAiOauth` and `oauthAccount` change. Every other byte, including `mcpOAuth`, stays as it was.
     - `~/.claude.json` is rewritten often by running sessions, so each attempt is re-read, written, and checked. It
       retries up to 6 times.
     - A `.bak` of each file is made before the first switch of each run.
  3. **Running sessions switch too, on their next request.**
     - Before each request, Claude Code checks the mtime of `.credentials.json`. When it changes, it drops its cached
       token and reads the file again. Before any refresh it also re-reads the file, and adopts a token that differs
       from its own instead of writing the old one back.
     - Tested on 2.1.335: a headless session that was mid-run logged "the credential now belongs to a different
       principal" on its first request after a switch.
  4. **Guard.** For 60 s after a switch, it watches the files.
     - If a session on the old account writes it back, the newer old token is saved into the old slot (so that account
       stays signed in) and the new login is put back.
     - If `~/.claude.json` comes back with the old `oauthAccount`, that is put back too.
- **Auto-switch:** when the live account reaches 95% of its 5-hour or 7-day limit, it switches to the next account in
  order that is under 95%, and the ring flashes with a notice ("Switched Claude to Business: Max at 96%").
  - The order is `account_order` in `settings.ini` (default `Max,Business,Ultra`, matched against each account's plan
    name; team and enterprise orgs are named Business).
- **Every account stays signed in:**
  - An account that is not live refreshes its own token with Claude Code's own refresh call and saves the new tokens at
    once.
  - The live login is never refreshed by Battery Code: Claude Code does that, and the new token is saved to its slot when
    the file changes.
  - The check and the refresh run under one lock, so the same token is never refreshed from two places.
  - If a refresh is refused, the account shows *sign in again*.
- **No usage is spent:** the usage check and token refresh are not model calls and do not count against any limit.
- **Not covered:** the Claude desktop app has its own sign-in and is not switched by this.

## Behaviour
- The tab opens once the pointer has stayed on it for 120 ms.
  - A window being moved or resized (title-bar drag, Snap Layouts) never opens it. It is detected with `GetGUIThreadInfo` /
    `GUI_INMOVESIZE` on the foreground thread.
  - A file drag does open it: the tab then stops being click-through, so the drop lands on the bar.
- Clicks pass through the closed tab.
- **Tray icon:** the Battery Code logo sits in the notification area (under ^ hidden icons, or drag it onto the taskbar),
  so you can see it is running. Left-click it to show the bar for a moment; right-click it for the same menu as the bar.
- **Launching it again** (for example from a desktop shortcut) does not start a second copy: the running one shows the
  bar with "Battery Code is running".
- It closes 180 ms after the pointer leaves the bar.
- It hides while a fullscreen app or presentation runs.
- Right-click the open bar for Keep awake, Cast to a TV, Claude accounts (switch, save, forget), Clear the shelf, Start with Windows,
  Hide during fullscreen apps, Refresh, Diagnostics and Exit.
- **Bluetooth resets.** Turning Bluetooth off and on, sleep and resume, or a restart of the Bluetooth service can silently kill
  the advert listener. Battery Code rebuilds it on its own:
  - when Windows stops it;
  - when a scan finds it not running;
  - after resume from sleep;
  - from a watchdog when no advert at all arrives for 25 s, or when AirPods are connected but no reading has been
    accepted for 25 s. The watchdog backs off up to 5 min while things stay quiet.
- **After a device change** (and after resume) it rescans every 5 s for a minute, because AirPods come up one service at a time.
  A scan taken mid-reconnect that says "not connected" does not throw readings away: a device counts as connected for 45 s
  after a scan last saw it connected.
- Starts with Windows through `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BatteryFloat`. The value is rewritten on every
  start unless the menu option is unticked.
- **Settings** are in `%LOCALAPPDATA%\BatteryFloat\settings.ini` (plain `key=value`, written by the app):

  | Key | Meaning |
  |---|---|
  | `autostart`, `hidefullscreen` | the two menu options (1 = on) |
  | `cast` | `off` hides the Cast button and its menu item (default `on`) |
  | `cast_engine` | `stream` never uses Chrome's mirroring for Full screen / This app, only the ffmpeg stream (default `auto`) |
  | `restore_pending`, `lid_scheme`, `lid_ac`, `lid_dc`, `ka_saved` | Keep awake: the saved lid-close action and display / sleep timeouts to put back |
  | `keep_awake_screen` | `off` lets the display turn off while Keep awake is on (default: the screen stays on) |
  | `account_order` | Claude accounts in auto-switch order (default `Max,Business,Ultra`) |
  | `shelf` | one line per file on the shelf |
- It sits on the **primary** screen.

## Where the numbers come from
1. **Windows' own Bluetooth battery value** (the one in Settings > Bluetooth & devices): CfgMgr32,
   `{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2`. This covers most Bluetooth mice, keyboards and headsets.
2. **AirPods / Beats.** Windows never gets their battery, so it is read from the Apple BLE "proximity pairing" advert
   (company 0x004C, type 0x07, 27 bytes), decoded as OpenPods/AirPodsDesktop do. It comes in **10% steps**.
   - **Matching:** the advert address rotates, so a reading is used only when its model id matches AirPods *paired with this
     PC*. Only AirPods **connected to this PC** appear, and the signal must be at least -75 dBm.
     Other people's AirPods are ignored, and **AirPods connected to a phone or anything else never show**: only devices connected to this PC appear.
   - **Model id:** bytes 3-4, little-endian. For example `1F 20` = 0x201F, the AirPods Max (USB-C), the same as `PID&201F` in the Windows device id.
   - **Levels:** byte 6 holds the two bud nibbles (0-10 = x10%), and status bit 5 says which nibble is left. Byte 7 holds the
     charging bits and the case level. One-battery models (Max, Solo, Studio...) take the larger nibble.
3. **External drives:**
   - every Removable drive;
   - Fixed drives whose storage bus is USB, SD or MMC (`IOCTL_STORAGE_QUERY_PROPERTY`);
   - never the system drive, nor virtual drives such as Google Drive.
4. **PlayStation controllers (DualSense, DualSense Edge).** Windows has no battery value for them, so it is read from the
   controller's own HID input report (USB report 0x01 byte 53, Bluetooth report 0x31 byte 54): the low nibble is the level
   (0-10), the high nibble says discharging, charging or full. It only asks the controller for this battery byte: the handle is
   shared, so games keep working, and nothing is written. On Bluetooth it first reads feature report 0x05, which just switches the
   pad to its full reports. Charging shows a bolt.

**Not covered:** 2.4 GHz dongle devices such as Logitech Lightspeed or Razer HyperSpeed need vendor protocols, so use the free
HaloBattery (github.com/HeyOkay/HaloBattery) for those. Thunderbolt/NVMe external SSDs report the NVMe bus and are left out.

## Files and commands
- `bin\batteryfloat.exe`: the app. It is one small exe with no installs (.NET Framework 4.8 and WinRT Bluetooth).
- `tools\batteryfloat.cs`, `tools\build.cmd`: the source, built with the in-box `csc.exe` (C# 5). Exit the app before rebuilding.
- `batteryfloat.exe --dump <file>`: a diagnostic report. It lists the Bluetooth devices, the Windows battery values, the paired
  Apple models, every drive with its bus type and why it was included or excluded, and the raw status byte of each
  PlayStation controller. It then logs 12 s of Apple adverts with the
  accept/ignore reason for each.
- `%LOCALAPPDATA%\BatteryFloat\live-status.txt`: the running app rewrites it every 30 s. It shows the listener state, how often
  it was rebuilt and why, how long ago an advert (any, Apple battery, accepted) arrived, the age of the last device scan, and
  the items shown. Right-click > **Diagnostics** rewrites it and opens it in Notepad. Use it when the bar looks wrong;
  `--dump` starts a separate listener, so it cannot see the running app's state.
- `batteryfloat.exe --pinned`: stays open, for screenshots.
- `batteryfloat.exe --switch <name|next>`, `--accounts`: see Claude accounts above.
- `batteryfloat.exe --test-guard <file>`: runs a switch and the guard on made-up login files in a temp folder (fake
  tokens, no network) and writes PASS or FAIL.
- `batteryfloat.exe --pinned-demo`: like `--pinned`, with made-up devices.
- `batteryfloat.exe --discover <file>`: asks the network for Cast devices for 8 s and writes one line each (name, model,
  capability bits, address, shown or hidden). It sends only the mDNS question; no device is ever connected to.
- `batteryfloat.exe --cast-test <result> <TV name part> <seconds> file <video> | live | clock <page.html>`: a short cast of neutral
  content to one real TV for trying the pipeline (never the screen or your windows): a video file, a generated test pattern
  through the stream, or a window of a throwaway Chrome showing a clock page through Chrome's mirroring. It writes the TV's
  media status, what the TV runs before and after, and refuses speakers.
- `... --cast-test <result> <TV> <seconds> mirror | mirror-loop | mirror-audio | mirror-screen [delay ms]`: the built-in Cast Streaming sender on a test
  pattern and tone (`mirror-screen` casts this PC's screen: use it only when watching) and a
  line of numbers (start time, frames, NACKs, checkpoints); `--cast-peek` is described above.
- `batteryfloat.exe --cast-demo <folder>`: draws the Cast button and panel with made-up TVs into PNGs (`cast-*.png`), without
  a window, the network or ffmpeg.
- `tools\test.cmd [--live]`: builds `bin\batteryfloat.selftest.exe` (the widget plus `tools\selftest.cs`) and runs it. It opens no
  window and never contacts a TV: sessions run against `tools\cast_fake_receiver.py`, a TLS server on 127.0.0.1 that decodes
  every message with its own protobuf reader, plays the TV and fetches the stream (or a file with Range requests) for ffprobe;
  and `tools\cast_fake_chrome.py`, a fake Chrome DevTools server for the Chrome engine. `cast_fake_receiver.py --mirror` also plays Chrome Mirroring: it checks the OFFER, answers it, decrypts the UDP frames (AES-CTR), writes them as H.264, and can drop a packet (NACK) or ask for a key frame (PLI). It covers the CastMessage
  encoding, the mDNS parser (made-up packets), the MP4 splitter, the ffmpeg command lines, the HTTP server, the panel and
  the whole connect / load / stop / TV-leaves flows. It needs Python 3 and openssl (Git for Windows has one) for the fake
  receiver's certificate; without them those parts are skipped. `--live` also captures this PC for real into a null sink or
  the fake receiver, and opens WASAPI loopback.
- `batteryfloat.exe --check-login <file>`: a read-only check that the account switch can rewrite the two Claude login files
  without changing anything else, and which login is live. It never prints a token.
- To rebuild the GIF: `batteryfloat.exe --demo <dir>`, then `py -3.13 tools\make_gif.py <dir>`. The result goes to `assets\showcase.gif`.

## What it touches
- **Registry**: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BatteryFloat` (start with Windows). Untick the menu option to
  remove it.
- **Files**:
  - `%LOCALAPPDATA%\BatteryFloat\settings.ini` and `live-status.txt`, plus the report or frames you ask for with
    `--dump` / `--demo`.
  - `%LOCALAPPDATA%\BatteryFloat\accounts\*.bin`: the saved Claude logins, DPAPI-encrypted for your Windows user.
  - `%LOCALAPPDATA%\BatteryFloat\accounts-status.txt` (labels, e-mails and usage of the saved accounts, no tokens) and
    `last-switch.txt` (the answer to the last `--switch`).
- **Hotkey**: Ctrl+Alt+Shift+C (switch to the next Claude account), registered while the app runs.
- **Claude login files** (only when you switch accounts): `~/.claude/.credentials.json` (the `claudeAiOauth` key only) and
  `~/.claude.json` (the `oauthAccount` key only), with a `.bak` of each next to them.
- **Power settings**: the lid-close action (`SUB_BUTTONS LIDACTION`), the display-off, console-lock, sleep and hibernate timeouts (AC and DC) of your power plan, only while Keep awake is
  on. The saved values are put back when it goes off, on Exit, or on the next start.
- **Bluetooth and drives**: read only. It listens to BLE adverts and reads battery and free-space values, and never pairs,
  connects or writes anything.
- **Network**:
  - **Cast** (only after you click Cast): an mDNS question to 224.0.0.251:5353 on each network adapter; a TLS connection to
    the TV you pick (port 8009); a listening port on your PC's address on that network, answering only that TV (a video file you
    chose, or the live stream). `ffmpeg.exe` is started as a hidden child process and captures the screen or one window and the
    sound the PC plays, or converts a file. With Chrome installed, a separate hidden Chrome (own profile folder) does the casting
    and talks to this widget only over a DevTools port on 127.0.0.1.
  - **Tailscale:** the local `tailscale.exe` lists your devices and sends the files you drop.
  - **api.anthropic.com:** `/api/oauth/usage`, every 5 min per saved account.
  - **platform.claude.com:** `/v1/oauth/token`, only to refresh an expired login of an account that is not live.

## License

MIT
