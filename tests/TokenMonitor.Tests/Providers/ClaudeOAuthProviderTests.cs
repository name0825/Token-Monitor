using System.Net;
using TokenMonitor.Core;
using TokenMonitor.Providers.Claude;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.Providers;

public class ClaudeOAuthProviderTests
{
    private const string Token = "sk-ant-oat01-super-secret-token";

    private static string ReadUsageFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude", "usage-response.json"));

    private static string WriteCredentialsFile(string directory, DateTimeOffset expiresAt, string accessToken = Token)
    {
        var path = Path.Combine(directory, "credentials.json");
        var json = $$"""
        {
          "claudeAiOauth": {
            "accessToken": "{{accessToken}}",
            "expiresAt": {{expiresAt.ToUnixTimeMilliseconds()}}
          }
        }
        """;
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsSuccess_AndSendsExpectedRequest()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        var handler = new FakeHttpMessageHandler((request, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReadUsageFixture())
            }));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Snapshots!.Count);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.anthropic.com/api/oauth/usage", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal(Token, request.Headers.Authorization!.Parameter);
        Assert.True(request.Headers.TryGetValues("anthropic-beta", out var betaValues));
        Assert.Equal("oauth-2025-04-20", Assert.Single(betaValues));
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsNotFound_WhenAccessTokenEmpty_WithoutRequest()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, DateTimeOffset.FromUnixTimeMilliseconds(0), accessToken: "");

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.NotFound, result.FailureKind);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, UsageFailureKind.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, UsageFailureKind.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, UsageFailureKind.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, UsageFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.Found, UsageFailureKind.Unavailable)]
    [InlineData(HttpStatusCode.MovedPermanently, UsageFailureKind.Unavailable)]
    public async Task GetUsageAsync_MapsHttpStatusCode_ToExpectedFailureKind(HttpStatusCode statusCode, UsageFailureKind expectedKind)
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedKind, result.FailureKind);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailable_WhenHandlerThrowsHttpRequestException()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        var handler = new FakeHttpMessageHandler((_, _) => throw new HttpRequestException("boom"));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailable_WhenRequestTimesOut_AndCallerTokenNotCancelled()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        var handler = new FakeHttpMessageHandler((_, _) => throw new TaskCanceledException("timed out"));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_PropagatesOperationCanceledException_WhenCallerTokenIsCancelled()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            cts.Cancel();
            throw new TaskCanceledException("cancelled", null, cts.Token);
        });
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetUsageAsync(cts.Token));
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailable_WhenResponseBodyReadThrowsIOException()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ThrowingHttpContent()
            }));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.DoesNotContain(Token, result.Message!);
    }

    private sealed class ThrowingHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("Simulated read failure");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            throw new IOException("Simulated read failure");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnauthorized_AndSendsNoRequest_WhenCredentialsExpired()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddMinutes(-1));

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unauthorized, result.FailureKind);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsNotFound_WhenCredentialsFileMissing()
    {
        using var tempDir = new TempDirectory();
        var missingPath = Path.Combine(tempDir.Path, "does-not-exist.json");

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, missingPath, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.NotFound, result.FailureKind);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsInvalidData_WhenCredentialsFileIsMalformed()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "credentials.json");
        File.WriteAllText(path, "{ not valid json");

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, path, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain(Token, result.Message!);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsInvalidData_WhenCredentialsFileIsOversized()
    {
        using var tempDir = new TempDirectory();
        var path = Path.Combine(tempDir.Path, "credentials.json");
        File.WriteAllText(path, new string(' ', 2 * 1024 * 1024));
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, path, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetUsageAsync_ReturnsInvalidData_WhenResponseBodyIsOversized(bool declareLength)
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            var bytes = new byte[2 * 1024 * 1024];
            Array.Fill(bytes, (byte)' ');
            HttpContent content = declareLength ? new ByteArrayContent(bytes) : new StreamContent(new UnknownLengthStream(bytes));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using var httpClient = new HttpClient(handler);

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailable_WhenResponseBodyStalls()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }));
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) };

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
    }

    [Fact]
    public async Task GetUsageAsync_PropagatesCancellation_WhenCallerCancelsDuringBodyRead()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) }));
        using var httpClient = new HttpClient(handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetUsageAsync(cts.Token));
    }

    [Fact]
    public async Task GetUsageAsync_UsesSingleDeadline_ForHeadersAndBody()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(1));
        var handler = new FakeHttpMessageHandler(async (_, token) =>
        {
            await Task.Delay(400, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) };
        });
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(600) };

        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, new FakeTimeProvider(now));
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await provider.GetUsageAsync(CancellationToken.None);
        stopwatch.Stop();

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.True(stopwatch.ElapsedMilliseconds < 900, $"elapsed {stopwatch.ElapsedMilliseconds}ms");
    }

    private static HttpResponseMessage RateLimitedResponse(TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        if (retryAfter is not null)
        {
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
        }

        return response;
    }

    [Fact]
    public async Task GetUsageAsync_SkipsRequest_WhileRateLimitGateIsActive_ThenRetriesAfterBackoff()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(10));
        var time = new FakeTimeProvider(now);
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(RateLimitedResponse()));
        using var httpClient = new HttpClient(handler);
        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, time);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(UsageFailureKind.RateLimited, first.FailureKind);
        Assert.Single(handler.Requests);

        time.Now = now.AddSeconds(59);
        var gated = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(UsageFailureKind.RateLimited, gated.FailureKind);
        Assert.Single(handler.Requests);

        time.Now = now.AddSeconds(60);
        var second = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(UsageFailureKind.RateLimited, second.FailureKind);
        Assert.Equal(2, handler.Requests.Count);

        time.Now = now.AddSeconds(60 + 119);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);

        time.Now = now.AddSeconds(60 + 120);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task GetUsageAsync_HonorsRetryAfterHeader_AndCapsAtThirtyMinutes()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(10));
        var time = new FakeTimeProvider(now);
        var retryAfter = TimeSpan.FromMinutes(5);
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(RateLimitedResponse(retryAfter)));
        using var httpClient = new HttpClient(handler);
        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, time);

        await provider.GetUsageAsync(CancellationToken.None);
        time.Now = now.AddMinutes(4);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Single(handler.Requests);

        time.Now = now.AddMinutes(5);
        retryAfter = TimeSpan.FromHours(5);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);

        time.Now = now.AddMinutes(5 + 29);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);

        time.Now = now.AddMinutes(5 + 30);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData(5, 5)]
    public async Task GetUsageAsync_StartsRateLimitCooldownWhenResponseArrives(int? retryAfterSeconds, int expectedCooldownSeconds)
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(10));
        var time = new FakeTimeProvider(now);
        var responseDelay = TimeSpan.FromSeconds(10);
        TimeSpan? retryAfter = retryAfterSeconds is int seconds ? TimeSpan.FromSeconds(seconds) : null;
        var handler = new FakeHttpMessageHandler((_, _) =>
        {
            time.Now += responseDelay;
            return Task.FromResult(RateLimitedResponse(retryAfter));
        });
        using var httpClient = new HttpClient(handler);
        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, time);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(UsageFailureKind.RateLimited, first.FailureKind);

        var retryAt = (now + responseDelay).AddSeconds(expectedCooldownSeconds);
        time.Now = retryAt.AddSeconds(-1);
        var gated = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(UsageFailureKind.RateLimited, gated.FailureKind);
        Assert.Single(handler.Requests);

        time.Now = retryAt;
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task GetUsageAsync_ResetsRateLimitBackoff_AfterSuccess()
    {
        using var tempDir = new TempDirectory();
        var now = DateTimeOffset.Parse("2026-09-16T00:00:00+00:00");
        var credentialsPath = WriteCredentialsFile(tempDir.Path, now.AddHours(10));
        var time = new FakeTimeProvider(now);
        var limited = true;
        var handler = new FakeHttpMessageHandler((_, _) => Task.FromResult(limited
            ? RateLimitedResponse()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReadUsageFixture()) }));
        using var httpClient = new HttpClient(handler);
        var provider = new ClaudeOAuthProvider(httpClient, credentialsPath, time);

        await provider.GetUsageAsync(CancellationToken.None);
        time.Now = now.AddMinutes(1);
        await provider.GetUsageAsync(CancellationToken.None);
        time.Now = now.AddMinutes(3);
        limited = false;
        var success = await provider.GetUsageAsync(CancellationToken.None);
        Assert.True(success.IsSuccess);
        Assert.Equal(3, handler.Requests.Count);

        limited = true;
        await provider.GetUsageAsync(CancellationToken.None);
        time.Now = now.AddMinutes(3).AddSeconds(60);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(5, handler.Requests.Count);
    }

    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnknownLengthStream : MemoryStream
    {
        public UnknownLengthStream(byte[] buffer) : base(buffer)
        {
        }

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();
    }

    [Fact]
    public void ResolveDefaultCredentialsPath_UsesClaudeConfigDir_WhenSet()
    {
        var path = ClaudeOAuthProvider.ResolveDefaultCredentialsPath(@"C:\custom\config", @"C:\Users\someone");

        Assert.Equal(Path.Combine(@"C:\custom\config", ".credentials.json"), path);
    }

    [Fact]
    public void ResolveDefaultCredentialsPath_FallsBackToUserProfile_WhenClaudeConfigDirNotSet()
    {
        var path = ClaudeOAuthProvider.ResolveDefaultCredentialsPath(null, @"C:\Users\someone");

        Assert.Equal(Path.Combine(@"C:\Users\someone", ".claude", ".credentials.json"), path);
    }
}
