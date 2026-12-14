namespace ClipForge.Core.Library;

public enum DateFilter { AnyTime, Today, Yesterday, Last7Days, Last30Days, Custom }

/// <summary>Turns the Library's date choice into the UTC range <see cref="ClipQuery"/> takes.</summary>
/// <remarks>
/// Days are the user's local days, so each end is converted on its own. When clocks change, a day is 23 or 25
/// hours long, and adding 24 hours would lose or gain an hour of clips.
/// </remarks>
public static class DateRange
{
    /// <param name="from">First day of a custom range, or null for no start.</param>
    /// <param name="to">Last day of a custom range (included), or null for no end.</param>
    public static (DateTime? FromUtc, DateTime? ToUtc) Resolve(DateFilter filter, DateOnly today, TimeZoneInfo zone,
        DateOnly? from = null, DateOnly? to = null)
    {
        (DateOnly? First, DateOnly? Last) days = filter switch
        {
            DateFilter.Today => (today, null),
            DateFilter.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            // Today counts as one of the days.
            DateFilter.Last7Days => (today.AddDays(-6), null),
            DateFilter.Last30Days => (today.AddDays(-29), null),
            DateFilter.Custom when from > to => (to, from), // typed the wrong way around
            DateFilter.Custom => (from, to),
            _ => (null, null),
        };
        return (days.First is { } first ? StartOfDayUtc(first, zone) : null,
                days.Last is { } last && last < DateOnly.MaxValue ? StartOfDayUtc(last.AddDays(1), zone) : null);
    }

    private static DateTime StartOfDayUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Some countries change their clocks at midnight, so that day starts at 1:00.
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
