#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DualSync.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DualSync.Gui;

/// <summary>Accepts PCM from the user-approved browser tab. Binds only to
/// IPv4 loopback on an ephemeral port. No file, device or playback commands.</summary>
internal sealed class TabBridge : IDisposable
{
    readonly IWebHost _server;
    readonly TabQueue _queue;
    readonly CancellationTokenSource _stop = new();
    readonly string _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    readonly byte[] _page = Resource("tab.html"), _script = Resource("tab.js"), _worklet = Resource("pcm.js");
    int _connected;
    public string Origin { get; }
    public string LaunchUrl => Origin + "/#" + _secret;

    static byte[] Resource(string name)
    {
        var asm = typeof(TabBridge).Assembly;
        string key = asm.GetManifestResourceNames().Single(n => n.EndsWith(".Studio." + name, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(key)!;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    public TabBridge(TabQueue queue)
    {
        _queue = queue;
        _server = new WebHostBuilder()
            .UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                options.AddServerHeader = false;
                options.Limits.MaxConcurrentConnections = 12;
                options.Limits.MaxConcurrentUpgradedConnections = 1;
                options.Limits.MaxRequestBodySize = 0;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            })
            .ConfigureLogging(b => b.ClearProviders())
            .Configure(app => { app.UseWebSockets(); app.Run(Serve); })
            .Build();
        try
        {
            _server.Start();
            Origin = _server.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
        }
        catch { _server.Dispose(); _stop.Dispose(); throw; }
    }

    async Task Serve(HttpContext context)
    {
        var req = context.Request;
        var response = context.Response;
        if (req.Method != "GET" || "http://" + req.Host.Value != Origin || req.QueryString.HasValue)
        { response.StatusCode = 403; return; }
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers["Permissions-Policy"] = "microphone=(), camera=(), display-capture=(self)";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; " +
            "worker-src 'self'; connect-src " + Origin.Replace("http:", "ws:") + "; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        if (req.Path == "/pcm")
        {
            if (!context.WebSockets.IsWebSocketRequest || req.Headers.Origin.ToString() != Origin ||
                !context.WebSockets.WebSocketRequestedProtocols.Contains("dual." + _secret))
            { response.StatusCode = 403; return; }
            if (Interlocked.CompareExchange(ref _connected, 1, 0) != 0) { response.StatusCode = 409; return; }
            try
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync("dual." + _secret);
                using var token = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stop.Token);
                using var abort = token.Token.Register(socket.Abort);
                var packet = new byte[4096];
                int count = 0;
                while (socket.State == WebSocketState.Open)
                {
                    var result = await socket.ReceiveAsync(packet.AsMemory(count), token.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token.Token);
                        break;
                    }
                    if (result.MessageType == WebSocketMessageType.Binary && count == 0 && result.Count == 0 && result.EndOfMessage)
                    {
                        _queue.Reset(false);
                        continue;
                    }
                    count += result.Count;
                    if (result.MessageType != WebSocketMessageType.Binary ||
                        (result.EndOfMessage ? count != packet.Length : count == packet.Length)) break;
                    if (!result.EndOfMessage) continue;
                    if (!_queue.Status.Active) _queue.Reset(true);
                    _queue.Push(MemoryMarshal.Cast<byte, short>(packet.AsSpan()));
                    count = 0;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
            finally { _queue.Reset(false); Interlocked.Exchange(ref _connected, 0); }
            return;
        }
        byte[]? body = req.Path.Value switch { "/" => _page, "/tab.js" => _script, "/pcm.js" => _worklet, _ => null };
        if (body == null) { response.StatusCode = 404; return; }
        response.ContentType = body == _page ? "text/html; charset=utf-8" : "text/javascript; charset=utf-8";
        await response.Body.WriteAsync(body, context.RequestAborted);
    }

    public void Dispose()
    {
        _stop.Cancel();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { _server.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        finally { _server.Dispose(); _stop.Dispose(); }
    }
}
