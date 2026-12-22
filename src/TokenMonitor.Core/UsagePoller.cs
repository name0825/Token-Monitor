namespace TokenMonitor.Core;

public sealed class UsagePoller : IAsyncDisposable
{
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);

    private readonly IUsageProvider _provider;
    private readonly TimeProvider _timeProvider;
    private readonly PollingSchedule _schedule;
    private readonly SemaphoreSlim _pollLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _runLock = new();

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _delayCts;
    private long? _delayStart;
    private Task? _loopTask;
    private long _generation;
    private bool _running;
    private bool _disposed;

    public UsagePoller(IUsageProvider provider, PollingOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _provider = provider;
        _timeProvider = timeProvider;
        _schedule = new PollingSchedule(options);
    }

    public UsagePoller(IUsageProvider provider, PollingOptions options)
        : this(provider, options, TimeProvider.System)
    {
    }

    public Tool Tool => _provider.Tool;

    public UsageResult? Latest { get; private set; }

    public DateTimeOffset? LatestAt { get; private set; }

    public event EventHandler<UsageResult>? Updated;

    public void Start()
    {
        lock (_runLock)
        {
            if (_running)
            {
                return;
            }

            _running = true;
            _delayStart = null;
            _generation++;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            long generation = _generation;
            CancellationToken cancellationToken = _runCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(generation, cancellationToken));
        }
    }

    public void Stop()
    {
        CancellationTokenSource? runCts;
        lock (_runLock)
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            _generation++;
            runCts = _runCts;
            _runCts = null;
        }

        runCts?.Cancel();
        runCts?.Dispose();
    }

    public void UpdateInterval(TimeSpan interval)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_runLock)
        {
            _schedule.UpdateInterval(interval);
            if (!_schedule.IsBackingOff)
            {
                _delayStart = null;
            }
            _delayCts?.Cancel();
        }
    }

    public async Task<UsageResult> RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await _pollLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await PollLockedAsync(null, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private async Task RunLoopAsync(long generation, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                TimeSpan remaining;
                await _pollLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    lock (_runLock)
                    {
                        if (generation != _generation || _disposed)
                        {
                            return;
                        }

                        remaining = _delayStart is { } start
                            ? _schedule.RecalculateDelay() - _timeProvider.GetElapsedTime(start)
                            : TimeSpan.Zero;
                        if (remaining > TimeSpan.Zero)
                        {
                            _delayCts = delayCts;
                        }
                    }

                    if (remaining <= TimeSpan.Zero)
                    {
                        await PollLockedAsync(generation, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                finally
                {
                    _pollLock.Release();
                }

                try
                {
                    await Task.Delay(remaining, _timeProvider, delayCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                finally
                {
                    lock (_runLock)
                    {
                        if (ReferenceEquals(_delayCts, delayCts))
                        {
                            _delayCts = null;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<UsageResult> PollLockedAsync(long? generation, CancellationToken cancellationToken)
    {
        UsageResult result;
        try
        {
            result = await _provider.GetUsageAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = UsageResult.Failure(UsageFailureKind.Unavailable, ex.Message);
        }

        lock (_runLock)
        {
            if (generation is not null && generation != _generation)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            Latest = result;
            LatestAt = _timeProvider.GetUtcNow();
            _schedule.Next(result);
            _delayStart = _timeProvider.GetTimestamp();
            _delayCts?.Cancel();
        }

        RaiseUpdated(result);
        return result;
    }

    private void RaiseUpdated(UsageResult result)
    {
        try
        {
            Updated?.Invoke(this, result);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Stop();
        _disposeCts.Cancel();

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.WaitAsync(DisposeTimeout).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException)
            {
            }
        }

        if (!await _pollLock.WaitAsync(DisposeTimeout).ConfigureAwait(false))
        {
            _ = DisposeWhenIdleAsync();
            return;
        }

        _disposeCts.Dispose();
        _pollLock.Dispose();
    }

    private async Task DisposeWhenIdleAsync()
    {
        await _pollLock.WaitAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
        _pollLock.Dispose();
    }
}
