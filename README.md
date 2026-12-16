# DualSync 2.0

Share Windows audio between laptops over Wi-Fi or Ethernet. Play music, video, a local file or any other sound on the host. The receiver plays the same audio on its own speakers. DualSync works without a music service account.

The desktop app includes a live timing dashboard, a microphone test, saved speaker profiles and 1 ms adjustments. It uses 48 kHz stereo PCM and runs on Windows x64.

[**Windows x64 installer**](https://github.com/sethun-r/dualsync/releases/latest/download/DualSync-Setup-win-x64.exe) · [Portable ZIP](https://github.com/sethun-r/dualsync/releases/latest/download/DualSync-win-x64.zip) · [Release notes and checksums](https://github.com/sethun-r/dualsync/releases/latest) · [Testing guide](CURRENT_STATE.md)

## Install on both laptops

1. Exit the old version from the system tray. Closing its window can leave it running.
2. Download **DualSync-Setup-win-x64.exe** on each laptop. Start the installer and choose **Install**. Open **DualSync** from the desktop or Start menu. Use the same version on both laptops.
3. For portable use, extract **DualSync-win-x64.zip** and open **DualSync.exe**. To update a portable copy, exit it and replace the executable.
4. The dashboard uses the Microsoft Edge WebView2 Runtime. If the runtime is missing, install [WebView2 Evergreen](https://developer.microsoft.com/microsoft-edge/webview2/#download-section). Both downloads include .NET and are unsigned.

Setup installs in the current user's local Programs folder. Windows Settings → Apps can remove the installed app. Your speaker profiles and preferences stay in the DualSync folder under roaming AppData.

## Play audio together

| Host laptop | Second laptop |
| --- | --- |
| Select **Host** and press **Start sharing**. | Choose **Receiver**, then **Find hosts**. |
| Play something through the Windows default output. | Select the computer and press **Connect**. |
| Open **Routing** to see the host addresses or change the network delay. | If discovery fails, enter the host IP. Check that both computers use the same UDP port, initially 47800. |

Use a trusted private network. DualSync sends unencrypted audio and accepts local listeners without pairing. All audio on the captured output can be heard on connected devices, including notifications. Use **Stop sharing** to end transmission. The app leaves adapter settings, IP addresses, DNS and network sharing alone.

## Calibrate the speakers

1. Connect exactly one receiver. Leave **Settings → Clock sync** enabled on the receiver and **Routing → Test signal** off on the host. Let the clocks settle.
2. Pause other audio and set both speakers to a comfortable volume. Put a microphone connected to the host near the listening position. A built-in microphone also works if it can hear both speakers.
3. On the host, open **Calibration**, select the microphone and choose **Measure & apply**. Stay quiet for about nine seconds. Cancel at any time.
4. DualSync plays four pairs of short sweeps. The receiver copy has a known delay of 650 ms during the test. The app subtracts that delay from the measured spacing. At least three pairs must agree within 5 ms. An unsuccessful test leaves the profile unchanged.
5. Wait for clock lock after the adjustment, then run the test again to check the remaining gap. **Undo correction** restores the prior trim. You can also use **Profiles → Undo test**.

The app reads the mic only during a test. Microphone samples stay in memory on the host. The test stores the timing result, not a recording. If the test cannot hear both speakers, check Windows desktop microphone permissions, disable microphone noise suppression for the test if necessary, and move the mic closer to the quieter speaker.

For manual adjustment, use **Overview → Fine tuning**. Each minus press moves the selected receiver 1 ms earlier. Each plus press moves it 1 ms later. Changes are saved automatically. The scale spans −300 to +300 ms, subject to available playback time. **Reset** sets the trim to zero. If the receiver sounds late, use minus. Use **Routing → Test signal → Clicks** before starting a session to check by ear. Turn it off again before microphone testing.

The receiver keeps an offset for each Windows playback endpoint. The host keeps a separate offset for each pair of outputs, playback mode and network profile. The two offsets add together. Use **Profiles** to review, edit or forget a saved timing. Calibrate one pair at a time before connecting several receivers.

## Choose the right playback path

| Mode | What happens | When to use it |
| --- | --- | --- |
| Direct | Windows plays the host immediately. DualSync captures that output and sends it over the network. | Easiest setup. Calibration can advance the receiver only as far as its spare buffer permits. |
| Delayed host | DualSync schedules the host and receivers together. It can hold the faster speaker back. | Best option when an echo remains, especially with Bluetooth or variable Wi-Fi delay. Audio also lags video by the buffer time. |

To delay the host, install a virtual audio cable such as [VB-CABLE](https://vb-audio.com/Cable/) on the host only. Route Windows playback to **CABLE Input**. Stop sharing, open **Routing**, enable **Delay this laptop too**, choose **CABLE Input** for capture and choose the physical speakers for playback. Keep those devices separate to avoid feedback. Start sharing again, connect the receiver and recalibrate. Disable any other route that plays a second undelayed copy. Return Windows playback to the speakers after using the virtual cable.

A virtual audio cable and a physical Ethernet cable serve different purposes. Both playback modes work on Wi-Fi. A direct Ethernet connection can use IPv6 link-local addresses while Windows assigns IPv4. **Routing → Link profile** switches between a 40 ms direct cable default and a 100 ms Wi-Fi or router default. The optional cable auto-connect feature looks for one host for up to two minutes after the cable is detected.

## Read the dashboard

- **Level** shows recent peak amplitude. **Timing** charts the receiver's estimated error against its playback schedule. The graph is limited to ±5 ms. The numerical readout shows the full reported value. A microphone test measures the actual audible difference.
- **Round trip** shows a clock probe's return time. **Headroom** is the spare audio buffer. Low headroom or rising late, lost or underrun counters point to a need for more delay.
- **Drift correction** shows the small change in playback rate in parts per million. Under **Routing**, choose Adaptive for variable conditions, Gentle for a slower response or Responsive for faster correction. Limit correction between 500 and 4,000 ppm. The setting affects scheduled playback on that computer.
- **Channel assignment** supports stereo, mono, left or right. Assign left to a delayed host and use Follow host on the receiver for right. Direct playback uses Windows' own channel balance.

## Troubleshooting

- **No host found** — Check private network access, Wi-Fi isolation, the UDP port and **Settings → Allow through Windows Firewall**. The firewall option asks before changing the rule.
- **Two clicks remain** — Check for a second audio route. If direct mode reports limited correction, use delayed host playback. Increase the network delay if the buffer keeps running dry.
- **No sound** — Check the Windows default output, microphone and speaker choices, the receiver's volume, and exclusive audio mode. Stop before changing devices in Routing. Refresh the device list if needed.
- **Diagnosis** — **Activity** provides logs and a copy diagnostics button. Check for local addresses and device information before sharing diagnostics. Settings and rolling logs are under `%APPDATA%\DualSync`.

## Build and test

With the .NET 8 SDK on Windows, run these commands from the repository root.

```powershell
dotnet build DualSync.sln -c Release
dotnet run --project tests/DualSync.SelfTest -c Release
.\scripts\publish-portable.ps1
.\dist\DualSync.exe --check-ui
```

The source installer, **Install-DualSync.bat**, builds from the repository and can install the .NET SDK. For a release installer, publish into `publish/` using the flags in [build.yml](.github/workflows/build.yml), then run `scripts/build-installer.ps1` with Inno Setup 7 installed.

A push to main publishes a stable version only if the commit message is exactly `Release DualSync vX.Y.Z` with the version from the project file and matching release notes in `docs/releases/`. Tag pushes must match the project version. The Windows build and the installation tests must pass first. Normal builds produce a GitHub Actions artifact.

The packaged UI check uses temporary defaults and opens all six pages at two window sizes. Exit other copies of DualSync first. See [CURRENT_STATE.md](CURRENT_STATE.md) for hardware checks and implementation details.
