namespace Dcb.EventSource.MaterializedViews;

internal static class MvTime
{
    // The template stores UTC times. A time that arrived without an offset is taken as UTC, not as local time.
    // The columns keep microseconds. The rest is cut off here, so the database has nothing to round.
    internal static DateTimeOffset Utc(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Unspecified ? value : value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
    }
}
