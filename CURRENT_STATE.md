# DualSync 3.0.0 verification guide

Native files and browser tabs feed the local speaker and the UDP sender from the same PCM timeline. Windows loopback is still available. Both computers need the new app for microphone calibration and full device telemetry. Run on a trusted LAN. A successful simulation or dashboard check cannot prove acoustic alignment on real speakers.

## Repeatable checks

- The [Windows build](https://github.com/sethun-r/dualsync/actions/workflows/build.yml) runs the full self-test, publishes the single-file app, then starts it with `--check-ui`. The UI check loads the packaged tab resources, checks v2 settings migration and exercises six pages, a simulated busy device, a buffer warning and recovery at 1,140 and 700 logical pixels. The installer check installs twice on a clean runner, validates both shortcuts and the executable checksum, opens the installed app, then uninstalls it. The artifact is uploaded only after these checks pass.
- `dotnet run --project tests/DualSync.SelfTest -c Release -- --timing-only` runs calibration, profiles, UDP speaker selection, capture gaps, automatic delay limits and simulated Windows device recovery checks. The normal invocation includes all of these plus the existing playback and network tests.
- The optional `--skip-adapter-enumeration` flag skips two live adapter queries on restricted Linux hosts. Windows CI uses the full suite. Real-time tests respond to scheduling stalls. Retain the reported headroom, late packets and underruns when diagnosing an intermittent failure.
- The desktop UI uses Edge WebView2 with embedded local markup. It communicates with the native audio engine through typed JSON messages. Browser tab mode alone starts a Kestrel HTTP and WebSocket listener on a random IPv4 loopback port. The endpoint checks the exact host, origin and a random per-session subprotocol. The launch URL carries the session key in its fragment. The page removes it from browser history. Only one tab connection and fixed-size stereo PCM blocks or a stop marker are accepted. Playback and the tray remain independent of the visible dashboard.

- The Windows native check generates a mono WAV, verifies stereo resampling and seeking, and rejects invalid session keys and origins. Fresh Chrome and Edge profiles each share their own synthetic tone using the actual tab page. The test checks the browser-reported suppression setting, worklet, local transport and queue reset.
- The transport tests compare host PCM with the first UDP block, exercise file controls, the tab queue, calibration injection, fractional feedback and reuse of a stable buffer. The optional delay memory requires a settled single pair and respects the user's original ceiling.

The capture regression runs two minutes of simulated audio with a missing 10 ms block every three seconds. It checks timestamp age, underruns and final delay. A separate test compares a late callback that catches up with a sustained gap that requires a fresh timeline. The retry test injects Windows error codes and a simulated clock. Physical WASAPI drivers must be checked separately.

## Physical device checks

1. Start with Audio file on two Windows laptops. Choose real speakers, connect, wait for lock and play a local file. Check seeking, pausing, replay and replacement. Switch to Browser tab, test Chrome and Edge separately, cancel once, select one tab with audio and confirm only the scheduled copy is audible. Test Stop, closing the browser page and ending the host session. Test both laptops on Wi-Fi with direct playback, then try a direct Ethernet connection. Verify discovery, explicit address entry, reconnect, channel assignment, volume and stopping from the tray.
2. Check each native source, then test Windows audio through a virtual cable to a different physical output. Check that the host and receiver both have headroom. Run Calibration in a quiet room. Repeat it and record the residual gap, spread, active endpoints and delay. Confirm that cancelling, muting a speaker or losing the connection leaves the old setting intact.
3. Test the 1 ms and 0.1 ms buttons with a click track. Switch to a Bluetooth output. Check that the new profile is independent, then restore the original speaker and verify its trim. Try Undo test and Forget. Confirm a previous 1.x global client adjustment migrates once.
4. Run a longer session. Compare the three correction modes and cap. Watch jitter, estimated error, drift, headroom and dropout counters. A successful clock lock describes the playback schedule. Measure remaining echo at the listening position.
5. With a virtual cable selected, change the Windows default playback device. The explicit capture selection should stay in place. Disconnect and reconnect the selected speaker and confirm the warning clears once Windows makes the device available. Verify that stopping the session also stops retries.
6. Check 100%, 125%, 150% and 200% Windows scaling, switching displays, resizing, navigation, close-to-tray and restart. Test the optional source installer and shortcuts independently of the portable build.

## Implementation map

| Area | Source |
| --- | --- |
| File decode, resampling, scheduling and bounded tab queue | `DualSync.Audio/LocalTrack.cs`, `DualSync.Core/NativeBus.cs` |
| Browser source and desktop actions | `DualSync.Gui/TabBridge.cs`, `NativeControls.cs`, `Studio/tab.js`, `Studio/pcm.js` |
| Stable delay learning and bounds | `DualSync.Core/BufferLearning.cs`, `DelayTuner.cs` |
| Four-sweep generator, sample delay and correlation | `DualSync.Core/AcousticCalibration.cs` |
| Microphone capture, conversion and cancellation | `DualSync.Audio/RoomMeasurement.cs` |
| Profile identity, correction limits and adaptive rates | `DualSync.Core/SpeakerTiming.cs`, `SyncPlayout.cs` |
| Optional versioned Hello suffix, per-output targets | `PeerTelemetry.cs`, `HostStreamer.cs`, `ClientReceiver.cs` |
| Active speaker pairs, calibration checks and persistence | `DualSync.Gui/SpeakerEngine.cs`, `SettingsStore.cs` |
| Windows shell, message handlers and UI | `MainForm.cs`, `StudioCommands.cs`, `DualSync.Gui/Studio/` |

Windows endpoint IDs are hashed with the computer name to distinguish outputs. The receiver sends the short identifier and timing statistics to its host. Audio packets are unchanged. The formerly reserved last byte of HelloAck contains the fractional target in tenths. Telemetry byte 3 carries the fractional trim and target digits. Receivers from version 2 read whole milliseconds. The network copy is delayed only for the test. Microphone audio is never fed to the streamer. Playback is adjusted by the signed difference between actual and expected sweep spacing, with a 10 ms headroom reserve for automatic advances in direct mode.
