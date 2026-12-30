using System;
using System.Collections.Generic;
using DualSync.Core;

// Plain data classes and the engine interface shared by the window code and the audio engine.
namespace DualSync.Gui
{
    public enum AppMode { Host, Client }

    public class KnownHost
    {
        public string Name { get; set; } = "";
        public string Address { get; set; } = "";
        public int Port { get; set; } = 47800;
    }

    public class AppSettings
    {
        public string LastMode { get; set; } = "Host";
        public int Port { get; set; } = 47800;
        public int PacketMs { get; set; } = 5;
        public int CaptureMs { get; set; } = 10;
        public int JitterBufferMs { get; set; } = 60;
        public int DeviceBufferMs { get; set; } = 20;

        // synchronization
        public bool SyncEnabled { get; set; } = true;
        public bool AutoDelay { get; set; } = true;
        public bool RememberBuffer { get; set; }
        public bool AutoConnectCable { get; set; } = true;
        public string LinkMode { get; set; } = "Auto";          // Auto | Cable | Wireless
        public int SyncDelayCableMs { get; set; } = 40;
        public int SyncDelayWirelessMs { get; set; } = 100;
        public string SourceMode { get; set; } = "System";
        public string NativeDeviceId { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Native => SourceMode is "Player" or "Tab";
        public bool HostPlaysLocally { get; set; } = false;
        public string CaptureDeviceId { get; set; } = "";
        public string OutputDeviceId { get; set; } = "";
        public string HostRole { get; set; } = "Stereo";
        public string ClientRole { get; set; } = "Auto";
        public int ClientAdjustMs { get; set; } = 0;
        public string Drift { get; set; } = "Adaptive";
        public int DriftLimit { get; set; } = 4000;
        public string MicrophoneId { get; set; } = "";
        public List<SpeakerProfile> Profiles { get; set; } = new();
        public string TestSignal { get; set; } = "Off";
        public int VolumePercent { get; set; } = 100;
        public string ManualHost { get; set; } = "";
        public bool AutoStart { get; set; } = false;
        public bool StartWithWindows { get; set; } = false;
        public bool StartMinimized { get; set; } = false;
        public bool CloseToTray { get; set; } = true;
        public bool TrayHintShown { get; set; } = false;
        public List<KnownHost> KnownHosts { get; set; } = new List<KnownHost>();
    }

    public class ClientRow
    {
        public string Name = "";
        public string Endpoint = "";
        public double ConnectedSec;
    }

    /// <summary>What kind of network link this PC currently has (read-only information about the adapters).</summary>
    public class LinkStatus
    {
        public string Kind = "None";            // None | WiFi | WiredNetwork | DirectCable | CablePending
        public string Adapter = "";
        public string Address = "";
        public bool IcsSuspected;
        public string IcsAdapter = "";
        public string IcsAddress = "";
    }

    /// <summary>Cable profile = short sync delay; wireless profile = longer delay. Automatic mode follows the cable.</summary>
    public static class LinkProfile
    {
        public static bool IsCable(AppSettings s, LinkStatus l)
        {
            if (s.LinkMode == "Cable") return true;
            if (s.LinkMode == "Wireless") return false;
            return l != null && l.Kind == "DirectCable";
        }

        public static int Delay(AppSettings s, LinkStatus l)
        {
            return IsCable(s, l) ? s.SyncDelayCableMs : s.SyncDelayWirelessMs;
        }
    }

    public class DeviceItem
    {
        public string Id = "";
        public string Name = "";
        public bool IsDefault;
        public bool IsVirtual;
        public override string ToString() { return Name + (IsDefault ? "  (Windows default)" : ""); }
    }

    public class HostStatus
    {
        public int SyncDelayMs;
        public bool AutoDelay;
        public bool BufferLimited;
        public double LocalHeadroomMs = double.NaN;
        public double HeadroomMs = double.NaN;
        public bool PlaysLocally;
        public DualSync.Core.NativeStatus Native;
        public string OutputDevice = "";
        public string OutputLatency = "";
        public long LocalLost, LocalLate, LocalUnderruns;
        public string AudioProblem = "";
        public bool Running;
        public bool TestTone;
        public string Device = "";
        public string Format = "";
        public int CaptureBufferMs;
        public float Peak;
        public long PacketsSent;
        public double Kbps;
        public List<ClientRow> Clients = new List<ClientRow>();
    }

    public class ClientStatus
    {
        public bool SyncMode;
        public bool ClockLocked;
        public double OffsetMs, RttMs, SyncErrorMs, SpeedPpm, AheadMs;
        public double HeadroomMs = double.NaN;
        public double HostDelayMs;
        public string Role = "";
        public string OutputLatency = "";
        public string AudioProblem = "";
        public bool Running;
        public bool Connected;
        public bool Playing;
        public double BufferedMs;
        public long Received, Missing, Lost, Late, Underruns, Skips;
        public double JitterMs;
        public float Peak;
        public string Device = "";
        public string Error = "";
    }

    public interface IEngine : IDisposable
    {
        bool IsRunning { get; }
        AppMode Mode { get; }
        void StartHost(AppSettings settings, bool testTone);
        void StartClient(string host, int port, AppSettings settings);
        void Stop();
        void SetVolume(int percent);
        void SetJitterBufferMs(int ms);
        void SetClientAdjust(int ms);
        void SetClientRole(string role);
        void SetHostRole(string role);
        void SetSyncDelay(int ms);
        List<DeviceItem> GetDevices();
        LinkStatus GetLink();
        HostStatus GetHostStatus();
        ClientStatus GetClientStatus();
        List<string> GetLocalAddresses();
        List<KnownHost> DiscoverHosts(int port);
        string BuildDiagnostics(AppSettings settings);
    }
}
