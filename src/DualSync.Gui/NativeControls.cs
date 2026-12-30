using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using DualSync.Audio;

namespace DualSync.Gui;

public sealed partial class MainForm
{
    async Task LoadTrack(string file)
    {
        var bus = _engine.Native ?? throw new InvalidOperationException("Start the file player first.");
        try { await Task.Run(() => bus.Load(new LocalTrack(file))); }
        catch (Exception ex) { throw new InvalidOperationException("Unable to open this file. Try a mono or stereo WAV or MP3.", ex); }
    }

    async Task ChooseFile()
    {
        if (_settings.SourceMode != "Player" || _settings.LastMode != "Host" || _settings.TestSignal != "Off") return;
        using var picker = new OpenFileDialog
        {
            Filter = "Audio files|*.wav;*.mp3;*.m4a;*.flac;*.aac;*.wma",
            Title = "Open audio in DualSync", CheckFileExists = true, RestoreDirectory = true
        };
        Busy(true);
        try
        {
            if (picker.ShowDialog(this) != DialogResult.OK || _exiting) return;
            if (_engine.IsRunning) await LoadTrack(picker.FileName);
            _mediaPath = picker.FileName;
        }
        finally { Busy(false); }
    }

    void OpenBrowser(string browser)
    {
        string url = _engine.BrowserUrl;
        if (url == null) throw new InvalidOperationException("Select Browser tab, turn off the test signal and start sharing first.");
        string relative = browser == "Chrome" ? @"Google\Chrome\Application\chrome.exe" : @"Microsoft\Edge\Application\msedge.exe";
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                                      Environment.SpecialFolder.LocalApplicationData })
        {
            string folder = Environment.GetFolderPath(root);
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var executable = Path.Combine(folder, relative);
            if (!File.Exists(executable)) continue;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.ArgumentList.Add(url);
            using var launched = Process.Start(start);
            return;
        }
        throw new InvalidOperationException("Browser unavailable. Install Chrome or Edge, or choose the other browser.");
    }
}
