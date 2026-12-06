using hotjob.Services.Common;

namespace hotjob.Tests.EmployerTests;

/// <summary>
/// Interview time convention: database/API instants are UTC ticks; UI and
/// notification readings are Vietnam wall-clock time (fixed UTC+7). None of
/// these conversions may consult the server time zone.
/// </summary>
public sealed class VietnamTimeTests
{
    private static readonly DateTime Utc = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void ToVietnam_SameDayAddsSevenHoursAsWallClock()
    {
        var wall = VietnamTime.ToVietnam(Utc);

        Assert.Equal(new DateTime(2026, 12, 1, 17, 30, 0), wall);
        Assert.Equal(DateTimeKind.Unspecified, wall.Kind);
    }

    [Fact]
    public void ToVietnam_RollsOverMidnightAndYear()
    {
        Assert.Equal(new DateTime(2026, 12, 2, 1, 30, 0),
            VietnamTime.ToVietnam(new DateTime(2026, 12, 1, 18, 30, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateTime(2027, 1, 1, 3, 0, 0),
            VietnamTime.ToVietnam(new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void ToVietnam_TreatsStoredTicksAsUtcRegardlessOfKind()
    {
        // Rows materialized from the database carry UTC ticks with an
        // unspecified (or local) Kind; the instant must not shift with the host.
        var unspecified = DateTime.SpecifyKind(Utc, DateTimeKind.Unspecified);
        var localInstant = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.FromHours(7)).LocalDateTime;

        Assert.Equal(new DateTime(2026, 12, 1, 17, 30, 0), VietnamTime.ToVietnam(unspecified));
        Assert.Equal(new DateTime(2026, 12, 1, 17, 30, 0), VietnamTime.ToVietnam(localInstant));
    }

    [Fact]
    public void FromVietnam_SubtractsSevenHoursAndStampsUtc()
    {
        var utc = VietnamTime.FromVietnam(new DateTime(2026, 12, 2, 1, 0, 0));

        Assert.Equal(new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc.Kind);
    }

    [Fact]
    public void FromVietnam_RollsBackAcrossYearAndIgnoresInputKind()
    {
        var wallLocal = DateTime.SpecifyKind(new DateTime(2027, 1, 1, 3, 0, 0), DateTimeKind.Local);

        var utc = VietnamTime.FromVietnam(wallLocal);

        Assert.Equal(new DateTime(2026, 12, 31, 20, 0, 0, DateTimeKind.Utc), utc);
    }

    [Theory]
    [InlineData("2026-12-01T10:30:00Z")]
    [InlineData("2026-12-01T18:30:00Z")]
    [InlineData("2026-12-31T20:00:00Z")]
    [InlineData("2027-01-01T00:00:00Z")]
    public void RoundTrip_PreservesTheInstant(string isoUtc)
    {
        var utc = DateTimeOffset.Parse(isoUtc, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;

        Assert.Equal(utc.Ticks, VietnamTime.FromVietnam(VietnamTime.ToVietnam(utc)).Ticks);
    }

    [Fact]
    public void NormalizeToUtc_UtcAndUnspecifiedKeepTicks_LocalKeepsInstant()
    {
        var unspecified = DateTime.SpecifyKind(Utc, DateTimeKind.Unspecified);
        var local = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.FromHours(7)).LocalDateTime;

        var fromUtc = VietnamTime.NormalizeToUtc(Utc);
        var fromUnspecified = VietnamTime.NormalizeToUtc(unspecified);
        var fromLocal = VietnamTime.NormalizeToUtc(local);

        Assert.Equal(Utc.Ticks, fromUtc.Ticks);
        Assert.Equal(DateTimeKind.Utc, fromUtc.Kind);
        Assert.Equal(Utc.Ticks, fromUnspecified.Ticks);
        Assert.Equal(DateTimeKind.Utc, fromUnspecified.Kind);
        Assert.Equal(Utc.Ticks, fromLocal.Ticks);
        Assert.Equal(DateTimeKind.Utc, fromLocal.Kind);
    }
}
