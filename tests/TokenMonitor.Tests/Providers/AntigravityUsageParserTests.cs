using TokenMonitor.Core;
using TokenMonitor.Providers.Antigravity;

namespace TokenMonitor.Tests.Providers;

public class AntigravityUsageParserTests
{
    private static string ReadFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "antigravity", "usage-response.json"));

    [Fact]
    public void Parse_Fixture_ExtractsAllFourGroupWindowSnapshots()
    {
        var observedAt = DateTimeOffset.Parse("2026-12-13T12:47:45Z");

        var result = AntigravityUsageParser.Parse(ReadFixture(), observedAt);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Snapshots);
        Assert.Equal(4, result.Snapshots.Count);

        var geminiWeekly = Assert.Single(result.Snapshots, s => s.Group == AntigravityGroups.Gemini && s.Window == UsageWindow.Weekly);
        Assert.Equal(Tool.Antigravity, geminiWeekly.Tool);
        Assert.Equal(UsageOrigin.Cli, geminiWeekly.Origin);
        Assert.Equal(observedAt, geminiWeekly.ObservedAt);
        Assert.Equal((1.0 - 0.9365361332893372) * 100.0, geminiWeekly.UsedPercent, precision: 6);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T12:27:15Z"), geminiWeekly.ResetsAt);

        var geminiFiveHour = Assert.Single(result.Snapshots, s => s.Group == AntigravityGroups.Gemini && s.Window == UsageWindow.FiveHour);
        Assert.Equal((1.0 - 0.7531445622444153) * 100.0, geminiFiveHour.UsedPercent, precision: 6);
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T17:27:15Z"), geminiFiveHour.ResetsAt);

        var thirdPartyWeekly = Assert.Single(result.Snapshots, s => s.Group == AntigravityGroups.ThirdParty && s.Window == UsageWindow.Weekly);
        Assert.Equal(0.0, thirdPartyWeekly.UsedPercent);
        Assert.Null(thirdPartyWeekly.ResetsAt);

        var thirdPartyFiveHour = Assert.Single(result.Snapshots, s => s.Group == AntigravityGroups.ThirdParty && s.Window == UsageWindow.FiveHour);
        Assert.Equal(0.0, thirdPartyFiveHour.UsedPercent);
        Assert.Null(thirdPartyFiveHour.ResetsAt);
    }

    [Fact]
    public void Parse_ReturnsInvalidData_WhenJsonIsInvalid()
    {
        var result = AntigravityUsageParser.Parse("{not json", DateTimeOffset.UtcNow);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
    }

    [Fact]
    public void Parse_ReturnsInvalidData_WhenGroupsMissing()
    {
        var result = AntigravityUsageParser.Parse("{\"status\":\"SUCCESS\",\"command\":{\"data\":{}}}", DateTimeOffset.UtcNow);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
    }

    [Theory]
    [InlineData("Please login first to check usage", UsageFailureKind.Unauthorized)]
    [InlineData("API key authentication does not support usage", UsageFailureKind.Unauthorized)]
    [InlineData("Backend temporarily unavailable", UsageFailureKind.Unavailable)]
    public void Parse_NonSuccessStatus_MapsAuthAndGenericFailuresWithoutExposingRawText(string responseText, UsageFailureKind expectedKind)
    {
        var json = $$"""
            {"status":"ERROR","response":"{{responseText}}"}
            """;

        var result = AntigravityUsageParser.Parse(json, DateTimeOffset.UtcNow);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedKind, result.FailureKind);
        Assert.DoesNotContain(responseText, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SkipsUnknownGroupsAndWindows_AndKeepsLastDuplicate()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "data": {
                  "groups": [
                    {
                      "name": "Other Models",
                      "buckets": [
                        { "id": "other-5h", "window": "5h", "remaining_fraction": 0.5 }
                      ]
                    },
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "gemini-monthly", "window": "monthly", "remaining_fraction": 0.5 },
                        { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.8 },
                        { "id": "gemini-5h", "window": "5h", "remaining_fraction": 0.25 }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var result = AntigravityUsageParser.Parse(json, DateTimeOffset.UtcNow);

        Assert.True(result.IsSuccess);
        var snapshot = Assert.Single(result.Snapshots!);
        Assert.Equal(AntigravityGroups.Gemini, snapshot.Group);
        Assert.Equal(UsageWindow.FiveHour, snapshot.Window);
        Assert.Equal(75.0, snapshot.UsedPercent);
    }

    [Fact]
    public void Parse_ClampsOutOfRangeRemainingFraction_AndIgnoresInvalidResetTime()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "gemini-5h", "window": "5h", "remaining_fraction": -0.2, "reset_time": "not-a-date" },
                        { "id": "gemini-weekly", "window": "weekly", "remaining_fraction": 1.5 }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var result = AntigravityUsageParser.Parse(json, DateTimeOffset.UtcNow);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Snapshots!.Count);

        var fiveHour = Assert.Single(result.Snapshots!, s => s.Window == UsageWindow.FiveHour);
        Assert.Equal(100.0, fiveHour.UsedPercent);
        Assert.Null(fiveHour.ResetsAt);

        var weekly = Assert.Single(result.Snapshots!, s => s.Window == UsageWindow.Weekly);
        Assert.Equal(0.0, weekly.UsedPercent);
    }

    [Fact]
    public void Parse_FallsBackToGroupNameAndBucketIdSuffix_WhenIdPrefixOrWindowMissing()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "data": {
                  "groups": [
                    {
                      "name": "Claude and GPT models",
                      "buckets": [
                        { "id": "custom-5h", "remaining_fraction": 0.4 }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var result = AntigravityUsageParser.Parse(json, DateTimeOffset.UtcNow);

        Assert.True(result.IsSuccess);
        var snapshot = Assert.Single(result.Snapshots!);
        Assert.Equal(AntigravityGroups.ThirdParty, snapshot.Group);
        Assert.Equal(UsageWindow.FiveHour, snapshot.Window);
        Assert.Equal(60.0, snapshot.UsedPercent);
    }
}
