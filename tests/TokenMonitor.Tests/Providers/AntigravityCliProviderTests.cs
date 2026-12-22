using System.ComponentModel;
using TokenMonitor.Core;
using TokenMonitor.Providers.Antigravity;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.Providers;

public class AntigravityCliProviderTests
{
    private static string ReadFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", "usage-response.json"));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetUsageAsync_ReturnsSnapshots_WhenSuccessfulJsonContainsRateLimitText(int exitCode)
    {
        var now = DateTimeOffset.Parse("2026-12-13T12:50:00Z");
        var time = new FakeTimeProvider(now);
        var json = ReadFixture().Insert(1, """ "error": "HTTP 429", """);
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(exitCode, json, string.Empty)),
            time);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(4, result.Snapshots!.Count);
        Assert.All(result.Snapshots!, s => Assert.Equal(now, s.ObservedAt));
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsNotFound_WhenExecutableMissing()
    {
        var provider = new AntigravityCliProvider(
            _ => throw new FileNotFoundException("agy not found"),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.NotFound, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsNotFound_WhenWin32FileNotFoundThrown()
    {
        var provider = new AntigravityCliProvider(
            _ => throw new Win32Exception(2),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.NotFound, result.FailureKind);
    }

    [Theory]
    [InlineData("", "Please sign in with your Google account", UsageFailureKind.Unauthorized)]
    [InlineData("", "HTTP 429 Too Many Requests", UsageFailureKind.RateLimited)]
    [InlineData("", "unknown failure", UsageFailureKind.Unavailable)]
    public async Task GetUsageAsync_NonZeroExitCode_MapsErrorCategories(string stdout, string stderr, UsageFailureKind expectedKind)
    {
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(1, stdout, stderr)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedKind, result.FailureKind);
    }

    [Theory]
    [InlineData("", "pid 4291 exited", UsageFailureKind.Unavailable)]
    [InlineData("", "wrote 14290 bytes", UsageFailureKind.Unavailable)]
    [InlineData("", "HTTP 429", UsageFailureKind.RateLimited)]
    [InlineData("", "rate-limit exceeded", UsageFailureKind.RateLimited)]
    [InlineData("", "ratelimit exceeded", UsageFailureKind.RateLimited)]
    [InlineData("", "rate_limit exceeded", UsageFailureKind.RateLimited)]
    [InlineData("rate-limit exceeded", "", UsageFailureKind.RateLimited)]
    [InlineData("error 429: slow down", "", UsageFailureKind.RateLimited)]
    [InlineData("please login", "", UsageFailureKind.Unauthorized)]
    [InlineData("{\"status\":\"ERROR\",\"response\":\"failed\",\"description\":\"use login to continue\"}", "", UsageFailureKind.Unavailable)]
    [InlineData("{\"description\":\"rate limit docs\"}", "", UsageFailureKind.Unavailable)]
    public async Task GetUsageAsync_NonZeroExitCode_ClassifiesKeywordsConservatively(string stdout, string stderr, UsageFailureKind expectedKind)
    {
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(1, stdout, stderr)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedKind, result.FailureKind);
    }

    [Theory]
    [InlineData("""{"status":"ERROR"}""")]
    [InlineData("""{"status":"ERROR","response":"HTTP 429"}""")]
    public async Task GetUsageAsync_NonZeroExitCode_StderrAuthKeywordStillWins_WhenStdoutIsJson(string stdout)
    {
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(1, stdout, "please login")),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(UsageFailureKind.Unauthorized, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_NonZeroExitCode_ParsesJsonUnauthorizedFromStdout()
    {
        const string json = "{\"status\":\"ERROR\",\"response\":\"User is not logged in\"}";
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(1, json, string.Empty)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unauthorized, result.FailureKind);
    }

    [Theory]
    [InlineData(0, "response", "HTTP 429")]
    [InlineData(0, "error", "rate-limit exceeded")]
    [InlineData(1, "response", "HTTP 429")]
    [InlineData(1, "error", "too many requests")]
    public async Task GetUsageAsync_ReturnsRateLimited_WhenJsonErrorReportsRateLimit(int exitCode, string field, string message)
    {
        var json = $$"""{"status":"ERROR","{{field}}":"{{message}}"}""";
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(exitCode, json, string.Empty)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.RateLimited, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsInvalidData_WhenOutputTruncated()
    {
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(0, string.Empty, string.Empty, OutputTruncated: true)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetUsageAsync_UnpairedSurrogateInStdout_ReturnsFailureWithoutThrowing(int exitCode)
    {
        var provider = new AntigravityCliProvider(
            _ => Task.FromResult(new AntigravityCommandResult(exitCode, "{\"status\":\"\uD800\"}", string.Empty)),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task ReadBoundedOutputAsync_StderrOverCap_ReturnsNullWhileStdoutNeverCompletes()
    {
        var task = AntigravityCliProvider.ReadBoundedOutputAsync(new NeverCompletingReader(), OverCapReader(), CancellationToken.None);

        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2)));

        Assert.Same(task, completed);
        Assert.Null(await task);
    }

    [Fact]
    public async Task ReadBoundedOutputAsync_StdoutOverCap_ReturnsNull()
    {
        var output = await AntigravityCliProvider.ReadBoundedOutputAsync(OverCapReader(), new StringReader("err"), CancellationToken.None);

        Assert.Null(output);
    }

    [Fact]
    public async Task ReadBoundedOutputAsync_SmallOutputs_ReturnsTexts()
    {
        var output = await AntigravityCliProvider.ReadBoundedOutputAsync(new StringReader("out"), new StringReader("err"), CancellationToken.None);

        Assert.NotNull(output);
        Assert.Equal("out", output.Value.Stdout);
        Assert.Equal("err", output.Value.Stderr);
    }

    private static StringReader OverCapReader() => new(new string('a', 1024 * 1024 + 1));

    private sealed class NeverCompletingReader : TextReader
    {
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task GetUsageAsync_RethrowsCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var provider = new AntigravityCliProvider(
            ct => Task.FromCanceled<AntigravityCommandResult>(ct),
            new FakeTimeProvider(DateTimeOffset.UtcNow));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetUsageAsync(cts.Token));
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailable_WhenRunnerTimesOut()
    {
        var provider = new AntigravityCliProvider(
            async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new AntigravityCommandResult(0, string.Empty, string.Empty);
            },
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            TimeSpan.FromMilliseconds(30));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_TimeoutMessage_UsesInjectedTimeout()
    {
        var provider = new AntigravityCliProvider(
            async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new AntigravityCommandResult(0, string.Empty, string.Empty);
            },
            new FakeTimeProvider(DateTimeOffset.UtcNow),
            TimeSpan.FromMilliseconds(30));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Contains("1초", result.Message);
        Assert.DoesNotContain("20초", result.Message);
    }
}
