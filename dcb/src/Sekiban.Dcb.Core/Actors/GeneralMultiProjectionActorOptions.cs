namespace Sekiban.Dcb.Actors;

/// <summary>
///     Configuration options for GeneralMultiProjection actors
/// </summary>
public class GeneralMultiProjectionActorOptions
{
    /// <summary>
    /// Seconds between store checks (60 by default or for negative values, zero disables).
    /// The first check takes 50–150% of this interval. Recovery requires a check while the missed
    /// event is still inside the safe window. A shorter interval than the effective window (at least
    /// SafeWindowMs, potentially longer with EnableDynamicSafeWindow) makes recovery near-certain
    /// at the cost of more store reads. Longer intervals can miss permanent non-delivery entirely.
    /// Values above 2,863,311 seconds are clamped, with a warning, so the jittered first tick stays within the Orleans timer limit.
    /// Zero disables the check and negative values select the default.
    /// </summary>
    public int FallbackCheckIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Providers for value-using projectors. Retained values are released only by promotion and compaction;
    /// custom hosts must compact their actors. Providers should enforce their own timeouts: a hung provider
    /// stalls in-memory commands. Strict-wait queries holding an evicted actor wait until their timeout,
    /// since that instance no longer receives publications.
    /// </summary>
    public Sekiban.Dcb.ExternalValues.IExternalValueProviderRegistry? ExternalValueProviders { get; set; }

    /// <summary>
    ///     Bounds the first-query gate wait after admission on a generic activation, in milliseconds.
    ///     While a bounded query waits, a clean empty timer read at the captured store head can
    ///     start authoritative verification early, without waiting for five empty timer ticks.
    ///     Zero or negative preserves blocking catch-up. Does not bound activation or request queuing.
    /// </summary>
    public int FirstQueryCatchUpMaxWaitMs { get; set; } = 0;

    public const int DefaultHotCatchUpPersistMaxFetchedEvents = 5000;
    public const int DefaultHotCatchUpPersistMaxIntervalSeconds = 300;

    /// <summary>
    ///     The safe window time in milliseconds to wait before processing events
    ///     to ensure consistency. Events within this window may arrive out of order.
    ///     Default is 20000 milliseconds (20 seconds).
    /// </summary>
    public int SafeWindowMs { get; set; } = 20000;

    /// <summary>
    ///     Maximum allowed size (bytes) of the serialized snapshot (Envelope JSON).
    ///     If positive, BuildSnapshotForPersistenceAsync will fail when the size exceeds this value.
    ///     Default is 2MB to align with Cosmos DB item size limits.
    /// </summary>
    public int MaxSnapshotSerializedSizeBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>
    ///     Maximum number of stream events to buffer while catch-up is active.
    ///     Set to 0 or negative to disable trimming (use with care).
    /// </summary>
    public int MaxPendingStreamEvents { get; set; } = 50000;

    /// <summary>
    ///     Number of events read per catch-up batch from the event store.
    ///     Lower values reduce peak memory usage during catch-up.
    /// </summary>
    public int CatchUpBatchSize { get; set; } = 500;

    /// <summary>
    ///     Delay deactivation window while catch-up is active.
    ///     The delay is renewed for each catch-up batch.
    /// </summary>
    public int CatchUpDeactivationDelayMinutes { get; set; } = 10;

    /// <summary>
    ///     Maximum consecutive catch-up batch failures before stopping catch-up.
    /// </summary>
    public int CatchUpMaxConsecutiveFailures { get; set; } = 120;

    /// <summary>
    ///     Maximum failure window in seconds while catch-up keeps failing.
    ///     Once exceeded, catch-up is stopped to avoid permanent active loops.
    /// </summary>
    public int CatchUpMaxFailureDurationSeconds { get; set; } = 300;

    /// <summary>
    ///     Number of events in a live stream batch that triggers snapshot persistence.
    ///     Set to 0 or negative to disable batch-triggered persistence.
    /// </summary>
    public int PersistBatchSize { get; set; } = 10_000;

    /// <summary>
    ///     Periodic persistence interval in seconds.
    ///     Set to 0 or negative to disable the periodic persistence timer.
    /// </summary>
    public int PersistIntervalSeconds { get; set; } = 60 * 60;

    /// <summary>
    ///     Hot-only catch-up event checkpoint cadence, default 5000. Drives both the cumulative
    ///     applied-event modulo and the fetched-event window. Set to 0 or negative to disable both.
    ///     Larger values reduce full-state snapshot writes but increase replay after interruption.
    /// </summary>
    public int HotCatchUpPersistMaxFetchedEvents { get; set; } = DefaultHotCatchUpPersistMaxFetchedEvents;

    /// <summary>
    ///     Hot-only catch-up checkpoint interval in seconds, default 300.
    ///     Set to 0 or negative to disable the time trigger. Larger values reduce full-state
    ///     snapshot writes but increase replay after interruption. Completion still persists new events.
    /// </summary>
    public int HotCatchUpPersistMaxIntervalSeconds { get; set; } = DefaultHotCatchUpPersistMaxIntervalSeconds;

