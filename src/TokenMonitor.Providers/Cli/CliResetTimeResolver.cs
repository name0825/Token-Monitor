using System.Globalization;

namespace TokenMonitor.Providers.Cli;

internal static class CliResetTimeResolver
{
    public static DateTimeOffset? ResolveNextOccurrence(DateTimeOffset observedAt, TimeZoneInfo zone, int hour, int minute, int? month, int? day)
    {
        try
        {
            var nowLocal = TimeZoneInfo.ConvertTime(observedAt, zone);

            DateTime candidate;
            bool yearly;
            if (month is int m && day is int d)
            {
                candidate = new DateTime(nowLocal.Year, m, d, hour, minute, 0);
                yearly = true;
            }
            else
            {
                candidate = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, hour, minute, 0);
                yearly = false;
            }

            var instant = EarliestInstantAfter(candidate, zone, observedAt);
            if (instant is null)
            {
                candidate = yearly ? candidate.AddYears(1) : candidate.AddDays(1);
                instant = EarliestInstantAfter(candidate, zone, DateTimeOffset.MinValue)
                    ?? throw new ArgumentOutOfRangeException(nameof(observedAt));
            }

            return instant;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static DateTimeOffset? EarliestInstantAfter(DateTime local, TimeZoneInfo zone, DateTimeOffset after)
    {
        var offsets = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local)
            : new[] { zone.GetUtcOffset(local) };

        DateTimeOffset? best = null;
        foreach (var offset in offsets)
        {
            var instant = new DateTimeOffset(local, offset);
            if (instant > after && (best is null || instant < best))
            {
                best = instant;
            }
        }

        return best;
    }

    public static int? ParseAbbreviatedMonth(string abbreviation)
    {
        for (var m = 1; m <= 12; m++)
        {
            if (CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m).Equals(abbreviation, StringComparison.OrdinalIgnoreCase))
            {
                return m;
            }
        }

        return null;
    }
}
