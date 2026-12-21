namespace Sekiban.Dcb.Orleans.Grains;

/// <summary>
///     Status information for the multi-projection grain
/// </summary>
/// <remarks>
/// Fallback signals reset on activation. If no check runs inside the safe window and the event
/// never arrives later, refreshes starting after the advanced safe head never see it. No signal
/// identifies that permanent omission, even as check counts and times continue to advance.
/// </remarks>
/// <param name="FallbackChecks">Checks this activation including head-only skips and failed store reads.</param>
/// <param name="FallbackRefreshes">Fallback refreshes started this activation.</param>
/// <param name="LastFallbackCheckTime">UTC start of the latest guarded check this activation.</param>
/// <param name="FallbackAppliedEvents">New store events applied by fallback this activation. Includes in-flight stream
/// events that would have arrived anyway, so this alone cannot establish loss.</param>
/// <param name="EventsSkippedBeforeSafeHead">Wrapper skips before the safe head this activation, including old redeliveries
/// evicted from the processed-id cache. Investigate and consider rebuilding before inferring loss.
/// During catch-up or refresh the cursor filter discards late non-external deliveries at or
/// before the cursor before they reach the wrapper, so those are invisible here.</param>
[GenerateSerializer]
public record MultiProjectionGrainStatus(
    [property: Id(0)]
    string ProjectorName,
    [property: Id(1)]
    bool IsSubscriptionActive,
    [property: Id(2)]
    bool IsCaughtUp,
    [property: Id(3)]
    string? CurrentPosition,
    [property: Id(4)]
    long EventsProcessed,
    [property: Id(5)]
    DateTime? LastEventTime,
    [property: Id(6)]
    DateTime? LastPersistTime,
    [property: Id(7)]
    long StateSize,
    [property: Id(10)]
    long SafeStateSize,
    [property: Id(11)]
    long UnsafeStateSize,
    [property: Id(8)]
    bool HasError,
    [property: Id(9)]
    string? LastError,
    [property: Id(12)]
    bool TombstoneFailClosedPending,
    [property: Id(13)]
    bool IsCatchUpActive,
    [property: Id(14)]
    int CatchUpBatchesProcessed,
    [property: Id(15)]
    bool FirstQueryCatchUpPending = false,
    [property: Id(16)]
    string? CatchUpTargetPosition = null,
    [property: Id(17)]
    string? LastBackgroundCatchUpError = null,
    [property: Id(18)]
    long FallbackChecks = 0,
    [property: Id(19)]
    long FallbackRefreshes = 0,
    [property: Id(20)]
    DateTime? LastFallbackCheckTime = null,
    [property: Id(21)]
    long FallbackAppliedEvents = 0,
    [property: Id(22)]
    long EventsSkippedBeforeSafeHead = 0)
{
    // Retain the previous record signatures for compiled clients and positional patterns.
    // System.Text.Json needs one designated constructor once two public ones exist; the members
    // added after it (Id 18 onwards) are init properties, so JSON still restores them.
    [System.Text.Json.Serialization.JsonConstructor]
    public MultiProjectionGrainStatus(
        string ProjectorName,
        bool IsSubscriptionActive,
        bool IsCaughtUp,
        string? CurrentPosition,
        long EventsProcessed,
        DateTime? LastEventTime,
        DateTime? LastPersistTime,
        long StateSize,
        long SafeStateSize,
        long UnsafeStateSize,
        bool HasError,
        string? LastError,
        bool TombstoneFailClosedPending,
        bool IsCatchUpActive,
        int CatchUpBatchesProcessed,
        bool FirstQueryCatchUpPending,
        string? CatchUpTargetPosition,
        string? LastBackgroundCatchUpError)
        : this(ProjectorName, IsSubscriptionActive, IsCaughtUp, CurrentPosition, EventsProcessed,
            LastEventTime, LastPersistTime, StateSize, SafeStateSize, UnsafeStateSize, HasError, LastError,
            TombstoneFailClosedPending, IsCatchUpActive, CatchUpBatchesProcessed, FirstQueryCatchUpPending,
            CatchUpTargetPosition, LastBackgroundCatchUpError, FallbackChecks: 0) { }

    public void Deconstruct(
        out string ProjectorName,
        out bool IsSubscriptionActive,
        out bool IsCaughtUp,
        out string? CurrentPosition,
        out long EventsProcessed,
        out DateTime? LastEventTime,
        out DateTime? LastPersistTime,
        out long StateSize,
        out long SafeStateSize,
        out long UnsafeStateSize,
        out bool HasError,
        out string? LastError,
        out bool TombstoneFailClosedPending,
        out bool IsCatchUpActive,
        out int CatchUpBatchesProcessed,
        out bool FirstQueryCatchUpPending,
        out string? CatchUpTargetPosition,
        out string? LastBackgroundCatchUpError)
    {
        ProjectorName = this.ProjectorName;
        IsSubscriptionActive = this.IsSubscriptionActive;
        IsCaughtUp = this.IsCaughtUp;
        CurrentPosition = this.CurrentPosition;
        EventsProcessed = this.EventsProcessed;
        LastEventTime = this.LastEventTime;
        LastPersistTime = this.LastPersistTime;
        StateSize = this.StateSize;
        SafeStateSize = this.SafeStateSize;
        UnsafeStateSize = this.UnsafeStateSize;
        HasError = this.HasError;
        LastError = this.LastError;
        TombstoneFailClosedPending = this.TombstoneFailClosedPending;
        IsCatchUpActive = this.IsCatchUpActive;
        CatchUpBatchesProcessed = this.CatchUpBatchesProcessed;
        FirstQueryCatchUpPending = this.FirstQueryCatchUpPending;
        CatchUpTargetPosition = this.CatchUpTargetPosition;
        LastBackgroundCatchUpError = this.LastBackgroundCatchUpError;
    }
}
