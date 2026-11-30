using System.Globalization;
using System.Text;
using System.Text.Json;
using TokenMonitor.Core;

namespace TokenMonitor.Providers.Codex;

public static class CodexRolloutParser
{
    private const int MaxLineLength = 1024 * 1024;

    public static UsageResult ParseLatest(IEnumerable<string> lines)
    {
        JsonElement? latestRateLimits = null;
        var latestTimestamp = default(DateTimeOffset);

        foreach (var line in lines)
        {
            ConsiderLine(line, ref latestRateLimits, ref latestTimestamp);
        }

        return BuildResult(latestRateLimits, latestTimestamp);
    }

    public static async Task<UsageResult> ParseLatestAsync(TextReader reader, CancellationToken cancellationToken)
    {
        JsonElement? latestRateLimits = null;
        var latestTimestamp = default(DateTimeOffset);

        var lineReader = new BoundedLineReader(reader);
        while (await lineReader.ReadLineAsync(cancellationToken) is { } line)
        {
            ConsiderLine(line, ref latestRateLimits, ref latestTimestamp);
        }

        return BuildResult(latestRateLimits, latestTimestamp);
    }

    private sealed class BoundedLineReader
    {
        private readonly TextReader _reader;
        private readonly char[] _buffer = new char[8192];
        private int _position;
        private int _length;

        public BoundedLineReader(TextReader reader)
        {
            _reader = reader;
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var builder = new StringBuilder();
            var overflow = false;
            var any = false;
            while (true)
            {
                if (_position == _length)
                {
                    _length = await _reader.ReadAsync(_buffer.AsMemory(), cancellationToken);
                    _position = 0;
                    if (_length == 0)
                    {
                        return any ? (overflow ? string.Empty : builder.ToString()) : null;
                    }
                }

                any = true;
                var span = _buffer.AsSpan(_position, _length - _position);
                var newline = span.IndexOf('\n');
                var take = newline < 0 ? span.Length : newline;
                if (!overflow)
                {
                    if (builder.Length + take > MaxLineLength)
                    {
                        overflow = true;
                        builder.Clear();
                    }
                    else
                    {
                        builder.Append(span[..take]);
                    }
                }

                if (newline >= 0)
                {
                    _position += newline + 1;
                    return overflow ? string.Empty : builder.ToString();
                }

                _position = _length;
            }
        }
    }

    private static void ConsiderLine(string line, ref JsonElement? latestRateLimits, ref DateTimeOffset latestTimestamp)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String || typeElement.GetString() != "event_msg")
            {
                return;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!payload.TryGetProperty("type", out var payloadTypeElement) || payloadTypeElement.ValueKind != JsonValueKind.String || payloadTypeElement.GetString() != "token_count")
            {
                return;
            }

            if (!payload.TryGetProperty("rate_limits", out var rateLimits) || rateLimits.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (!root.TryGetProperty("timestamp", out var timestampElement) || timestampElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var timestampText = timestampElement.GetString();
            if (timestampText is null || !DateTimeOffset.TryParse(timestampText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp))
            {
                return;
            }

            if (BuildSnapshot(rateLimits, "primary", timestamp) is null && BuildSnapshot(rateLimits, "secondary", timestamp) is null)
            {
                return;
            }

            if (latestRateLimits is null || timestamp >= latestTimestamp)
            {
                latestTimestamp = timestamp;
                latestRateLimits = rateLimits.Clone();
            }
        }
    }

    private static UsageResult BuildResult(JsonElement? latestRateLimits, DateTimeOffset latestTimestamp)
    {
        if (latestRateLimits is null)
        {
            return UsageResult.Failure(UsageFailureKind.NoData, "No qualifying token_count line found");
        }

        var snapshotsByWindow = new Dictionary<UsageWindow, UsageSnapshot>();

        var primarySnapshot = BuildSnapshot(latestRateLimits.Value, "primary", latestTimestamp);
        if (primarySnapshot is not null)
        {
            snapshotsByWindow[primarySnapshot.Window] = primarySnapshot;
        }

        var secondarySnapshot = BuildSnapshot(latestRateLimits.Value, "secondary", latestTimestamp);
        if (secondarySnapshot is not null)
        {
            snapshotsByWindow[secondarySnapshot.Window] = secondarySnapshot;
        }

        if (snapshotsByWindow.Count == 0)
        {
            return UsageResult.Failure(UsageFailureKind.NoData, "No usable rate limit windows found");
        }

        return UsageResult.Success(snapshotsByWindow.Values.ToList());
    }

    private static UsageSnapshot? BuildSnapshot(JsonElement rateLimits, string propertyName, DateTimeOffset observedAt)
    {
        if (!rateLimits.TryGetProperty(propertyName, out var windowElement) || windowElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!windowElement.TryGetProperty("window_minutes", out var windowMinutesElement) || windowMinutesElement.ValueKind != JsonValueKind.Number || !windowMinutesElement.TryGetInt32(out var windowMinutes))
        {
            return null;
        }

        UsageWindow? window = windowMinutes switch
        {
            300 => UsageWindow.FiveHour,
            10080 => UsageWindow.Weekly,
            _ => null
        };

        if (window is null)
        {
            return null;
        }

        if (!windowElement.TryGetProperty("used_percent", out var usedPercentElement) || usedPercentElement.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var usedPercent = usedPercentElement.GetDouble();

        DateTimeOffset? resetsAt = null;
        if (windowElement.TryGetProperty("resets_at", out var resetsAtElement) && resetsAtElement.ValueKind == JsonValueKind.Number && resetsAtElement.TryGetInt64(out var resetsAtSeconds)
            && resetsAtSeconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && resetsAtSeconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            resetsAt = DateTimeOffset.FromUnixTimeSeconds(resetsAtSeconds);
        }

        return new UsageSnapshot(Tool.Codex, window.Value, usedPercent, resetsAt, observedAt, UsageOrigin.Log);
    }
}
