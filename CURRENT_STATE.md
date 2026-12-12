# DualSync 1.2.2

**Windows x64 · 12 December 2026**

This release addresses overlapping text in Settings at higher display scales. The main remaining check is to repeat the scroll and resize test on Windows at the original display scale.

## What changed

| Area | Change |
| --- | --- |
| `src/DualSync.Gui/MainForm.cs` | Builds the controls before applying DPI scaling. Fits the window to the active monitor, gives the logo its own space and scrolls the Host, Client and Settings pages independently of their content height. |
| Settings | Aligns all five numeric inputs with their captions. Help text wraps within the space left beside each input. All six Behaviour checkboxes keep their existing settings and handlers. The version appears at the bottom. |
| `src/DualSync.Gui/Theme.cs` | Custom checkboxes repaint the full background, measure and draw captions with matching wrapping rules, scale the tick and use the standard checkbox keyboard behaviour. Labels and buttons adapt to available space. |
| Version | `DualSync.Gui.csproj` and the installer display version show version 1.2.2. No installation steps changed. |

The UI changes preserve the 1.2.1 audio engine, UDP protocol, settings format and Core self-tests.

## Verification

The [Windows build](https://github.com/sethun-r/dualsync/actions/runs/49005171264) of the same application code passed all 106 self-test checks, including IPv4 and IPv6 loopback and adapter enumeration. Each release build has its own [workflow log](https://github.com/sethun-r/dualsync/actions/workflows/build.yml).

### Local checks

| Check | Result and limits |
| --- | --- |
| Build | All four projects built in Release on Linux using .NET SDK 8.0.428 and Windows targeting. The build reported zero errors and zero warnings. The portable Windows x64 publish includes .NET 8.0.34. The local executable is unsigned. |
| GUI | A temporary Mono WinForms harness used a fake engine and disabled settings writes. It simulated 100%, 125%, 150% and 200% layouts at three window sizes per scale. Navigation, row bounds, caption heights, scrolling and checkbox state checks passed. The harness substituted DPI values and scaling for Windows-only callbacks. It cannot validate Windows painting or live monitor changes. |
| Core | The normal self-test stopped when Linux denied adapter enumeration in `HostDiscovery.DefaultTargets()`. A separate runner called the original test methods individually and continued past that exception and the one in `NetLink.ReadAdapters()`. **104 checks passed, 2 blocked**. No failing assertion was suppressed. |
| Coverage | Passing checks included IPv4 and IPv6 loopback, discovery on explicit loopback targets, loss and reordering, reconnect, clock and playout simulations, channel selection, delay tuning, synthetic link classification and the network-change source scan. Real subnet broadcast target enumeration and live adapter reading were blocked. |
| Audio | The installed NAudio.Wasapi 2.2.1 assembly contains the private `WasapiOut.audioClient` field with the type expected by `AudioPlayer.ProbeLatency`. Actual buffer and latency reads require Windows audio hardware. A diagnostic containing `(estimated)` indicates the fallback path. |

Physical two-laptop playback, the Windows installer and the native tray still need testing. Loopback timing does not measure acoustic alignment.

## Windows acceptance check

1. Exit the running copy from the tray. Closing the window can leave it running, and the single-instance lock would bring that copy back. Download `DualSync.exe` from [Releases](https://github.com/sethun-r/dualsync/releases/tag/v1.2.2) and start it. DualSync uses the existing settings and log in `%APPDATA%\DualSync`. If it starts minimized, open its tray icon.
2. Confirm **1.2.2** at the bottom of Settings. At the original display scale, scroll up and down repeatedly, resize the window, and switch between all four pages. All six Behaviour captions should remain legible, with no repeated letters, missing lines or text from other controls. Check all three Tools buttons and the five numeric inputs.
3. With streaming stopped, use Tab and Space on **Clock-synchronized playback**. Each press should toggle once. Restore the original value. If another monitor is available, move the open window between displays with different scaling and repeat the scroll check.
4. Run the standard self-test from the source folder on a machine with adapter access. Check the final count and any skipped tests. CI allows this step to fail without stopping the publish job.
5. On two Windows laptops, start **Host → Test signal → Clicks**, then **Start Streaming**. On the other laptop, use **Client → Discover hosts → Connect**. Check for one audible click per second after fine adjustment. Record the device names, output latency, headroom, lost and late packets, and underruns. Repeat over Wi-Fi and direct Ethernet. Test device changes and reconnect separately.

If the visual problem returns, capture the full window, Windows display scale, text size, screen resolution and whether it followed scrolling, a resize or a monitor move. To switch back, exit DualSync from the tray before starting the previous executable.

## Developer map

| Project | Where to start |
| --- | --- |
| `src/DualSync.Core` | `Protocol`, `HostStreamer`, `ClientReceiver` and `Discovery` handle transport. `ClockSync`, `SyncPlayout` and `DelayTuner` handle scheduled playback. `JitterBuffer` handles simple buffering. `NetLink` reads and classifies network adapters. |
| `src/DualSync.Audio` | `LoopbackCapture` and `AudioPlayer` use WASAPI through NAudio. |
| `src/DualSync.Gui` | `Program` sets per-monitor DPI awareness and single-instance behaviour. `MainForm` and `Theme` own the UI. `Engine` manages sessions through `IEngine`. |
| `tests/DualSync.SelfTest` | Console checks for Core, simulated playback, UDP and source scanning. GUI checks are separate. |

Defaults are UDP port 47800, 48 kHz stereo signed 16-bit PCM, 5 ms packets, a 40 ms direct Ethernet profile and a 100 ms wireless profile. The physical Ethernet connection and optional VB-CABLE delayed local playback are independent choices. The normal host path plays through Windows immediately. Client calibration still matters.

Keep adapter inspection read-only. The optional firewall action is separate and requires user approval. No adapter, IP, DNS, DHCP, routing or sharing changes are required for the visual check.

## Rebuild on Windows

Run these commands from the folder containing `DualSync.sln` with the .NET 8 SDK installed.

```powershell
dotnet build DualSync.sln -c Release
dotnet run --project tests/DualSync.SelfTest -c Release
.\scripts\publish-portable.ps1
```

The portable output is `dist\DualSync.exe`. The source installer is a separate path that updates the installed copy and offers a firewall rule. It is unnecessary for the layout check.
