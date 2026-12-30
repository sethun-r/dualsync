using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using System.Linq;

namespace DualSync.Gui
{
    public static class SettingsStore
    {
        static string FilePath { get { return Path.Combine(AppLog.Folder, "settings.json"); } }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath));
                    if (s != null) { Sanitize(s); return s; }
                }
            }
            catch (Exception ex) { AppLog.Write("could not read settings, using defaults: " + ex.Message); }
            return new AppSettings { SourceMode = "Player" };
        }

        public static void Save(AppSettings s)
        {
            try
            {
                Sanitize(s);
                Directory.CreateDirectory(AppLog.Folder);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex) { AppLog.Write("could not save settings: " + ex.Message); }
        }

        public static void Sanitize(AppSettings s)
        {
            s.Port = Math.Max(1024, Math.Min(65535, s.Port));
            s.PacketMs = Math.Max(2, Math.Min(7, s.PacketMs));
            s.CaptureMs = Math.Max(10, Math.Min(100, s.CaptureMs));
            s.JitterBufferMs = Math.Max(20, Math.Min(1000, s.JitterBufferMs));
            s.DeviceBufferMs = Math.Max(10, Math.Min(200, s.DeviceBufferMs));
            s.SyncDelayCableMs = Math.Max(10, Math.Min(1000, s.SyncDelayCableMs));
            s.SyncDelayWirelessMs = Math.Max(10, Math.Min(1000, s.SyncDelayWirelessMs));
            if (s.LinkMode != "Cable" && s.LinkMode != "Wireless") s.LinkMode = "Auto";
            s.ClientAdjustMs = Math.Max(-300, Math.Min(300, s.ClientAdjustMs));
            s.MicrophoneId ??= "";
            if (s.SourceMode is not ("Player" or "Tab" or "System")) s.SourceMode = "System";
            s.NativeDeviceId ??= "";
            if (s.Drift is not ("Adaptive" or "Gentle" or "Responsive")) s.Drift = "Adaptive";
            s.DriftLimit = Math.Clamp(s.DriftLimit, 500, 4000);
            s.Profiles ??= new();
            s.Profiles = s.Profiles.Where(p => p is { Key.Length: > 0 and < 128, Label: not null, TrimMs: >= -300 and <= 300 })
                .OrderByDescending(p => p.UpdatedUtc).DistinctBy(p => p.Key).Take(128).ToList();
            if (s.CaptureDeviceId == null) s.CaptureDeviceId = "";
            if (s.OutputDeviceId == null) s.OutputDeviceId = "";
            if (s.HostRole != "Left" && s.HostRole != "Right" && s.HostRole != "Mono") s.HostRole = "Stereo";
            if (s.ClientRole != "Left" && s.ClientRole != "Right" && s.ClientRole != "Mono" && s.ClientRole != "Stereo") s.ClientRole = "Auto";
            if (s.TestSignal != "Tone" && s.TestSignal != "Clicks") s.TestSignal = "Off";
            s.VolumePercent = Math.Max(0, Math.Min(200, s.VolumePercent));
            if (s.KnownHosts == null) s.KnownHosts = new System.Collections.Generic.List<KnownHost>();
            if (s.ManualHost == null) s.ManualHost = "";
            if (s.LastMode != "Host" && s.LastMode != "Client") s.LastMode = "Client";
        }
    }

    /// <summary>"Start with Windows" = a value under HKCU\...\Run (no admin rights needed).</summary>
    public static class StartupRegistration
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "DualSync";

        public static void Set(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    if (enable) key.SetValue(ValueName, "\"" + Environment.ProcessPath + "\" --minimized");
                    else key.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex) { AppLog.Write("could not update the Windows startup entry: " + ex.Message); }
        }
    }

    public static class FirewallHelper
    {
        public static string RuleName(int port) { return "DualSync-UDP-" + port; }

        /// <summary>Adds an inbound UDP allow rule limited to the local subnet (works for Wi-Fi, router Ethernet and a direct laptop-to-laptop cable, which Windows classes as a public network). Shows the Windows admin (UAC) prompt.</summary>
        public static bool TryOpen(int port)
        {
            try
            {
                string n = RuleName(port);
                string args = "/c netsh advfirewall firewall delete rule name=" + n + " >nul 2>&1 & netsh advfirewall firewall add rule name=" + n +
                              " dir=in action=allow protocol=UDP localport=" + port + " profile=any remoteip=localsubnet";
                var psi = new ProcessStartInfo("cmd.exe", args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit(30000);
                    return p.HasExited && p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("firewall rule not added: " + ex.Message);
                return false;
            }
        }
    }
}
