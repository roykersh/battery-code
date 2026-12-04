# <img src="assets/icon.png" alt="" width="40" align="absmiddle"> Battery Code

A small tab under the laptop camera, at the top centre of the screen. It is always there (except during fullscreen apps).
Hover it and it slides open into an info bar. The top row holds the controls: your live **Claude account** with its usage,
**Keep awake**, and **Taildrop** buttons for sending files. Below it, while anything is connected, a second row shows up to 4
battery devices and USB drives. Move the mouse away and it closes.

![The tab under the camera opens on hover into an info bar: batteries in green, amber and red with a charging bolt, then USB drives with free space in blue, amber and red, then both together](assets/showcase.gif)

*Made-up devices, drawn by the widget's own code (`batteryfloat.exe --demo`).*

## Install
Download `batteryfloat.exe` from the [latest release](https://github.com/roykersh/battery-code/releases/latest), put it
in a folder of your own (for example `C:\Tools\battery-float\bin`) and run it once. It adds itself to Windows startup.
For a desktop icon, right-click the exe > Show more options > Send to > Desktop (create shortcut): the exe carries the logo.
There is nothing else to install: Windows 10/11 already ships .NET Framework 4.8.

To build it yourself instead: `tools\build.cmd` (writes `bin\batteryfloat.exe`).

Optional, for the extra features:
- **Drop to send** needs [Tailscale](https://tailscale.com) installed and signed in here and on the devices you send to
  (PCs, Android or iPhone). Without it the shelf still works, but there are no device buttons.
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
  - It sets both to *Do nothing* and asks Windows to keep the system running (`SetThreadExecutionState`).
  - No admin rights are needed.
- **While ON:** a red glow surrounds the tab and the bar, and the hint line says
  "Stays on with the lid closed. Lower the brightness."
- **OFF:** puts the saved values back on the power plan they came from. Exit does the same.
- **It never survives a restart.** If the app crashed while it was ON, the next start sees `restore_pending=1` and restores.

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
- Right-click the open bar for Keep awake, Claude accounts (switch, save, forget), Clear the shelf, Start with Windows,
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
  | `restore_pending`, `lid_scheme`, `lid_ac`, `lid_dc` | Keep awake: the saved lid-close actions to put back |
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
- **Power settings**: the lid-close action (`SUB_BUTTONS LIDACTION`, AC and DC) of your power plan, only while Keep awake is
  on. The saved values are put back when it goes off, on Exit, or on the next start.
- **Bluetooth and drives**: read only. It listens to BLE adverts and reads battery and free-space values, and never pairs,
  connects or writes anything.
- **Network**:
  - **Tailscale:** the local `tailscale.exe` lists your devices and sends the files you drop.
  - **api.anthropic.com:** `/api/oauth/usage`, every 5 min per saved account.
  - **platform.claude.com:** `/v1/oauth/token`, only to refresh an expired login of an account that is not live.

## License

MIT
