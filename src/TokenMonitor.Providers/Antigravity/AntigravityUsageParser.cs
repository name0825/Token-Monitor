using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenMonitor.Core;

namespace TokenMonitor.Providers.Antigravity;

public static class AntigravityUsageParser
{
    private static readonly Regex RateLimitPattern = new(
        @"rate[-_ ]?limit|too many requests|\b429\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] AuthKeywords =
    [
        "login",
        "sign in",
        "unauthorized",
        "unauthenticated",
        "api key",
        "not logged in",
    ];

    public static UsageResult Parse(string json, DateTimeOffset observedAt)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return UsageResult.Failure(UsageFailureKind.InvalidData, ex.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return UsageResult.Failure(UsageFailureKind.InvalidData, "Root element is not an object");
            }

            if (root.TryGetProperty("status", out var statusElement)
                && statusElement.ValueKind == JsonValueKind.String)
            {
                var status = statusElement.GetString();
                if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                {
                    var responseText = TryGetString(root, "response");
                    var errorText = TryGetString(root, "error");
                    if (ContainsAuthKeyword(responseText) || ContainsAuthKeyword(errorText))
                    {
                        return UsageResult.Failure(UsageFailureKind.Unauthorized, "Antigravity 로그인이 필요합니다");
                    }

                    if (ContainsRateLimitKeyword(responseText) || ContainsRateLimitKeyword(errorText))
                    {
                        return UsageResult.Failure(UsageFailureKind.RateLimited, "요청 제한");
                    }

                    return UsageResult.Failure(UsageFailureKind.Unavailable, "Antigravity 사용량 조회 실패");
                }
            }

            if (!root.TryGetProperty("command", out var commandElement)
                || commandElement.ValueKind != JsonValueKind.Object
                || !commandElement.TryGetProperty("data", out var dataElement)
                || dataElement.ValueKind != JsonValueKind.Object
                || !dataElement.TryGetProperty("groups", out var groupsElement)
                || groupsElement.ValueKind != JsonValueKind.Array)
            {
                return UsageResult.Failure(UsageFailureKind.InvalidData, "No usable usage data found");
            }

            var snapshotsByKey = new Dictionary<(string Group, UsageWindow Window), UsageSnapshot>();

            foreach (var groupElement in groupsElement.EnumerateArray())
            {
                if (groupElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var groupName = TryGetString(groupElement, "name");
                if (!groupElement.TryGetProperty("buckets", out var bucketsElement)
                    || bucketsElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var bucket in bucketsElement.EnumerateArray())
                {
                    if (bucket.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var bucketId = TryGetString(bucket, "id");
                    var groupKey = ResolveGroupKey(bucketId, groupName);
                    if (groupKey is null)
                    {
                        continue;
                    }

                    var windowText = TryGetString(bucket, "window");
                    var window = ResolveWindow(windowText, bucketId);
                    if (window is null)
                    {
                        continue;
                    }

                    if (!bucket.TryGetProperty("remaining_fraction", out var remainingElement)
                        || remainingElement.ValueKind != JsonValueKind.Number
                        || !remainingElement.TryGetDouble(out var remaining)
                        || !double.IsFinite(remaining))
                    {
                        continue;
                    }

                    var usedPercent = Math.Clamp((1.0 - remaining) * 100.0, 0.0, 100.0);
                    var resetsAt = ParseNullableDateTimeOffset(bucket, "reset_time");

                    snapshotsByKey[(groupKey, window.Value)] = new UsageSnapshot(
                        Tool.Antigravity,
                        window.Value,
                        usedPercent,
                        resetsAt,
                        observedAt,
                        UsageOrigin.Cli,
                        groupKey);
                }
            }

            if (snapshotsByKey.Count > 0)
            {
                return UsageResult.Success(snapshotsByKey.Values.ToList());
            }

            return UsageResult.Failure(UsageFailureKind.InvalidData, "No usable usage data found");
        }
    }

    internal static bool ContainsRateLimitKeyword(string? text) =>
        !string.IsNullOrEmpty(text) && RateLimitPattern.IsMatch(text);

    internal static bool ContainsAuthKeyword(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var keyword in AuthKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ResolveGroupKey(string? bucketId, string? groupName)
    {
        if (!string.IsNullOrEmpty(bucketId))
        {
            if (bucketId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityGroups.Gemini;
            }

            if (bucketId.StartsWith("3p-", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityGroups.ThirdParty;
            }
        }

        if (!string.IsNullOrEmpty(groupName))
        {
            if (groupName.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityGroups.Gemini;
            }

            if (groupName.Contains("claude", StringComparison.OrdinalIgnoreCase)
                || groupName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                || groupName.Contains("3p", StringComparison.OrdinalIgnoreCase))
            {
                return AntigravityGroups.ThirdParty;
            }
        }

        return null;
    }

    private static UsageWindow? ResolveWindow(string? windowText, string? bucketId)
    {
        if (!string.IsNullOrEmpty(windowText))
        {
            if (string.Equals(windowText, "5h", StringComparison.OrdinalIgnoreCase))
            {
                return UsageWindow.FiveHour;
            }

            if (string.Equals(windowText, "weekly", StringComparison.OrdinalIgnoreCase))
            {
                return UsageWindow.Weekly;
            }
        }

        if (!string.IsNullOrEmpty(bucketId))
        {
            if (bucketId.EndsWith("-5h", StringComparison.OrdinalIgnoreCase))
            {
                return UsageWindow.FiveHour;
            }

            if (bucketId.EndsWith("-weekly", StringComparison.OrdinalIgnoreCase))
            {
                return UsageWindow.Weekly;
            }
        }

        return null;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String)
        {
            return property.GetString();
        }

        return null;
    }

    private static DateTimeOffset? ParseNullableDateTimeOffset(JsonElement element, string propertyName)
    {
        var text = TryGetString(element, propertyName);
        if (text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
        {
            return value;
        }

        return null;
    }
}
