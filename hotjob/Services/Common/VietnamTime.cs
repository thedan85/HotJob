namespace hotjob.Services.Common;

/// <summary>
/// Interview time convention: instants are stored in the database as UTC ticks,
/// while every interview UI display/input and generated notification uses
/// Vietnam wall-clock time (fixed UTC+7; Vietnam observes no DST). Conversions
/// never consult the server time zone, so results are identical on any host.
/// </summary>
public static class VietnamTime
{
    /// <summary>Fixed Vietnam offset from UTC.</summary>
    public static readonly TimeSpan Offset = TimeSpan.FromHours(7);

    /// <summary>
    /// Normalizes an API/service instant to stored UTC ticks without assuming
    /// the server zone: Utc is kept, Local is converted by instant, and
    /// Unspecified ticks are read as UTC (the documented DTO convention).
    /// </summary>
    public static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    /// <summary>Stored UTC instant → Vietnam wall-clock reading (Kind=Unspecified, for pickers/display).</summary>
    public static DateTime ToVietnam(DateTime utc) =>
        DateTime.SpecifyKind(NormalizeToUtc(utc).Add(Offset), DateTimeKind.Unspecified);

    /// <summary>Vietnam wall-clock reading (picker input, any Kind) → stored UTC instant (Kind=Utc).</summary>
    public static DateTime FromVietnam(DateTime vietnamWallTime) =>
        DateTime.SpecifyKind(
            DateTime.SpecifyKind(vietnamWallTime, DateTimeKind.Unspecified).Subtract(Offset),
            DateTimeKind.Utc);
}
