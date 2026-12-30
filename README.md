# DualSync 3.0.0

Play audio on two Windows laptops over Wi-Fi or Ethernet. **Choose Audio file or Browser tab to schedule both speakers without VB-CABLE.** DualSync sends the same 48 kHz stereo audio to both playback clocks. There is no account, extra sound driver or change to your Windows output required for these sources.

For other desktop applications, use **Windows audio**. That mode can share your default audio immediately or use a separate output such as VB-CABLE for delayed host playback.

[**Windows x64 installer**](https://github.com/sethun-r/dualsync/releases/latest/download/DualSync-Setup-win-x64.exe) · [Portable ZIP](https://github.com/sethun-r/dualsync/releases/latest/download/DualSync-win-x64.zip) · [Release notes and checksums](https://github.com/sethun-r/dualsync/releases/latest) · [Testing guide](CURRENT_STATE.md)

## Install on both laptops

1. Exit the old version from the system tray. Closing its window can leave it running.
2. Download **DualSync-Setup-win-x64.exe** on each laptop. Start the installer and choose **Install**. Open **DualSync** from the desktop or Start menu. Use the same version on both laptops.
3. For portable use, extract **DualSync-win-x64.zip** and open **DualSync.exe**. To update a portable copy, exit it and replace the executable.
4. The dashboard uses the Microsoft Edge WebView2 Runtime. If the runtime is missing, install [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/#download-section). Both downloads include .NET and are unsigned.

Setup installs in the current user's local Programs folder. Windows Settings → Apps can remove the installed app. Your speaker profiles and preferences stay in the DualSync folder under roaming AppData.

## Play together without VB-CABLE

Use a trusted private network. Anyone who can reach the UDP service can listen without pairing. The stream is unencrypted. Press **Stop sharing** to end transmission. Closing the window can leave DualSync running in the system tray.

1. **On the host**, choose **Host** and select **Audio file** or **Browser tab** in Overview. New installations start in Audio file. An upgrade keeps the previous Windows route until you select another source. Stop sharing before switching sources.
2. **Check Routing** on each laptop. Choose its physical speakers under **Play on**. On the host, turn **Test signal** off. On the receiver, keep **Settings → Clock sync** on. Start with a low volume.
3. Press **Start sharing** on the host. On the other laptop, choose **Receiver → Find hosts**, select the host and press **Connect**. If discovery fails, enter the host address listed under **Routing**. Both laptops must use the same UDP port, initially 47800.
4. Wait for **Clock locked**. The native engine sends silence before playback so both clocks can settle. Start audio using the steps below.

If you previously routed Windows to CABLE Input, switch **Windows Settings → System → Sound → Output** back to your speakers. Reset any per-app routing in Volume mixer to **Default**. You can leave the cable installed.

### Audio file

Press **Open file** on the host and select a mono or stereo file. Press **Play**. Use **Pause** or the seek bar to control both speakers. The receiver needs only DualSync. Opening another file leaves it paused. Press Play again after the track ends to replay it.

PCM WAV is a good first test. MP3, M4A, AAC, FLAC and WMA depend on the installed Windows Media Foundation codecs. The app keeps the selection in memory for this session. Only decoded audio travels to the receiver. File and browser sharing always start manually.

### Browser tab

1. Open the audio you want in a current desktop version of **Chrome** or **Edge** on the host. Pause it.
2. In DualSync, press **Open Chrome** or **Open Edge** for that same browser. Keep the DualSync page open.
3. On that page, press **Share tab audio**. Select your audio tab, enable **Also share tab audio** and confirm. Play the original tab. Use that tab's controls to pause or seek.
4. Press **Stop sharing tab** on the browser page to release the tab and return its sound to the browser. Press **Stop sharing** in DualSync to end the network session.

The browser requests screen-sharing permission for tab capture. DualSync disables the video track and accepts audio only when the browser reports that it can suppress the original local copy. The browser page connects to a temporary service on this PC at `127.0.0.1`. Only one browser page can connect at a time. Close a previous page before opening a new one. Firefox, entire windows, desktop capture and protected streams are outside this mode's support. Video stays in the original tab and can lead the buffered sound.

## Share other Windows audio

Select **Host → Windows audio**. With **Routing → Delay this laptop too** off, the host plays immediately. Connect the receiver as above. Everything sent to the captured Windows output, including notification sounds, can be heard by connected listeners. If the host plays first and you hear an echo, use a native source above or [set up a separate delayed host route](#set-up-vb-cable-on-windows-11).

## Calibrate the speakers

1. Connect exactly one receiver. Leave **Settings → Clock sync** enabled on the receiver and **Routing → Test signal** off on the host. Let the clocks settle.
2. Pause other audio and set both speakers to a comfortable volume. Put a microphone connected to the host near the listening position. A built-in microphone also works if it can hear both speakers.
3. On the host, open **Calibration**, select the microphone and choose **Measure & apply**. Stay quiet for about nine seconds. Cancel at any time.
4. DualSync plays four pairs of short sweeps. The receiver copy has a known delay of 650 ms during the test. The app subtracts that delay from the measured spacing. At least three pairs must agree within 5 ms. An unsuccessful test leaves the profile unchanged.
5. Wait for clock lock after the adjustment, then run the test again to check the remaining gap. **Undo correction** restores the prior trim. You can also use **Profiles → Undo test**.

The app reads the mic only during a test. Microphone samples stay in memory on the host. Only the timing result is saved. If the test cannot hear both speakers, check Windows desktop microphone permissions, disable microphone noise suppression for the test if necessary, and move the mic closer to the quieter speaker.

For manual adjustment, use **Overview → Fine tuning**. Each minus press moves the selected receiver 1 ms earlier. Each plus press moves it 1 ms later. Use **−0.1 ms** and **+0.1 ms** to fine-tune. The step size controls the requested timing. Actual accuracy depends on the devices, network and listening position. Changes are saved automatically. The scale spans −300 to +300 ms, subject to available playback time. **Reset** sets the trim to zero. If the receiver sounds late, use minus. Use **Routing → Test signal → Clicks** before starting a session to check by ear. Turn it off again before microphone testing.

The receiver keeps an offset for each Windows playback endpoint. The host keeps a separate offset for each pair of outputs, playback mode and network profile. The two offsets add together. Audio file and Browser tab share a native speaker profile, separate from direct and delayed Windows playback. Use **Profiles** to review, edit or forget a saved timing. Calibrate one pair at a time before connecting several receivers.

## Choose the right playback path

| Mode | What happens | When to use it |
| --- | --- | --- |
| Audio file | DualSync decodes a local file and schedules both speakers. | First test for two laptops. No driver or browser needed. |
| Browser tab | Chrome or Edge routes a single tab through DualSync. | Web audio without other system sounds or an extra driver. |
| Windows audio · Direct | Windows plays the host immediately. DualSync captures that output and sends it over the network. | Easiest setup. Calibration can advance the receiver only as far as its spare buffer permits. |
| Windows audio · Delayed host | DualSync schedules the host and receivers together. It can hold the faster speaker back. | Use a separate capture endpoint to delay system-wide sound. Audio also lags video by the buffer time. |

A virtual audio cable and a physical Ethernet cable serve different purposes. All playback modes work on Wi-Fi. A direct Ethernet connection can use IPv6 link-local addresses while Windows assigns IPv4. **Routing → Link profile** switches between a 40 ms direct cable default and a 100 ms Wi-Fi or router default. The optional cable auto-connect feature looks for one host for up to two minutes after the cable is detected.

## Set up VB-CABLE on Windows 11

This optional setup is for **Windows audio** when the host plays first. Skip this section for **Audio file** or **Browser tab**. **Only the host needs VB-CABLE.** It gives DualSync a way to hold back the host's audio until both laptops can play together. You can keep using Wi-Fi. Voicemeeter is optional.

### 1. Install the cable on the host

If **CABLE Input (VB-Audio Virtual Cable)** already appears in Windows sound outputs, skip installation.

1. Download the standard Windows **VB-CABLE** ZIP from [VB-Audio](https://vb-audio.com/Cable/). Right-click the ZIP and choose **Extract All**.
2. Open the extracted folder. Right-click `VBCABLE_Setup_x64.exe` and choose **Run as administrator**. Click **Install Driver** and restart Windows.

### 2. Route the host audio

On the host, open **Settings → System → Sound → Output** in Windows. Select **CABLE Input (VB-Audio Virtual Cable)**. Your speakers may go quiet until you start sharing. This is expected.

Open DualSync, choose **Host** and click **Stop sharing** if a session is running. Go to **Routing**, click **Refresh devices** and set these options in order.

| Host setting in DualSync | Choose |
| --- | --- |
| **Audio source** | **Windows audio** |
| **Delay this laptop too** | **On** |
| **Capture from** | **CABLE Input (VB-Audio Virtual Cable)** |
| **Play on** | The host's real speakers, for example **Speakers (Realtek Audio)**. Select the device by name. |
| **Test signal** | **Off** |

**Why CABLE Input twice?** Windows sends sound to this virtual playback device. DualSync uses Windows loopback capture to read what is playing on that same device. **CABLE Output** is the recording end of the cable. Leave it unused here. Choosing the cable for **Play on** would feed audio back into itself.

To share just one app, leave Windows output on your speakers and set only that app's **Output device** to **CABLE Input** under **Settings → System → Sound → Volume mixer → Apps**. The DualSync settings above stay the same.

### 3. Connect and check both speakers

1. On the host, press **Start sharing**.
2. On the second laptop, choose **Receiver**. Set **Routing → Play on** to its own speakers and leave **Settings → Clock sync** on. Open **Overview → Find hosts**, select the host and click **Connect**.
3. Play music on the host at a comfortable volume. Check that **Level** moves and that you hear music from both laptops.
4. Once you see **Clock locked**, pause the music. With one receiver connected, open **Calibration** on the host, select a real microphone that can hear both speakers and press **Measure & apply**. Keep quiet for about nine seconds. See [Calibrate the speakers](#calibrate-the-speakers) for the 1 ms and 0.1 ms controls.

### Fix silence or an extra echo

- **CABLE Input is missing** — Restart Windows after installing the driver. Stop sharing and use **Routing → Refresh devices**.
- **Level stays flat** — Check the music app's output in **Volume mixer**. Set it to **CABLE Input** or use **Default** if Windows already sends sound to the cable. Reopen the app if needed.
- **Level moves but the host is silent** — Stop sharing, check **Delay this laptop too** and select your physical speakers under **Play on**. Start sharing again.
- **You hear two copies** — Close Voicemeeter for the first test. In Windows, open **Settings → System → Sound → More sound settings → Recording → CABLE Output → Properties → Listen**. Leave **Listen to this device** unchecked so only DualSync plays the host copy.

### Return to normal laptop audio

On the host, click **Stop sharing** and turn off **Routing → Delay this laptop too**. Switch Windows **Sound → Output** back to your physical speakers. If you changed an individual app in Volume mixer, set its output back to **Default**. You can leave VB-CABLE installed.

## Read the dashboard

- **Level** shows recent peak amplitude. **Timing** charts the receiver's estimated error against its playback schedule. The graph is limited to ±5 ms. The numerical readout shows the full reported value. A microphone test measures the actual audible difference.
- **Round trip** shows a clock probe's return time. **Headroom** shows how much audio was left after filling the playback buffer. A negative value means it ran short. With a receiver selected, compare its **Headroom** with **Host headroom** in the session details. Host headroom appears for native sources and delayed Windows audio.
- **Automatic buffer adjustment** waits six seconds after each change and adds up to 64 ms above your starting delay, subject to a 400 ms automatic ceiling. Starting at 100 ms allows up to 164 ms before speaker trims. A manually selected value above 400 ms stays available. The tuner ignores packet loss when the buffer has ample spare audio. **Drift correction** and manual speaker timing still work with automatic buffering off.
- **Remember stable delay** is optional under **Routing** for Audio file and Browser tab with automatic adjustment on. After 30 steady seconds of playback with one locked receiver, DualSync saves the base delay for that speaker pair and link profile. When you reconnect, leave playback paused while the clocks settle. A saved delay is reused only if the starting delay matches and the current buffer allows it. **Profiles → Forget** removes the saved delay and trim together.
- **Tab buffer** and **Tab dropouts** describe the path from the browser to DualSync on the host. If these dropouts rise, check CPU load and browser power-saving settings before changing network latency.
- **Drift correction** shows the small change in playback rate in parts per million. Under **Routing**, choose Adaptive for variable conditions, Gentle for a slower response or Responsive for faster correction. Limit correction between 500 and 4,000 ppm. The setting affects scheduled playback on that computer.
- **Channel assignment** supports stereo, mono, left or right. Assign left to a delayed host and use Follow host on the receiver for right. Direct playback uses Windows' own channel balance.

## Troubleshooting

- **File or tab controls missing** — Stop sharing, select the source in Overview, and set **Routing → Test signal** to **Off**. Clicks or Tone replaces a native source until switched off.
- **Browser page disconnected** — Close the old DualSync browser page, start a Browser tab session and open a new page from DualSync. Choose another browser tab with audio enabled. A window or whole screen will be rejected. If sound is unavailable, test a local WAV first.
- **No host found** — Check private network access, Wi-Fi isolation, the UDP port and **Settings → Allow through Windows Firewall**. The firewall option asks before changing the rule.
- **Two clicks remain** — Check for a second audio route. If direct mode reports limited correction, [set up delayed host playback](#set-up-vb-cable-on-windows-11). Increase the network delay if the buffer keeps running dry.
- **No sound** — Check the Windows default output, microphone and speaker choices, the receiver's volume, and exclusive audio mode. Stop before changing devices in Routing. Refresh the device list if needed.
- **Diagnosis** — **Activity** provides logs and a copy diagnostics button. Check for local addresses and device information before sharing diagnostics. Settings and rolling logs are under `%APPDATA%\DualSync`.

### Playback stops or Windows reports a busy device

`0x88890004` means Windows invalidated an audio device. `0x8889000A` means it is in use. DualSync uses shared mode. Another app can still take exclusive access. During a session the dashboard names the device, shows **Retrying** and clears the warning when audio returns. If startup failed, start sharing again after freeing the device.

1. Close other audio tools, including Voicemeeter if running. Check the system tray. If a headset or speaker was unplugged, reconnect it.
2. If the device stays busy, press **Win + R**, enter `mmsys.cpl` and open **Playback**. Select the device named in the warning, then **Properties → Advanced**. If available, clear **Allow applications to take exclusive control of this device** and click **Apply**. This also prevents other apps from using exclusive mode on that device. [Microsoft explains this setting](https://learn.microsoft.com/en-us/windows/win32/coreaudio/exclusive-mode-streams).
3. Stop sharing. Under **Routing → Refresh devices**, choose the real speakers for playback. Only the optional delayed Windows route needs **CABLE Input** for capture. Turn **Test signal** off. Start sharing and reconnect the receiver. If necessary, restart Windows before reopening DualSync.

### Delay keeps rising

Start with **Wi-Fi / router delay (ms)** at **100**. If the dashboard warns that the automatic limit was reached, check **Activity** for the host and receiver headroom. If only the receiver runs low, try a steadier Wi-Fi connection or Ethernet. If both run low, check capture on the host and close other audio tools. For a comparison, stop sharing, turn **Automatic buffer adjustment** off and try **150 ms**. A higher buffer adds time between the original sound and both speakers. Calibrate only after playback is steady.

## Build and test

With the .NET 8 SDK on Windows, run these commands from the repository root.

```powershell
dotnet build DualSync.sln -c Release
dotnet run --project tests/DualSync.SelfTest -c Release
dotnet run --project tests/DualSync.NativeTest -c Release
.\scripts\publish-portable.ps1
.\dist\DualSync.exe --check-ui
```

The native test uses a fresh Chrome profile with a generated tone. Add `-- --edge` to repeat it in Edge. Windows CI runs both. If Chrome is unavailable, add `-- --skip-browser` to that test for the WAV and local endpoint checks.

The source installer, **Install-DualSync.bat**, builds from the repository and can install the .NET SDK. For a release installer, publish into `publish/` using the flags in [build.yml](.github/workflows/build.yml), then run `scripts/build-installer.ps1` with Inno Setup 7 installed.

A push to main publishes a stable version only if the commit message is exactly `Release DualSync vX.Y.Z` with the version from the project file and matching release notes in `docs/releases/`. Tag pushes must match the project version. The Windows build and the installation tests must pass first. Normal builds produce a GitHub Actions artifact.

The packaged UI check uses temporary defaults and opens all six pages at two window sizes. Exit other copies of DualSync first. See [CURRENT_STATE.md](CURRENT_STATE.md) for hardware checks and implementation details.
