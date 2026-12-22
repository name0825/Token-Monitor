using TokenMonitor.Providers.Cli;

namespace TokenMonitor.Tests.Cli;

public class CliResetTimeResolverTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void ExplicitMonthDay_EqualToTodayButTimeAlreadyPassed_RollsToNextYear()
    {
        var observedAt = new DateTimeOffset(2026, 3, 15, 18, 0, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 9, minute: 0, month: 3, day: 15);

        Assert.Equal(new DateTimeOffset(2027, 3, 15, 9, 0, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void ExplicitMonthDay_Today_TimeInFuture_ReturnsToday()
    {
        var observedAt = new DateTimeOffset(2026, 3, 15, 6, 0, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 9, minute: 0, month: 3, day: 15);

        Assert.Equal(new DateTimeOffset(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void TimeOnly_JustPassedWithinTolerance_ReturnsPastInstant()
    {
        var observedAt = new DateTimeOffset(2026, 3, 15, 9, 2, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 9, minute: 0, month: null, day: null);

        Assert.Equal(new DateTimeOffset(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void ExplicitMonthDay_JustPassedWithinTolerance_ReturnsPastInstant()
    {
        var observedAt = new DateTimeOffset(2026, 3, 15, 9, 5, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 9, minute: 0, month: 3, day: 15);

        Assert.Equal(new DateTimeOffset(2026, 3, 15, 9, 0, 0, TimeSpan.Zero), result);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(12, 31)]
    public void ResetBeforeMidnight_WithinTolerance_ReturnsPreviousDate(int? month, int? day)
    {
        var observedAt = new DateTimeOffset(2026, 1, 1, 0, 4, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 23, minute: 59, month: month, day: day);

        Assert.Equal(new DateTimeOffset(2025, 12, 31, 23, 59, 0, TimeSpan.Zero), result);
    }

    [Theory]
    [InlineData(null, null, 1, 1)]
    [InlineData(12, 31, 12, 31)]
    public void ResetBeforeMidnight_BeyondTolerance_ReturnsFutureDate(int? month, int? day, int expectedMonth, int expectedDay)
    {
        var observedAt = new DateTimeOffset(2026, 1, 1, 0, 5, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 23, minute: 59, month: month, day: day);

        Assert.Equal(new DateTimeOffset(2026, expectedMonth, expectedDay, 23, 59, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void TimeOnly_PassedBeyondTolerance_RollsToNextDay()
    {
        var observedAt = new DateTimeOffset(2026, 3, 15, 9, 6, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, Utc, hour: 9, minute: 0, month: null, day: null);

        Assert.Equal(new DateTimeOffset(2026, 3, 16, 9, 0, 0, TimeSpan.Zero), result);
    }

    private static readonly TimeZoneInfo DstZone = CreateDstZone();

    private static TimeZoneInfo CreateDstZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("TestDst", TimeSpan.FromHours(-5), "TestDst", "TestDst", "TestDstDaylight", new[] { rule });
    }

    [Fact]
    public void AmbiguousLocalTime_SecondOccurrenceStillInFuture_ReturnsSecondOccurrence()
    {
        var observedAt = new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, DstZone, hour: 1, minute: 30, month: null, day: null);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void AmbiguousLocalTime_FirstOccurrenceStillInFuture_ReturnsFirstOccurrence()
    {
        var observedAt = new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, DstZone, hour: 1, minute: 30, month: 11, day: 1);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void InvalidLocalTime_InSpringForwardGap_ResolvesToSameDay()
    {
        var observedAt = new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero);

        var result = CliResetTimeResolver.ResolveNextOccurrence(observedAt, DstZone, hour: 2, minute: 30, month: null, day: null);

        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero), result);
    }
}
