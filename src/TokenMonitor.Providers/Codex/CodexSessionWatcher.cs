using System.Diagnostics;

namespace TokenMonitor.Providers.Codex;

public sealed class CodexSessionWatcher : IDisposable
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    private readonly string _sessionsDirectory;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _maxWait;
    private readonly object _gate = new();
    private long? _burstStart;
    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private Timer? _retryTimer;
    private bool _disposed;

    public CodexSessionWatcher(string sessionsDirectory, TimeSpan debounce) : this(sessionsDirectory, debounce, TimeSpan.FromSeconds(10))
    {
    }

    internal CodexSessionWatcher(string sessionsDirectory, TimeSpan debounce, TimeSpan maxWait)
    {
        if (string.IsNullOrWhiteSpace(sessionsDirectory))
        {
            throw new ArgumentException("Sessions directory must be provided", nameof(sessionsDirectory));
        }

        if (debounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounce));
        }

        _sessionsDirectory = sessionsDirectory;
        _debounce = debounce;
        _maxWait = maxWait;
    }

    public CodexSessionWatcher(string sessionsDirectory) : this(sessionsDirectory, TimeSpan.FromSeconds(2))
    {
    }

    public bool IsActive { get; private set; }

    public event EventHandler? Changed;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null || _retryTimer is not null)
            {
                return;
            }

            if (!TryStartWatcher())
            {
                ScheduleRetry();
            }
        }
    }

    private bool TryStartWatcher()
    {
        if (!Directory.Exists(_sessionsDirectory))
        {
            return false;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(_sessionsDirectory, "rollout-*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };

            watcher.Created += OnFileSystemEvent;
            watcher.Changed += OnFileSystemEvent;
            watcher.Renamed += OnFileSystemEvent;
            watcher.Error += OnError;

            _watcher = watcher;
            _timer ??= new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
            watcher.EnableRaisingEvents = true;
            IsActive = true;
            return true;
        }
        catch (IOException)
        {
            watcher?.Dispose();
            _watcher = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            watcher?.Dispose();
            _watcher = null;
            return false;
        }
        catch (ArgumentException)
        {
            watcher?.Dispose();
            _watcher = null;
            return false;
        }
    }

    private void ScheduleRetry()
    {
        _retryTimer ??= new Timer(OnRetryTimer, null, RetryInterval, Timeout.InfiniteTimeSpan);
    }

    private void OnRetryTimer(object? state)
    {
        var started = false;

        lock (_gate)
        {
            if (_disposed || _watcher is not null)
            {
                return;
            }

            if (TryStartWatcher())
            {
                _retryTimer?.Dispose();
                _retryTimer = null;
                started = true;
            }
            else
            {
                _retryTimer?.Change(RetryInterval, Timeout.InfiniteTimeSpan);
            }
        }

        if (started)
        {
            RaiseChanged();
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        ScheduleRaise();
    }

    internal FileSystemWatcher? CurrentWatcher
    {
        get
        {
            lock (_gate)
            {
                return _watcher;
            }
        }
    }

    internal void OnError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(sender, _watcher))
            {
                return;
            }

            if (e.GetException() is not InternalBufferOverflowException)
            {
                _watcher.Created -= OnFileSystemEvent;
                _watcher.Changed -= OnFileSystemEvent;
                _watcher.Renamed -= OnFileSystemEvent;
                _watcher.Error -= OnError;
                _watcher.Dispose();
                _watcher = null;
                IsActive = false;
                ScheduleRetry();
            }
        }

        ScheduleRaise();
    }

    private void ScheduleRaise()
    {
        if (_debounce == TimeSpan.Zero)
        {
            RaiseChanged();
            return;
        }

        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            var remaining = _burstStart is null ? TimeSpan.Zero : _maxWait - Stopwatch.GetElapsedTime(_burstStart.Value, now);
            if (remaining <= TimeSpan.Zero)
            {
                _burstStart = now;
                remaining = _maxWait;
            }

            var delay = remaining < _debounce ? remaining : _debounce;
            _timer?.Change(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer(object? state)
    {
        lock (_gate)
        {
            _burstStart = null;
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnFileSystemEvent;
                _watcher.Changed -= OnFileSystemEvent;
                _watcher.Renamed -= OnFileSystemEvent;
                _watcher.Error -= OnError;
                _watcher.Dispose();
                _watcher = null;
            }

            _timer?.Dispose();
            _timer = null;
            _retryTimer?.Dispose();
            _retryTimer = null;
            IsActive = false;
        }
    }
}
