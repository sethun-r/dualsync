# DualSync

**1.2.2-preview.1** includes the Settings layout and repaint changes. See [CURRENT_STATE.md](CURRENT_STATE.md) for the changes, verification results and Windows checklist.

Play the same Windows audio on two laptops at once, in step. The **host** laptop captures whatever it plays (WASAPI loopback,
no virtual cable needed for the basic mode) and sends it over your network or a direct Ethernet cable; the **client** laptop
plays it. Each laptop can play the full stereo sound, only the Left or Right channel, or a Mono mix.

## Get DualSync (do this on BOTH laptops)

**Option A - portable preview.** Download the `DualSync-win-x64` artifact from a successful [Windows build](https://github.com/sethun-r/dualsync/actions/workflows/build.yml) on `main`. Exit any running DualSync instance from the system tray. Extract the Windows x64 portable archive into a separate folder and open `DualSync.exe`. This unsigned build includes the runtime and uses the same settings as the installed app. Check the version at the bottom of Settings.

**Option B - build and install on your PC.** This adds Start menu and desktop shortcuts and an uninstall entry.

1. **Code -> Download ZIP** on GitHub (or `git clone`), then right-click the ZIP -> **Extract All...** (do not run files from inside the ZIP).
2. Double-click **`Install-DualSync.bat`** in the extracted source folder.
3. Wait a few minutes. It needs internet once: it fetches the .NET 8 SDK if missing (about 200 MB, no admin rights) and the NAudio
   library, builds DualSync, installs it to `%LOCALAPPDATA%\Programs\DualSync`, and offers the firewall rule (one administrator prompt).
   If the build fails the installer prints the error.

## How the synchronization works (short)

* Both laptops measure the difference between their clocks (a small ping/pong 8 times a second, like NTP).
* Every captured sample is stamped with the host's clock. Each laptop plays that sample exactly **Sync delay** milliseconds later
  (e.g. 60 ms), on its own clock, taking its own sound card's output latency into account. A tiny speed correction (under 0.4 %,
  inaudible) absorbs clock drift. Actual alignment depends on both audio devices and calibration.
* The **Sync delay** is what makes it robust: packets have that long to arrive. On a cable 40 ms is plenty; on Wi-Fi use 90-160 ms.

## Two ways to run the host

| | Direct (default) | Cable mode (optional) |
|---|---|---|
| This PC's own sound | plays normally, immediately | played by DualSync with the same delay as the client |
| Needs | nothing | free virtual cable driver (VB-CABLE) |
| Sync delay | small (cable profile about 40 ms): it should roughly match this PC's own output delay, so you calibrate it by ear (below) | both laptops target the same delay (e.g. 100–160 ms) |
| Left/Right on THIS PC | use Windows' own Balance (button in the app) | done by DualSync |
| Video | stays in step | audio lags video by the delay (VLC has an audio-delay setting; browsers do not) |

**Cable mode setup (host only):** install VB-CABLE, set Windows' default playback device to "CABLE Input", then in DualSync
Host -> Synchronization tick "Also delay this PC's own sound", choose **CABLE Input** under *Capture from* and your real speakers
under *Play on*. (Never the same device for both - the app refuses, it would feed back.)

## Using a direct Ethernet cable (recommended)

1. Plug one cable between the two laptops (a normal cable works; modern network cards auto-detect). Keep Wi-Fi on for internet.
2. DualSync can use an IPv6 link-local address (`fe80::`) while Windows assigns a `169.254.x.x` IPv4 address. Leave Internet Connection Sharing and Mobile Hotspot off for a dedicated audio cable.
3. **DualSync notices the cable while it is open.** The Host and Client pages show **Connected by cable (Ethernet, 169.254.x.x)**, and
   the sidebar shows "Direct cable". While the cable is still getting its address it says "Cable plugged in - Windows is assigning an
   address". Unplug it and the app goes back to **Wireless** by itself.
