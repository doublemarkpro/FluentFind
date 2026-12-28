namespace FluentFind;

// The shell link COM objects stay on a single STA per pass. Coalesce changes
// from Explorer (including our own writes) and do no polling during searches.
internal sealed class ShortcutIconMonitor : IDisposable
{
    readonly ShortcutIconSync _sync;
    readonly Action _onFailure;
    readonly object _gate = new();
    readonly List<FileSystemWatcher> _watchers = [];
    readonly Timer _delay;
    bool _closed, _running, _pending;
    uint? _seed;

    public ShortcutIconMonitor(ShortcutIconSync sync, Action onFailure)
    {
        _sync = sync;
        _onFailure = onFailure;
        _delay = new Timer(_ => { lock (_gate) { if (!_closed && _seed != null) Queue(); } });
    }

    public void Request(uint? seed)
    {
        lock (_gate)
        {
            if (_closed) return;
            _seed = seed;
            _delay.Change(Timeout.Infinite, Timeout.Infinite);
            Queue();
        }
    }

    void Queue()
    {
        _pending = true;
        if (_running) return;
        _running = true;
        var thread = new Thread(Run) { Name = "FluentFind shortcut icons", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    void Run()
    {
        while (true)
        {
            uint? seed;
            lock (_gate)
            {
                if (!_pending || _closed) { _running = false; return; }
                _pending = false;
                seed = _seed;
            }
            try
            {
                Watch(seed.HasValue);
                _sync.Apply(seed);
                if (_sync.Failures > 0) _onFailure();
            }
            catch (Exception ex) { App.Log(ex); _onFailure(); }
        }
    }

    void Watch(bool enable)
    {
        if (!enable) { StopWatching(); return; }
        lock (_gate) { if (_closed || _watchers.Count != 0) return; }
        foreach (var (folder, filter, recursive) in _sync.WatchLocations())
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(folder, filter)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
                };
                watcher.Created += LinkChanged;
                watcher.Renamed += LinkChanged;
                watcher.Changed += LinkChanged;
                watcher.EnableRaisingEvents = true;
                lock (_gate)
                {
                    if (_closed) return;
                    _watchers.Add(watcher);
                    watcher = null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { App.Log(ex); }
            finally { watcher?.Dispose(); }
        }
    }

    void LinkChanged(object sender, FileSystemEventArgs args)
    {
        // A failed atomic replacement must not schedule another attempt
        // just because our own temporary .lnk was created beside the target.
        if (Path.GetFileName(args.FullPath).StartsWith(".ff-", StringComparison.OrdinalIgnoreCase)) return;
        lock (_gate)
        {
            if (!_closed && _seed.HasValue) _delay.Change(650, Timeout.Infinite);
        }
    }

    void StopWatching()
    {
        FileSystemWatcher[] watchers;
        lock (_gate)
        {
            watchers = _watchers.ToArray();
            _watchers.Clear();
        }
        foreach (var watcher in watchers) watcher.Dispose();
    }

    public void Dispose()
    {
        lock (_gate) { _closed = true; }
        _delay.Dispose();
        StopWatching();
    }
}
