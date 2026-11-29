# DualSync

Play the same Windows audio on two laptops at once, in step. The **host** laptop captures whatever it plays (WASAPI loopback,
no virtual cable needed for the basic mode) and sends it over your network or a direct Ethernet cable; the **client** laptop
plays it. Each laptop can play the full stereo sound, only the Left or Right channel, or a Mono mix.

## Get DualSync (do this on BOTH laptops)

**Option A - ready-made exe.** On this repository's **Releases** page (or the latest successful run under the **Actions** tab ->
artifact `DualSync-win-x64`) download `DualSync.exe` and double-click it. It is built automatically by GitHub from this source. It is
portable (no shortcuts or uninstaller) and unsigned, so Windows SmartScreen shows "Windows protected your PC": **More info -> Run anyway**.

**Option B - installer that builds it on your PC** (adds Start menu + desktop shortcuts and an uninstall entry):
1. **Code -> Download ZIP** on GitHub (or `git clone`), then right-click the ZIP -> **Extract All...** (do not run files from inside the ZIP).
2. Double-click **`Install-DualSync.bat`** (SmartScreen: More info -> Run anyway).
3. Wait a few minutes. It needs internet once: it fetches the .NET 8 SDK if missing (about 200 MB, no admin rights) and the NAudio
   library, builds DualSync, installs it to `%LOCALAPPDATA%\Programs\DualSync`, and offers the firewall rule (one administrator prompt).
   If the build fails the installer prints the error.

## How the synchronization works (short)

* Both laptops measure the difference between their clocks (a small ping/pong 8 times a second, like NTP).
* Every captured sample is stamped with the host's clock. Each laptop plays that sample exactly **Sync delay** milliseconds later
  (e.g. 60 ms), on its own clock, taking its own sound card's output latency into account. A tiny speed correction (under 0.4 %,
  inaudible) absorbs clock drift. So both laptops emit the same sample at the same real moment.
* The **Sync delay** is what makes it robust: packets have that long to arrive. On a cable 40 ms is plenty; on Wi-Fi use 90-160 ms.

## Two ways to run the host

| | Direct (default) | Cable mode (optional) |
|---|---|---|
| This PC's own sound | plays normally, immediately | played by DualSync with the same delay as the client |
| Needs | nothing | free virtual cable driver (VB-CABLE) |
| Sync delay | small (about 40-60 ms): it should roughly match this PC's own output delay, so you calibrate it by ear (below) | any value (e.g. 100-160 ms), laptops are in step exactly |
| Left/Right on THIS PC | use Windows' own Balance (button in the app) | done by DualSync |
| Video | stays in step | audio lags video by the delay (VLC has an audio-delay setting; browsers do not) |

**Cable mode setup (host only):** install VB-CABLE, set Windows' default playback device to "CABLE Input", then in DualSync
Host -> Synchronization tick "Also delay this PC's own sound", choose **CABLE Input** under *Capture from* and your real speakers
under *Play on*. (Never the same device for both - the app refuses, it would feed back.)

## Using a direct Ethernet cable (recommended)

1. Plug one cable between the two laptops (a normal cable works; modern network cards auto-detect). Keep Wi-Fi on if you like.
2. Wait up to a minute: Windows gives each laptop a `169.254.x.x` address by itself.
3. In DualSync: on the host the Host page lists the addresses, the cable one is marked **<- direct cable**. On the client press
   **Discover hosts** (or type that address) and Connect. DualSync's firewall rule covers this link (it allows your local subnet on
   any network type; a direct cable counts as a "public" network in Windows).
4. Set the Sync delay preset **Ethernet cable 40**. The cable removes Wi-Fi jitter, so this is the lowest-delay setup.

## Left / Right / Mono

* Host page -> *This laptop*: Stereo, Left only, Right only, or Mono. The other laptop is told the **opposite** automatically
  (Left <-> Right; Mono and Stereo stay the same). On the client you can override it (Client -> Plays).
* Left/Right/Mono send that sound to **both** speakers of the laptop. Put the laptops left and right of you.
* In *direct* mode the host laptop plays whatever Windows plays, so to make it play only one side use Windows' balance (button
  "Open Windows sound settings" -> your speakers -> Properties -> Levels -> Balance). **Check afterwards that the other laptop
  still gets both channels** - if it goes silent, Windows' balance affects the captured audio on your driver; use cable mode instead.

## Lining the laptops up (calibration, 2 minutes)

The software can't see your speakers, so each laptop's real output delay (drivers, Bluetooth, speaker DSP) is estimated, not known.
Finish by ear:
1. Host: set *Test signal* to **Clicks**, press Start Streaming. The host plays a click once a second like any program would.
2. Client: Connect. If you hear two clicks, move **Fine adjust** until they merge into one: if the client's click comes *after*
   the host's, move left (negative); if before, right. Changes apply instantly.
