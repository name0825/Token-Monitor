using System.Reflection;
using TokenMonitor.Providers.Codex;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.Providers;

public class CodexSessionWatcherTests
{
    [Fact]
    public async Task Changed_FiresWithinMaxWait_WhenEventsKeepArriving()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(600));
        var tcs = new TaskCompletionSource();
        watcher.Changed += (_, _) => tcs.TrySetResult();
        watcher.Start();

        var path = Path.Combine(tempDir.Path, "rollout-busy.jsonl");
        var writing = true;
        var writer = Task.Run(async () =>
        {
            while (Volatile.Read(ref writing))
            {
                File.AppendAllText(path, "{}\n");
                await Task.Delay(50);
            }
        });

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(4)));
        Volatile.Write(ref writing, false);
        await writer;

        Assert.Same(tcs.Task, completed);
    }

    [Fact]
    public void Event_ArrivingAfterBurstIsDue_StartsNewDebouncedBurst()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(500));
        var raises = 0;
        watcher.Changed += (_, _) => Interlocked.Increment(ref raises);
        watcher.Start();
        var original = watcher.CurrentWatcher!;
        var gate = typeof(CodexSessionWatcher).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(watcher)!;

        Monitor.Enter(gate);
        try
        {
            watcher.OnError(original, new ErrorEventArgs(new InternalBufferOverflowException()));
            Thread.Sleep(600);
            watcher.OnError(original, new ErrorEventArgs(new InternalBufferOverflowException()));
        }
        finally
        {
            Monitor.Exit(gate);
        }

        Thread.Sleep(100);
        Assert.Equal(1, Volatile.Read(ref raises));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref raises) < 2 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(20);
        }

        Assert.Equal(2, Volatile.Read(ref raises));
    }

    [Fact]
    public async Task Start_ActivatesAndRaisesChanged_WhenDirectoryIsCreatedLater()
    {
        using var tempDir = new TempDirectory();
        var sessionsDirectory = Path.Combine(tempDir.Path, "missing");
        using var watcher = new CodexSessionWatcher(sessionsDirectory, TimeSpan.FromMilliseconds(50));
        var tcs = new TaskCompletionSource();
        watcher.Changed += (_, _) => tcs.TrySetResult();

        watcher.Start();
        Assert.False(watcher.IsActive);

        Directory.CreateDirectory(sessionsDirectory);
        File.WriteAllText(Path.Combine(sessionsDirectory, "rollout-created-before-watch.jsonl"), "{}");

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(tcs.Task, completed);
        Assert.True(watcher.IsActive);
    }

    [Fact]
    public async Task Start_RaisesChanged_WhenMatchingFileIsWritten()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(50));
        var tcs = new TaskCompletionSource();
        watcher.Changed += (_, _) => tcs.TrySetResult();

        watcher.Start();
        Assert.True(watcher.IsActive);

        File.WriteAllText(Path.Combine(tempDir.Path, "rollout-test.jsonl"), "{}");

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(tcs.Task, completed);
    }

    [Fact]
    public async Task Error_RecreatesWatcher_AndRaisesChangedForNewFiles()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(50));
        watcher.Start();

        var original = watcher.CurrentWatcher!;
        var restarted = new TaskCompletionSource();
        watcher.Changed += (_, _) =>
        {
            if (watcher.IsActive && !ReferenceEquals(original, watcher.CurrentWatcher))
            {
                restarted.TrySetResult();
            }
        };

        watcher.OnError(original, new ErrorEventArgs(new IOException("Watcher invalidated")));
        Assert.False(watcher.IsActive);

        var completed = await Task.WhenAny(restarted.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(restarted.Task, completed);

        var fileChanged = new TaskCompletionSource();
        watcher.Changed += (_, _) => fileChanged.TrySetResult();
        File.WriteAllText(Path.Combine(tempDir.Path, "rollout-after-restart.jsonl"), "{}");

        completed = await Task.WhenAny(fileChanged.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(fileChanged.Task, completed);
    }

    [Fact]
    public void Error_BufferOverflow_KeepsWatcher()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(50));
        watcher.Start();

        var original = watcher.CurrentWatcher!;

        watcher.OnError(original, new ErrorEventArgs(new InternalBufferOverflowException()));

        Assert.True(watcher.IsActive);
        Assert.Same(original, watcher.CurrentWatcher);
    }

    [Fact]
    public async Task Start_DoesNotRaiseChanged_ForNonMatchingFile()
    {
        using var tempDir = new TempDirectory();
        using var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(50));
        var raised = false;
        watcher.Changed += (_, _) => raised = true;

        watcher.Start();

        File.WriteAllText(Path.Combine(tempDir.Path, "not-a-rollout.txt"), "{}");
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        Assert.False(raised);
    }

    [Fact]
    public async Task Dispose_StopsRaisingChanged()
    {
        using var tempDir = new TempDirectory();
        var watcher = new CodexSessionWatcher(tempDir.Path, TimeSpan.FromMilliseconds(50));
        var raised = false;
        watcher.Changed += (_, _) => raised = true;

        watcher.Start();
        watcher.Dispose();

        File.WriteAllText(Path.Combine(tempDir.Path, "rollout-after-dispose.jsonl"), "{}");
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        Assert.False(raised);
    }
}