    /// <summary>
    ///     When true (default), skips persistence when the safe checkpoint has not
    ///     advanced since the last successful persist for the same projector version.
    /// </summary>
    public bool SkipPersistWhenSafeCheckpointUnchanged { get; set; } = true;

    /// <summary>
    ///     Optional projector-specific overrides for persistence policy.
    ///     Keys are projector names (e.g. "KanyushaListProjection").
    /// </summary>
    public Dictionary<string, MultiProjectionPersistenceOverrideOptions> ProjectorPersistenceOverrides { get; set; } =
        new(StringComparer.Ordinal);

    // Dynamic SafeWindow controls (optional; default OFF)
    public bool EnableDynamicSafeWindow { get; set; } = false;

    /// <summary>
    /// Maximum extra milliseconds that can be added to SafeWindow by dynamic lag tracking.
    /// </summary>
    public int MaxExtraSafeWindowMs { get; set; } = 30000;

    /// <summary>
    /// Exponential moving average alpha for stream lag (0..1]. Larger values react faster.
    /// </summary>
    public double LagEmaAlpha { get; set; } = 0.2;

    /// <summary>
    /// Per-second decay factor applied to observed lag when no updates (0..1]. Closer to 1 decays slower.
    /// </summary>
    public double LagDecayPerSecond { get; set; } = 0.98;

    /// <summary>
    ///     When true, queries return explicit errors if state restoration failed during activation.
    ///     When false (default), queries return empty results for backward compatibility.
    ///     Enable this for stricter error handling in production environments.
    /// </summary>
    public bool FailOnUnhealthyActivation { get; set; } = false;

    /// <summary>
    ///     Maximum number of processed event IDs to keep for duplicate suppression.
    ///     Lower values reduce memory usage; too low may allow rare duplicate re-processing.
    /// </summary>
    public int ProcessedEventIdCacheSize { get; set; } = 200000;

    /// <summary>
    ///     Whether to force a Gen2 GC with LOH compaction after persisting a large snapshot.
    /// </summary>
    public bool ForceGcAfterLargeSnapshotPersist { get; set; } = true;

    /// <summary>
    ///     Snapshot size threshold (bytes) that triggers the optional post-persist GC.
    /// </summary>
    public long LargeSnapshotGcThresholdBytes { get; set; } = 10_000_000;

    /// <summary>
    ///     When true (default), uses the stream-based snapshot I/O path for persistence.
    ///     When false, uses the existing byte[] path for backward compatibility.
    /// </summary>
    public bool UseStreamingSnapshotIO { get; set; } = true;

    /// <summary>
    ///     When true, serializes the safe payload around unsafe folds and compares the serialized bytes, failing fast if an
    ///     unmarked projector mutates it. Non-deterministic serialization (for example, unordered collection output) can
    ///     produce a false positive. This diagnostic has serialization overhead and is disabled by default.
    /// </summary>
    public bool VerifySafeStateIsolation { get; set; } = false;
}

public sealed class MultiProjectionPersistenceOverrideOptions
{
    /// <summary>Overrides <see cref="GeneralMultiProjectionActorOptions.FallbackCheckIntervalSeconds"/> for this projector.</summary>
    public int? FallbackCheckIntervalSeconds { get; set; }

    /// <summary>Null inherits the global first-query wait; zero or negative preserves blocking catch-up.</summary>
    public int? FirstQueryCatchUpMaxWaitMs { get; set; }

    /// <summary>
    ///     Overrides GeneralMultiProjectionActorOptions.PersistBatchSize for a specific projector.
    ///     Set to 0 or negative to disable batch-triggered persistence for that projector.
    /// </summary>
    public int? PersistBatchSize { get; set; }

    /// <summary>
    ///     Overrides GeneralMultiProjectionActorOptions.PersistIntervalSeconds for a specific projector.
    ///     Set to 0 or negative to disable periodic persistence for that projector.
    /// </summary>
    public int? PersistIntervalSeconds { get; set; }

    /// <summary>
    ///     Overrides the hot-only cumulative modulo and fetched-event cadence for this projector.
    ///     Null inherits the global value; 0 or negative disables both event triggers.
    ///     Larger values reduce full-state snapshot writes but increase replay after interruption.
    /// </summary>
    public int? HotCatchUpPersistMaxFetchedEvents { get; set; }

    /// <summary>
    ///     Overrides the hot-only checkpoint interval in seconds for this projector.
    ///     Null inherits the global value; 0 or negative disables the time trigger.
    ///     Larger values reduce full-state snapshot writes but increase replay after interruption.
    /// </summary>
    public int? HotCatchUpPersistMaxIntervalSeconds { get; set; }

    /// <summary>
    ///     Overrides GeneralMultiProjectionActorOptions.SkipPersistWhenSafeCheckpointUnchanged
    ///     for a specific projector.
    /// </summary>
    public bool? SkipPersistWhenSafeCheckpointUnchanged { get; set; }
}
