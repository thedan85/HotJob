namespace hotjob.Services.Employer;

/// <summary>
/// Interview wall times are entered in Vietnam time, this portal's operating
/// timezone; storage and candidate notifications stay in UTC.
/// </summary>
public static class InterviewTime
{
    public static readonly TimeZoneInfo VietnamTimeZone =
        TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");

    /// <summary>Interprets an unspecified wall time as Vietnam time. UTC values pass
    /// through; Local values keep their existing local-time meaning.</summary>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(value, DateTimeKind.Unspecified), VietnamTimeZone)
    };

    /// <summary>Converts a stored UTC instant to Vietnam wall time for editing/display.</summary>
    public static DateTime FromUtc(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), VietnamTimeZone);
}