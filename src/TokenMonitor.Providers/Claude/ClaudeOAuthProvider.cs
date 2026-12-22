using System.Net;
using System.Net.Http.Headers;
using TokenMonitor.Core;

namespace TokenMonitor.Providers.Claude;

public sealed class ClaudeOAuthProvider : IUsageProvider
{
    private const string UsageEndpoint = "https://api.anthropic.com/api/oauth/usage";

    private readonly HttpClient _httpClient;
    private readonly string _credentialsPath;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset? _rateLimitedUntil;
    private TimeSpan _nextBackoff = MinimumRateLimitBackoff;

    private static readonly TimeSpan MinimumRateLimitBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaximumRateLimitBackoff = TimeSpan.FromMinutes(30);

    public ClaudeOAuthProvider(HttpClient httpClient, string credentialsPath, TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient;
        _credentialsPath = credentialsPath;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Tool Tool => Tool.Claude;

    public async Task<UsageResult> GetUsageAsync(CancellationToken cancellationToken)
    {
        if (_rateLimitedUntil is { } until && _timeProvider.GetUtcNow() < until)
        {
            return UsageResult.Failure(UsageFailureKind.RateLimited, "Usage endpoint is rate limited; waiting before retrying");
        }

        string json;
        try
        {
            using var stream = new FileStream(_credentialsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = await BoundedText.ReadToEndAsync(reader, BoundedText.MaxChars, cancellationToken);
            if (text is null)
            {
                return UsageResult.Failure(UsageFailureKind.InvalidData, "Credentials file is too large");
            }

            json = text;
        }
        catch (FileNotFoundException)
        {
            return UsageResult.Failure(UsageFailureKind.NotFound, "Credentials file not found");
        }
        catch (DirectoryNotFoundException)
        {
            return UsageResult.Failure(UsageFailureKind.NotFound, "Credentials file not found");
        }
        catch (IOException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, "Failed to read credentials file");
        }
        catch (UnauthorizedAccessException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, "Failed to read credentials file");
        }

        var credentials = ClaudeCredentialsParser.Parse(json);
        if (credentials is null)
        {
            return UsageResult.Failure(UsageFailureKind.InvalidData, "Failed to parse credentials file");
        }

        if (string.IsNullOrWhiteSpace(credentials.AccessToken))
        {
            return UsageResult.Failure(UsageFailureKind.NotFound, "Credentials file has no access token");
        }

        var now = _timeProvider.GetUtcNow();
        if (credentials.ExpiresAt <= now)
        {
            return UsageResult.Failure(UsageFailureKind.Unauthorized, "Credentials are expired");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        request.Headers.Add("anthropic-beta", "oauth-2025-04-20");

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_httpClient.Timeout != Timeout.InfiniteTimeSpan)
        {
            deadlineCts.CancelAfter(_httpClient.Timeout);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadlineCts.Token);
        }
        catch (HttpRequestException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, "Request to usage endpoint failed");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, "Request to usage endpoint timed out");
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return UsageResult.Failure(UsageFailureKind.Unauthorized, $"Usage endpoint returned {(int)response.StatusCode}");
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                RecordRateLimit(response, _timeProvider.GetUtcNow());
                return UsageResult.Failure(UsageFailureKind.RateLimited, "Usage endpoint rate limited the request");
            }

            if (!response.IsSuccessStatusCode)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, $"Usage endpoint returned {(int)response.StatusCode}");
            }

            if (response.Content.Headers.ContentLength > BoundedText.MaxChars)
            {
                return UsageResult.Failure(UsageFailureKind.InvalidData, "Usage endpoint response is too large");
            }

            string body;
            try
            {
                using var bodyStream = await response.Content.ReadAsStreamAsync(deadlineCts.Token);
                using var bodyReader = new StreamReader(bodyStream);
                var text = await BoundedText.ReadToEndAsync(bodyReader, BoundedText.MaxChars, deadlineCts.Token);
                if (text is null)
                {
                    return UsageResult.Failure(UsageFailureKind.InvalidData, "Usage endpoint response is too large");
                }

                body = text;
            }
            catch (HttpRequestException)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, "Failed to read usage endpoint response");
            }
            catch (IOException)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, "Failed to read usage endpoint response");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, "Reading usage endpoint response timed out");
            }

            _rateLimitedUntil = null;
            _nextBackoff = MinimumRateLimitBackoff;
            return ClaudeUsageParser.Parse(body, now);
        }
    }

    private void RecordRateLimit(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan? delay = retryAfter?.Delta ?? (retryAfter?.Date - now);
        if (delay is null || delay.Value <= TimeSpan.Zero)
        {
            delay = _nextBackoff;
            _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, MaximumRateLimitBackoff.Ticks));
        }

        if (delay.Value > MaximumRateLimitBackoff)
        {
            delay = MaximumRateLimitBackoff;
        }

        _rateLimitedUntil = now + delay.Value;
    }

    public static string ResolveDefaultCredentialsPath()
    {
        return ResolveDefaultCredentialsPath(
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            Environment.GetEnvironmentVariable("USERPROFILE") ?? string.Empty);
    }

    public static string ResolveDefaultCredentialsPath(string? claudeConfigDir, string userProfile)
    {
        if (!string.IsNullOrEmpty(claudeConfigDir))
        {
            return Path.Combine(claudeConfigDir, ".credentials.json");
        }

        return Path.Combine(userProfile, ".claude", ".credentials.json");
    }
}
