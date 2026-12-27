namespace SafeLearnKids.Web;

/// <summary>The families' clock. Days, study windows, streaks, late flags and the times shown on pages follow one time
/// zone (App:TimeZone, default Asia/Ho_Chi_Minh), whatever zone the server runs in; the database keeps UTC (BUG-041).</summary>
public static class FamilyClock
{
    public const string DefaultZone = "Asia/Ho_Chi_Minh";

    public static TimeZoneInfo Zone { get; private set; } = Find(DefaultZone);

    public static void Use(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id)) Zone = Find(id.Trim());
    }

    private static TimeZoneInfo Find(string id)
    {
        try
        {
            // IANA ids work on Windows too (ICU); the Windows id is the fallback for older systems.
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (id == DefaultZone && TryFind("SE Asia Standard Time") is { } windows) return windows;
            return TimeZoneInfo.Local;
        }
    }

    private static TimeZoneInfo? TryFind(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    public static DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone);

    public static DateOnly Today => DateOnly.FromDateTime(Now);

    /// <summary>A stored time (UTC; EF reads it back without a kind) as the families' wall-clock time.</summary>
    public static DateTime ToFamilyTime(this DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => TimeZoneInfo.ConvertTime(value, Zone),
        _ => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(value, DateTimeKind.Utc), Zone)
    };

    public static DateTime ToFamilyTime(this DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone).DateTime;

    /// <summary>The UTC instant a family day starts.</summary>
    public static DateTime StartUtc(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified), Zone);
}
