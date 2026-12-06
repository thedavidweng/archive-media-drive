using ArchiveMediaDrive.Core;
using Xunit;

namespace ArchiveMediaDrive.Core.Tests;

public sealed class NightlyWarmupScheduleTests
{
    private static readonly TimeZoneInfo Zone = FindZone();

    private static TimeZoneInfo FindZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private static DateTimeOffset Local(int y, int m, int d, int h, int min)
    {
        var local = new DateTime(y, m, d, h, min, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Zone.GetUtcOffset(local)).ToUniversalTime();
    }

    [Fact]
    public void Before_the_hour_runs_the_same_morning()
    {
        var next = NightlyWarmupSchedule.NextRun(Local(2026, 12, 6, 1, 30), Zone);

        Assert.Equal(Local(2026, 12, 6, 4, 0), next);
    }

    [Fact]
    public void After_the_hour_runs_the_next_morning()
    {
        var next = NightlyWarmupSchedule.NextRun(Local(2026, 12, 5, 20, 0), Zone);

        Assert.Equal(Local(2026, 12, 6, 4, 0), next);
    }

    [Fact]
    public void Exactly_at_the_hour_waits_for_tomorrow()
    {
        var next = NightlyWarmupSchedule.NextRun(Local(2026, 12, 5, 4, 0), Zone);

        Assert.Equal(Local(2026, 12, 6, 4, 0), next);
    }

    [Fact]
    public void A_custom_hour_is_used()
    {
        var next = NightlyWarmupSchedule.NextRun(Local(2026, 12, 5, 20, 0), Zone, hour: 2);

        Assert.Equal(Local(2026, 12, 6, 2, 0), next);
    }

    [Fact]
    public void Stays_at_the_same_local_hour_across_the_daylight_saving_change()
    {
        var next = NightlyWarmupSchedule.NextRun(Local(2027, 3, 13, 20, 0), Zone);

        Assert.Equal(4, TimeZoneInfo.ConvertTime(next, Zone).Hour);
        Assert.Equal(14, TimeZoneInfo.ConvertTime(next, Zone).Day);
    }
}
