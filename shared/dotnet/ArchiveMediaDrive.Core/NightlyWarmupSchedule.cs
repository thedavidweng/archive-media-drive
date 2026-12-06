namespace ArchiveMediaDrive.Core;

public static class NightlyWarmupSchedule
{
    public const int DefaultHour = 4;

    public static DateTimeOffset NextRun(DateTimeOffset nowUtc, TimeZoneInfo zone, int hour = DefaultHour)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        var candidate = new DateTime(local.Year, local.Month, local.Day, hour, 0, 0, DateTimeKind.Unspecified);
        var candidateOffset = new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
        if (candidateOffset <= nowUtc)
        {
            candidate = candidate.AddDays(1);
            candidateOffset = new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
        }

        return candidateOffset.ToUniversalTime();
    }
}
