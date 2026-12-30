using System.Net;
using System.Net.WebSockets;
using DualSync.Audio;
using DualSync.Core;
using DualSync.Gui;
using Microsoft.Playwright;
using NAudio.Wave;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine("Verified " + name);
}

string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
try
{
    using (var wave = new WaveFileWriter(file, new WaveFormat(44100, 16, 1)))
    {
        for (int i = 0; i < 44100; i++) wave.WriteSample(i < 22050 ? .125f : -.125f);
    }
    using var track = new LocalTrack(file);
    var samples = new short[480];
    Check(track.Length == 48000 && track.Read(samples) == 240 && samples[202] > 2000 &&
        samples[202] == samples[203], "mono WAV decoding and 44.1 to 48 kHz conversion");
    track.Seek(36000);
    Check(track.Read(samples) == 240 && samples[202] < -2000 && track.Position == 36240, "seeking after resampling");
}
finally { File.Delete(file); }

var queue = new TabQueue();
using var bridge = new TabBridge(queue);
using var web = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(bridge.Origin) };
Check(web.BaseAddress.IsLoopback && (await web.GetAsync("/pcm")).StatusCode == HttpStatusCode.Forbidden &&
    (await web.GetAsync("/invalid")).StatusCode == HttpStatusCode.NotFound, "local-only browser endpoints");
string key = bridge.LaunchUrl.Split('#')[1];
async Task<bool> Denied(string origin, string secret)
{
    using var ws = new ClientWebSocket();
    ws.Options.Proxy = null;
    ws.Options.SetRequestHeader("Origin", origin);
    ws.Options.AddSubProtocol("dual." + secret);
    using var timeout = new CancellationTokenSource(5000);
    try { await ws.ConnectAsync(new Uri(bridge.Origin.Replace("http:", "ws:") + "/pcm"), timeout.Token); }
    catch (WebSocketException) { return true; }
    return false;
}
Check(await Denied(bridge.Origin, "wrong") && await Denied("https://example.invalid", key),
    "rejection of incorrect session keys and cross-origin streams");
if (args.Contains("--skip-browser")) return;

// Fresh browser profile. Only our randomly titled synthetic audio tab can be selected.
bool edge = args.Contains("--edge");
string browserName = edge ? "Edge" : "Chrome";
using var pw = await Playwright.CreateAsync();
string title = "DualSyncFixture" + Guid.NewGuid().ToString("N");
await using var browser = await pw.Chromium.LaunchAsync(new()
{
    Headless = true, Channel = edge ? "msedge" : "chrome",
    IgnoreDefaultArgs = new[] { "--mute-audio" },
    Args = new[] { "--auto-select-tab-capture-source-by-title=" + title, "--autoplay-policy=no-user-gesture-required" }
});
var context = await browser.NewContextAsync();
var fixture = await context.NewPageAsync();
await fixture.SetContentAsync($"<title>{title}</title><button>Start audio</button>");
await fixture.EvaluateAsync("""
    () => {
        window.audio = new AudioContext();
        const signal = audio.createOscillator(), gain = audio.createGain();
        gain.gain.value = 0.08;
        signal.connect(gain).connect(audio.destination);
        signal.start();
        return audio.resume();
    }
    """);
var page = await context.NewPageAsync();
page.SetDefaultTimeout(12000);
await page.GotoAsync(bridge.LaunchUrl);
var action = page.Locator("#action");
var status = page.Locator("#state");
try
{
    await action.ClickAsync();
    bool heard = false;
    var pcm = new short[480];
    for (int i = 0; i < 400 && !heard; i++)
    {
        await Task.Delay(25);
        queue.Read(pcm);
        heard = pcm.Any(s => Math.Abs((int)s) > 50);
    }
    Console.WriteLine("Browser status " + await status.InnerTextAsync());
    Check(heard && queue.Status.Active && (await action.InnerTextAsync()).Contains("Stop"),
        $"{browserName} tab capture, local suppression setting, AudioWorklet and PCM transport");
    await action.ClickAsync();
    Check(SpinWait.SpinUntil(() => !queue.Status.Active, 3000) && queue.Status.Buffered == 0,
        "tab stop releases the stream and flushes queued audio");
}
catch
{
    Console.WriteLine("Browser check failed. " + await status.InnerTextAsync());
    throw;
}