4. **Two delay profiles:** the host keeps one sync delay for the cable (default 40 ms) and one for wireless (default 100 ms). In
   *Connection type -> Automatic* (default) it switches between them the moment the cable is plugged in or removed, and tells the client.
   You can force either profile. The delay box always edits the profile that is active ("Delay (cable)" / "Delay (wireless)").
5. **Automatic connection.** When a cable appears while DualSync is open (or was already plugged in when it started), a laptop that is
   not streaming looks for a DualSync host on the cable every few seconds for two minutes (the host may start streaming a little
   later) and **connects by itself** when it finds exactly one. Turn that off in Settings -> "Connect automatically when a host is found
   on a direct cable". The other laptop only has to press Start Streaming. A client shows "Cable not connected - plug it in" if the
   cable is pulled, and reconnects by itself when it is back.
6. The firewall rule covers this link (your local subnet only, any network type; Windows calls a direct cable a "public" network).

A cable into a **router** (Ethernet with a gateway) is shown as "Wired network" and uses the wireless profile, because the other laptop
may still be on Wi-Fi. Virtual adapters (WSL, Hyper-V, VPN, VirtualBox, hotspot) are ignored.

## Automatic lowest safe delay

The minimum delay is not zero: sound has to be captured, sent, and be at the sound card one buffer before it is heard, so the floor is
about *the client's sound-card latency + the network (well under 1 ms on a cable) + one 10 ms callback + a small safety margin*, typically
30-50 ms in shared mode. DualSync finds that floor by itself: every second each client reports its **headroom** (the spare audio it had
beyond what the sound card needed, minimum over the last few seconds) and any late/lost packets, and the host

* raises the delay by 8 ms at once if a packet is late/lost or headroom drops below 6 ms,
* lowers it (by half the surplus, 2-10 ms, at most once every 12 s) while headroom stays above 22 ms,
* and remembers the result for the next start.

With the cable option ("Also delay this PC's own sound") it can lower the delay to the true floor. In direct mode (this PC's own sound is
not delayed) it only ever **raises** the delay, never below the value you set, because lowering it would play the other laptop before
this laptop's own un-delayed sound. A smaller **Device buffer** (Settings, default 20 ms) lowers the floor; there is no compression, so no
codec delay is added. Turn it off with the checkbox on the Host page.

## Network safety

DualSync reads adapter information to show link status and uses UDP port 47800 by default.
It leaves adapter settings, IP addresses, DNS, DHCP, routes and Windows sharing settings alone.
The installer or Settings page can request a local-subnet firewall rule with your approval.
The self-test scans the source and scripts for common commands that change networking.

A warning for `192.168.137.1` means Windows Internet Connection Sharing or Mobile Hotspot may be active.
Use **Settings → Copy diagnostics** to review the adapter names and addresses before changing anything.
Sharing is optional for other uses and unnecessary for a dedicated DualSync cable.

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
* **Internet stopped working / an adapter has 192.168.137.1:** see [Network safety](#network-safety) to check for Windows sharing.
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

## Preview checks

All four projects built in Release, and the Windows x64 portable publish succeeded. A separate runner recorded 104 passing self-test checks, including IPv6 loopback. Two checks required access to the local network adapter list, which was unavailable. The standard runner stops at the first such exception in this environment.

Settings, navigation and scrolling passed simulated layout checks at 100%, 125%, 150% and 200%. Native Windows DPI changes, physical audio synchronization, the tray and installation still need testing. See [the Windows checklist](CURRENT_STATE.md) for details.

## Developing

* Needs the .NET 8 SDK. `dotnet run --project tests/DualSync.SelfTest -c Release` runs the self-test (any OS, no sound card).
* `scripts\build.ps1` builds everything; `scripts\publish-portable.ps1` makes `dist\DualSync.exe`.
* GitHub Actions (`.github/workflows/build.yml`) runs the self-test and builds `DualSync.exe` for pushes to `main` and pull requests. Tags beginning with `v` trigger a release build.

## Credits

DualSync by **T4X**. Windows audio uses [NAudio](https://github.com/naudio/NAudio) by Mark Heath (MIT licence).
