using System.Threading.Channels;
using TokenMonitor.Core;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.Core;

public class UsagePollerTests
{
    private static UsageResult SuccessResult() =>
        UsageResult.Success([new UsageSnapshot(Tool.Claude, UsageWindow.FiveHour, 10, null, DateTimeOffset.UtcNow, UsageOrigin.Api)]);

    private static PollingOptions LongInterval() => new()
    {
        Interval = TimeSpan.FromMinutes(30),
        MinimumInterval = TimeSpan.FromMinutes(30),
    };

    [Fact]
    public async Task Start_PopulatesLatestAndRaisesUpdated_OnFirstPoll()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        await using var poller = new UsagePoller(provider, LongInterval());

        var tcs = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => tcs.TrySetResult(result);

        poller.Start();
        var raised = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(raised.IsSuccess);
        Assert.NotNull(poller.Latest);
        Assert.True(poller.Latest!.IsSuccess);
        Assert.NotNull(poller.LatestAt);
    }

    [Fact]
    public async Task Start_ReturnsBeforeSynchronousProviderWorkCompletes()
    {
        using var providerStarted = new ManualResetEventSlim();
        using var releaseProvider = new ManualResetEventSlim();
        var provider = new FakeUsageProvider(Tool.Codex, ct =>
        {
            providerStarted.Set();
            releaseProvider.Wait(TimeSpan.FromSeconds(5));
            return Task.FromResult(SuccessResult());
        });
        await using var poller = new UsagePoller(provider, LongInterval());

        Task startTask = Task.Run(() => poller.Start());
        try
        {
            Assert.True(providerStarted.Wait(TimeSpan.FromSeconds(5)));
            await startTask.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            releaseProvider.Set();
            await startTask;
        }
    }

    [Fact]
    public void Start_IsIdempotent_WhenCalledTwice()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        var poller = new UsagePoller(provider, LongInterval());

        poller.Start();
        var exception = Record.Exception(() => poller.Start());

        Assert.Null(exception);
    }

    [Fact]
    public async Task RefreshAsync_ReturnsResultAndUpdatesLatest()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        await using var poller = new UsagePoller(provider, LongInterval());

        var result = await poller.RefreshAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(result, poller.Latest);
        Assert.NotNull(poller.LatestAt);
    }

    public enum RefreshTiming
    {
        BeforeTimerRegistration,
        DuringDelay,
        TimerExpiresDuringRefresh,
    }

    [Theory]
    [InlineData(RefreshTiming.BeforeTimerRegistration, false)]
    [InlineData(RefreshTiming.BeforeTimerRegistration, true)]
    [InlineData(RefreshTiming.DuringDelay, false)]
    [InlineData(RefreshTiming.DuringDelay, true)]
    [InlineData(RefreshTiming.TimerExpiresDuringRefresh, false)]
    [InlineData(RefreshTiming.TimerExpiresDuringRefresh, true)]
    public async Task RefreshAsync_RebasesNextAutomaticPollOnRefreshResult(RefreshTiming timing, bool refreshRateLimited)
    {
        var clock = new PollingClock();
        var timeout = TimeSpan.FromSeconds(5);
        var options = new PollingOptions
        {
            Interval = TimeSpan.FromMinutes(1),
            InitialBackoff = TimeSpan.FromMinutes(10),
        };
        var limited = UsageResult.Failure(UsageFailureKind.RateLimited, "429");
        var first = refreshRateLimited ? SuccessResult() : limited;
        var refreshed = refreshRateLimited ? limited : SuccessResult();
        var manualResponse = new TaskCompletionSource<UsageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextAutomaticPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, _ =>
        {
            switch (Interlocked.Increment(ref callCount))
            {
                case 1:
                    return Task.FromResult(first);
                case 2:
                    return manualResponse.Task;
                default:
                    nextAutomaticPoll.TrySetResult();
                    return Task.FromResult(SuccessResult());
            }
        });
        await using var poller = new UsagePoller(provider, options, clock);
        var refreshStarted = new TaskCompletionSource<Task<UsageResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (timing == RefreshTiming.BeforeTimerRegistration)
        {
            poller.Updated += (_, result) =>
            {
                if (ReferenceEquals(result, first))
                {
                    refreshStarted.SetResult(poller.RefreshAsync());
                }
            };
        }

        poller.Start();
        if (timing != RefreshTiming.BeforeTimerRegistration)
        {
            var pending = await clock.NextTimerAsync().WaitAsync(timeout);
            Assert.Equal(refreshRateLimited ? options.Interval : options.InitialBackoff, pending.Delay);
            refreshStarted.SetResult(poller.RefreshAsync());
            if (timing == RefreshTiming.TimerExpiresDuringRefresh)
            {
                clock.Advance(pending.Delay);
                pending.Fire();
            }
        }

        var refresh = await refreshStarted.Task.WaitAsync(timeout);
        clock.Advance(TimeSpan.FromSeconds(10));
        manualResponse.SetResult(refreshed);
        Assert.Same(refreshed, await refresh.WaitAsync(timeout));
        var next = await clock.NextTimerAsync().WaitAsync(timeout);
        Assert.Equal(refreshRateLimited ? options.InitialBackoff : options.Interval, next.Delay);
        Assert.Equal(2, Volatile.Read(ref callCount));

        clock.Advance(next.Delay);
        next.Fire();
        await nextAutomaticPoll.Task.WaitAsync(timeout);
        Assert.Equal(3, Volatile.Read(ref callCount));
    }

    private sealed class PollingClock : TimeProvider
    {
        private readonly Channel<(TimeSpan Delay, Action Fire)> _timers = Channel.CreateUnbounded<(TimeSpan, Action)>();
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
        public Task<(TimeSpan Delay, Action Fire)> NextTimerAsync() => _timers.Reader.ReadAsync().AsTask();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Writer.TryWrite((dueTime, () => callback(state)));
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }

    [Fact]
    public async Task DisposeAsync_IsSafeAndIdempotent()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        var poller = new UsagePoller(provider, LongInterval());
        poller.Start();

        await poller.DisposeAsync();
        var exception = await Record.ExceptionAsync(() => poller.DisposeAsync().AsTask());

        Assert.Null(exception);
    }

    [Fact]
    public async Task GetUsageAsync_ExceptionFromProvider_BecomesUnavailableFailure()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => throw new InvalidOperationException("boom"));
        await using var poller = new UsagePoller(provider, LongInterval());

        var result = await poller.RefreshAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
    }

    private static PollingOptions ShortInterval() => new()
    {
        Interval = TimeSpan.FromMilliseconds(50),
        MinimumInterval = TimeSpan.FromMilliseconds(50),
    };

    [Fact]
    public async Task Stop_PreventsFurtherPolls_AfterTimeAdvances()
    {
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(SuccessResult());
        });
        await using var poller = new UsagePoller(provider, ShortInterval());

        var firstPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => firstPoll.TrySetResult(result);

        poller.Start();
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        poller.Stop();

        var countAfterStop = Volatile.Read(ref callCount);
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        Assert.Equal(countAfterStop, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task Start_AfterStop_PollsAgain()
    {
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(SuccessResult());
        });
        await using var poller = new UsagePoller(provider, LongInterval());

        var firstPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => firstPoll.TrySetResult(result);

        poller.Start();
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        poller.Stop();

        var secondPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => secondPoll.TrySetResult(result);

        poller.Start();
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task UpdateInterval_WakesPendingDelay_AndAppliesNewInterval()
    {
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(SuccessResult());
        });
        await using var poller = new UsagePoller(provider, LongInterval());

        var firstPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => firstPoll.TrySetResult(result);

        poller.Start();
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => secondPoll.TrySetResult(result);

        poller.UpdateInterval(TimeSpan.FromMilliseconds(50));
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task StopThenStart_ResultFromStoppedRun_DoesNotUpdateLatestOrRaiseUpdated()
    {
        var staleResult = UsageResult.Failure(UsageFailureKind.Unavailable, "stale");
        var freshResult = SuccessResult();
        var staleGate = new TaskCompletionSource<UsageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstCallStarted.TrySetResult();
                return staleGate.Task;
            }

            return Task.FromResult(freshResult);
        });
        await using var poller = new UsagePoller(provider, LongInterval());

        var raised = new List<UsageResult>();
        var freshRaised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        poller.Updated += (_, result) =>
        {
            lock (raised)
            {
                raised.Add(result);
            }

            if (ReferenceEquals(result, freshResult))
            {
                freshRaised.TrySetResult();
            }
        };

        poller.Start();
        await firstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        poller.Stop();
        poller.Start();

        staleGate.SetResult(staleResult);
        await freshRaised.Task.WaitAsync(TimeSpan.FromSeconds(5));

        lock (raised)
        {
            Assert.DoesNotContain(staleResult, raised);
        }
        Assert.Same(freshResult, poller.Latest);
    }

    [Fact]
    public async Task UpdateInterval_DuringRateLimitBackoff_DoesNotPollImmediately()
    {
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
        {
            Interlocked.Increment(ref callCount);
            return Task.FromResult(UsageResult.Failure(UsageFailureKind.RateLimited, "429"));
        });
        var options = new PollingOptions
        {
            Interval = TimeSpan.FromMinutes(1),
            MinimumInterval = TimeSpan.FromMinutes(1),
            InitialBackoff = TimeSpan.FromMinutes(30),
            MaximumBackoff = TimeSpan.FromMinutes(30),
        };
        await using var poller = new UsagePoller(provider, options);

        var firstPoll = new TaskCompletionSource<UsageResult>();
        poller.Updated += (_, result) => firstPoll.TrySetResult(result);

        poller.Start();
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        poller.UpdateInterval(TimeSpan.FromMilliseconds(50));
        await Task.Delay(TimeSpan.FromMilliseconds(400));

        Assert.Equal(1, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task StopThenStart_OldLoopPastGenerationCheck_DoesNotClobberNewLoopDelay()
    {
        using var releaseOldHandler = new ManualResetEventSlim();
        var oldHandlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eventCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        await using var poller = new UsagePoller(provider, LongInterval());

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        poller.Updated += (_, _) =>
        {
            switch (Interlocked.Increment(ref eventCount))
            {
                case 1:
                    oldHandlerEntered.TrySetResult();
                    releaseOldHandler.Wait(TimeSpan.FromSeconds(10));
                    break;
                case 2:
                    secondPoll.TrySetResult();
                    break;
                case 3:
                    thirdPoll.TrySetResult();
                    break;
            }
        };

        poller.Start();
        await oldHandlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        poller.Stop();
        poller.Start();
        releaseOldHandler.Set();

        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        poller.UpdateInterval(TimeSpan.FromMilliseconds(50));
        await thirdPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RefreshAsync_WhileLoopResultIsBeingPublished_DoesNotPublishOutOfOrder()
    {
        using var releaseLoopHandler = new ManualResetEventSlim();
        var loopHandlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopResult = UsageResult.Failure(UsageFailureKind.Unavailable, "loop");
        var refreshResult = SuccessResult();
        var callCount = 0;
        var provider = new FakeUsageProvider(Tool.Claude, ct =>
            Task.FromResult(Interlocked.Increment(ref callCount) == 1 ? loopResult : refreshResult));
        await using var poller = new UsagePoller(provider, LongInterval());

        var raised = new List<UsageResult>();
        poller.Updated += (_, result) =>
        {
            lock (raised)
            {
                raised.Add(result);
            }

            if (ReferenceEquals(result, loopResult))
            {
                loopHandlerEntered.TrySetResult();
                releaseLoopHandler.Wait(TimeSpan.FromSeconds(10));
            }
        };

        poller.Start();
        await loopHandlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var refreshTask = poller.RefreshAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(300));

        Assert.False(refreshTask.IsCompleted);
        Assert.Same(loopResult, poller.Latest);

        releaseLoopHandler.Set();
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(refreshResult, poller.Latest);
        lock (raised)
        {
            Assert.Equal([loopResult, refreshResult], raised);
        }
    }

    [Fact]
    public void Stop_IsIdempotent()
    {
        var provider = new FakeUsageProvider(Tool.Claude, ct => Task.FromResult(SuccessResult()));
        var poller = new UsagePoller(provider, LongInterval());

        var exception = Record.Exception(() =>
        {
            poller.Stop();
            poller.Start();
            poller.Stop();
            poller.Stop();
        });

        Assert.Null(exception);
    }
}