3. Switch the test signal off. The adjustment is remembered per laptop.

What to expect: the *measured* clock agreement is shown on the client (Clock offset, Link round trip, Sync error). On a cable the
round trip is well under 1 ms. Whether the **sound** is aligned depends on the sound cards, which is why step 2 exists; I won't claim
a number like "under 10 ms" until you have confirmed it with the clicks (a phone recording of both laptops shows it clearly).

## Settings and tray

Port, packet size, capture/device buffers, start with Windows, start minimized, keep running in the tray, auto-reconnect, firewall
button, "Copy diagnostics", log folder, and a switch for clock-synchronized playback (off = simple buffering without alignment).
Everything is saved automatically to `%APPDATA%\DualSync`. Closing the window keeps DualSync in the tray (right-click -> Exit).

## Troubleshooting

* **No host found:** start streaming on the host first; same network; use the cable address; run Settings -> Allow through Windows
  Firewall on the host; or type the address.
* **Lost / late / underruns climb on the client:** raise the Sync delay on the host (cable 40-60, Wi-Fi 90-160).
* **Client says "Syncing clocks" for long:** the link is dropping packets; check cable/Wi-Fi.
* **Host meter empty while audio plays:** the app plays to a different device than Windows' default, or uses exclusive mode.
* **Crackling:** raise Device buffer (Settings) or the Sync delay; close CPU-heavy programs.
* **"Capture and playback are the same device":** cable mode needs two different devices (cable + speakers).
* Settings -> **Copy diagnostics** collects version, settings, devices, addresses, stats and the recent log.

## Project layout

```
Install-DualSync.bat        double-click installer (calls scripts\install.ps1)
scripts\                    install.ps1, uninstall.ps1, build.ps1, publish-portable.ps1
src\DualSync.Core\          protocol, clock sync, scheduled playout, host/client networking, discovery (no dependencies)
src\DualSync.Audio\         WASAPI loopback capture + playback with exact output-latency probing (NAudio.Wasapi)
src\DualSync.Gui\           the Windows app (WinForms): window, tray, settings, engine
tests\DualSync.SelfTest\    self-test, no sound card needed: dotnet run --project tests\DualSync.SelfTest -c Release
```

Transport: UDP, 5 ms packets (992 bytes), 16-bit 48 kHz stereo (~1.6 Mbit/s per client), several clients supported, automatic
reconnect, discovery by UDP broadcast. No encryption: use trusted networks.

## What is verified, and what is not

Verified in my Linux sandbox (**68/68 self-test checks**), including:
* clock-offset estimation against simulated networks (random 0.8-4.8 ms path delays, spikes, 100 ppm drift, clock steps): error under 1.5 ms;
* scheduled playout against a simulated host, network and sound card (clocks off by +-100 ppm): every click heard within 0.2 ms of schedule;
* lost and very late packets, instant re-alignment when the calibration changes, Left/Right/Mono mapping;
* **two virtual laptops over real UDP** with different clocks (7.65 s apart) and different sound-card latencies: clicks left both within 0.05 ms;
* the earlier transport tests (wire format, conversion, loss/reordering, reconnect, discovery) and settings/engine logic;
* the window was compiled and rendered (screenshots reviewed) with Mono WinForms; the audio layer was compiled against NAudio 2.2.1's source.

**Not verified (needs real Windows audio hardware and your network):** actual WASAPI capture and playback, the exact output
latency NAudio reports (read via reflection, with a fallback estimate), how your sound cards, Bluetooth or speaker DSP add delay,
real Wi-Fi/cable behaviour, the installer scripts, building with the real Windows SDK, tray and high-DPI behaviour. The simulated
results show the algorithm is right; your calibration with the clicks is what confirms the actual sound.

## Developing

* Needs the .NET 8 SDK. `dotnet run --project tests/DualSync.SelfTest -c Release` runs the self-test (any OS, no sound card).
* `scripts\build.ps1` builds everything; `scripts\publish-portable.ps1` makes `dist\DualSync.exe`.
* GitHub Actions (`.github/workflows/build.yml`) runs the self-test and builds `DualSync.exe` on every push; pushing a tag such as
  `v1.0.0` publishes it as a Release.

## Credits

Audio access uses [NAudio](https://github.com/naudio/NAudio) (MIT licence) by Mark Heath. DualSync's own code has no licence file yet:
add one (for example MIT, via GitHub's "Add file -> Create new file -> LICENSE" template picker) before sharing the repository publicly.

