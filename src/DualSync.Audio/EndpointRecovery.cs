namespace DualSync.Audio;

/// <summary>One retry loop per endpoint. Never reopen WASAPI on a device callback thread.</summary>
internal sealed class EndpointRecovery : IDisposable
{
    readonly object _gate = new();
    readonly Func<string?> _reopen;
    readonly Action<string> _log;
    readonly Func<int, Task> _pause;
    bool _running, _again, _disposed;
    volatile string? _problem;
    public string? Problem => _problem;

    public EndpointRecovery(Func<string?> reopen, Action<string> log, Func<int, Task>? pause = null)
    {
        _reopen = reopen;
        _log = log;
        _pause = pause ?? Task.Delay;
    }

    public static string Explain(string path, string device, Exception? error)
    {
        string label = string.IsNullOrWhiteSpace(device) ? path : $"{path} on '{device}'";
        return error?.GetBaseException().HResult switch
        {
            unchecked((int)0x88890004) => $"{label} was interrupted by a Windows device change (0x88890004). Reconnect the device or select another in Routing.",
            unchecked((int)0x8889000A) => $"{label} is busy (0x8889000A). Close apps using exclusive audio or turn off exclusive control in Windows sound properties.",
            _ => $"{label} failed. {error?.Message ?? "Windows stopped the stream."}"
        };
    }

    public void Request(string? problem = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (problem != null) _problem = problem;
            if (_running) { _again = true; return; }
            _running = true;
            _ = Task.Run(Retry);
        }
        if (problem != null) _log(problem + " Retrying automatically.");
    }

    async Task Retry()
    {
        int wait = 700;
        string? previous = null;
        while (true)
        {
            await _pause(wait).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed) return;
                _again = false;
            }

            // Stop/Dispose can join the WASAPI thread. Do not hold _gate
            // during this call, as a stopped event may request another retry.
            string? success = null, failure = null;
            try { success = _reopen(); }
            catch (Exception ex) { failure = ex.Message; }

            lock (_gate)
            {
                if (_disposed) return;
                if (failure != null)
                {
                    _problem = failure;
                    wait = wait < 2000 ? 2000 : Math.Min(8000, wait * 2);
                }
                else if (_again)
                {
                    wait = 700;
                    continue;
                }
                else
                {
                    _problem = null;
                    _running = false;
                }
            }
            if (failure == null)
            {
                if (success != null) _log(success);
                return;
            }
            if (failure != previous) _log(failure + " Retrying automatically every 2–8 seconds.");
            previous = failure;
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }
}
