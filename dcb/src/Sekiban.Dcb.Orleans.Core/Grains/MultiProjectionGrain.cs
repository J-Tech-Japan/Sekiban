using Sekiban.Dcb.ExternalValues;
using System;
using Sekiban.Dcb.Runtime.Native;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Streams;
using Sekiban.Dcb.Actors;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Orleans.ServiceId;
using Sekiban.Dcb.Orleans.Streams;
using Sekiban.Dcb.Orleans.Serialization;
using Sekiban.Dcb.Runtime;
using Sekiban.Dcb.Storage;
using Sekiban.Dcb.Storage.Checkpoints;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.ColdEvents;
using System.Text;
using System.Runtime;
using System.Runtime.ExceptionServices;
namespace Sekiban.Dcb.Orleans.Grains;

/// <summary>
///     Simplified pure infrastructure grain with minimal business logic
///     Demonstrates separation of concerns
/// </summary>
public partial class MultiProjectionGrain : Grain, IMultiProjectionGrain, ILifecycleParticipant<IGrainLifecycle>
{
    private const int StreamingCatchUpApplyChunkSize = 4096;
    private const string EmptyLogValue = "empty";
    private const int CatchUpEventTypeSummaryTopN = 5;
    private const long CatchUpInformationElapsedThresholdMs = 1000;
    private const string PersistOutcomeNotAttempted = "not_attempted";
    private const string PersistOutcomeDurableWrite = "durable_write";
    private const string PersistOutcomeNoDurableWrite = "no_durable_write";
    private const int DefaultSnapshotEnvelopeSizeLimitBytes = 2 * 1024 * 1024;
    private const int SnapshotEnvelopeBase64ExpansionNumerator = 3;
    private const int SnapshotEnvelopeBase64ExpansionDenominator = 4;
    private const int SnapshotEnvelopeReservedOverheadBytes = 16 * 1024;
    private readonly IProjectionActorHostFactory _actorHostFactory;

    // The merged actor options used to create the host on activation, retained so an operator reset can recreate a
    // fresh host in-activation for a full rebuild without waiting for a deactivation cycle.
    private GeneralMultiProjectionActorOptions? _mergedActorOptions;

    // Activation-local coordinator serialising EVERY external IMultiProjectionStateStore mutation (snapshot upsert and
    // the reset's delete) and rejecting an upsert while faulted. Acquired AFTER the grain-state write gate wherever both
    // are held (reset), never before, so there is no lock cycle: upserts take only this coordinator; grain-state writes
    // take only the store gate; the reset takes the store gate then this coordinator. Initialised in the constructor.
    private readonly ExternalStoreCoordinator _externalStore;
    private readonly IEventStore _eventStore;

    // The grain does NOT retain the raw IPersistentState it is injected with: it hands it to this store in the
    // constructor and reaches persisted state only through here, so nothing but the store can call WriteStateAsync.
    private readonly CoordinatedGrainStateStore _stateStore;

    // The live-runtime LastPosition. It advances as events are processed, ahead of any persist (a checkpoint clears the
    // persisted LastPosition), so it is kept as an ephemeral grain field rather than mutating the persisted payload
    // outside the coordinator. Seeded from the committed state on activation; surfaced by status queries.
    private string? _liveLastPosition;

    // SEK-G18/G21: the sole resolver for catch-up START positions. A restored record position is leased exactly once
    // across both the timer and in-call paths and cannot be displaced by host-payload inference while pending.
    private readonly CatchUpStartPositionLeaseResolver _catchUpStartPositions = new();

    // SEK-G18 (#1086): the last SafeWindowThreshold persisted (seeded verbatim from the restored checkpoint record). While
    // the safe checkpoint position is unchanged, the persist writes THIS value verbatim rather than a fresh wall-clock
    // threshold, so a no-progress restart preserves the checkpoint's threshold exactly instead of drifting.
    private string? _lastPersistedSafeWindowThreshold;

    private readonly IEventSubscriptionResolver _subscriptionResolver;
    private readonly IMultiProjectionStateStore? _multiProjectionStateStore;
    private readonly IProjectionStatusStore? _projectionStatusStore;
    private readonly ProjectionStatusOptions _projectionStatusOptions;
    private readonly string _activationId = Guid.CreateVersion7().ToString("N");
    private ProjectionStatusWriterIdentity? _projectionStatusWriterIdentity;
    private long _projectionStatusSequence;
    private int _projectionStatusDirty = 1;
    private int _projectionStatusWriteInProgress;
    private int _projectionStatusFailureAttempt;
    private DateTimeOffset _projectionStatusNextAttemptUtc;
    private DateTimeOffset _projectionStatusLastFailureLogUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _projectionStatusLastConflictLogUtc = DateTimeOffset.MinValue;
    private IDisposable? _projectionStatusTimer;
    private readonly object _projectionStatusCursorGate = new();
    private string? _lastAppliedSortableUniqueId;
    private string? _lastTraversedSortableUniqueId;

    // SEK-G20: the SOLE checkpoint-mutation coordinator. It — not the grain — holds the generation/tombstone CAS surface
    // and is the only type that calls any checkpoint mutation (CAS or legacy). It owns the adopted-token + rebuilt-pending
    // state and arms this grain's query barrier on a tombstone rejection. Null only when no external store is configured.
    private CheckpointMutationCoordinator? _checkpointMutation;
    private bool _orderedRebuildFromFreshHost;
    private volatile bool _activationRestoreCancellationRequested;
    private bool _activationRestoreCompleted;
    private bool _restoreActivationCancelled;
    private readonly GeneralMultiProjectionActorOptions? _injectedActorOptions;
    private readonly ILogger<MultiProjectionGrain> _logger;
    private readonly IEventStoreFactory? _eventStoreFactory;
    private readonly IServiceIdProvider _serviceIdProvider;
    private string? _grainKey;
    private string? _projectorName;
    private string _serviceId = DefaultServiceIdProvider.DefaultServiceId;

    // State restoration tracking
    private DateTime? _stateRestoredAt;
    private StateRestoreSource _stateRestoreSource = StateRestoreSource.None;
    private bool _activationHealthy = true;  // Default to healthy for backward compatibility
    private string? _activationFailureReason;
    private bool _restoreRetirementFailed;

    // A known-record restore failure durably clears the four-field integrity watermark before replay begins. A
    // zero-progress deactivation in that same activation must not repopulate only the payload-size portions of that
    // watermark; keep the retired all-zero bundle until a fresh safe checkpoint is durably established.
    private bool _retiredWatermarkAwaitingFreshSafeCheckpoint;

    // Orleans infrastructure
    private IAsyncStream<SerializableEvent>? _orleansStream;
    private StreamSubscriptionHandle<SerializableEvent>? _orleansStreamHandle;
    private IDisposable? _persistTimer;
    private IDisposable? _fallbackTimer;

    // Projection host - engine-agnostic abstraction over the projection actor
    private IProjectionActorHost? _host;
    // Host-instance lifetime, independent of query-gate arm generations. Failed restoration without a known
    // record leaves a fresh host pristine, preserving the activation's replay from zero.
    private bool _hostIsPristine = true;
    // A reference scopes the prohibition to the exact host whose rejected snapshot crossed an invalidation.
    private IProjectionActorHost? _staleCheckpointHost;
    private IProjectionActorHost? _operatorMarkerHost;

    private void FenceCheckpointHost()
    {
        _staleCheckpointHost = _host;
        _orderedRebuildFromFreshHost = false;
        _firstQueryGate.Arm();
    }

    private sealed class ExternalPersistenceBlockedByStaleHostException : Exception
    {
        public ExternalPersistenceBlockedByStaleHostException()
            : base("External checkpoint persistence is blocked until the stale host is replayed.") { }
    }

    // A host replaced while its persist was in flight is superseded: its snapshot predates the replacement, so it is
    // treated like a stale host and never written, whichever host is marked now.
    private bool IsStaleCheckpointHost(IProjectionActorHost? host) =>
        host is not null &&
        // A queued writer can acquire the gate after marker publication but before the operator resumes.
        ((ReferenceEquals(host, _operatorMarkerHost) && _stateStore.Committed is IRebuildMarkerState { RebuildRequired: true }) ||
         ReferenceEquals(host, _staleCheckpointHost) || (_host is not null && !ReferenceEquals(host, _host)));

    // Simple tracking
    private bool _isInitialized;
    private string? _lastError;

    // SEK-G14: the projection fault this grain is stuck on. Captured from the actor when a catch-up/stream apply
    // fails, persisted into grain state, and restored on activation so a fresh grain fails queries from the first one.
    private ProjectionFaultDescriptor? _projectionFault;
    private bool _faultPersistFailed;

    // Set on activation when NO durable fault was restored. The first query on such an activation must synchronously
    // catch up to the event-store head before answering, so a fault whose descriptor was lost (a process loss while
    // persistence was failing) is re-established BEFORE any success — closing the restart window the packet forbids.
    // It is per-activation and consumed by the first query only; an already-active projection's ordinary lag is
    // untouched. The single-flight sharing (concurrent first callers await one task; failure is retryable; success is
    // sticky) lives in the gate component, which a friend test drives directly.
    private readonly FirstQueryCatchUpGate _firstQueryGate = new();

    // SEK-G85: tombstone arm episode generation. Fail-closed queries apply only while this matches the live gate generation.
    private int _tombstoneFailClosedArmGeneration;
    private int _boundedWaitArmGeneration;
    private int _boundedFullReplayArmGeneration;
    private bool _isDeactivating;
    private bool _rebuildWarningLogged;
    private Task? _boundedCatchUpInitiation;
    private Task? _boundedGateSettlement;
    private int _firstQueryCatchUpMaxWaitMs;
    private string? _lastBackgroundCatchUpError;
    private int _backgroundErrorArmGeneration;

    // The last event-store read exception the in-call catch-up swallowed (ProcessSerializableBatch launders a failed
    // read into an empty batch for the resilient background path). The first-query barrier consults it to fail closed
    // with the original exception when catch-up did not reach the head, instead of answering empty success.
    private Exception? _catchUpReadException;
    private IGrainTimer? _faultPersistRetryTimer;
    private int _faultPersistRetryAttempt;
    private static readonly TimeSpan FaultPersistRetryBase = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan FaultPersistRetryCap = TimeSpan.FromSeconds(30);

    private long _eventsProcessed;
    private readonly HashSet<Guid> _processedEventIds = new(); // Track processed event IDs to prevent double counting
    private readonly Queue<Guid> _processedEventIdOrder = new();
    private DateTime? _lastEventTime;

    // Event delivery statistics (debug/no-op selectable)
    private readonly Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics _eventStats;
    private readonly bool _eventStatsEnabled;

    // Event batching
    private readonly List<SerializableEvent> _eventBuffer = new();
    private readonly HashSet<string> _unsafeEventIds = new(); // Track which buffered events are unsafe
    private DateTime _lastBufferFlush = DateTime.UtcNow;
    private readonly TimeSpan _batchTimeout = TimeSpan.FromMilliseconds(50); // Flush promptly but return quickly to stream
    private IDisposable? _batchTimer;
    private IDisposable? _immediateFlushTimer;
    private bool _subscriptionStarting;
    private DateTime _lastCatchUpUtc = DateTime.MinValue;
    private readonly TimeSpan _minCatchUpInterval = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _overlapCooldown = TimeSpan.FromSeconds(10);

    // Catch-up state management
    private class CatchUpProgress
    {
        public CatchUpStartPositionLease? StartLease { get; set; }
        public SortableUniqueId? InitialPosition { get; set; }
        public SortableUniqueId? CurrentPosition { get; set; }
        public SortableUniqueId? TargetPosition { get; set; }
        public bool IsActive { get; set; }
        public bool HadNewEvents { get; set; }
        public bool IsFallback { get; init; }
        public bool InheritedNewEvents { get; init; }
        public int ConsecutiveEmptyBatches { get; set; }
        public bool EmptyReadMissedEviction { get; set; }
        public DateTime LastAttempt { get; set; }
        public int BatchesProcessed { get; set; }
        public DateTime StartTime { get; set; }
    }

    private CatchUpProgress _catchUpProgress = new();
    // Serialises timer and in-call catch-up writers for this activation. Interleaving timers may wait here, but a
    // superseded timer run can never write into the progress object installed by a first-query invocation.
    private readonly CatchUpRunExecutionGate _catchUpExecutionGate = new();
    private IDisposable? _catchUpTimer;
    private readonly Queue<SerializableEvent> _pendingStreamEvents = new();
    // Replay can outlive the processed-ID cache. Unlink matching receipts as each batch commits.
    private readonly LinkedList<SerializableEvent> _pendingExternalEvents = new();
    private readonly Dictionary<Guid, LinkedListNode<SerializableEvent>> _pendingExternalById = new();
    private int PendingStreamCount => (_pendingStreamEvents?.Count ?? 0) + (_pendingExternalEvents?.Count ?? 0);

    private Dictionary<Guid, string>? _evictedDuringRead;
    private const int DefaultCatchUpBatchSize = 500;
    private const int MaxConsecutiveEmptyBatches = 5; // More batches before considering complete
    private static readonly GeneralMultiProjectionActorOptions DefaultActorOptions = new();
    private readonly TimeSpan _catchUpInterval = TimeSpan.FromSeconds(1); // Standard interval after performance fix
    private TimeSpan _catchUpDeactivationDelay = TimeSpan.FromMinutes(10);
    private int _catchUpMaxConsecutiveFailures = 120;
    private TimeSpan _catchUpMaxFailureDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CatchUpStallThreshold = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim CatchUpBatchSemaphore = new(1, 1);
    private bool _catchUpDeactivationDelayActive;
    private int _catchUpConsecutiveFailureCount;
    private DateTime? _catchUpFailureWindowStartUtc;

    // Delegate these to configuration
    private int _persistBatchSize = DefaultActorOptions.PersistBatchSize; // Persist less frequently to avoid blocking deliveries
    private TimeSpan _persistInterval = TimeSpan.FromSeconds(DefaultActorOptions.PersistIntervalSeconds);
    private bool _skipPersistWhenSafeCheckpointUnchanged = true;
    private int _hotCatchUpPersistMaxFetchedEvents = DefaultActorOptions.HotCatchUpPersistMaxFetchedEvents;
    private TimeSpan _hotCatchUpPersistMaxInterval = TimeSpan.FromSeconds(DefaultActorOptions.HotCatchUpPersistMaxIntervalSeconds);
    // Orleans GrainTimer caps both delays at 0xFFFFFFFE ms. Reserve the full 1.5x jitter before rounding.
    internal const int MaxFallbackSeconds = (int)(0xFFFFFFFEL / 1500);
    private bool _fallbackClampLogged;
    private int _fallbackCheckIntervalSeconds;
    private bool _fallbackInFlight;
    // Activation-local counters survive host replacement and catch-up progress resets.
    private long _fallbackChecks, _fallbackRefreshes, _fallbackAppliedEvents, _eventsSkippedBeforeSafeHead;
    private DateTime? _lastFallbackCheckTime;
    private int _maxPendingStreamEvents = 50000;
    private int _catchUpBatchSize = DefaultCatchUpBatchSize;
    private int _processedEventIdCacheSize = 200000;
    private bool _forceGcAfterLargeSnapshotPersist = true;
    private long _largeSnapshotGcThresholdBytes = LargePayloadThresholdBytes;

    private IEventStore? _resolvedCatchUpEventStore;
    private bool _useStreamingSnapshotIO;
    private readonly TempFileSnapshotManager? _tempFileSnapshotManager;
    private bool _hybridCatchUpCheckLogged;
    private HybridReadBatchMetadata? _lastHybridReadBatchMetadata;
    private long _eventsProcessedSinceLastCatchUpPersist;
    private long _eventsFetchedSinceLastCatchUpPersist;
    private DateTime _lastCatchUpPersistUtc = DateTime.UtcNow;
    private bool? _lastCatchUpUsedCold;
    private long _catchUpBatchSkipCount;
    private string _lastPersistOutcome = PersistOutcomeNotAttempted;

    private void ResetCatchUpPersistWindow(bool resetReadPath = false)
    {
        _eventsProcessedSinceLastCatchUpPersist = 0;
        _eventsFetchedSinceLastCatchUpPersist = 0;
        _lastCatchUpPersistUtc = DateTime.UtcNow;
        if (resetReadPath)
        {
            _lastCatchUpUsedCold = null;
        }
    }

    private void ObserveCatchUpReadPath(HybridReadBatchMetadata? metadata)
    {
        var usedCold = metadata?.UsedCold == true;
        if (_lastCatchUpUsedCold.HasValue && _lastCatchUpUsedCold.Value != usedCold)
        {
            // A cold-to-hot (or hot-to-cold) transition starts a new logical catch-up window. The applied count,
            // fetched count, and elapsed-time fallback must move together; carrying only one of them makes the next
            // threshold dependent on the previous storage path.
            ResetCatchUpPersistWindow();
        }

        _lastCatchUpUsedCold = usedCold;
    }

    internal sealed record PersistPolicySettings(
        int PersistBatchSize,
        TimeSpan PersistInterval,
        bool SkipPersistWhenSafeCheckpointUnchanged,
        int HotCatchUpPersistMaxFetchedEvents = GeneralMultiProjectionActorOptions.DefaultHotCatchUpPersistMaxFetchedEvents,
        int HotCatchUpPersistMaxIntervalSeconds = GeneralMultiProjectionActorOptions.DefaultHotCatchUpPersistMaxIntervalSeconds,
        int FirstQueryCatchUpMaxWaitMs = 0,
        int? FallbackCheckIntervalSeconds = null);

    internal static GeneralMultiProjectionActorOptions MergeActorOptions(
        GeneralMultiProjectionActorOptions baseOptions,
        PersistPolicySettings persistPolicy) =>
        new()
        {
            FallbackCheckIntervalSeconds = persistPolicy.FallbackCheckIntervalSeconds ?? baseOptions.FallbackCheckIntervalSeconds,
            FirstQueryCatchUpMaxWaitMs = baseOptions.FirstQueryCatchUpMaxWaitMs,
            SafeWindowMs = baseOptions.SafeWindowMs,
            MaxSnapshotSerializedSizeBytes = baseOptions.MaxSnapshotSerializedSizeBytes,
            MaxPendingStreamEvents = baseOptions.MaxPendingStreamEvents,
            CatchUpBatchSize = baseOptions.CatchUpBatchSize,
            CatchUpDeactivationDelayMinutes = baseOptions.CatchUpDeactivationDelayMinutes,
            CatchUpMaxConsecutiveFailures = baseOptions.CatchUpMaxConsecutiveFailures,
            CatchUpMaxFailureDurationSeconds = baseOptions.CatchUpMaxFailureDurationSeconds,
            HotCatchUpPersistMaxFetchedEvents = baseOptions.HotCatchUpPersistMaxFetchedEvents,
            HotCatchUpPersistMaxIntervalSeconds = baseOptions.HotCatchUpPersistMaxIntervalSeconds,
            PersistBatchSize = persistPolicy.PersistBatchSize,
            PersistIntervalSeconds = persistPolicy.PersistInterval > TimeSpan.Zero
                ? (int)persistPolicy.PersistInterval.TotalSeconds
                : 0,
            SkipPersistWhenSafeCheckpointUnchanged = persistPolicy.SkipPersistWhenSafeCheckpointUnchanged,
            EnableDynamicSafeWindow = baseOptions.EnableDynamicSafeWindow,
            MaxExtraSafeWindowMs = baseOptions.MaxExtraSafeWindowMs,
            LagEmaAlpha = baseOptions.LagEmaAlpha,
            LagDecayPerSecond = baseOptions.LagDecayPerSecond,
            FailOnUnhealthyActivation = baseOptions.FailOnUnhealthyActivation,
            ProcessedEventIdCacheSize = baseOptions.ProcessedEventIdCacheSize,
            ForceGcAfterLargeSnapshotPersist = baseOptions.ForceGcAfterLargeSnapshotPersist,
            LargeSnapshotGcThresholdBytes = baseOptions.LargeSnapshotGcThresholdBytes,
            UseStreamingSnapshotIO = baseOptions.UseStreamingSnapshotIO,
            VerifySafeStateIsolation = baseOptions.VerifySafeStateIsolation,
            ProjectorPersistenceOverrides = baseOptions.ProjectorPersistenceOverrides,
            ExternalValueProviders = baseOptions.ExternalValueProviders
        };

    private sealed record CatchUpPersistDecision(
        bool ShouldPersist,
        string Reason);

    private sealed record CatchUpBatchTelemetry(
        int BatchNumber,
        string StartPosition,
        string CurrentPosition,
        string LastAppliedPosition,
        string TargetPosition,
        int RequestedMaxCount,
        int FetchedCount,
        int FilteredCount,
        int AppliedCount,
        int PendingStreamEventsBefore,
        int PendingStreamEventsAfter,
        long ReadElapsedMs,
        long ApplyElapsedMs,
        long PersistElapsedMs,
        long SafePromotionElapsedMs,
        long TotalElapsedMs,
        string ReadSource,
        int ColdEventsRead,
        int HotEventsRead,
        bool ReachedColdSegmentBoundary,
        int SegmentCount,
        bool PersistTriggered,
        string PersistReason,
        string EventTypeSummary)
    {
        public string PersistOutcome { get; init; } = PersistOutcomeNotAttempted;
    }

    private sealed record PersistCheckpoint(
        string ProjectorVersion,
        string? SafePosition,
        int? SafeVersion,
        int? UnsafeVersion,
        string? SafeThresholdValue,
        DateTime? SafeThresholdTime);

    private sealed record StreamingExternalStorePersistResult(
        bool ExternalStoreSaved,
        long UploadElapsedMs,
        bool BlockedByFault = false);

    // Keep the pre-SEK-G24 constructor metadata intact for existing binary consumers. Orleans uses the annotated
    // constructor below when the optional status services are registered; direct callers can continue using this
    // compatibility overload and receive the original no-registry behavior.
    public MultiProjectionGrain(
        [PersistentState("multiProjection", "OrleansStorage")] IPersistentState<MultiProjectionGrainState> state,
        IProjectionActorHostFactory actorHostFactory,
        IEventStore eventStore,
        IEventSubscriptionResolver? subscriptionResolver,
        IMultiProjectionStateStore? multiProjectionStateStore,
        Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics? eventStats,
        GeneralMultiProjectionActorOptions? actorOptions,
        TempFileSnapshotManager? tempFileSnapshotManager = null,
        ILogger<MultiProjectionGrain>? logger = null,
        IEventStoreFactory? eventStoreFactory = null,
        IServiceIdProvider? serviceIdProvider = null)
        : this(
            state,
            actorHostFactory,
            eventStore,
            subscriptionResolver,
            multiProjectionStateStore,
            eventStats,
            actorOptions,
            tempFileSnapshotManager,
            logger,
            eventStoreFactory,
            serviceIdProvider,
            projectionStatusStore: null,
            projectionStatusOptions: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public MultiProjectionGrain(
        [PersistentState("multiProjection", "OrleansStorage")] IPersistentState<MultiProjectionGrainState> state,
        IProjectionActorHostFactory actorHostFactory,
        IEventStore eventStore,
        IEventSubscriptionResolver? subscriptionResolver,
        IMultiProjectionStateStore? multiProjectionStateStore,
        Sekiban.Dcb.MultiProjections.IMultiProjectionEventStatistics? eventStats,
        GeneralMultiProjectionActorOptions? actorOptions,
        TempFileSnapshotManager? tempFileSnapshotManager = null,
        ILogger<MultiProjectionGrain>? logger = null,
        IEventStoreFactory? eventStoreFactory = null,
        IServiceIdProvider? serviceIdProvider = null,
        IProjectionStatusStore? projectionStatusStore = null,
        ProjectionStatusOptions? projectionStatusOptions = null)
    {
        // Transfer ownership of the injected persistent state to the coordinated store immediately; keep no raw
        // IPersistentState reference on the grain so writes cannot bypass the single-writer gate. The live-fault
        // predicate lets the store suppress a checkpoint while the actor is faulted even before the descriptor persists.
        _stateStore = new CoordinatedGrainStateStore(
            state ?? throw new ArgumentNullException(nameof(state)),
            () => _host?.CurrentFault is not null);
        _externalStore = new ExternalStoreCoordinator(ExternalPersistenceBlockedByFault);
        _actorHostFactory = actorHostFactory ?? throw new ArgumentNullException(nameof(actorHostFactory));
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _subscriptionResolver = subscriptionResolver ?? new DefaultOrleansEventSubscriptionResolver();
        _multiProjectionStateStore = multiProjectionStateStore;
        _checkpointMutation = multiProjectionStateStore is null
            ? null
            : new CheckpointMutationCoordinator(multiProjectionStateStore, FenceCheckpointHost);
        _eventStats = eventStats ?? new Sekiban.Dcb.MultiProjections.NoOpMultiProjectionEventStatistics();
        _eventStatsEnabled = _eventStats is not NoOpMultiProjectionEventStatistics;
        _injectedActorOptions = actorOptions;
        _tempFileSnapshotManager = tempFileSnapshotManager;
        _logger = logger ?? NullLogger<MultiProjectionGrain>.Instance;
        _eventStoreFactory = eventStoreFactory;
        _serviceIdProvider = serviceIdProvider ?? new DefaultServiceIdProvider();
        _projectionStatusStore = projectionStatusStore;
        _projectionStatusOptions = projectionStatusOptions ?? new ProjectionStatusOptions();

        if (_injectedActorOptions is not null)
        {
            _persistBatchSize = Math.Max(0, _injectedActorOptions.PersistBatchSize);
            _persistInterval = _injectedActorOptions.PersistIntervalSeconds > 0
                ? TimeSpan.FromSeconds(_injectedActorOptions.PersistIntervalSeconds)
                : TimeSpan.Zero;
            _skipPersistWhenSafeCheckpointUnchanged = _injectedActorOptions.SkipPersistWhenSafeCheckpointUnchanged;
        }
    }

    private (string GrainKey, string ProjectorName, string ServiceId) GetIdentity()
    {
        if (!string.IsNullOrEmpty(_grainKey) && !string.IsNullOrEmpty(_projectorName))
        {
            return (_grainKey!, _projectorName!, _serviceId);
        }

        var grainKey = this.GetPrimaryKeyString();
        var parsed = ServiceIdGrainKey.Parse(grainKey);
        _grainKey = grainKey;
        _projectorName = parsed.RawKey;
        _serviceId = parsed.ServiceId;
        return (_grainKey, _projectorName, _serviceId);
    }

    private string GetProjectorName() => GetIdentity().ProjectorName;

    private string GetGrainKey() => GetIdentity().GrainKey;

    private PersistPolicySettings ResolvePersistPolicySettings(string projectorName)
    {
        var options = _injectedActorOptions ?? DefaultActorOptions;

        var fallbackSeconds = options.FallbackCheckIntervalSeconds;
        var persistBatchSize = options.PersistBatchSize;
        var persistIntervalSeconds = options.PersistIntervalSeconds;
        var skipPersistWhenUnchanged = options.SkipPersistWhenSafeCheckpointUnchanged;
        var firstQueryMaxWaitMs = options.FirstQueryCatchUpMaxWaitMs;
        var hotMaxFetchedEvents = options.HotCatchUpPersistMaxFetchedEvents;
        var hotMaxIntervalSeconds = options.HotCatchUpPersistMaxIntervalSeconds;

        if (options.ProjectorPersistenceOverrides != null &&
            options.ProjectorPersistenceOverrides.TryGetValue(projectorName, out var projectorOverride))
        {
            fallbackSeconds = projectorOverride.FallbackCheckIntervalSeconds ?? fallbackSeconds;
            firstQueryMaxWaitMs = projectorOverride.FirstQueryCatchUpMaxWaitMs ?? firstQueryMaxWaitMs;
            hotMaxFetchedEvents = projectorOverride.HotCatchUpPersistMaxFetchedEvents ?? hotMaxFetchedEvents;
            hotMaxIntervalSeconds = projectorOverride.HotCatchUpPersistMaxIntervalSeconds ?? hotMaxIntervalSeconds;

            if (projectorOverride.PersistBatchSize.HasValue)
            {
                persistBatchSize = projectorOverride.PersistBatchSize.Value;
            }

            if (projectorOverride.PersistIntervalSeconds.HasValue)
            {
                persistIntervalSeconds = projectorOverride.PersistIntervalSeconds.Value;
            }

            if (projectorOverride.SkipPersistWhenSafeCheckpointUnchanged.HasValue)
            {
                skipPersistWhenUnchanged = projectorOverride.SkipPersistWhenSafeCheckpointUnchanged.Value;
            }
        }

        persistBatchSize = Math.Max(0, persistBatchSize);
        persistIntervalSeconds = Math.Max(0, persistIntervalSeconds);

        return new PersistPolicySettings(
            PersistBatchSize: persistBatchSize,
            PersistInterval: persistIntervalSeconds > 0
                ? TimeSpan.FromSeconds(persistIntervalSeconds)
                : TimeSpan.Zero,
            SkipPersistWhenSafeCheckpointUnchanged: skipPersistWhenUnchanged,
            HotCatchUpPersistMaxFetchedEvents: hotMaxFetchedEvents,
            HotCatchUpPersistMaxIntervalSeconds: hotMaxIntervalSeconds,
            FirstQueryCatchUpMaxWaitMs: firstQueryMaxWaitMs,
            FallbackCheckIntervalSeconds: fallbackSeconds < 0 ? DefaultActorOptions.FallbackCheckIntervalSeconds : fallbackSeconds);
    }

    private void ApplyPersistPolicySettings(string projectorName)
    {
        var settings = ResolvePersistPolicySettings(projectorName);
        _firstQueryCatchUpMaxWaitMs = settings.FirstQueryCatchUpMaxWaitMs;
        var seconds = settings.FallbackCheckIntervalSeconds ?? DefaultActorOptions.FallbackCheckIntervalSeconds;
        _fallbackCheckIntervalSeconds = Math.Min(seconds, MaxFallbackSeconds);
        if (seconds > MaxFallbackSeconds && !_fallbackClampLogged)
        {
            _fallbackClampLogged = true;
            _logger.LogWarning("Clamping FallbackCheckIntervalSeconds from {Seconds} to {Maximum} for the Orleans timer",
                seconds, MaxFallbackSeconds);
        }
        _persistBatchSize = settings.PersistBatchSize;
        _persistInterval = settings.PersistInterval;
        _skipPersistWhenSafeCheckpointUnchanged = settings.SkipPersistWhenSafeCheckpointUnchanged;
        _hotCatchUpPersistMaxFetchedEvents = settings.HotCatchUpPersistMaxFetchedEvents;
        _hotCatchUpPersistMaxInterval = settings.HotCatchUpPersistMaxIntervalSeconds > 0
            ? TimeSpan.FromSeconds(settings.HotCatchUpPersistMaxIntervalSeconds)
            : TimeSpan.Zero;
    }

    private static string FormatLogValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return EmptyLogValue;
        }

        return value.Length > 20 ? value[..20] : value;
    }

    private static string BuildCatchUpEventTypeSummary(IEnumerable<string> eventTypes)
    {
        var topTypes = eventTypes
            .Where(eventType => !string.IsNullOrWhiteSpace(eventType))
            .GroupBy(eventType => eventType, StringComparer.Ordinal)
            .Select(group => new { EventType = group.Key, Count = group.Count() })
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.EventType, StringComparer.Ordinal)
            .Take(CatchUpEventTypeSummaryTopN)
            .ToList();

        if (topTypes.Count == 0)
        {
            return EmptyLogValue;
        }

        return string.Join(", ", topTypes.Select(item => $"{item.EventType}:{item.Count}"));
    }

    private static bool ShouldLogCatchUpBatchAtInformation(CatchUpBatchTelemetry telemetry) =>
        telemetry.TotalElapsedMs >= CatchUpInformationElapsedThresholdMs ||
        telemetry.PersistTriggered ||
        telemetry.FilteredCount > 0 ||
        (telemetry.RequestedMaxCount > 0 &&
         telemetry.FetchedCount > 0 &&
         telemetry.FetchedCount < telemetry.RequestedMaxCount &&
         telemetry.FetchedCount * 2 <= telemetry.RequestedMaxCount);

    private void LogCatchUpBatchSummary(string projectorName, CatchUpBatchTelemetry telemetry)
    {
        var logLevel = ShouldLogCatchUpBatchAtInformation(telemetry)
            ? LogLevel.Information
            : LogLevel.Debug;

        _logger.Log(
            logLevel,
            MultiProjectionLogEvents.CatchUpBatchSummary,
            "[{ProjectorName}] Catch-up batch summary. BatchNumber={BatchNumber}, StartPosition={StartPosition}, CurrentPosition={CurrentPosition}, LastAppliedPosition={LastAppliedPosition}, TargetPosition={TargetPosition}, RequestedMaxCount={RequestedMaxCount}, FetchedCount={FetchedCount}, FilteredCount={FilteredCount}, AppliedCount={AppliedCount}, PendingStreamEventsBefore={PendingStreamEventsBefore}, PendingStreamEventsAfter={PendingStreamEventsAfter}, ReadElapsedMs={ReadElapsedMs}, ApplyElapsedMs={ApplyElapsedMs}, PersistElapsedMs={PersistElapsedMs}, SafePromotionElapsedMs={SafePromotionElapsedMs}, TotalElapsedMs={TotalElapsedMs}, ReadSource={ReadSource}, ColdEventsRead={ColdEventsRead}, HotEventsRead={HotEventsRead}, ReachedColdSegmentBoundary={ReachedColdSegmentBoundary}, SegmentCount={SegmentCount}, PersistTriggered={PersistTriggered}, PersistReason={PersistReason}, PersistOutcome={PersistOutcome}, EventTypeSummary={EventTypeSummary}",
            projectorName,
            telemetry.BatchNumber,
            telemetry.StartPosition,
            telemetry.CurrentPosition,
            telemetry.LastAppliedPosition,
            telemetry.TargetPosition,
            telemetry.RequestedMaxCount,
            telemetry.FetchedCount,
            telemetry.FilteredCount,
            telemetry.AppliedCount,
            telemetry.PendingStreamEventsBefore,
            telemetry.PendingStreamEventsAfter,
            telemetry.ReadElapsedMs,
            telemetry.ApplyElapsedMs,
            telemetry.PersistElapsedMs,
            telemetry.SafePromotionElapsedMs,
            telemetry.TotalElapsedMs,
            telemetry.ReadSource,
            telemetry.ColdEventsRead,
            telemetry.HotEventsRead,
            telemetry.ReachedColdSegmentBoundary,
            telemetry.SegmentCount,
            telemetry.PersistTriggered,
            telemetry.PersistReason,
            telemetry.PersistOutcome,
            telemetry.EventTypeSummary);
    }

    private void ResetHybridCatchUpLogging()
    {
        _hybridCatchUpCheckLogged = false;
        _lastHybridReadBatchMetadata = null;
    }

    private static string? NormalizeSortableUniqueId(string? sortableUniqueId) =>
        ProjectionHeadStatusUtilities.NormalizeSortableUniqueId(sortableUniqueId);

    /// <summary>
    ///     Returns the event store used for catch-up reads.
    ///     Preference order:
    ///     1) Injected HybridEventStore when ServiceIdProvider matches grain ServiceId
    ///        (keeps cold + hot merge in one read path).
    ///     2) IEventStoreFactory-created ServiceId-scoped store when available.
    ///     3) Injected IEventStore fallback.
    ///     The result is cached for the grain's lifetime after first resolution.
    /// </summary>
    // Head reader for a bounded first query. It never resolves or caches the catch-up store on the grain turn:
    // when the store is not resolved yet, the thread-pool capture builds a read-only store for this one head read
    // from values captured here (the same choice GetCatchUpEventStore would make), so a slow or failing store
    // factory can neither block the caller nor touch grain state. Failures mean no trigger.
    private Func<Task<string>> CreateBoundedHeadReader()
    {
        if (_resolvedCatchUpEventStore is { } resolved) return () => resolved.GetLatestSortableUniqueIdAsync();
        var serviceId = GetIdentity().ServiceId;
        var injected = _eventStore;
        var factory = _eventStoreFactory;
        var provider = _serviceIdProvider;
        return () =>
        {
            IEventStore store = injected is HybridEventStore
                ? factory is not null && !string.Equals(provider.GetCurrentServiceId(), serviceId, StringComparison.Ordinal)
                    ? factory.CreateForService(serviceId)
                    : injected
                : factory?.CreateForService(serviceId) ?? injected;
            return store.GetLatestSortableUniqueIdAsync();
        };
    }

    private IEventStore GetCatchUpEventStore()
    {
        if (_resolvedCatchUpEventStore != null)
            return _resolvedCatchUpEventStore;

        // Ensure _serviceId is parsed from grain key before resolving catch-up store.
        GetIdentity();

        // When cold-event hybrid read is configured, keep using the injected IEventStore
        // so catch-up reads can merge cold segments + hot tail in one path.
        if (_eventStore is HybridEventStore)
        {
            var currentServiceId = _serviceIdProvider.GetCurrentServiceId();
            if (!string.Equals(currentServiceId, _serviceId, StringComparison.Ordinal))
            {
                if (_eventStoreFactory != null)
                {
                    _resolvedCatchUpEventStore = _eventStoreFactory.CreateForService(_serviceId);
                    _logger.LogWarning(
                        "[{ProjectorName}] ServiceIdProvider returned {CurrentServiceId}, but grain ServiceId is {GrainServiceId}. " +
                        "Using factory-created ServiceId-scoped store for catch-up.",
                        GetProjectorName(),
                        currentServiceId,
                        _serviceId);
                    return _resolvedCatchUpEventStore;
                }

                _logger.LogWarning(
                    "[{ProjectorName}] ServiceIdProvider returned {CurrentServiceId}, but grain ServiceId is {GrainServiceId}. " +
                    "Falling back to injected hybrid store because no factory is available.",
                    GetProjectorName(),
                    currentServiceId,
                    _serviceId);
            }

            _resolvedCatchUpEventStore = _eventStore;
            _logger.LogDebug(
                "[{ProjectorName}] Using injected hybrid event store for catch-up (cold + hot, ServiceId={ServiceId})",
                GetProjectorName(),
                _serviceId);
            return _resolvedCatchUpEventStore;
        }

        if (_eventStoreFactory != null)
        {
            _resolvedCatchUpEventStore = _eventStoreFactory.CreateForService(_serviceId);
            _logger.LogDebug(
                "[{ProjectorName}] Using factory-created event store for catch-up (ServiceId={ServiceId})",
                GetProjectorName(),
                _serviceId);
        }
        else
        {
            _resolvedCatchUpEventStore = _eventStore;
        }

        return _resolvedCatchUpEventStore;
    }

    public Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true, bool waitForCatchUp = false) =>
        GrainFailureTransport.PrepareAsync(GetStateCoreAsync(canGetUnsafeState, waitForCatchUp), () => ServiceProvider);

    private async Task<MultiProjectionState> GetStateCoreAsync(bool canGetUnsafeState, bool waitForCatchUp)
    {
        await EnsureInitializedAsync();

        if (_restoreRetirementFailed)
        {
            throw CreateRestoreRetirementFailure();
        }

        if (_host == null)
        {
            throw new InvalidOperationException("Projection host not initialized");
        }

        var rebuildBlock = await ResolveRebuildBeforeQueryAsync();
        if (rebuildBlock is not null)
        {
            throw rebuildBlock; // SEK-G18 #6 fail-closed while rebuild pending
        }

        var tombstoneBlock = TryTombstoneFailClosedBlock();
        if (tombstoneBlock is not null)
        {
            throw tombstoneBlock;
        }

        // Fails closed with the original head/read failure.
        await AwaitFirstQueryCatchUpAsync();

        await StartSubscriptionAsync();

        // Start catch-up in background (fire-and-forget, does not block)
        if (!ReloadBlocked) _ = CatchUpFromEventStoreAsync();

        // If waitForCatchUp is true, wait with timeout
        if (waitForCatchUp && _catchUpProgress.IsActive)
        {
            await WaitForCatchUpWithTimeoutAsync(TimeSpan.FromSeconds(30));
        }

        var queryHost = CaptureQueryHost();
        var state = await queryHost.GetStateAsync(canGetUnsafeState);

        // Enrich state with catch-up progress information
        return EnrichStateWithCatchUpProgress(state);
    }

    /// <summary>
    ///     Enrich the projection state with catch-up progress information.
    /// </summary>
    private MultiProjectionState EnrichStateWithCatchUpProgress(MultiProjectionState state)
    {
        if (!_catchUpProgress.IsActive)
        {
            return state;
        }

        // Calculate approximate progress percentage based on batches processed
        double? progressPercent = null;
        if (_catchUpProgress.BatchesProcessed > 0 && _eventsProcessed > 0)
        {
            var elapsed = DateTime.UtcNow - _catchUpProgress.StartTime;
            if (elapsed.TotalSeconds > 1)
            {
                // Estimate based on events per second and typical event counts
                // This is a rough estimate since we don't know total event count upfront
                var eventsPerSecond = _eventsProcessed / elapsed.TotalSeconds;
                if (eventsPerSecond > 0)
                {
                    // Use batches processed as a proxy for progress
                    // Typical large projection might have 100+ batches
                    progressPercent = Math.Min(99.0, _catchUpProgress.BatchesProcessed * 1.5);
                }
            }
        }

        return state with
        {
            IsCatchUpInProgress = true,
            CatchUpCurrentPosition = _catchUpProgress.CurrentPosition?.Value,
            CatchUpTargetPosition = _catchUpProgress.TargetPosition?.Value,
            CatchUpProgressPercent = progressPercent
        };
    }

    /// <summary>
    ///     Wait for catch-up to complete with a timeout.
    /// </summary>
    private async Task WaitForCatchUpWithTimeoutAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var checkInterval = TimeSpan.FromMilliseconds(500);

        while (_catchUpProgress.IsActive && DateTime.UtcNow < deadline)
        {
            await Task.Delay(checkInterval);
        }
    }

    /// <summary>
    ///     Feed the event delivery statistics. Development-time diagnostic only: it never throws and never
    ///     affects projection results. The statistics only read event ids, so the serialized events are wrapped
    ///     without deserializing their payloads.
    /// </summary>
    private void RecordEventDeliveries(IEnumerable<SerializableEvent> events, bool fromStream)
    {
        if (!_eventStatsEnabled) return;
        try
        {
            var deliveries = events.Select(e => new Event(
                DeliveryStatisticsPayload.Instance,
                e.SortableUniqueIdValue,
                e.EventPayloadName,
                e.Id,
                e.EventMetadata,
                e.Tags));
            if (fromStream)
            {
                _eventStats.RecordStreamBatch(deliveries);
            }
            else
            {
                _eventStats.RecordCatchUpBatch(deliveries);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[{ProjectorName}] Failed to record event delivery statistics", GetProjectorName());
        }
    }

    private sealed class DeliveryStatisticsPayload : IEventPayload
    {
        public static readonly DeliveryStatisticsPayload Instance = new();
    }

    /// <summary>
    ///     Get event delivery statistics for debugging
    /// </summary>
    public Task<EventDeliveryStatistics> GetEventDeliveryStatisticsAsync()
    {
        var snap = _eventStats.Snapshot();
        var stats = new EventDeliveryStatistics
        {
            TotalUniqueEvents = snap.totalUnique,
            TotalDeliveries = snap.totalDeliveries,
            DuplicateDeliveries = snap.duplicateDeliveries,
            EventsWithMultipleDeliveries = snap.eventsWithMultipleDeliveries,
            MaxDeliveryCount = snap.maxDeliveryCount,
            AverageDeliveryCount = snap.averageDeliveryCount,
            StreamUniqueEvents = snap.streamUnique,
            StreamDeliveries = snap.streamDeliveries,
            CatchUpUniqueEvents = snap.catchUpUnique,
            CatchUpDeliveries = snap.catchUpDeliveries,
            Message = snap.message
        };

        return Task.FromResult(stats);
    }

    // In-process timer tests park the actual capture and metadata write on either side of the external save.
    internal interface IPersistTestObserver
    {
        Task CapturingAsync();
        Task BeforeMetadataAsync();
        void TimerAttemptFinished();
    }

    private async Task<PersistCheckpoint> CapturePersistCheckpointAsync(string projectorName, IProjectionActorHost snapshotHost)
    {
        int? safeVersion = null;
        int? unsafeVersion = null;
        try
        {
            var (metadata, metadataFailure) = await TaskFailureCapture.CaptureAsync(snapshotHost.GetStateMetadataAsync(includeUnsafe: true));
            if (metadataFailure is null && metadata is not null)
            {
                safeVersion = metadata.SafeVersion;
                unsafeVersion = metadata.UnsafeVersion;
                var safeLastId = metadata.SafeLastSortableUniqueId ?? string.Empty;
                if (safeLastId.Length >= 20) safeLastId = safeLastId.Substring(0, 20);
                var unsafeLastId = metadata.UnsafeLastSortableUniqueId ?? string.Empty;
                if (unsafeLastId.Length >= 20) unsafeLastId = unsafeLastId.Substring(0, 20);
                _logger.LogDebug(
                    "[{ProjectorName}] Snapshot state - Safe: {SafeVersion} events @ {SafeLastId}, Unsafe: {UnsafeVersion} events @ {UnsafeLastId}",
                    projectorName,
                    metadata.SafeVersion,
                    FormatLogValue(safeLastId),
                    metadata.UnsafeVersion,
                    FormatLogValue(unsafeLastId));
            }
        }
        catch
        {
            // Metadata is best-effort for diagnostics and skip detection.
        }

        if (_multiProjectionStateStore is IPersistTestObserver observer) await observer.CapturingAsync();
        string? safeThresholdValue = null;
        DateTime? safeThresholdTime = null;
        try
        {
            var candidateSafeThreshold = snapshotHost.PeekCurrentSafeWindowThreshold();
            var safeThresholdId = new SortableUniqueId(candidateSafeThreshold);
            safeThresholdValue = candidateSafeThreshold;
            safeThresholdTime = safeThresholdId.GetDateTime();
        }
        catch
        {
            // Safe-threshold diagnostics are optional.
        }

        return new PersistCheckpoint(
            ProjectorVersion: snapshotHost.GetProjectorVersion(),
            SafePosition: await snapshotHost.GetSafeLastSortableUniqueIdAsync(),
            SafeVersion: safeVersion,
            UnsafeVersion: unsafeVersion,
            SafeThresholdValue: safeThresholdValue,
            SafeThresholdTime: safeThresholdTime);
    }

    private static void ClearDurableRebuildMarker(MultiProjectionGrainState s)
    {
        s.RebuildRequired = false;
        s.RebuildOffendingEventId = null;
        s.RebuildOffendingPosition = null;
    }

    private bool ShouldSkipPersistForUnchangedSafeCheckpoint(
        string projectorVersion,
        string? safePosition,
        int? safeVersion,
        bool snapshotHostClean)
    {
        // A clean host can repair a durable marker left behind by an earlier persist, even without new events.
        if (_stateStore.Committed is IRebuildMarkerState { RebuildRequired: true } &&
            snapshotHostClean)
        {
            return false;
        }

        if (_checkpointMutation is { PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true } &&
            snapshotHostClean && !_hostIsPristine)
        {
            return false;
        }

        if (!_skipPersistWhenSafeCheckpointUnchanged)
        {
            return false;
        }

        if (!string.Equals(_stateStore.Committed.ProjectorVersion, projectorVersion, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(_stateStore.Committed.LastSortableUniqueId ?? string.Empty, safePosition ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        if (safeVersion.HasValue)
        {
            return _stateStore.Committed.LastGoodSafeVersion > 0 && safeVersion.Value == _stateStore.Committed.LastGoodSafeVersion;
        }

        return true;
    }

    // SEK-G18 (#1086): the SafeWindowThreshold value to persist. When the safe checkpoint POSITION is unchanged versus the
    // committed checkpoint, the threshold is preserved VERBATIM (the last-persisted value, seeded from the restored record)
    // rather than recomputed from wall-clock — so a restart that writes zero new events persists an IDENTICAL threshold.
    // When the safe checkpoint advances, a fresh threshold is written and remembered.
    private string ResolvePersistedSafeWindowThreshold(PersistCheckpoint checkpoint)
    {
        var fresh = checkpoint.SafeThresholdValue ?? _host!.PeekCurrentSafeWindowThreshold();
        var safeUnchanged = string.Equals(
            _stateStore.Committed.LastSortableUniqueId ?? string.Empty,
            checkpoint.SafePosition ?? string.Empty,
            StringComparison.Ordinal);
        if (safeUnchanged && !string.IsNullOrEmpty(_lastPersistedSafeWindowThreshold))
        {
            return _lastPersistedSafeWindowThreshold;
        }
        _lastPersistedSafeWindowThreshold = fresh;
        return fresh;
    }

    private PersistAttempt? TryShortCircuitPersist(string projectorName, PersistCheckpoint checkpoint, bool snapshotHostClean)
    {
        // A conflict on a different write may already have refreshed the store. Do not report
        // a stale checkpoint as an unchanged success or short-circuit on its newer watermark.
        var current = (MultiProjectionGrainStateSnapshot)_stateStore.Committed;
        var tracked = _stateStore.Tracked;
        if (!tracked.SameCheckpoint(current) || !tracked.SameMarker(current) || !tracked.SameFault(current))
        {
            RejectStaleWriter(GrainStateWriteKind.Checkpoint);
            return PersistAttempt.Completed(false);
        }
        var lastGoodSafeVersion = current.LastGoodSafeVersion;
        if (checkpoint.SafeVersion.HasValue && lastGoodSafeVersion > 0 && checkpoint.SafeVersion.Value < lastGoodSafeVersion)
        {
            _lastError = $"Integrity guard blocked persist: safeVersion {checkpoint.SafeVersion.Value} < LastGoodSafeVersion {lastGoodSafeVersion}";
            _logger.LogError(
                MultiProjectionLogEvents.IntegrityGuardBlockedPersist,
                "BLOCKED persist: {ProjectorName} - safeVersion regression detected. Current={CurrentSafeVersion}, LastGood={LastGoodSafeVersion}. State will NOT be saved.",
                projectorName,
                checkpoint.SafeVersion.Value,
                lastGoodSafeVersion);
            _stateRestoreSource = StateRestoreSource.Failed;
            return PersistAttempt.Completed(false);
        }

        if (!ShouldSkipPersistForUnchangedSafeCheckpoint(
                checkpoint.ProjectorVersion,
                checkpoint.SafePosition,
                checkpoint.SafeVersion,
                snapshotHostClean))
        {
            return null;
        }

        _lastError = null;
        _logger.LogDebug(
            "[{ProjectorName}] Skipping persistence because the safe checkpoint is unchanged (ProjectorVersion={ProjectorVersion}, SafeVersion={SafeVersion}, SafePosition={SafePosition})",
            projectorName,
            checkpoint.ProjectorVersion,
            checkpoint.SafeVersion,
            FormatLogValue(checkpoint.SafePosition));
        return PersistAttempt.Completed(true);
    }

    // SEK-G18 #2: the persisted EventsProcessed is the SAFE-checkpoint count (events reflected in the safe state at
    // SafePosition), NOT the total served count. The external record's LastSortableUniqueId is the safe position, so its
    // EventsProcessed must be the matching safe count: on restore _eventsProcessed is seeded from it (the safe baseline)
    // and the exclusive catch-up from the safe position re-adds the still-unsafe + new events exactly once (no double
    // count). SafeVersion is best-effort metadata; fall back to _eventsProcessed when it is unavailable.
    private long ResolveSafeEventsProcessed(PersistCheckpoint checkpoint) =>
        checkpoint.SafeVersion is { } safeVersion ? safeVersion : _eventsProcessed;

    private async Task<bool> CanSaveToExternalStoreAsync(
        string projectorName,
        string projectorVersion,
        long localSafeEventsProcessed,
        IProjectionActorHost snapshotHost)
    {
        if (_multiProjectionStateStore is null)
        {
            return false;
        }

        if (IsStaleCheckpointHost(snapshotHost)) return false;
        var (latestRecordOrNull, latestFailure) = await TaskFailureCapture.CaptureAsync(
            _multiProjectionStateStore.GetLatestForVersionAsync(projectorName, projectorVersion));
        // A concurrent persist can mark this host while the read is in flight. This is a deliberate skip,
        // not a store-ahead/read-failure Warning, and must not build or upload another stale snapshot.
        if (IsStaleCheckpointHost(snapshotHost)) return false;
        if (latestFailure is not null)
        {
            _lastError = $"External store read failed: {latestFailure.Message}";
            _logger.LogWarning(
                "Skip external store save: failed to read latest state for {ProjectorName} v{ProjectorVersion}.",
                projectorName,
                projectorVersion);
            return false;
        }

        // Compare SAFE count vs SAFE count: the external record's EventsProcessed is the count at its safe position, and
        // localSafeEventsProcessed is ours. (A legacy record persisted with the old total count is >= its safe count, so
        // the comparison is at worst conservatively skip-biased against a legacy peer — never a stale overwrite.)
        var orderedTombstoneRebuild = _orderedRebuildFromFreshHost &&
            _checkpointMutation is { IsCapable: true, PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true } &&
            _checkpointMutation.AdoptedSlot.Record is { } adoptedRecord &&
            string.Equals(adoptedRecord.ProjectorName, projectorName, StringComparison.Ordinal) &&
            string.Equals(adoptedRecord.ProjectorVersion, projectorVersion, StringComparison.Ordinal) &&
            latestRecordOrNull is not null && latestRecordOrNull == adoptedRecord;
        if (!orderedTombstoneRebuild &&
            latestRecordOrNull is { } latestRecord &&
            latestRecord.EventsProcessed > localSafeEventsProcessed)
        {
            _lastError = $"External store has newer safe state ({latestRecord.EventsProcessed}) than local ({localSafeEventsProcessed})";
            _logger.LogWarning(
                "Skip external store save: latest safe EventsProcessed {LatestEvents} > local {LocalEvents} for {ProjectorName} v{ProjectorVersion}.",
                latestRecord.EventsProcessed,
                localSafeEventsProcessed,
                projectorName,
                projectorVersion);
            return false;
        }

        return true;
    }

    private async Task<bool> RetireIntegrityWatermarkAsync(
        string projectorName, string failureReason, CancellationToken cancellationToken)
    {
        var baseline = _stateStore.Committed;
        var watermarkCleared = false;
        try
        {
            ThrowIfRestoreCancelled(cancellationToken);
            var outcome = await WriteWithRetryAsync(
                GrainStateWriteKind.MetadataMaintenance,
                s =>
                {
                    ThrowIfRestoreCancelled(cancellationToken);
                    s.LastGoodSafeVersion = 0;
                    s.LastGoodPayloadBytes = 0;
                    s.LastGoodOriginalSizeBytes = 0;
                    s.LastGoodEventsProcessed = 0;
                });

            watermarkCleared = outcome == GrainStateWriteOutcome.Committed;
            ThrowIfRestoreCancelled(cancellationToken);
            if (outcome == GrainStateWriteOutcome.Committed)
            {
                // The external record was positively obtained but could not become a host snapshot. Invalidate that
                // derived record before the ordered rebuild. A fresh-host rebuild may save below a tombstoned record's
                // old count using the exact tombstone CAS token. The authoritative event stream remains untouched.
                ThrowIfRestoreCancelled(cancellationToken);
                await InvalidateExternalDerivedSnapshotAsync(cancellationToken);
                ThrowIfRestoreCancelled(cancellationToken);
                _retiredWatermarkAwaitingFreshSafeCheckpoint = true;
                _logger.LogWarning(
                    "[{ProjectorName}] Integrity watermark retired after known-present snapshot restore failure. "
                    + "Failure={FailureReason}",
                    projectorName,
                    failureReason);
                return true;
            }

            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            _lastError = $"Integrity watermark retirement was not committed: {outcome}";
            _logger.LogError(
                "[{ProjectorName}] Integrity watermark retirement failed; no durable checkpoint was committed. "
                + "Outcome={Outcome}, Failure={FailureReason}",
                projectorName,
                outcome,
                failureReason);
            return false;
        }
        catch (Exception ex)
        {
            if (watermarkCleared && (cancellationToken.IsCancellationRequested || IsRestoreCancellation(ex)))
            {
                // The invalidation read can outlive activation. Undo the metadata retirement before failing activation;
                // the coordinator checks cancellation before mutating the external checkpoint.
                await WriteWithRetryAsync(GrainStateWriteKind.MetadataMaintenance, s =>
                {
                    s.LastGoodSafeVersion = baseline.LastGoodSafeVersion;
                    s.LastGoodPayloadBytes = baseline.LastGoodPayloadBytes;
                    s.LastGoodOriginalSizeBytes = baseline.LastGoodOriginalSizeBytes;
                    s.LastGoodEventsProcessed = baseline.LastGoodEventsProcessed;
                });
            }
            ThrowIfRestoreCancelled(cancellationToken, ex);
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            _lastError = $"Integrity watermark retirement failed: {ex.Message}";
            _logger.LogError(
                ex,
                "[{ProjectorName}] Integrity watermark retirement failed; no durable checkpoint was committed. "
                + "Failure={FailureReason}",
                projectorName,
                failureReason);
            return false;
        }
    }

    private InvalidOperationException CreateRestoreRetirementFailure() =>
        new($"Projection activation halted because integrity watermark retirement did not commit: {_activationFailureReason}");

    private async Task<StreamingExternalStorePersistResult> SaveStreamingSnapshotToExternalStoreAsync(
        string projectorName,
        PersistCheckpoint checkpoint,
        string filePath,
        long tempFileSize,
        IProjectionActorHost snapshotHost)
    {
        if (_multiProjectionStateStore is null)
        {
            return new StreamingExternalStorePersistResult(true, 0);
        }

        var uploadStartMs = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!await CanSaveToExternalStoreAsync(projectorName, checkpoint.ProjectorVersion, ResolveSafeEventsProcessed(checkpoint), snapshotHost))
        {
            _logger.LogDebug("[{ProjectorName}] External store save skipped (store ahead or read failed)", projectorName);
            return new StreamingExternalStorePersistResult(
                ExternalStoreSaved: false,
                UploadElapsedMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(uploadStartMs).TotalMilliseconds,
                BlockedByFault: IsStaleCheckpointHost(snapshotHost));
        }

        var writeRequest = new MultiProjectionStateWriteRequest(
            ProjectorName: projectorName,
            ProjectorVersion: checkpoint.ProjectorVersion,
            PayloadType: typeof(SerializableMultiProjectionStateEnvelope).FullName!,
            LastSortableUniqueId: checkpoint.SafePosition ?? string.Empty,
            EventsProcessed: ResolveSafeEventsProcessed(checkpoint),
            IsOffloaded: false,
            OffloadKey: null,
            OffloadProvider: null,
            OriginalSizeBytes: tempFileSize,
            CompressedSizeBytes: tempFileSize,
            SafeWindowThreshold: ResolvePersistedSafeWindowThreshold(checkpoint),
            CreatedAt: _stateStore.Committed.LastPersistTime == default
                ? DateTime.UtcNow
                : _stateStore.Committed.LastPersistTime,
            UpdatedAt: DateTime.UtcNow,
            BuildSource: "GRAIN_STREAM",
            BuildHost: Environment.MachineName);

        using var uploadStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var saveResult = await UpsertExternalStateCoordinatedAsync(
            writeRequest,
            uploadStream,
            snapshotHost,
            _injectedActorOptions?.MaxSnapshotSerializedSizeBytes ?? 2 * 1024 * 1024);
        if (saveResult.Failure is { } saveFailure)
        {
            // A fault-block is a deliberate skip, not a store failure: log it as such and never report saved.
            if (saveFailure is ExternalPersistenceBlockedByFaultException or ExternalPersistenceBlockedByStaleHostException)
            {
                _logger.LogDebug(
                    "[{ProjectorName}] External store save skipped: {Reason}",
                    projectorName, saveFailure.Message);
            }
            else
            {
                _lastError = $"External store save failed: {saveFailure.Message}";
                _logger.LogWarning("[{ProjectorName}] {LastError}", projectorName, _lastError);
            }

            return new StreamingExternalStorePersistResult(
                ExternalStoreSaved: false,
                UploadElapsedMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(uploadStartMs).TotalMilliseconds,
                BlockedByFault: saveFailure is ExternalPersistenceBlockedByFaultException or ExternalPersistenceBlockedByStaleHostException);
        }

        return new StreamingExternalStorePersistResult(
            ExternalStoreSaved: true,
            UploadElapsedMs: (long)System.Diagnostics.Stopwatch.GetElapsedTime(uploadStartMs).TotalMilliseconds);
    }

    public Task<MultiProjectionCatchUpStatus> GetCatchUpStatusAsync()
    {
        var status = new MultiProjectionCatchUpStatus(
            _catchUpProgress.IsActive,
            _catchUpProgress.CurrentPosition?.Value,
            _catchUpProgress.TargetPosition?.Value,
            _catchUpProgress.BatchesProcessed,
            _catchUpProgress.ConsecutiveEmptyBatches,
            _catchUpProgress.StartTime,
            _catchUpProgress.LastAttempt,
            PendingStreamCount);
        return Task.FromResult(status);
    }

    public async Task<MultiProjectionHeadStatusSnapshot> GetProjectionHeadStatusAsync()
    {
        await EnsureInitializedAsync();

        var (_, projectorName, _) = GetIdentity();
        var projectorVersion = _stateStore.Committed.ProjectorVersion;
        ProjectionHeadStatus? hostStatus = null;

        if (_host != null)
        {
            hostStatus = await _host.GetProjectionHeadStatusAsync();
            projectorName = ProjectionHeadStatusUtilities.EnsureProjectorNameConsistency(
                projectorName,
                hostStatus.ProjectorName);
            if (!string.IsNullOrWhiteSpace(hostStatus.ProjectorVersion))
            {
                projectorVersion = hostStatus.ProjectorVersion;
            }
        }

        var currentPosition = hostStatus?.Current;
        var consistentPosition = hostStatus?.Consistent;
        var catchUpStatus = hostStatus?.CatchUp;
        var currentLastSortableUniqueId = NormalizeSortableUniqueId(currentPosition?.LastSortableUniqueId)
            ?? NormalizeSortableUniqueId(_catchUpProgress.CurrentPosition?.Value)
            ?? NormalizeSortableUniqueId(_stateStore.Committed.LastSortableUniqueId);
        var consistentLastSortableUniqueId = NormalizeSortableUniqueId(consistentPosition?.LastSortableUniqueId)
            ?? NormalizeSortableUniqueId(_stateStore.Committed.LastSortableUniqueId);

        return new MultiProjectionHeadStatusSnapshot(
            ProjectorName: projectorName,
            ProjectorVersion: projectorVersion,
            CurrentEventVersion: currentPosition?.EventVersion ?? consistentPosition?.EventVersion ?? _stateStore.Committed.LastGoodSafeVersion,
            CurrentLastSortableUniqueId: currentLastSortableUniqueId,
            ConsistentEventVersion: consistentPosition?.EventVersion ?? _stateStore.Committed.LastGoodSafeVersion,
            ConsistentLastSortableUniqueId: consistentLastSortableUniqueId,
            IsCatchUpInProgress: _catchUpProgress.IsActive || catchUpStatus?.IsInProgress == true,
            CatchUpCurrentSortableUniqueId: NormalizeSortableUniqueId(_catchUpProgress.CurrentPosition?.Value)
                ?? NormalizeSortableUniqueId(catchUpStatus?.CurrentSortableUniqueId),
            CatchUpTargetSortableUniqueId: NormalizeSortableUniqueId(_catchUpProgress.TargetPosition?.Value)
                ?? NormalizeSortableUniqueId(catchUpStatus?.TargetSortableUniqueId)
                ?? currentLastSortableUniqueId,
            PendingStreamEventCount: PendingStreamCount > 0
                ? PendingStreamCount
                : catchUpStatus?.PendingStreamEventCount ?? 0);
    }

    /// <summary>
    ///     Get health status for monitoring and diagnostics.
    ///     This method is safe to call even before initialization completes.
    /// </summary>
    public Task<MultiProjectionHealthStatus> GetHealthStatusAsync()
    {
        // Safe access - return defaults if not initialized
        var lastPersistTime = _stateStore.Committed.LastPersistTime;
        var lastSortableUniqueId = _stateStore.Committed.LastSortableUniqueId;
        var pendingCount = PendingStreamCount;
        var isCatchUpActive = _catchUpProgress?.IsActive ?? false;

        return Task.FromResult(new MultiProjectionHealthStatus(
            IsInitialized: _isInitialized,
            HasProjectionActor: _host != null,
            EventsProcessed: _eventsProcessed,
            LastError: _lastError,
            IsCatchUpActive: isCatchUpActive,
            LastPersistTime: lastPersistTime == default ? null : lastPersistTime,
            LastSortableUniqueId: lastSortableUniqueId,
            PendingStreamEvents: pendingCount,
            StateRestoredAt: _stateRestoredAt,
            StateRestoreSource: _stateRestoreSource,
            IsHealthy: _activationHealthy
        ));
    }

    public Task<string> GetSnapshotJsonAsync(bool canGetUnsafeState = true) =>
        GrainFailureTransport.PrepareAsync(GetSnapshotJsonCoreAsync(canGetUnsafeState), () => ServiceProvider);

    private async Task<string> GetSnapshotJsonCoreAsync(bool canGetUnsafeState)
    {
        await EnsureInitializedAsync();

        if (_restoreRetirementFailed)
        {
            throw CreateRestoreRetirementFailure();
        }

        if (_host == null)
        {
            throw new InvalidOperationException("Projection host not initialized");
        }

        var rebuildBlock = await ResolveRebuildBeforeQueryAsync();
        if (rebuildBlock is not null)
        {
            throw rebuildBlock; // SEK-G18 #6 fail-closed while rebuild pending
        }

        var tombstoneBlock = TryTombstoneFailClosedBlock();
        if (tombstoneBlock is not null)
        {
            throw tombstoneBlock;
        }

        // Fails closed with the original head/read failure.
        await AwaitFirstQueryCatchUpAsync();

        var queryHost = CaptureQueryHost();
        if (queryHost is NativeProjectionActorHost native && ReloadBlocked)
            return await native.ReadLatchedStateJsonAsync(canGetUnsafeState);

        await using var snapshotStream = new MemoryStream();
        await queryHost.WriteSnapshotToStreamAsync(
            snapshotStream,
            canGetUnsafeState,
            CancellationToken.None);

        snapshotStream.Position = 0;
        using var reader = new StreamReader(snapshotStream, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    /// <inheritdoc />
    public async Task AddEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true)
    {
        var blockedOnArrival = UsesExternalValues && ReloadBlocked;
        await EnsureInitializedAsync();
        using var applyLease = await EnterApplyAsync();
        if (UsesExternalValues && (await HandleExternalDeliveryAsync(events) || blockedOnArrival))
        {
            throw Unavailable();
        }

        if (_restoreRetirementFailed)
        {
            throw CreateRestoreRetirementFailure();
        }

        if (_host == null)
        {
            throw new InvalidOperationException("Projection host not initialized");
        }

        // Track event deliveries as well for events coming from the EventStore catch-up
        // so that delivery statistics include both stream and catch-up paths.
        RecordEventDeliveries(events, fromStream: false);
        if (UsesExternalValues && BufferDirectDeliveries)
        {
            await EnqueuePendingStreamEventsAsync(events, _catchUpProgress.CurrentPosition);
            return;
        }

        // Filter out already processed events to prevent double counting
        var newEvents = events.Where(IsNewDelivery).ToList();

        if (newEvents.Count > 0)
        {
            var deliveryHost = _host;
            var applied = await ApplyHostEventsAsync(newEvents, finishedCatchUp);
            if (IsStaleCheckpointHost(deliveryHost)) return;
            _eventsProcessed += applied;

            var lastApplied = newEvents
                .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
                .Last()
                .SortableUniqueIdValue;
            MarkProjectionStatusDirty(lastApplied, applied > 0 ? lastApplied : null);

            // Mark events as processed
            foreach (var ev in newEvents)
            {
                TrackProcessedEventId(ev.Id);
            }

            if (newEvents.Count > 0)
            {
                _lastEventTime = DateTime.UtcNow;
            }

            await RebuildProjectionIfSignaledAsync("AddEventsAsync");
        }
    }

    // SEK-G18: the dual-state accessor signals RebuildRequired when a live event promoted to safe OUT of global
    // SortableUniqueId order versus the held safe head — which the incremental (compacted-baseline) path cannot reorder.
    // The single mandated remedy is a full ordered rebuild from the authoritative event store. NOT the G14 fault path —
    // that is reserved for failures OF the rebuild itself.
    private async Task RebuildProjectionIfSignaledAsync(string observingPath)
    {
        if (_host is IRebuildSignalingHost { RebuildRequired: true })
        {
            await TriggerDurableFullRebuildAsync(observingPath);
        }
    }

    // SEK-G18 #6: durably establish the rebuild BEFORE discarding the live host. First arm the first-query barrier so no
    // query can serve the stale pre-rebuild payload; then, inside the single-writer gate, invalidate the derived EXTERNAL
    // snapshot (beforeWrite) and clear the persisted grain-state checkpoint copy-on-write. Only after that durable clear
    // commits is the live host recreated and the barrier re-armed, so the next state/scalar/list query synchronously
    // replays the full ordered history from the authoritative store before it can answer. A process/silo loss at ANY point
    // after the external snapshot is invalidated leaves a fresh activation with no snapshot to restore, forcing the same
    // full replay. If the durable transition itself fails, the barrier stays armed and the live host keeps RebuildRequired,
    // so queries remain fail-closed and the next apply/query retries — never a stale success. The authoritative store is
    // read in SortableUniqueId order, so the from-beginning replay does not re-trip the guard; a poison event on replay
    // establishes the G14 persisted fault via the existing per-event boundary.
    private async Task TriggerDurableFullRebuildAsync(string observingPath = "stream/batch processing")
    {
        if (_stateSuperseded) return;
        var signal = _host as IRebuildSignalingHost;
        if (!_rebuildWarningLogged)
        {
            _logger.LogWarning(
                MultiProjectionLogEvents.RuntimeFullRebuildRequired,
                "Runtime full rebuild required: {ProjectorName}, OffendingEventId={OffendingEventId}, OffendingPosition={OffendingPosition}, Reason={Reason}, SafeHeadPosition={SafeHeadPosition}, SafeHeadEventId={SafeHeadEventId}, SignalTimeUtc={SignalTimeUtc}, ObservingPath={ObservingPath}, EventsProcessed={EventsProcessed}",
                GetProjectorName(), signal?.RebuildOffendingEventId, signal?.RebuildOffendingPosition,
                signal?.RebuildReason, signal?.RebuildSafeHeadPosition, signal?.RebuildSafeHeadEventId,
                signal?.RebuildSignaledAtUtc, observingPath, _eventsProcessed);
            _rebuildWarningLogged = true;
        }
        // A pre-existing fault remains the durable fail-closed authority.
        if (_isDeactivating && (_projectionFault is not null || _host?.CurrentFault is not null ||
            !string.IsNullOrEmpty(_stateStore.Committed.FaultMessage)))
        {
            // Keep a committed fault as is. A fault held only in memory (its earlier write failed) is persisted now,
            // so the next activation stays fail-closed instead of restoring the old checkpoint.
            if (string.IsNullOrEmpty(_stateStore.Committed.FaultMessage) &&
                (_projectionFault ?? _host?.CurrentFault) is { } pendingFault)
            {
                try
                {
                    await WriteWithRetryAsync(
                        GrainStateWriteKind.FaultDescriptor, s => WriteFaultIntoState(s, pendingFault));
                }
                catch (Exception ex)
                {
                    _lastError = $"Projection fault persist on deactivation failed: {ex.Message}";
                }
            }
            return;
        }
        await CatchUpProductionTestHooks.PublishAsync(
            CatchUpProductionHookPoint.RebuildRequiredDetected,
            new CatchUpProductionObservation(_serviceId, GetProjectorName(), _catchUpProgress.StartLease, _catchUpProgress.CurrentPosition));
        // Block queries in THIS activation before touching any durable state.
        _firstQueryGate.Arm();

        // SEK-G20: capture the FULL offending-event context (id + position) behind the rebuild signal BEFORE the host is
        // recreated (which clears it). It is written into the durable marker, and — on a non-capable store — into the G14
        // fault descriptor for the fail-closed fallback.
        var offendingEventId = (_host as IRebuildSignalingHost)?.RebuildOffendingEventId;
        var offendingPosition = (_host as IRebuildSignalingHost)?.RebuildOffendingPosition;

        // External recovery can precede any host rebuild signal. Preserve a usable operator reset token.
        if (UsesExternalValues && _failedMinimum != null && string.IsNullOrEmpty(offendingPosition))
        {
            offendingPosition = _failedMinimum;
            offendingEventId = _failedMinimumId.ToString();
        }

        // SEK-G20 FAIL-CLOSED FALLBACK: a retrograde rebuild against an EXTERNAL store that does NOT support the
        // generation/tombstone CAS cannot be made cross-cluster safe (a peer's unconditional write could re-contaminate).
        // Rather than silently rebuild (the G18 single-cluster behavior, unsafe when the store is shared), enter the G14
        // persisted-fault path with FULL context so the projection fails closed and an operator reset is required.
        if (_multiProjectionStateStore is not null && _checkpointMutation is { IsCapable: false })
        {
            var fault = new ProjectionFaultDescriptor(
                EventId: Guid.TryParse(offendingEventId, out var oid) ? oid : Guid.Empty,
                EventType: string.Empty,
                ProjectorName: GetProjectorName(),
                Position: offendingPosition ?? string.Empty,
                Message: "SEK-G20: a retrograde full rebuild is required but the checkpoint store does not support the "
                    + "generation/tombstone CAS capability; failing closed (operator reset required) rather than risk a "
                    + "cross-cluster stale re-contamination.",
                FaultedAtUtc: DateTime.UtcNow.Ticks);
            _projectionFault = fault;
            try
            {
                await WriteWithRetryAsync(GrainStateWriteKind.FaultDescriptor, s => WriteFaultIntoState(s, fault));
            }
            catch (Exception ex)
            {
                _lastError = $"Projection non-capable-store rebuild fault persist failed: {ex.Message}";
            }
            if (!_stateSuperseded) PinFaultedActivation();
            _firstQueryGate.Arm();
            return;
        }

        await CommitFullRebuildAsync(offendingEventId, offendingPosition, requested: false);
    }

    public Task RebuildFromEventsAsync() =>
        GrainFailureTransport.PrepareAsync(RebuildFromEventsCoreAsync(), () => ServiceProvider);

    private async Task<bool> RebuildFromEventsCoreAsync()
    {
        await EnsureInitializedAsync();
        using var lease = await EnterApplyAsync();
        EnsureOperatorRebuildAllowed();
        await CommitFullRebuildAsync(null, null, requested: true);
        return true;
    }

    // Ordinary stream applies can establish a fault during any provider await. Only a token reset may clear it.
    private void EnsureOperatorRebuildAllowed()
    {
        if (HasLiveProjectionFault || _stateStore.Committed.FaultEventId != null ||
            !string.IsNullOrEmpty(_stateStore.Committed.FaultMessage))
            throw new InvalidOperationException("Projection faulted. Use ResetProjectionFaultAsync first.");
        if (_host is null || ReloadBlocked || _stateSuperseded || _isDeactivating || _restoreRetirementFailed)
            throw new InvalidOperationException("Projection unavailable for rebuild.");
    }

    private async Task CommitFullRebuildAsync(string? offendingEventId, string? offendingPosition, bool requested)
    {
        if (requested) _operatorMarkerHost = _host;
        // (1) FAIL-FIRST durable marker: commit RebuildRequired=true to grain state BEFORE the external snapshot is
        //     touched. A process/silo loss AFTER this commit is safe — a fresh activation observes the marker (checked
        //     before restore) and forces a full ordered replay even though the external snapshot is still intact. If the
        //     marker commit fails, the external snapshot is NOT invalidated (nothing half-done): pin the activation so it
        //     does not deactivate into a crash window, keep the barrier armed and the live host's RebuildRequired set, and
        //     the next apply/query retries.
        GrainStateWriteOutcome markerOutcome;
        try
        {
            markerOutcome = await WriteWithRetryAsync(
                GrainStateWriteKind.RebuildMarker,
                s =>
                {
                    s.RebuildRequired = true;
                    s.RebuildOffendingEventId = offendingEventId;
                    s.RebuildOffendingPosition = offendingPosition;
                }, guard: requested ? OperatorGuard : null);
            if (requested && markerOutcome == GrainStateWriteOutcome.Committed) FenceCheckpointHost();
        }
        catch (Exception ex)
        {
            if (requested) throw;
            _markerPinned = true;
            _lastError = $"Projection rebuild marker persist failed: {ex.Message}";
            PinFaultedActivation();
            _firstQueryGate.Arm();
            return;
        }
        finally
        {
            if (requested) _operatorMarkerHost = null;
        }

        if (requested)
        {
            EnsureOperatorRebuildAllowed();
            if (markerOutcome != GrainStateWriteOutcome.Committed)
                throw new InvalidOperationException("Projection rebuild marker was not committed.");
        }
        if (markerOutcome != GrainStateWriteOutcome.Committed) return;
        if (_markerPinned) ReleaseStatePin();
        _lastError = null;

        // Deactivation only establishes the obligation; the next activation owns the replay.
        if (_isDeactivating) return;

        // (2) Marker is durable. Invalidate the derived EXTERNAL snapshot and clear the derived checkpoint (the marker
        //     STAYS true — a failure here still leaves a durable rebuild requirement, so a crash rebuilds correctly).
        try
        {
            if (await WriteWithRetryAsync(GrainStateWriteKind.OperatorReset, ResetDerivedStateForFullRebuild,
                    guard: requested ? OperatorGuard : null,
                    beforeWrite: () => InvalidateExternalDerivedSnapshotAsync(requireConfirmed: requested))
                != GrainStateWriteOutcome.Committed)
            {
                if (requested)
                {
                    EnsureOperatorRebuildAllowed();
                    throw new InvalidOperationException("Projection checkpoint clear was not committed.");
                }
                return;
            }
        }
        catch (Exception ex)
        {
            _lastError = $"Projection rebuild external/checkpoint clear failed: {ex.Message}";
            _firstQueryGate.Arm();
            if (requested) throw;
            return; // marker durable; the barrier stays armed and a retry / fresh activation completes the rebuild.
        }

        if (requested) EnsureOperatorRebuildAllowed();
        // (3) Recreate the live host + re-arm the barrier so the next state/scalar/list query synchronously replays the
        //     full ordered history from the authoritative store before it can answer. The durable marker is cleared only
        //     after the rebuilt checkpoint is durably committed (in the persist path).
        RecreateHostForFullRebuild();
        ArmBoundedFullReplayEpisode();
        _orderedRebuildFromFreshHost =
            _checkpointMutation is { IsCapable: true, PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true };
        if (requested)
        {
            await InitiateCatchUpIfNeeded(forceFull: true);
            EnsureOperatorRebuildAllowed();
        }

        bool OperatorGuard(IReadOnlyMultiProjectionGrainState committed)
        {
            EnsureOperatorRebuildAllowed();
            return committed.FaultEventId is null && string.IsNullOrEmpty(committed.FaultMessage);
        }
    }

    // SEK-G18 #6: called at the start of EVERY state/scalar/list query, before the first-query barrier. If the live host is
    // signalling RebuildRequired, drive the durable transition. On marker-commit success the host is recreated (live
    // RebuildRequired cleared) and this returns null so the query proceeds into the barrier's full ordered replay. While
    // the marker store write keeps failing, the live host retains RebuildRequired and this returns a fail-closed error so
    // the query NEVER serves the stale pre-rebuild payload — the activation stays pinned (no discard/deactivation) and the
    // external snapshot is untouched, and the next query retries. (option (c): a marker-commit failure plus a simultaneous
    // hard crash is the documented known residual.)
    private async Task<Exception?> ResolveRebuildBeforeQueryAsync()
    {
        if (ReloadBlocked)
            return _externalRebuild || _needDurableRebuild || HasPendingDurableRebuildObligation()
                ? CreateTombstoneRebuildPendingException() : StaleCheckpointBlock();
        // Preserve the durable runtime rebuild, including a stale host's own retrograde invalidation.
        if (_host is IRebuildSignalingHost { RebuildRequired: true })
        {
            using var lease = await EnterApplyAsync();
            if (!ReloadBlocked && _host is IRebuildSignalingHost { RebuildRequired: true })
                await TriggerDurableFullRebuildAsync("query");
        }
        else if (IsStaleCheckpointHost(_host) && !ExternalPersistenceBlockedByFault() && _projectionFault is null)
        {
            var staleHost = _host;
            // A read already in flight owns this gate through apply and completion persist. Let it finish on
            // the stale host before resetting any progress or replacing the host; release before the query barrier.
            await using (await _catchUpExecutionGate.EnterAsync())
            {
                using var lease = await EnterApplyAsync();
                if (!ReloadBlocked && ReferenceEquals(_host, staleHost) && IsStaleCheckpointHost(_host) &&
                    _host is not IRebuildSignalingHost { RebuildRequired: true } &&
                    !ExternalPersistenceBlockedByFault() && _projectionFault is null)
                {
                    _firstQueryGate.Arm();
                    try
                    {
                        var outcome = await WriteWithRetryAsync(
                            GrainStateWriteKind.OperatorReset, ResetDerivedStateForFullRebuild);
                        if (outcome != GrainStateWriteOutcome.Committed)
                            throw new InvalidOperationException("Projection rebuild checkpoint clear was not committed.");
                        // Interleaved timer work (e.g. the buffer flush) may have faulted the stale host while the write
                        // was awaited. A fault keeps its G14 operator-reset semantics, so never discard it here.
                        if (ReferenceEquals(_host, staleHost) && _host?.CurrentFault is null &&
                            !ExternalPersistenceBlockedByFault() && _projectionFault is null)
                        {
                            RecreateHostForFullRebuild();
                            ArmBoundedFullReplayEpisode();
                            _orderedRebuildFromFreshHost =
                                _checkpointMutation is { IsCapable: true, PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true };
                        }
                    }
                    catch (Exception ex)
                    {
                        _lastError = $"Projection rebuild external/checkpoint clear failed: {ex.Message}";
                        _firstQueryGate.Arm();
                    }
                }
            }
            if (_host is IRebuildSignalingHost { RebuildRequired: true })
            {
                using var lease = await EnterApplyAsync();
                if (!ReloadBlocked && _host is IRebuildSignalingHost { RebuildRequired: true })
                    await TriggerDurableFullRebuildAsync("query");
            }
        }

        if (_host is IRebuildSignalingHost { RebuildRequired: true } &&
            _projectionFault is { } fault && _stateStore.Committed.FaultEventId == fault.EventId.ToString())
            return new SekibanProjectionFaultException(fault);

        if (_host is IRebuildSignalingHost { RebuildRequired: true } ||
            (IsStaleCheckpointHost(_host) && !ExternalPersistenceBlockedByFault() && _projectionFault is null))
        {
            return new InvalidOperationException(
                MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix + " the durable rebuild marker is not yet committed, so the query fails "
                + "closed rather than serve a stale pre-rebuild result.");
        }

        return null;
    }

    public async Task<MultiProjectionGrainStatus> GetStatusAsync()
    {
        var currentPosition = _liveLastPosition;
        // Replay batches are provisional until CompleteCatchUp drains pending receipts and
        // finishes promotion. Keep reporting the restored count while the timer probes the tail.
        var replaying = BufferDuringRecovery;
        var isCaughtUp = _orleansStreamHandle != null && !replaying && !ReloadBlocked && !_retryExternalReplay;

        long stateSize = 0;
        long safeStateSize = 0;
        long unsafeStateSize = 0;
        if (_host != null)
        {
            try
            {
                unsafeStateSize = _host.EstimateStateSizeBytes(includeUnsafeDetails: true);
                safeStateSize = _host.EstimateStateSizeBytes(includeUnsafeDetails: false);
                stateSize = safeStateSize; // Backward-compatible: report safe payload size in StateSize
                var projectorName = GetProjectorName();
                _logger.LogDebug(
                    "[{ProjectorName}] State size - Safe: {SafeBytes:N0} bytes, Unsafe: {UnsafeBytes:N0} bytes, Events: {EventsProcessed:N0}",
                    projectorName,
                    safeStateSize,
                    unsafeStateSize,
                    _eventsProcessed);
            }
            catch
            {
                // Ignore errors when estimating size during status fetch
            }
        }

        return new MultiProjectionGrainStatus(
            GetProjectorName(),
            _orleansStreamHandle != null,
            isCaughtUp,
            currentPosition,
            replaying ? _restoredEventsProcessed : _eventsProcessed,
            _lastEventTime,
            DateTime.UtcNow,
            stateSize,
            safeStateSize,
            unsafeStateSize,
            !string.IsNullOrEmpty(_lastError),
            _lastError,
            TombstoneFailClosedPending,
            _catchUpProgress.IsActive,
            _catchUpProgress.BatchesProcessed,
            _firstQueryGate.IsPending,
            _catchUpProgress.TargetPosition?.Value,
            LastBackgroundCatchUpError,
            _fallbackChecks,
            _fallbackRefreshes,
            _lastFallbackCheckTime,
            _fallbackAppliedEvents,
            _eventsSkippedBeforeSafeHead);
    }

    private bool HasPendingDurableRebuildObligation() =>
        _stateStore.Committed is IRebuildMarkerState { RebuildRequired: true } ||
        _checkpointMutation is { PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true };

    private void CompletePersistErrorState(
        string projectorName, bool durableObligationPending, bool externalStoreSaved,
        bool externalSaveBlockedByFault, bool isCompletionPersist, string? lastErrorBeforePersist)
    {
        // Completion runs while catch-up is still active. All other callers are intermediate during replay.
        if (durableObligationPending && !externalStoreSaved && !externalSaveBlockedByFault && !IsStaleCheckpointHost(_host))
        {
            if (_catchUpProgress.IsActive && !isCompletionPersist)
            {
                // Intermediate persists neither set nor clear an unmet-obligation error.
                _lastError = lastErrorBeforePersist;
                return;
            }

            _lastError ??= "External store did not save the pending durable rebuild obligation";
            _logger.LogWarning(
                MultiProjectionLogEvents.DurableRebuildObligationNotSaved,
                "[{ProjectorName}] Durable rebuild obligation was not saved: {LastError}",
                projectorName, _lastError);
        }
        else
        {
            _lastError = null;
        }
    }

    private async Task<PersistAttempt> CompleteSkippedExternalPersistAsync(
        IProjectionActorHost snapshotHost, string projectorName, PersistCheckpoint checkpoint, bool isCompletionPersist, string? lastErrorBeforePersist,
        bool staleHostBlocked = false)
    {
        if (ReloadBlocked) return PersistAttempt.Completed(false);
        var durableObligationPending = HasPendingDurableRebuildObligation();
        _logger.LogDebug("[{ProjectorName}] External store save skipped: {Reason}", projectorName,
            staleHostBlocked ? "stale host must replay" : "store ahead or read failed");
        if (!await WriteOrleansStateWithRetryAsync(snapshotHost, s =>
        {
            s.ProjectorName = projectorName;
            s.ProjectorVersion = checkpoint.ProjectorVersion;
            s.LastSortableUniqueId = checkpoint.SafePosition;
            s.EventsProcessed = _eventsProcessed;
            s.LastPersistTime = DateTime.UtcNow;
            // ApplyPersistFields with externalStoreSaved=false: preserve LastGood and the durable marker.
            s.SerializedState = null;
            s.StateSize = 0;
            s.SafeLastPosition = null;
            s.LastPosition = null;
        })) return PersistAttempt.Completed(IsStaleCheckpointHost(snapshotHost));
        snapshotHost.CompactSafeHistory();
        CompactRetainedCollections();
        CompletePersistErrorState(projectorName, durableObligationPending, false, staleHostBlocked,
            isCompletionPersist, lastErrorBeforePersist);
        _lastPersistOutcome = PersistOutcomeNoDurableWrite;
        return PersistAttempt.Completed(true);
    }

    // Threshold for forcing GC before serialization (10MB payload)
    private const long LargePayloadThresholdBytes = 10_000_000;

    public Task<bool> PersistStateAsync() =>
        GrainFailureTransport.PrepareAsync(PersistStateReportingFailureAsync(), () => ServiceProvider);

    // The public persist surface faults its task with the attempt's failure; internal callers use the attempt itself.
    private async Task<bool> PersistStateReportingFailureAsync()
    {
        var attempt = await PersistStateCoreAsync(isCompletionPersist: false);
        if (attempt.Failure is { } failure)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return attempt.Value;
    }

    // This guard only establishes the rebuild obligation; it never calls persistence recursively.
    private async Task<bool> StopPersistForRebuildAsync(IProjectionActorHost? snapshotHost = null)
    {
        if (snapshotHost is not null && !ReferenceEquals(snapshotHost, _host))
        {
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            return true;
        }
        if (_host is not IRebuildSignalingHost { RebuildRequired: true }) return false;
        await TriggerDurableFullRebuildAsync(_isDeactivating ? "deactivation persist" : "persist force-promotion");
        _lastPersistOutcome = PersistOutcomeNoDurableWrite;
        return true;
    }

    private async Task<PersistAttempt> PersistStateCoreAsync(bool isCompletionPersist)
    {
        using var applyLease = await EnterApplyAsync();
        return await PersistStateUnderGateAsync(isCompletionPersist);
    }

    private async Task<PersistAttempt> PersistStateUnderGateAsync(bool isCompletionPersist)
    {
        // Only completion can checkpoint a recovering host after draining direct deliveries.
        if (ReloadBlocked || _retryExternalReplay || (!isCompletionPersist && UsesExternalValues &&
            (_restoredCatchUpPending || UnprocessedReceipts().Any())))
        {
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            return PersistAttempt.Completed(false);
        }
        if (_restoreActivationCancelled || (!_activationRestoreCompleted && _activationRestoreCancellationRequested))
        {
            return PersistAttempt.Failed(new OperationCanceledException("Snapshot restore cancelled"));
        }
        if (_stateSuperseded) return PersistAttempt.Completed(false);
        var lastErrorBeforePersist = _lastError;
        _lastPersistOutcome = PersistOutcomeNotAttempted;
        if (_restoreRetirementFailed)
        {
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            return PersistAttempt.Failed(CreateRestoreRetirementFailure());
        }

        try
        {
            var startUtc = DateTime.UtcNow;
            var projectorName = GetProjectorName();

            if (_host == null)
            {
                _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                return PersistAttempt.Failed(new InvalidOperationException("Projection host not initialized"));
            }

            // Whatever faulted the actor — the background timer, the stream, or RefreshAsync's own loop — capture it
            // into the state now, so the persisted snapshot re-establishes the fault on the next activation. A faulted
            // projection makes no safe-checkpoint progress, so the snapshot persist below would short-circuit and never
            // write the grain state; write it here directly so the fault survives a restart regardless.
            if (!ReloadBlocked && _host.CurrentFault is { } liveFault &&
                !(_isDeactivating && _host is IRebuildSignalingHost { RebuildRequired: true } &&
                  !string.IsNullOrEmpty(_stateStore.Committed.FaultMessage)))
            {
                _projectionFault = liveFault;
                await WriteWithRetryAsync(GrainStateWriteKind.FaultDescriptor, s => WriteFaultIntoState(s, liveFault));
            }

            if (await StopPersistForRebuildAsync()) return PersistAttempt.Completed(false);

            _logger.LogDebug(
                "[{ProjectorName}] Starting persistence at {StartUtc:yyyy-MM-dd HH:mm:ss.fff} UTC",
                projectorName,
                startUtc);

            // Phase1: force promotion of buffered events before snapshot. Deferred safe-history repair is fail-closed:
            // publishing an old snapshot after a repair failure would permit compaction/switch to lose the retained
            // ordering input, so do not continue to checkpoint capture or any durable write.
            try
            {
                _host.ForcePromoteBufferedEvents();
            }
            catch (Exception exception)
            {
                _lastError = $"Deferred safe-history repair failed: {exception.Message}";
                _logger.LogWarning(exception, "[{ProjectorName}] {LastError}", projectorName, _lastError);
                _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                return PersistAttempt.Failed(exception);
            }

            if (await StopPersistForRebuildAsync()) return PersistAttempt.Completed(false);

            // Bind marker repair to the host whose snapshot is written, before any save awaits.
            var snapshotHost = _host;
            var checkpoint = await CapturePersistCheckpointAsync(projectorName, snapshotHost);
            if (await StopPersistForRebuildAsync(snapshotHost)) return PersistAttempt.Completed(false);
            var snapshotHostClean = snapshotHost is not IRebuildSignalingHost { RebuildRequired: true };
            if (IsStaleCheckpointHost(snapshotHost))
            {
                return await CompleteSkippedExternalPersistAsync(snapshotHost, projectorName, checkpoint, isCompletionPersist, lastErrorBeforePersist,
                    staleHostBlocked: true);
            }
            var shortCircuit = TryShortCircuitPersist(projectorName, checkpoint, snapshotHostClean);
            if (shortCircuit is not null)
            {
                _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                return shortCircuit.Value;
            }

            // Use streaming path when enabled and temp file manager is available
            if (_useStreamingSnapshotIO && _tempFileSnapshotManager is not null)
            {
                return await PersistStateStreamingAsync(
                    projectorName, checkpoint, snapshotHost, snapshotHostClean, isCompletionPersist, lastErrorBeforePersist);
            }

            if (_multiProjectionStateStore is not null &&
                !await CanSaveToExternalStoreAsync(projectorName, checkpoint.ProjectorVersion, ResolveSafeEventsProcessed(checkpoint), snapshotHost))
            {
                return await CompleteSkippedExternalPersistAsync(snapshotHost, projectorName, checkpoint, isCompletionPersist, lastErrorBeforePersist,
                    staleHostBlocked: IsStaleCheckpointHost(snapshotHost));
            }

            if (await StopPersistForRebuildAsync(snapshotHost)) return PersistAttempt.Completed(false);

            // Get snapshot as opaque bytes from the host
            await using var snapshotStream = new MemoryStream();
            var (snapshotWritten, snapshotWriteFailure) = await TaskFailureCapture.CaptureAsync(
                snapshotHost.WriteSnapshotForPersistenceToStreamAsync(
                    snapshotStream,
                    canGetUnsafeState: false,
                    offloadThresholdBytes: GetSnapshotPayloadOffloadThresholdBytes(),
                    CancellationToken.None));
            if (snapshotWriteFailure is not null)
            {
                _lastError = snapshotWriteFailure.Message;
                _logger.LogWarning("[{ProjectorName}] {LastError}", projectorName, _lastError);
                _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                return PersistAttempt.Failed(snapshotWriteFailure);
            }

            if (!snapshotWritten)
            {
                _lastError = "Snapshot write returned no durable result";
                _logger.LogWarning("[{ProjectorName}] {LastError}", projectorName, _lastError);
                _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                return PersistAttempt.Completed(false);
            }

            var envelopeSize = snapshotStream.Length;

            // Get metadata via host
            var safeVersion = checkpoint.SafeVersion;
            var unsafeVersion = checkpoint.UnsafeVersion;
            long originalSizeBytes = envelopeSize;
            long compressedSizeBytes = envelopeSize;
            var projectorVersion = checkpoint.ProjectorVersion;
            var safePosition = checkpoint.SafePosition;
            var safeThresholdTime = checkpoint.SafeThresholdTime;

            _logger.LogDebug(
                "[{ProjectorName}] v10: Writing snapshot: {EnvelopeSize:N0} bytes, {EventsProcessed:N0} events, checkpoint: {Checkpoint}",
                projectorName,
                envelopeSize,
                _eventsProcessed,
                FormatLogValue(safePosition));
            _logger.LogInformation(
                MultiProjectionLogEvents.PersistDetails,
                "Persist: {ProjectorName}, Events={EventsProcessed}, SafeVer={SafeVersion}, UnsafeVer={UnsafeVersion}, EnvelopeSize={EnvelopeSize}, SafeThreshold={SafeThreshold}",
                projectorName,
                _eventsProcessed,
                safeVersion,
                unsafeVersion,
                envelopeSize,
                safeThresholdTime);

            var durableObligationPending = HasPendingDurableRebuildObligation();
            var externalSaveBlockedByFault = false;
            var externalStoreSaved = _multiProjectionStateStore == null;
            var allowExternalStoreSave = _multiProjectionStateStore is not null &&
                                         await CanSaveToExternalStoreAsync(projectorName, projectorVersion, ResolveSafeEventsProcessed(checkpoint), snapshotHost);

            if (await StopPersistForRebuildAsync(snapshotHost)) return PersistAttempt.Completed(false);

            // v10: Save to external store (Postgres/Cosmos) if available
            if (_multiProjectionStateStore != null && allowExternalStoreSave)
            {
                snapshotStream.Position = 0;
                var writeRequest = new MultiProjectionStateWriteRequest(
                    ProjectorName: projectorName,
                    ProjectorVersion: projectorVersion,
                    PayloadType: typeof(SerializableMultiProjectionStateEnvelope).FullName!,
                    LastSortableUniqueId: safePosition ?? string.Empty,
                    EventsProcessed: ResolveSafeEventsProcessed(checkpoint),
                    IsOffloaded: false,
                    OffloadKey: null,
                    OffloadProvider: null,
                    OriginalSizeBytes: originalSizeBytes,
                    CompressedSizeBytes: compressedSizeBytes,
                    SafeWindowThreshold: ResolvePersistedSafeWindowThreshold(checkpoint),
                    CreatedAt: _stateStore.Committed.LastPersistTime == default
                        ? DateTime.UtcNow
                        : _stateStore.Committed.LastPersistTime,
                    UpdatedAt: DateTime.UtcNow,
                    BuildSource: "GRAIN",
                    BuildHost: Environment.MachineName);

                var saveResult = await UpsertExternalStateCoordinatedAsync(
                    writeRequest,
                    snapshotStream,
                    snapshotHost,
                    _injectedActorOptions?.MaxSnapshotSerializedSizeBytes ?? 2 * 1024 * 1024);
                if (saveResult.Failure is { } saveFailure)
                {
                    // externalStoreSaved stays false: no LastGood/persisted metadata may advance after this rejection.
                    // A fault-block is a deliberate skip, not a store failure — log accordingly and never report saved.
                    if (saveFailure is ExternalPersistenceBlockedByFaultException or ExternalPersistenceBlockedByStaleHostException)
                    {
                        externalSaveBlockedByFault = true;
                        _logger.LogDebug(
                            "[{ProjectorName}] External store save skipped: {Reason}",
                            projectorName, saveFailure.Message);
                    }
                    else
                    {
                        _lastError = $"External store save failed: {saveFailure.Message}";
                        _logger.LogWarning("[{ProjectorName}] {LastError}", projectorName, _lastError);
                    }
                    // Continue to save Orleans state as fallback info
                }
                else
                {
                    externalStoreSaved = true;
                    _logger.LogDebug("[{ProjectorName}] External store save succeeded", projectorName);
                }
            }

            if (_multiProjectionStateStore != null && !allowExternalStoreSave)
            {
                externalSaveBlockedByFault |= IsStaleCheckpointHost(snapshotHost);
                _logger.LogDebug("[{ProjectorName}] External store save skipped (store ahead or read failed)", projectorName);
            }

            // v9: Update Orleans state with key info only (auxiliary/monitoring). Assignment runs UNDER the write gate
            // (inside WriteOrleansStateWithRetryAsync -> ExecuteGuardedWriteAsync), so it commits atomically with the write and
            // cannot interleave with a concurrent fault-descriptor persist.
            void ApplyPersistFields(MultiProjectionGrainState s)
            {
                s.ProjectorName = projectorName;
                s.ProjectorVersion = projectorVersion;
                s.LastSortableUniqueId = safePosition;
                s.EventsProcessed = _eventsProcessed;
                s.LastPersistTime = DateTime.UtcNow;

                // Update LastGood fields only when the external store save succeeded.
                if (externalStoreSaved)
                {
                    if (safeVersion is > 0)
                    {
                        s.LastGoodSafeVersion = safeVersion.Value;
                    }

                    if (!_retiredWatermarkAwaitingFreshSafeCheckpoint || safeVersion is > 0)
                    {
                        if (envelopeSize > 0)
                        {
                            s.LastGoodPayloadBytes = envelopeSize;
                        }
                        if (originalSizeBytes > 0)
                        {
                            s.LastGoodOriginalSizeBytes = originalSizeBytes;
                        }
                        s.LastGoodEventsProcessed = _eventsProcessed;

                        if (snapshotHostClean && !IsStaleCheckpointHost(snapshotHost) &&
                            _host is not IRebuildSignalingHost { RebuildRequired: true })
                        {
                            ClearDurableRebuildMarker(s);
                        }
                    }
                }

                // Clear legacy fields
                s.SerializedState = null;
                s.StateSize = 0;
                s.SafeLastPosition = null;
                s.LastPosition = null;
            }

            if (!await WriteOrleansStateWithRetryAsync(snapshotHost, ApplyPersistFields))
                return PersistAttempt.Completed(IsStaleCheckpointHost(snapshotHost));
            if (externalStoreSaved && safeVersion is > 0)
            {
                _retiredWatermarkAwaitingFreshSafeCheckpoint = false;
            }
            snapshotHost.CompactSafeHistory();
            CompactRetainedCollections();
            CompletePersistErrorState(projectorName, durableObligationPending, externalStoreSaved,
                externalSaveBlockedByFault, isCompletionPersist, lastErrorBeforePersist);
            var finishUtc = DateTime.UtcNow;
            _logger.LogDebug(
                "[{ProjectorName}] Persistence completed in {ElapsedMs:F0}ms - {EnvelopeSize:N0} bytes, {EventsProcessed:N0} events saved",
                projectorName,
                (finishUtc - startUtc).TotalMilliseconds,
                envelopeSize,
                _eventsProcessed);

            if (_forceGcAfterLargeSnapshotPersist && envelopeSize >= _largeSnapshotGcThresholdBytes)
            {
                TryCompactAfterLargePersist(projectorName, envelopeSize);
            }

            _lastPersistOutcome = externalStoreSaved
                ? PersistOutcomeDurableWrite
                : PersistOutcomeNoDurableWrite;
            return PersistAttempt.Completed(true);
        }
        catch (Exception ex)
        {
            _lastError = $"Persistence failed: {ex.Message}";
            _logger.LogError(ex, "[{ProjectorName}] Persistence failed", GetProjectorName());
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            return PersistAttempt.Failed(ex);
        }
    }

    /// <summary>
    ///     Streaming persist path: writes snapshot to a temp file, then streams to external store.
    ///     Avoids holding the entire serialized snapshot in a byte[] simultaneously.
    /// </summary>
    private async Task<PersistAttempt> PersistStateStreamingAsync(
        string projectorName, PersistCheckpoint checkpoint, IProjectionActorHost snapshotHost, bool snapshotHostClean,
        bool isCompletionPersist, string? lastErrorBeforePersist)
    {
        var buildStartMs = System.Diagnostics.Stopwatch.GetTimestamp();
        string? tempFilePath = null;
        try
        {
            if (_multiProjectionStateStore is not null &&
                !await CanSaveToExternalStoreAsync(projectorName, checkpoint.ProjectorVersion, ResolveSafeEventsProcessed(checkpoint), snapshotHost))
            {
                return await CompleteSkippedExternalPersistAsync(snapshotHost, projectorName, checkpoint, isCompletionPersist, lastErrorBeforePersist,
                    staleHostBlocked: IsStaleCheckpointHost(snapshotHost));
            }

            // Step 1: Write snapshot to temp file
            var (tempStream, filePath) = await _tempFileSnapshotManager!.CreateTempFileStreamAsync(projectorName);
            tempFilePath = filePath;

            try
            {
                if (await StopPersistForRebuildAsync(snapshotHost)) return PersistAttempt.Completed(false);
                var (snapshotWritten, writeFailure) = await TaskFailureCapture.CaptureAsync(
                    snapshotHost.WriteSnapshotForPersistenceToStreamAsync(
                        tempStream,
                        canGetUnsafeState: false,
                        offloadThresholdBytes: GetSnapshotPayloadOffloadThresholdBytes(),
                        CancellationToken.None));
                if (writeFailure is not null)
                {
                    _lastError = writeFailure.Message;
                    _logger.LogWarning("[{ProjectorName}] Streaming snapshot write failed: {Error}", projectorName, _lastError);
                    _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                    return PersistAttempt.Failed(writeFailure);
                }

                if (!snapshotWritten)
                {
                    _lastError = "Streaming snapshot write returned no durable result";
                    _logger.LogWarning("[{ProjectorName}] Streaming snapshot write failed: {Error}", projectorName, _lastError);
                    _lastPersistOutcome = PersistOutcomeNoDurableWrite;
                    return PersistAttempt.Completed(false);
                }

                await tempStream.FlushAsync();
                var tempFileSize = tempStream.Length;
                await tempStream.DisposeAsync();

                var buildElapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(buildStartMs).TotalMilliseconds;

                // Step 2: Collect metadata
                var safeVersion = checkpoint.SafeVersion;
                var projectorVersion = checkpoint.ProjectorVersion;
                var safePosition = checkpoint.SafePosition;

                if (await StopPersistForRebuildAsync(snapshotHost)) return PersistAttempt.Completed(false);

                // Step 3: Stream to external store
                var durableObligationPending = HasPendingDurableRebuildObligation();
                var externalStorePersistResult = await SaveStreamingSnapshotToExternalStoreAsync(
                    projectorName,
                    checkpoint,
                    filePath,
                    tempFileSize,
                    snapshotHost);
                var externalStoreSaved = externalStorePersistResult.ExternalStoreSaved;

                var peakMemory = GC.GetTotalMemory(forceFullCollection: false);

                // Step 4: Update Orleans state. Assignment runs UNDER the write gate (via ExecuteWriteAsync) so it
                // commits atomically with the write and cannot interleave with a concurrent fault-descriptor persist.
                void ApplyPersistFields(MultiProjectionGrainState s)
                {
                    s.ProjectorName = projectorName;
                    s.ProjectorVersion = projectorVersion;
                    s.LastSortableUniqueId = safePosition;
                    s.EventsProcessed = _eventsProcessed;
                    s.LastPersistTime = DateTime.UtcNow;

                    if (externalStoreSaved)
                    {
                        if (safeVersion is > 0)
                        {
                            s.LastGoodSafeVersion = safeVersion.Value;
                        }
                        if (!_retiredWatermarkAwaitingFreshSafeCheckpoint || safeVersion is > 0)
                        {
                            if (tempFileSize > 0)
                                s.LastGoodPayloadBytes = tempFileSize;
                            if (tempFileSize > 0)
                                s.LastGoodOriginalSizeBytes = tempFileSize;
                            s.LastGoodEventsProcessed = _eventsProcessed;
                            if (snapshotHostClean && !IsStaleCheckpointHost(snapshotHost) &&
                                _host is not IRebuildSignalingHost { RebuildRequired: true })
                            {
                                ClearDurableRebuildMarker(s);
                            }
                        }
                    }

                    s.SerializedState = null;
                    s.StateSize = 0;
                    s.SafeLastPosition = null;
                    s.LastPosition = null;
                }

                if (!await WriteOrleansStateWithRetryAsync(snapshotHost, ApplyPersistFields))
                    return PersistAttempt.Completed(IsStaleCheckpointHost(snapshotHost));
                if (externalStoreSaved && safeVersion is > 0)
                {
                    _retiredWatermarkAwaitingFreshSafeCheckpoint = false;
                }
                snapshotHost.CompactSafeHistory();
                CompactRetainedCollections();

                CompletePersistErrorState(projectorName, durableObligationPending, externalStoreSaved,
                    externalStorePersistResult.BlockedByFault, isCompletionPersist, lastErrorBeforePersist);

                var metrics = new SnapshotPersistMetrics(
                    SnapshotBuildMs: (long)buildElapsedMs,
                    SnapshotUploadMs: externalStorePersistResult.UploadElapsedMs,
                    TempFileSizeBytes: tempFileSize,
                    PeakManagedMemoryBytes: peakMemory);
                _logger.LogInformation(
                    MultiProjectionLogEvents.PersistDetails,
                    "StreamingPersist: {ProjectorName}, BuildMs={BuildMs}, UploadMs={UploadMs}, TempFileBytes={TempFileBytes}, PeakMemory={PeakMemory}, Events={Events}",
                    projectorName, metrics.SnapshotBuildMs, metrics.SnapshotUploadMs,
                    metrics.TempFileSizeBytes, metrics.PeakManagedMemoryBytes, _eventsProcessed);

                if (_forceGcAfterLargeSnapshotPersist && tempFileSize >= _largeSnapshotGcThresholdBytes)
                {
                    TryCompactAfterLargePersist(projectorName, tempFileSize);
                }

                _lastPersistOutcome = externalStoreSaved
                    ? PersistOutcomeDurableWrite
                    : PersistOutcomeNoDurableWrite;
                return PersistAttempt.Completed(true);
            }
            catch
            {
                // Dispose stream on error path before delete
                try { tempStream.Dispose(); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            _lastError = $"Streaming persistence failed: {ex.Message}";
            _logger.LogError(ex, "[{ProjectorName}] Streaming persistence failed", projectorName);
            _lastPersistOutcome = PersistOutcomeNoDurableWrite;
            return PersistAttempt.Failed(ex);
        }
        finally
        {
            if (tempFilePath is not null)
            {
                await _tempFileSnapshotManager!.SafeDeleteAsync(tempFilePath);
            }
        }
    }

    private int GetSnapshotPayloadOffloadThresholdBytes()
    {
        var envelopeLimit = _injectedActorOptions?.MaxSnapshotSerializedSizeBytes
            ?? DefaultSnapshotEnvelopeSizeLimitBytes;
        if (envelopeLimit <= 0)
        {
            return DefaultSnapshotEnvelopeSizeLimitBytes;
        }

        var adjustedLimit = Math.Max(1L, envelopeLimit - SnapshotEnvelopeReservedOverheadBytes);
        var derivedThreshold = adjustedLimit * SnapshotEnvelopeBase64ExpansionNumerator
            / SnapshotEnvelopeBase64ExpansionDenominator;
        return (int)Math.Clamp(derivedThreshold, 1L, int.MaxValue);
    }

    // Debug: force promotion of ALL buffered events regardless of window
    public async Task ForcePromoteAllAsync()
    {
        using var applyLease = await EnterApplyAsync();
        if (ReloadBlocked) return;
        if (_host != null)
        {
            try
            {
                _host.ForcePromoteAllBufferedEvents();
                LogIncludedEvents(_host);
            }
            catch { }
        }
    }

    public async Task StopSubscriptionAsync()
    {
        if (_orleansStreamHandle != null)
        {
            await _orleansStreamHandle.UnsubscribeAsync();
            _orleansStreamHandle = null;
        }
    }

    public async Task StartSubscriptionAsync()
    {
        await EnsureInitializedAsync();

        if (_restoreRetirementFailed)
        {
            return;
        }

        // Defensive: ensure stream is prepared even if lifecycle hook hasn't run yet
        if (_orleansStream == null)
        {
            var grainKey = GetGrainKey();
            var streamInfo = _subscriptionResolver.Resolve(grainKey);
            if (streamInfo is OrleansSekibanStream orleansStream)
            {
                var streamProvider = this.GetStreamProvider(orleansStream.ProviderName);
                _orleansStream = streamProvider.GetStream<SerializableEvent>(
                    StreamId.Create(orleansStream.StreamNamespace, orleansStream.StreamId));
            }
        }

        // Subscribe to Orleans stream if not already subscribed
        if (_orleansStreamHandle == null && _orleansStream != null && !_subscriptionStarting)
        {
            try
            {
                _subscriptionStarting = true;
                var projectorName = GetProjectorName();
                _logger.LogDebug("[SimplifiedPureGrain-{ProjectorName}] Starting subscription to Orleans stream", projectorName);

                var observer = new StreamBatchObserver(this);

                // Check for existing persistent subscriptions and resume/deduplicate
                var existing = await _orleansStream.GetAllSubscriptionHandles();
                if (existing != null && existing.Count > 0)
                {
                    // Resume the oldest handle
                    var primary = existing[0];
                    _orleansStreamHandle = await primary.ResumeAsync(observer);
                    _logger.LogDebug(
                        "[SimplifiedPureGrain-{ProjectorName}] Resumed existing stream subscription ({HandleCount} handles found)",
                        projectorName,
                        existing.Count);

                    // Unsubscribe duplicates
                    for (int i = 1; i < existing.Count; i++)
                    {
                        try
                        {
                            await existing[i].UnsubscribeAsync();
                            _logger.LogDebug(
                                "[SimplifiedPureGrain-{ProjectorName}] Unsubscribed duplicate stream subscription handle #{HandleIndex}",
                                projectorName,
                                i);
                        }
                        catch (Exception exDup)
                        {
                            _logger.LogWarning(
                                exDup,
                                "[SimplifiedPureGrain-{ProjectorName}] Failed to unsubscribe duplicate handle #{HandleIndex}",
                                projectorName,
                                i);
                        }
                    }
                }
                else
                {
                    _orleansStreamHandle = await _orleansStream.SubscribeAsync(observer, null);
                    _logger.LogDebug("[SimplifiedPureGrain-{ProjectorName}] Successfully subscribed to Orleans stream (new)", projectorName);
                }
            }
            catch (Exception ex)
            {
                var projectorName = GetProjectorName();
                _logger.LogError(ex, "[SimplifiedPureGrain-{ProjectorName}] Failed to subscribe to Orleans stream", projectorName);
                _lastError = $"Stream subscription failed: {ex.Message}";
                throw;
            }
            finally
            {
                _subscriptionStarting = false;
            }
        }
        else if (_orleansStreamHandle != null)
        {
            var projectorName = GetProjectorName();
            _logger.LogDebug("[SimplifiedPureGrain-{ProjectorName}] Stream subscription already active", projectorName);
        }
        // Do not auto-catch-up here; catch-up will be triggered by state/query access
    }

    public Task<SerializableQueryResult> ExecuteQueryAsync(SerializableQueryParameter queryParameter) =>
        ExecuteQueryInternalAsync(queryParameter, waitForCatchUp: false);

    public Task<SerializableQueryResult> ExecuteQueryAsync(SerializableQueryParameter queryParameter, bool waitForCatchUp) =>
        ExecuteQueryInternalAsync(queryParameter, waitForCatchUp);

    public Task<SerializableListQueryResult> ExecuteListQueryAsync(SerializableQueryParameter queryParameter) =>
        ExecuteListQueryInternalAsync(queryParameter, waitForCatchUp: false);

    public Task<SerializableListQueryResult> ExecuteListQueryAsync(SerializableQueryParameter queryParameter, bool waitForCatchUp) =>
        ExecuteListQueryInternalAsync(queryParameter, waitForCatchUp);

    private sealed record QueryExecutionMetadata(
        int? SafeVersion,
        string? SafeThreshold,
        DateTime? SafeThresholdTime,
        int? UnsafeVersion,
        bool IsCatchUpInProgress);

    private async Task<SerializableQueryResult> ExecuteQueryInternalAsync(
        SerializableQueryParameter queryParameter, bool waitForCatchUp)
    {
        if (_restoreRetirementFailed)
        {
            throw CreateRestoreRetirementFailure();
        }

        // Check health if FailOnUnhealthyActivation is enabled
        if (_injectedActorOptions?.FailOnUnhealthyActivation == true && !_activationHealthy)
        {
            _logger.LogWarning(
                MultiProjectionLogEvents.QueryRejected,
                "Query rejected due to unhealthy activation: {ProjectorName}",
                GetProjectorName());
            throw new InvalidOperationException($"Projection not healthy: {_activationFailureReason}");
        }

        await EnsureInitializedAsync();

        if (_host == null)
        {
            return new SerializableQueryResult();
        }

        try
        {
            var rebuildBlock = await ResolveRebuildBeforeQueryAsync();
            if (rebuildBlock is not null)
            {
                throw rebuildBlock; // SEK-G18 #6 fail-closed while rebuild pending
            }

            var tombstoneBlock = TryTombstoneFailClosedBlock();
            if (tombstoneBlock is not null)
            {
                throw tombstoneBlock;
            }

            await AwaitFirstQueryCatchUpAsync();

            var catchingUp = await PrepareForQueryExecutionAsync(waitForCatchUp);
            var queryHost = CaptureQueryHost();
            var queryMetadata = await GetQueryExecutionMetadataAsync(queryHost, catchingUp);

            var result = await queryHost.ExecuteQueryAsync(
                queryParameter,
                queryMetadata.SafeVersion,
                queryMetadata.SafeThreshold,
                queryMetadata.SafeThresholdTime,
                queryMetadata.UnsafeVersion);

            var resultValue = result;

            if (queryMetadata.IsCatchUpInProgress)
            {
                resultValue = resultValue with { IsCatchUpInProgress = true };
            }

            return resultValue;
        }
        catch (Exception ex)
        {
            if (!IsQueryFailClosedException(ex))
            {
                _lastError = $"Query failed: {ex.Message}";
            }

            throw;
        }
    }

    private async Task<SerializableListQueryResult> ExecuteListQueryInternalAsync(
        SerializableQueryParameter queryParameter, bool waitForCatchUp)
    {
        if (_restoreRetirementFailed)
        {
            throw CreateRestoreRetirementFailure();
        }

        // Check health if FailOnUnhealthyActivation is enabled
        if (_injectedActorOptions?.FailOnUnhealthyActivation == true && !_activationHealthy)
        {
            _logger.LogWarning(
                MultiProjectionLogEvents.QueryRejected,
                "List query rejected due to unhealthy activation: {ProjectorName}",
                GetProjectorName());
            throw new InvalidOperationException($"Projection not healthy: {_activationFailureReason}");
        }

        await EnsureInitializedAsync();

        if (_host == null)
        {
            return new SerializableListQueryResult();
        }

        try
        {
            var rebuildBlock = await ResolveRebuildBeforeQueryAsync();
            if (rebuildBlock is not null)
            {
                throw rebuildBlock; // SEK-G18 #6 fail-closed while rebuild pending
            }

            var tombstoneBlock = TryTombstoneFailClosedBlock();
            if (tombstoneBlock is not null)
            {
                throw tombstoneBlock;
            }

            await AwaitFirstQueryCatchUpAsync();

            var catchingUp = await PrepareForQueryExecutionAsync(waitForCatchUp);
            var queryHost = CaptureQueryHost();
            var queryMetadata = await GetQueryExecutionMetadataAsync(queryHost, catchingUp);

            var result = await queryHost.ExecuteListQueryAsync(
                queryParameter,
                queryMetadata.SafeVersion,
                queryMetadata.SafeThreshold,
                queryMetadata.SafeThresholdTime,
                queryMetadata.UnsafeVersion);

            var resultValue = result;

            if (queryMetadata.IsCatchUpInProgress)
            {
                resultValue = resultValue with { IsCatchUpInProgress = true };
            }

            return resultValue;
        }
        catch (Exception ex)
        {
            if (!IsQueryFailClosedException(ex))
            {
                _lastError = $"List query failed: {ex.Message}";
            }

            throw;
        }
    }

    private Exception? StaleCheckpointBlock()
    {
        if (!IsStaleCheckpointHost(_host)) return null;
        // Preserve the live fault a query would have observed without reading the stale payload.
        if (!ReloadBlocked && _host?.CurrentFault is { } fault)
            return new SekibanProjectionFaultException(fault);
        return new InvalidOperationException(
            $"{MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix} checkpoint reload in progress.");
    }

    private IProjectionActorHost CaptureQueryHost()
    {
        if (StaleCheckpointBlock() is { } error) throw error;
        // Subscription or catch-up may have yielded to a durable rebuild after the initial barrier.
        if (_needDurableRebuild || (_externalRebuild && _firstQueryGate.IsPending))
            throw CreateTombstoneRebuildPendingException();
        return _host!;
    }

    private static async Task<QueryExecutionMetadata> GetQueryExecutionMetadataAsync(IProjectionActorHost host, bool isCatchUpInProgress)
    {
        int? safeVersion = null;
        string? safeThreshold = null;
        DateTime? safeThresholdTime = null;
        int? unsafeVersion = null;

        // A state the host cannot serve leaves its version unknown.
        var (safeState, safeStateFailure) = await TaskFailureCapture.CaptureAsync(host.GetStateAsync(canGetUnsafeState: false));
        if (safeStateFailure is null && safeState is not null)
        {
            safeVersion = safeState.Version;
        }

        safeThreshold = host.PeekCurrentSafeWindowThreshold();
        try
        {
            var safeThresholdId = new SortableUniqueId(safeThreshold);
            safeThresholdTime = safeThresholdId.GetDateTime();
        }
        catch { }

        var (unsafeState, unsafeStateFailure) = await TaskFailureCapture.CaptureAsync(host.GetStateAsync(canGetUnsafeState: true));
        if (unsafeStateFailure is null && unsafeState is not null)
        {
            unsafeVersion = unsafeState.Version;
        }

        return new QueryExecutionMetadata(
            safeVersion,
            safeThreshold,
            safeThresholdTime,
            unsafeVersion,
            isCatchUpInProgress);
    }

    private async Task<bool> PrepareForQueryExecutionAsync(bool waitForCatchUp)
    {
        if (ReloadBlocked) return false;
        await StartSubscriptionAsync();

        if (_orleansStreamHandle == null || waitForCatchUp)
        {
            await CatchUpFromEventStoreAsync();
        }

        var isCatchUpInProgress = _catchUpProgress.IsActive;
        if (waitForCatchUp && isCatchUpInProgress)
        {
            await WaitForCatchUpWithTimeoutAsync(TimeSpan.FromSeconds(30));
            return _catchUpProgress.IsActive;
        }

        return isCatchUpInProgress;
    }

    public async Task<bool> IsSortableUniqueIdReceived(string sortableUniqueId)
    {
        await EnsureInitializedAsync();

        if (_host == null) return false;

        return await _host.IsSortableUniqueIdReceivedAsync(sortableUniqueId);
    }

    public async Task RefreshAsync()
    {
        var result = await RefreshWithAuthoritativeCursorAsync(forceEvenIfCatchUpActive: false);
        if (result.ReadFailure is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // forceEvenIfCatchUpActive: the first-query barrier needs the in-call catch-up to RUN even when a background
    // catch-up (re)started by EnsureInitializedAsync has flipped IsActive on — otherwise the barrier would return
    // without reading and could not re-establish a fault or reach the head. Normal RefreshAsync keeps the guard so a
    // manual refresh does not fight an already-running catch-up.
    private Task<CatchUpInvocationResult> RefreshWithAuthoritativeCursorAsync(bool forceEvenIfCatchUpActive) =>
        RunRefreshAsync(forceEvenIfCatchUpActive, fallbackHost: null);

    private async Task<CatchUpInvocationResult> RunRefreshAsync(
        bool forceEvenIfCatchUpActive, IProjectionActorHost? fallbackHost)
    {
        var projectorName = GetProjectorName();
        _logger.LogDebug("[{ProjectorName}] Refreshing: Re-reading events from event store", projectorName);

        await EnsureInitializedAsync();
        static CatchUpInvocationResult Skipped() =>
            new(new CatchUpStartPositionLease(null, CatchUpStartPositionSource.InferredCheckpoint), null);

        if (_restoreRetirementFailed || ReloadBlocked || _host == null) return Skipped();
        var refreshHost = _host;
        bool Superseded() => !ReferenceEquals(refreshHost, _host) ||
            (fallbackHost != null && !CanRunFallback(fallbackHost));

        await CatchUpProductionTestHooks.PublishAsync(
            CatchUpProductionHookPoint.InvocationBeforeGate,
            new CatchUpProductionObservation(_serviceId, projectorName, null, null));
        await using (await _catchUpExecutionGate.EnterAsync())
        {
            using var applyLease = await EnterApplyAsync();
            if (Superseded()) return Skipped();
            if (ReloadBlocked) throw Unavailable();
            await CatchUpProductionTestHooks.PublishAsync(
                CatchUpProductionHookPoint.InvocationEnteredGate,
                new CatchUpProductionObservation(_serviceId, projectorName, _catchUpProgress.StartLease, null));
            if (Superseded()) return Skipped();
            RecoverStaleCatchUpIfNeeded(projectorName);
            var inheritedStart = forceEvenIfCatchUpActive && _catchUpProgress.IsActive
                ? _catchUpProgress.StartLease
                : null;
            if (_catchUpProgress.IsActive && !forceEvenIfCatchUpActive)
            {
                _logger.LogDebug(
                    "[{ProjectorName}] Refresh skipped because catch-up is already active",
                    projectorName);
                return new CatchUpInvocationResult(
                    _catchUpProgress.StartLease
                    ?? new CatchUpStartPositionLease(
                        _catchUpProgress.InitialPosition,
                        CatchUpStartPositionSource.InferredCheckpoint),
                    null);
            }

            // Refresh is expected to complete catch-up before returning. A forced first-query run inherits the active
            // timer run's START lease before superseding it, so a restored record remains authoritative even when the
            // background path won the one-shot lease race.
            _catchUpTimer?.Dispose();
            _catchUpTimer = null;

            // A null non-restored timer START may belong to a host that has since gained a safe checkpoint. Resume only
            // from SAFE, never from the timer's fetched cursor (which can include the unsafe window). A restored record
            // remains authoritative even when its START is null.
            var startLease = inheritedStart is { Source: not CatchUpStartPositionSource.RestoredCheckpoint, StartPosition: null } && !_hostIsPristine
                ? await _catchUpStartPositions.AcquireAsync(false, GetCurrentPositionAsync)
                : inheritedStart
                ?? await _catchUpStartPositions.AcquireAsync(
                    forceFullReplay: false,
                    GetCurrentPositionAsync);
            if (Superseded()) return Skipped();
            var currentPosition = startLease.StartPosition;
            MarkProjectionStatusDirty(currentPosition?.Value);
            var invocationReached = currentPosition;
            var inheritedNewEvents = _catchUpProgress.HadNewEvents;
            if (fallbackHost != null) _fallbackRefreshes++;
            _catchUpProgress = new CatchUpProgress
            {
                IsFallback = fallbackHost != null,
                InheritedNewEvents = inheritedNewEvents,
                StartLease = startLease,
                InitialPosition = currentPosition,
                CurrentPosition = currentPosition,
                TargetPosition = null,
                IsActive = true,
                HadNewEvents = inheritedNewEvents,
                ConsecutiveEmptyBatches = 0,
                BatchesProcessed = 0,
                StartTime = DateTime.UtcNow,
                LastAttempt = DateTime.MinValue
            };
            ResetHybridCatchUpLogging();
            ResetCatchUpFailureTracking();
            if (inheritedStart is null && !inheritedNewEvents)
            {
                // A fresh invocation owns a new logical window. A forced first-query invocation with an inherited
                // active run deliberately keeps the prior window's applied/fetched/time progress, including when
                // its null lease is replaced by a safe-checkpoint START. Re-reading does not reset persist cadence.
                ResetCatchUpPersistWindow(resetReadPath: true);
            }
            _catchUpBatchSkipCount = 0;

            await MoveBufferedStreamEventsToPendingAsync(currentPosition);
            if (ReloadBlocked) throw Unavailable();
            if (!ReferenceEquals(refreshHost, _host)) return Skipped();
            var invocationProgress = _catchUpProgress;
            var invocationHost = _host;
            Exception? readFailure = null;
            var failedReads = 0;

            try
            {
                await CatchUpProductionTestHooks.PublishAsync(
                    CatchUpProductionHookPoint.InvocationBeforeRead,
                    new CatchUpProductionObservation(_serviceId, projectorName, startLease, currentPosition));
                const int maxRefreshBatches = 20000;
                for (var i = 0; i < maxRefreshBatches && _catchUpProgress.IsActive &&
                    IsCurrentCatchUpBatch(invocationProgress, invocationHost); i++)
                {
                    _catchUpReadException = null;
                    var batch = await ProcessBatchUnderGateAsync(applyLease);
                    if (_catchUpReadException is { } readError)
                    {
                        // A failed read says nothing about the tail, so it never counts as an empty batch.
                        if (applyLease == null && ++failedReads < MaxConsecutiveEmptyBatches) continue;
                        readFailure = readError;
                        break;
                    }
                    failedReads = 0;
                    if (!IsCurrentCatchUpBatch(invocationProgress, invocationHost) ||
                        (applyLease != null && (ReloadBlocked || !invocationProgress.IsActive))) break;
                    if (batch.LastFetchedPosition is { } batchCursor &&
                        (invocationReached is null || batchCursor.IsLaterThan(invocationReached)))
                    {
                        invocationReached = batchCursor;
                    }

                    if (batch.FetchedCount == 0 && !_catchUpProgress.EmptyReadMissedEviction)
                    {
                        _catchUpProgress.ConsecutiveEmptyBatches++;
                        if (_catchUpProgress.ConsecutiveEmptyBatches >= MaxConsecutiveEmptyBatches)
                        {
                            await CompleteCatchUp();
                        }
                    }
                    else
                    {
                        _catchUpProgress.ConsecutiveEmptyBatches = 0;
                    }
                }
            }
            finally
            {
                // Bounded waits resume on the next poll. Otherwise an active external run needs
                // its timer back to finish catch-up and drain buffered deliveries.
                if (IsCurrentCatchUpBatch(invocationProgress, invocationHost) && _catchUpTimer is null)
                {
                    if (BoundedWaitPending)
                        invocationProgress.IsActive = false;
                    else if ((applyLease != null || readFailure != null) && invocationProgress.IsActive && !_isDeactivating &&
                             !ReloadBlocked && !_restoreRetirementFailed && !HasLiveProjectionFault)
                        StartCatchUpTimer();
                }

                // RefreshAsync's in-call loop can fault the actor without going through the background failure handlers,
                // so capture and persist the fault on this production path while preserving the original exception.
                if (IsCurrentCatchUpBatch(invocationProgress, invocationHost))
                    await CaptureAndPersistProjectionFaultIfAnyAsync();
            }

            var result = new CatchUpInvocationResult(startLease, invocationReached, readFailure);
            await CatchUpProductionTestHooks.PublishAsync(
                CatchUpProductionHookPoint.InvocationCompleted,
                new CatchUpProductionObservation(_serviceId, projectorName, result.Start, result.AuthoritativeReachedPosition));
            return result;
        }
    }

    private static bool IsRestoreCancellation(Exception exception) =>
        exception is OperationCanceledException ||
        (exception is AggregateException aggregate && aggregate.InnerExceptions.Any(IsRestoreCancellation)) ||
        (exception.InnerException is { } inner && IsRestoreCancellation(inner));

    private static void ThrowIfRestoreCancelled(CancellationToken cancellationToken, Exception? failure = null)
    {
        if (cancellationToken.IsCancellationRequested || (failure is not null && IsRestoreCancellation(failure)))
        {
            throw new OperationCanceledException("Snapshot restore cancelled", failure, cancellationToken);
        }
    }

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        using var cancellationRegistration = cancellationToken.Register(
            () => _activationRestoreCancellationRequested = true);
        try
        {
            await ActivateWithRestoreAsync(cancellationToken);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested || IsRestoreCancellation(ex))
        {
            _restoreActivationCancelled = true;
            _logger.LogWarning(ex,
                "[{ProjectorName}] Snapshot restore cancelled: {Failure}.{TimeoutAdvice}",
                GetProjectorName(), ex.Message,
                cancellationToken.IsCancellationRequested
                    ? " A restore longer than GrainCollectionOptions.ActivationTimeout needs a larger activation timeout."
                    : string.Empty);
            throw new OperationCanceledException("Snapshot restore cancelled", ex, cancellationToken);
        }
    }

    private async Task ActivateWithRestoreAsync(CancellationToken cancellationToken)
    {
        ThrowIfRestoreCancelled(cancellationToken);
        var projectorName = GetProjectorName();
        _logger.LogInformation(
            MultiProjectionLogEvents.ActivationStarted,
            "Grain activation started: {ProjectorName}",
            projectorName);

        // Adopt the state Orleans populated as the committed baseline for reads. If accessing it throws (corrupt or
        // incompatible), clear and proceed with fresh state.
        try
        {
            _stateStore.AdoptProviderStateAsCommitted();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Orleans state access failed, clearing: {ProjectorName}", projectorName);
            try
            {
                await _stateStore.ClearStateAsync();
            }
            catch
            {
                // Ignore clear errors - we'll proceed with fresh state
            }
        }

        // Create projection host via factory
        bool forceFullCatchUp = false;
        var knownRecordObtained = false;
        var knownRecordFailureHandled = false;
        if (_host == null)
        {
            _logger.LogDebug("Creating new projection host: {ProjectorName}", projectorName);
            // Merge injected options - snapshot offload is handled by IMultiProjectionStateStore
            var baseOptions = _injectedActorOptions ?? DefaultActorOptions;
            var persistPolicySettings = ResolvePersistPolicySettings(projectorName);
            var mergedOptions = MergeActorOptions(baseOptions, persistPolicySettings);
            // Resolve grain cadence separately: merged host options retain the base hot-only values.
            ApplyPersistPolicySettings(projectorName);
            _maxPendingStreamEvents = mergedOptions.MaxPendingStreamEvents;
            _catchUpBatchSize = Math.Max(1, mergedOptions.CatchUpBatchSize);
            _catchUpDeactivationDelay = TimeSpan.FromMinutes(Math.Max(1, mergedOptions.CatchUpDeactivationDelayMinutes));
            _catchUpMaxConsecutiveFailures = Math.Max(1, mergedOptions.CatchUpMaxConsecutiveFailures);
            _catchUpMaxFailureDuration = TimeSpan.FromSeconds(Math.Max(10, mergedOptions.CatchUpMaxFailureDurationSeconds));
            _processedEventIdCacheSize = Math.Max(1000, mergedOptions.ProcessedEventIdCacheSize);
            _forceGcAfterLargeSnapshotPersist = mergedOptions.ForceGcAfterLargeSnapshotPersist;
            _largeSnapshotGcThresholdBytes = Math.Max(1_000_000, mergedOptions.LargeSnapshotGcThresholdBytes);
            _useStreamingSnapshotIO = mergedOptions.UseStreamingSnapshotIO;

            // Merged host options carry the base hot-only values; the grain uses the resolved _hotCatchUpPersist* fields instead.
            _mergedActorOptions = mergedOptions; // retained so an operator reset can recreate a fresh host in-activation

            var initialHost = CreateProjectionHost(projectorName, mergedOptions);
            using var activationLease = _restoredCatchUpPending
                ? await (_externalApplyGate ??= new()).EnterAsync() : null;
            _host = initialHost;

            _hostIsPristine = true;
            CaptureProjectionStatusWriterIdentity(projectorName);
            var projectorVersion = _projectionStatusWriterIdentity!.ProjectorVersion;
            bool restoredFromExternalStore = false;

            // SEK-G18 #6: a durable RebuildRequired marker means the persisted/external checkpoint may be the stale
            // pre-rebuild payload. Checked BEFORE any restore: do NOT restore it — arm the shared query barrier and force a
            // full ordered replay from the authoritative store. The marker is cleared only after the rebuilt checkpoint is
            // durably committed (persist path), so a fresh activation cannot serve stale success in the crash window.
            var durableRebuildPending = _stateStore.Committed is IRebuildMarkerState { RebuildRequired: true };
            if (durableRebuildPending)
            {
                if (UsesExternalValues) _externalRebuild = true;
                _logger.LogWarning(
                    "Durable rebuild marker set on activation: {ProjectorName} — forcing full ordered replay, skipping restore",
                    projectorName);
                _firstQueryGate.Arm();
                forceFullCatchUp = true;
            }

            // SEK-G20 RESTORE AUTHORITY: on a capable store, read the checkpoint control plane (generation/token/lifecycle)
            // BEFORE binding any payload. A TOMBSTONE means a retrograde rebuild is in flight (possibly by another cluster);
            // do NOT bind the possibly-stale payload — force a full ordered replay and mark this activation to CommitRebuilt
            // on the exact tombstone token. An ACTIVE slot is ADOPTED so the first persist CASes on its exact token, so a
            // stale writer is rejected rather than re-contaminating the shared row.
            var checkpointTombstoned = false;
            CheckpointSlot? activeSlotToAdopt = null;
            CheckpointSlot? slot = null;
            Exception? slotFailure = null;
            if (_checkpointMutation is { IsCapable: true })
            {
                (slot, slotFailure) = await TaskFailureCapture.CaptureAsync(
                    _checkpointMutation.ReadSlotAsync(projectorName, projectorVersion, cancellationToken));
                ThrowIfRestoreCancelled(cancellationToken, slotFailure);
                if (slotFailure is null && slot is not null)
                {
                    if (slot.IsTombstoned)
                    {
                        if (UsesExternalValues) _externalRebuild = true;
                        _logger.LogWarning(
                            "Checkpoint tombstone observed on activation: {ProjectorName} — forcing full ordered replay (rebuilt commit pending)",
                            projectorName);
                        ThrowIfRestoreCancelled(cancellationToken);
                        GrainStateWriteOutcome? resetOutcome = null;
                        try
                        {
                            resetOutcome = await WriteWithRetryAsync(
                                GrainStateWriteKind.MetadataMaintenance, s =>
                                {
                                    ThrowIfRestoreCancelled(cancellationToken);
                                    s.LastGoodSafeVersion = 0;
                                    s.LastGoodPayloadBytes = 0;
                                    s.LastGoodOriginalSizeBytes = 0;
                                    s.LastGoodEventsProcessed = 0;
                                });
                        }
                        catch (Exception ex)
                        {
                            ThrowIfRestoreCancelled(cancellationToken, ex);
                            _logger.LogWarning(ex,
                                "[{ProjectorName}] Tombstone watermark reset did not commit; keeping the integrity guard",
                                projectorName);
                        }
                        ThrowIfRestoreCancelled(cancellationToken);
                        if (_stateSuperseded) throw CreateRestoreRetirementFailure();
                        _checkpointMutation.AdoptTombstone(slot);
                        _orderedRebuildFromFreshHost = resetOutcome == GrainStateWriteOutcome.Committed;
                        if (!durableRebuildPending)
                        {
                            _firstQueryGate.Arm();
                            _tombstoneFailClosedArmGeneration = _firstQueryGate.ArmGeneration;
                            forceFullCatchUp = true;
                            checkpointTombstoned = true;
                        }
                    }
                    else if (slot.IsActive)
                    {
                        ThrowIfRestoreCancelled(cancellationToken);
                        activeSlotToAdopt = slot;
                    }
                }
            }

            // Restore from external store (Postgres/Cosmos) — skipped when a durable rebuild is pending or a tombstone was
            // observed (the payload under a tombstone is not authoritative).
            if (_multiProjectionStateStore != null && !durableRebuildPending && !checkpointTombstoned)
            {
                try
                {
                    _logger.LogInformation(
                        "Restoring from external store (version match): {ProjectorName} v{ProjectorVersion}",
                        projectorName,
                        projectorVersion);
                    // Never fall back to a lifecycle-blind payload lookup after a failed slot read.
                    var (latestRecord, stateStoreFailure) = slotFailure is null
                        ? await TaskFailureCapture.CaptureAsync(ReadRestoreRecordAsync(projectorName, projectorVersion, slot, cancellationToken))
                        : (null, slotFailure);
                    if (stateStoreFailure is not null) activeSlotToAdopt = null;

                    ThrowIfRestoreCancelled(cancellationToken, stateStoreFailure);
                    if (stateStoreFailure is not null)
                    {
                        // Explicit error from state store (e.g., blob read failure)
                        var errorMsg = stateStoreFailure.Message;
                        _logger.LogError(
                            MultiProjectionLogEvents.StateRestoreFailed,
                            stateStoreFailure,
                            "External store query failed: {ProjectorName}, Error: {Error}",
                            projectorName, errorMsg);
                        _stateRestoreSource = StateRestoreSource.Failed;
                        _activationFailureReason = errorMsg;
                        forceFullCatchUp = true;
                    }
                    else if (latestRecord is { } record)
                    {
                        knownRecordObtained = true;
                        var (snapshotStream, stateStreamFailure) = await TaskFailureCapture.CaptureAsync(
                            _multiProjectionStateStore.OpenStateDataReadStreamAsync(
                                record,
                                cancellationToken));

                        if (stateStreamFailure is not null)
                        {
                            ThrowIfRestoreCancelled(cancellationToken, stateStreamFailure);
                            var errorMsg = record.IsOffloaded
                                ? $"State stream open failed for offloaded key: {record.OffloadKey}"
                                : stateStreamFailure.Message;
                            _logger.LogError(
                                MultiProjectionLogEvents.BlobReadFailed,
                                stateStreamFailure,
                                "State stream open failed: {ProjectorName}, IsOffloaded: {IsOffloaded}, OffloadKey: {OffloadKey}",
                                projectorName,
                                record.IsOffloaded,
                                record.OffloadKey);
                            _stateRestoreSource = StateRestoreSource.Failed;
                            _activationFailureReason = errorMsg;
                            knownRecordFailureHandled = true;
                        }
                        else
                        {
                            Exception? snapshotFailure = null;
                            try
                            {
                                ThrowIfRestoreCancelled(cancellationToken);
                                long? restoredSnapshotBytes = null;
                                if (snapshotStream.CanSeek)
                                {
                                    restoredSnapshotBytes = snapshotStream.Length;
                                    snapshotStream.Position = 0;
                                }
                                var (_, restoreFailure) = await TaskFailureCapture.CaptureAsync(
                                    _host.RestoreSnapshotFromStreamAsync(snapshotStream, cancellationToken));

                                ThrowIfRestoreCancelled(cancellationToken, restoreFailure);
                                if (restoreFailure is not null)
                                {
                                    _logger.LogError(
                                        MultiProjectionLogEvents.StateRestoreFailed,
                                        restoreFailure,
                                        "Snapshot restore failed: {ProjectorName}",
                                        projectorName);
                                    var errorMsg = restoreFailure.Message;
                                    _stateRestoreSource = StateRestoreSource.Failed;
                                    _activationFailureReason = errorMsg;
                                    knownRecordFailureHandled = true;
                                }
                                else
                                {
                                    _hostIsPristine = false;
                                    _eventsProcessed = record.EventsProcessed;
                                    if (UsesExternalValues) _restoredEventsProcessed = _eventsProcessed;
                                    MarkProjectionStatusDirty(record.LastSortableUniqueId, record.LastSortableUniqueId);
                                    ClearProcessedEventCache();

                                    // SEK-G18 (#1086): take the catch-up start verbatim from the restored checkpoint record, so
                                    // catch-up reads strictly AFTER the durable safe position (exclusive) without re-folding it.
                                    _catchUpStartPositions.Restore(
                                        string.IsNullOrEmpty(record.LastSortableUniqueId)
                                            ? null
                                            : new SortableUniqueId(record.LastSortableUniqueId));

                                    // SEK-G18 (#1086): seed the last-persisted SafeWindowThreshold verbatim so a no-progress
                                    // re-persist writes the SAME value instead of a fresh wall-clock threshold (no drift).
                                    if (UsesExternalValues) _durableSnapshotPosition = record.LastSortableUniqueId;
                                    _lastPersistedSafeWindowThreshold = record.SafeWindowThreshold;

                                    int? postSafeVersion = null;
                                    int? postUnsafeVersion = null;
                                    try
                                    {
                                        var (metadata, metadataFailure) = await TaskFailureCapture.CaptureAsync(
                                            _host.GetStateMetadataAsync(includeUnsafe: true));
                                        if (metadataFailure is null && metadata is not null)
                                        {
                                            postSafeVersion = metadata.SafeVersion;
                                            postUnsafeVersion = metadata.UnsafeVersion;
                                        }
                                    }
                                    catch (Exception ex) { ThrowIfRestoreCancelled(cancellationToken, ex); }
                                    ThrowIfRestoreCancelled(cancellationToken);

                                    _logger.LogInformation(
                                        MultiProjectionLogEvents.RestoreDetails,
                                        "Restore: {ProjectorName}, RecordEvents={RecordEvents}, StateDataLen={StateDataLen}, Original={OriginalSize}, Compressed={CompressedSize}, PostSafeVer={PostSafeVersion}, PostUnsafeVer={PostUnsafeVersion}",
                                        projectorName,
                                        record.EventsProcessed,
                                        restoredSnapshotBytes ?? 0,
                                        record.OriginalSizeBytes,
                                        record.CompressedSizeBytes,
                                        postSafeVersion,
                                        postUnsafeVersion);

                                    if (record.EventsProcessed > 1000 && postSafeVersion == 0)
                                    {
                                        _logger.LogWarning(
                                            MultiProjectionLogEvents.SafeVersionZero,
                                            "SUSPICIOUS: {ProjectorName} - {EventsProcessed} events but safeVersion=0 after restore",
                                            projectorName,
                                            record.EventsProcessed);
                                    }

                                    _logger.LogInformation(
                                        MultiProjectionLogEvents.StateRestoreSuccess,
                                        "State restored: {ProjectorName}, Position: {Position}, Events: {Events}",
                                        projectorName, record.LastSortableUniqueId, record.EventsProcessed);
                                    restoredFromExternalStore = true;
                                    _stateRestoredAt = DateTime.UtcNow;
                                    _stateRestoreSource = StateRestoreSource.ExternalStore;
                                }
                            }
                            catch (Exception ex)
                            {
                                snapshotFailure = ex;
                                throw;
                            }
                            finally
                            {
                                try
                                {
                                    await snapshotStream.DisposeAsync();
                                }
                                catch (Exception) when (snapshotFailure is not null && IsRestoreCancellation(snapshotFailure))
                                {
                                    // Disposal must complete before cancellation escapes, but its failure must not
                                    // replace cancellation already detected while restoring the snapshot.
                                }
                            }
                        }
                    }
                    else
                    {
                        _logger.LogInformation(
                            MultiProjectionLogEvents.StateNotFound,
                            "No state found in external store: {ProjectorName} v{ProjectorVersion}",
                            projectorName,
                            projectorVersion);

                        // Reset integrity guard fields when external snapshot is missing.
                        // Without this, LastGoodSafeVersion from a previous successful run
                        // permanently blocks persist because catch-up starts at safeVersion=0.
                        if (_stateStore.Committed.LastGoodSafeVersion > 0)
                        {
                            var previousVersion = _stateStore.Committed.ProjectorVersion;
                            if (!string.IsNullOrWhiteSpace(previousVersion) &&
                                !string.Equals(previousVersion, projectorVersion, StringComparison.Ordinal))
                            {
                                _logger.LogInformation(
                                    MultiProjectionLogEvents.VersionChangeRebuildFromEvents,
                                    "No snapshot for {ProjectorName} v{CurrentVersion} yet (previous committed version {PreviousVersion}); "
                                    + "resetting the integrity guard and rebuilding from events.",
                                    projectorName,
                                    projectorVersion,
                                    previousVersion);
                            }
                            else
                            {
                                _logger.LogWarning(
                                    "Resetting integrity guard: LastGoodSafeVersion was {LastGood} but external snapshot is missing. "
                                    + "This allows catch-up to rebuild and persist a new snapshot. {ProjectorName}",
                                    _stateStore.Committed.LastGoodSafeVersion,
                                    projectorName);
                            }
                            ThrowIfRestoreCancelled(cancellationToken);
                            await WriteWithRetryAsync(GrainStateWriteKind.MetadataMaintenance, s =>
                            {
                                ThrowIfRestoreCancelled(cancellationToken);
                                s.LastGoodSafeVersion = 0;
                                s.LastGoodPayloadBytes = 0;
                                s.LastGoodOriginalSizeBytes = 0;
                                s.LastGoodEventsProcessed = 0;
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    ThrowIfRestoreCancelled(cancellationToken, ex);
                    _logger.LogError(
                        MultiProjectionLogEvents.StateRestoreFailed,
                        ex,
                        "State restoration exception: {ProjectorName}",
                        projectorName);
                    if (knownRecordObtained && !knownRecordFailureHandled)
                    {
                        knownRecordFailureHandled = true;
                        _stateRestoreSource = StateRestoreSource.Failed;
                        _activationFailureReason = ex.Message;
                    }
                    else if (!knownRecordObtained)
                    {
                        _stateRestoreSource = StateRestoreSource.Failed;
                        _activationFailureReason = ex.Message;
                        forceFullCatchUp = true;
                    }
                }
                if (_stateSuperseded) throw CreateRestoreRetirementFailure();
                // Classify all restore and disposal failures before making any durable retirement decision.
                ThrowIfRestoreCancelled(cancellationToken);
                if (knownRecordFailureHandled)
                {
                    if (await RetireIntegrityWatermarkAsync(projectorName, _activationFailureReason!, cancellationToken))
                    {
                        forceFullCatchUp = true;
                    }
                    else
                    {
                        _restoreRetirementFailed = true;
                    }
                }
            }
            else if (_multiProjectionStateStore == null)
            {
                _logger.LogDebug(
                    MultiProjectionLogEvents.NoExternalStore,
                    "No external state store configured: {ProjectorName}",
                    projectorName);
            }

            ThrowIfRestoreCancelled(cancellationToken);
            if (activeSlotToAdopt is not null && _checkpointMutation!.AdoptedSlot is null)
            {
                _orderedRebuildFromFreshHost = false;
                _checkpointMutation.AdoptActive(activeSlotToAdopt);
            }
            // A known record that failed at any point after record acquisition is not a valid restore baseline. This is
            // especially important when the host restore returned success but stream disposal then threw: discard any
            // partially-restored host only after the watermark retirement has committed, then begin the ordered replay
            // against a fresh host. The retirement-write failure path is deliberately excluded by the flag above.
            if (knownRecordObtained &&
                _stateRestoreSource == StateRestoreSource.Failed &&
                !_restoreRetirementFailed)
            {
                RecreateHostForFullRebuild();
                _orderedRebuildFromFreshHost =
                    _checkpointMutation is { IsCapable: true, PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true };
                restoredFromExternalStore = false;
                forceFullCatchUp = true;
            }

            if (!restoredFromExternalStore && !_restoreRetirementFailed)
            {
                _logger.LogInformation("No persisted state, will perform full catch-up: {ProjectorName}", projectorName);
                forceFullCatchUp = true;
            }
        }

        ThrowIfRestoreCancelled(cancellationToken);
        await base.OnActivateAsync(cancellationToken);
        ThrowIfRestoreCancelled(cancellationToken);

        // Cleanup stale temp files from previous activations
        if (_tempFileSnapshotManager is not null)
        {
            await _tempFileSnapshotManager.CleanupStaleFilesAsync();
        }

        ThrowIfRestoreCancelled(cancellationToken);
        // After activation, start catch-up in background (fire-and-forget).
        // This prevents Orleans activation timeout when catch-up takes longer than 30 seconds.
        // Queries will return partial/stale data with IsCatchUpInProgress=true until catch-up completes.
        // Re-establish any persisted fault BEFORE the (fire-and-forget) catch-up starts, so the first query fails
        // closed instead of answering empty/partial success in the window before catch-up re-reaches the poison.
        await RestoreProjectionFaultIfPersistedAsync();
        ThrowIfRestoreCancelled(cancellationToken);
        _activationRestoreCompleted = true;

        // If nothing was restored, we cannot be sure a fault is not waiting in the un-caught-up tail (its descriptor
        // may have been lost to a process crash while persistence was failing). The first query must therefore
        // synchronously catch up before it can answer — no fresh-activation empty-success window.
        // SEK-G85: skip when a tombstone arm episode already armed the gate — a second Arm() would bump generation and
        // clear TombstoneFailClosedPending before queries can observe the fail-closed window.
        if (_projectionFault is null && !_restoreRetirementFailed && _tombstoneFailClosedArmGeneration == 0)
        {
            ArmActivationFirstQueryGate();
        }

        if (!_restoreRetirementFailed)
        {
            if (BoundedWaitPending)
            {
                ObserveCatchUpRestart(CatchUpFromEventStoreAsync(forceFullCatchUp));
            }
            else
            {
                _ = CatchUpFromEventStoreAsync(forceFullCatchUp);
            }
        }

        // Auto-start subscription so stream-only projections resume after crashes/restarts.
        if (!_restoreRetirementFailed)
        {
            try
            {
                await StartSubscriptionAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to auto-start stream subscription on activation: {ProjectorName}",
                    projectorName);
            }
        }

        // Mark state restore source based on whether we need full catch-up
        if (_restoreRetirementFailed)
        {
            _activationHealthy = false;
            _logger.LogError(
                MultiProjectionLogEvents.UnhealthyActivation,
                "Grain activation halted: integrity watermark retirement failed; no durable checkpoint was committed: {ProjectorName}, Reason: {Reason}",
                projectorName,
                _activationFailureReason);
        }
        else if (_stateRestoreSource == StateRestoreSource.Failed && _eventsProcessed == 0)
        {
            // External store restore failed, catch-up will rebuild state
            _activationHealthy = false;
            _logger.LogWarning(
                MultiProjectionLogEvents.UnhealthyActivation,
                "Grain activated without persisted state - catch-up in progress: {ProjectorName}, Reason: {Reason}",
                projectorName, _activationFailureReason);
        }
        else if (forceFullCatchUp && _stateRestoreSource != StateRestoreSource.Failed)
        {
            _stateRestoreSource = StateRestoreSource.FullCatchUp;
            _stateRestoredAt = DateTime.UtcNow;
        }

        _logger.LogInformation(
            MultiProjectionLogEvents.ActivationCompleted,
            "Grain activation completed (catch-up running in background): {ProjectorName}",
            projectorName);
    }

    public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        using var applyLease = await EnterApplyAsync();
        _reloadTimer?.Dispose();
        _isDeactivating = true;
        var projectorName = GetProjectorName();
        _logger.LogInformation(
            MultiProjectionLogEvents.DeactivationStarted,
            "Grain deactivation started: {ProjectorName}, Reason: {Reason}",
            projectorName, reason);

        // Stop catch-up if active
        if (_catchUpProgress.IsActive)
        {
            _catchUpProgress.IsActive = false;
            _catchUpTimer?.Dispose();
            _catchUpTimer = null;
        }
        ResetCatchUpFailureTracking();
        EndCatchUpDeactivationDelay();

        // Persist state before deactivation
        try
        {
            var persistResult = ReloadBlocked ? PersistAttempt.Completed(true) : await PersistStateUnderGateAsync(isCompletionPersist: false);
            if (persistResult.Failure is { } persistFailure)
            {
                _logger.LogError(
                    MultiProjectionLogEvents.DeactivationPersistFailed,
                    persistFailure,
                    "PersistStateAsync failed during deactivation: {ProjectorName}",
                    projectorName);
            }
            else if (!persistResult.Value)
            {
                _logger.LogWarning(
                    MultiProjectionLogEvents.DeactivationPersistFailed,
                    "PersistStateAsync returned false during deactivation: {ProjectorName}",
                    projectorName);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                MultiProjectionLogEvents.DeactivationPersistCancelled,
                "State persistence cancelled during shutdown: {ProjectorName}",
                projectorName);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                MultiProjectionLogEvents.DeactivationPersistFailed,
                ex,
                "Failed to persist state during deactivation: {ProjectorName}",
                projectorName);
        }

        // Clean up Orleans resources
        try
        {
            if (_orleansStreamHandle != null)
            {
                await _orleansStreamHandle.UnsubscribeAsync();
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Stream unsubscription cancelled: {ProjectorName}", projectorName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to unsubscribe from stream: {ProjectorName}", projectorName);
        }

        // Flush any remaining events
        try
        {
            await FlushUnderGateAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush event buffer: {ProjectorName}", projectorName);
        }

        _persistTimer?.Dispose();
        _fallbackTimer?.Dispose();
        _batchTimer?.Dispose();
        _catchUpTimer?.Dispose();
        _faultPersistRetryTimer?.Dispose();
        _projectionStatusTimer?.Dispose();

        await base.OnDeactivateAsync(reason, cancellationToken);
    }

    /// <inheritdoc />
    public Task<ProjectionFaultReadResult> TryGetProjectionFaultAsync() =>
        GrainFailureTransport.PrepareAsync(TryGetProjectionFaultCoreAsync(), () => ServiceProvider);

    private async Task<ProjectionFaultReadResult> TryGetProjectionFaultCoreAsync()
    {
        await EnsureInitializedAsync();

        // This is intentionally the immutable committed snapshot, never _projectionFault or the host. During a
        // fault-persistence outage the live actor still fails closed while this returns empty: handing out a live
        // token that ResetProjectionFaultAsync is guaranteed to reject would be worse than reporting no COMMITTED
        // descriptor. Conversely, only a null FaultEventId is "none"; any partial/corrupt committed descriptor is
        // a read failure, not a healthy answer.
        var committed = _stateStore.Committed;
        if (committed.FaultEventId is null)
        {
            return ProjectionFaultReadResult.NoCommittedFault;
        }

        if (string.IsNullOrWhiteSpace(committed.ProjectorName) ||
            string.IsNullOrWhiteSpace(committed.FaultEventId) ||
            string.IsNullOrWhiteSpace(committed.FaultEventType) ||
            string.IsNullOrWhiteSpace(committed.FaultPosition) ||
            committed.FaultMessage is null ||
            committed.FaultedAtUtcTicks <= 0 ||
            !Guid.TryParse(committed.FaultEventId, out var faultEventId))
        {
            throw new InvalidOperationException(
                "The committed projection-fault descriptor is incomplete or malformed and cannot be used as a reset token.");
        }

        var firstObservedUtc = new DateTime(committed.FaultedAtUtcTicks, DateTimeKind.Utc);
        return new ProjectionFaultReadResult(
            HasFault: true,
            Fault: new ProjectionFaultInfo(
                committed.ProjectorName,
                faultEventId,
                committed.FaultEventType,
                committed.FaultPosition,
                committed.FaultMessage,
                firstObservedUtc));
    }

    /// <inheritdoc />
    public Task<bool> ResetProjectionFaultAsync(ResetProjectionFaultRequest request) =>
        GrainFailureTransport.PrepareAsync(ResetProjectionFaultCoreAsync(request), () => ServiceProvider);

    private async Task<bool> ResetProjectionFaultCoreAsync(ResetProjectionFaultRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        await EnsureInitializedAsync();
        using var applyLease = await EnterApplyAsync();
        if (_host is null)
        {
            throw new InvalidOperationException("Projection host not initialized");
        }

        GrainStateWriteOutcome outcome;
        try
        {
            // ONE atomic precondition inside the single-writer gate: projector name + fault event id + fault position
            // must all match the CURRENT persisted descriptor (the concurrency authority). A mismatch or missing value
            // in ANY field fails the guard with zero mutation, zero provider write, zero external delete, zero live
            // clear. On a match, still inside the gate, the derived EXTERNAL snapshot is invalidated (beforeWrite) so a
            // fresh activation cannot restore a pre-poison snapshot, then the descriptor + derived checkpoint are
            // durably cleared copy-on-write. A same-token race serialises: the first commits and clears the descriptor,
            // so the second's guard no longer matches and it does nothing.
            outcome = await WriteWithRetryAsync(
                GrainStateWriteKind.OperatorReset,
                ResetDerivedStateForFullRebuild,
                committed => FaultTokenMatchesCommitted(committed, request),
                beforeWrite: () => InvalidateExternalDerivedSnapshotAsync());
        }
        catch (Exception ex)
        {
            // The external-snapshot invalidation or the persisted clear write failed: the committed descriptor is
            // retained (rolled back) and the LIVE actor fault is untouched, so state/scalar/list queries stay rejected
            // and fault-persist retry stays coherent.
            _lastError = $"Projection fault reset failed: {ex.Message}";
            throw;
        }

        if (outcome != GrainStateWriteOutcome.Committed)
        {
            throw new InvalidOperationException(
                "Projection fault reset rejected: the request token does not match the current persisted fault "
                + "(wrong/missing projector, event id, or position; stale token; or no fault present).");
        }

        // Durable clear committed (descriptor + derived checkpoint gone; external snapshot invalidated). Only now clear
        // the LIVE actor fault and REBUILD in-activation: recreate a fresh host and re-arm the first-query barrier, so
        // the very next query synchronously catches up from the beginning before it can answer — no early healthy
        // window, no reliance on a deactivation cycle. If the poison remains, the per-event boundary re-establishes and
        // persists the fault again on rebuild (reset never skips or quarantines); a permanent clear is earned only when
        // the same position replays successfully.
        ClearLiveProjectionFault();
        if (UsesExternalValues)
        {
            ClearExternalReload();
            _retrySeconds = InitialRetrySeconds;
        }
        RecreateHostForFullRebuild();
        _orderedRebuildFromFreshHost =
            _checkpointMutation is { IsCapable: true, PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true };
        return true;
    }

    private static bool FaultTokenMatchesCommitted(
        IReadOnlyMultiProjectionGrainState committed,
        ResetProjectionFaultRequest request) =>
        // Every request AND persisted field must be present (non-null, non-empty) before any equality check — a null or
        // empty value in any of them is a non-match, never normalized to "". Only then does exact equality decide.
        !string.IsNullOrEmpty(request.ProjectorName) &&
        !string.IsNullOrEmpty(request.FaultEventId) &&
        !string.IsNullOrEmpty(request.FaultPosition) &&
        !string.IsNullOrEmpty(committed.ProjectorName) &&
        !string.IsNullOrEmpty(committed.FaultEventId) &&
        !string.IsNullOrEmpty(committed.FaultPosition) &&
        string.Equals(committed.ProjectorName, request.ProjectorName, StringComparison.Ordinal) &&
        string.Equals(committed.FaultEventId, request.FaultEventId, StringComparison.Ordinal) &&
        string.Equals(committed.FaultPosition, request.FaultPosition, StringComparison.Ordinal);

    private sealed class CheckpointPayloadMismatchException()
        : InvalidOperationException("Checkpoint payload does not match the active slot.");

    private async Task<MultiProjectionStateRecord?> ReadRestoreRecordAsync(
        string name, string version, CheckpointSlot? slot, CancellationToken cancellationToken)
    {
        // Absence follows the normal missing-record path, including the integrity watermark reset.
        if (slot is { Exists: false } || _multiProjectionStateStore is null) return null;
        var record = await _multiProjectionStateStore.GetLatestForVersionAsync(name, version, cancellationToken);
        // The payload lookup may be weaker than the slot read. This checks metadata, not stream bytes.
        // A null slot.Record keeps today's path (no metadata to match), so only a recorded Active slot treats a
        // missing payload as a mismatch.
        if (record is null && slot is { IsActive: true, Record: not null }) throw new CheckpointPayloadMismatchException();
        if (record is not null && slot?.Record is { } expected && (
            record.LastSortableUniqueId != expected.LastSortableUniqueId ||
            record.EventsProcessed != expected.EventsProcessed ||
            record.UpdatedAt != expected.UpdatedAt ||
            record.OffloadKey != expected.OffloadKey))
            throw new CheckpointPayloadMismatchException();
        return record;
    }

    // Invalidates the derived EXTERNAL snapshot (Postgres/Cosmos IMultiProjectionStateStore) for the current projector +
    // version, so a fresh activation cannot restore a pre-poison snapshot and the rebuild starts from the beginning.
    // Derived-state only — this never deletes authoritative events. A no-op when no external store is configured.
    private async Task InvalidateExternalDerivedSnapshotAsync(CancellationToken cancellationToken = default, bool requireConfirmed = false)
    {
        if (_multiProjectionStateStore is null || _host is null)
        {
            return;
        }

        // Route the invalidation through the external-store coordinator so any parked/in-flight snapshot upsert completes
        // BEFORE this invalidation, and no upsert runs concurrently with it.
        await _externalStore.InvalidateAsync(() =>
        {
            // A queued restore retirement must re-check after acquiring the external mutation gate too.
            cancellationToken.ThrowIfCancellationRequested();
            return PerformCheckpointInvalidationCoreAsync(cancellationToken, requireConfirmed);
        });
    }

    // The SINGLE capability-aware invalidation shared by the retrograde-rebuild path and the admin DeleteExternalStateAsync
    // path — always run inside the external-store coordinator. Delegates to the sole CheckpointMutationCoordinator (durable
    // bump+tombstone CAS on a capable store; verified legacy delete otherwise). The grain holds no raw checkpoint mutation reach.
    private async Task PerformCheckpointInvalidationCoreAsync(CancellationToken cancellationToken = default, bool requireConfirmed = false)
    {
        _orderedRebuildFromFreshHost = false;
        if (requireConfirmed) EnsureOperatorRebuildAllowed();
        var result = await _checkpointMutation!.InvalidateAsync(GetProjectorName(), _host!.GetProjectorVersion(), cancellationToken);
        if (requireConfirmed)
        {
            EnsureOperatorRebuildAllowed();
            if (result == CheckpointInvalidationResult.Indeterminate)
                throw new InvalidOperationException("External checkpoint invalidation was not confirmed.");
        }
    }

    // True while a fault exists on the live actor OR the committed persisted descriptor. No external snapshot may be
    // upserted in this state — a faulted projection has no valid derived state, and this stops a stale/late upsert from
    // recreating data a reset is invalidating.
    private bool ExternalPersistenceBlockedByFault() =>
        _host?.CurrentFault is not null || _stateStore.Committed.FaultEventId is not null;

    // The one path every external snapshot upsert (normal persist, streaming persist, version rewrite) goes through:
    // serialised on the external-store coordinator AND rejected while faulted. When faulted it returns a
    // failed outcome carrying ExternalPersistenceBlockedByFaultException (NOT a success carrying false), so every
    // caller inspecting only IsSuccess takes the not-saved branch and cannot report the snapshot as saved or advance
    // persisted metadata after the rejection.
    private Task<PersistAttempt> UpsertExternalStateCoordinatedAsync(
        MultiProjectionStateWriteRequest request,
        Stream stream,
        IProjectionActorHost? snapshotHost,
        int offloadThreshold)
    {
        if (_checkpointMutation is null)
        {
            return Task.FromResult(PersistAttempt.Completed(false));
        }

        // SEK-G20: every product persist goes through the sole CheckpointMutationCoordinator — an EXPECTED-TOKEN CAS on a
        // capable store (a stale writer is ConditionRejected and NEVER re-contaminates the row; a rebuilt commit is one
        // atomic same-row CAS on the exact tombstone token), or the legacy unconditional upsert on a non-capable store.
        // The grain holds no raw checkpoint mutation reach. Serialised on the external-store coordinator gate here.
        return _externalStore.UpsertAsync(async () =>
        {
            // Version rewrites pass null: they serialize a stored record, so guard the live host at gate entry.
            var writeHost = snapshotHost ?? _host;
            var sameVersion = string.Equals(request.ProjectorVersion, writeHost?.GetProjectorVersion(), StringComparison.Ordinal);
            if (sameVersion && IsStaleCheckpointHost(writeHost))
            {
                _logger.LogDebug("[{ProjectorName}] External checkpoint save blocked for stale host", request.ProjectorName);
                return PersistAttempt.Failed(new ExternalPersistenceBlockedByStaleHostException());
            }

            var previousSlot = _checkpointMutation.AdoptedSlot;
            var heldGeneration = previousSlot?.Generation ?? 0;
            if (ReloadBlocked) return PersistAttempt.Completed(false);
            var outcome = await _checkpointMutation.PersistAsync(request, stream, offloadThreshold, sameVersion);
            if (UsesExternalValues && outcome.Failure is null && sameVersion && snapshotHost != null)
                _durableSnapshotPosition = request.LastSortableUniqueId;
            var result = outcome.Failure is { } persistFailure
                ? PersistAttempt.Failed(persistFailure)
                : PersistAttempt.Completed(true);
            var adoptedGeneration = _checkpointMutation.AdoptedSlot?.Generation ?? 0;
            if (!result.IsSuccess && sameVersion && ReferenceEquals(writeHost, _host) && IsStaleCheckpointHost(writeHost))
            {
                _logger.LogWarning(
                    MultiProjectionLogEvents.StaleCheckpointHost,
                    "[{ProjectorName}] Checkpoint rejected (held generation {HeldGeneration}, observed {AdoptedGeneration}); host must replay before saving",
                    request.ProjectorName, heldGeneration, adoptedGeneration);
                result = PersistAttempt.Failed(new ExternalPersistenceBlockedByStaleHostException());
            }
            if (!ReferenceEquals(previousSlot, _checkpointMutation.AdoptedSlot) || result.IsSuccess)
            {
                _orderedRebuildFromFreshHost = false;
            }
            return result;
        });
    }

    // Arm before any restore or gate await. Only successful completion can release direct deliveries.
    private IProjectionActorHost CreateProjectionHost(string name, GeneralMultiProjectionActorOptions options)
    {
        var host = _actorHostFactory.Create(name, options, _logger);
        if (host is IRebuildSignalingHost { UsesExternalValues: true }) _restoredCatchUpPending = true;
        return host;
    }

    // Recreates a fresh actor host in the current activation and re-arms the first-query barrier, so the next query
    // rebuilds the projection from the beginning (external snapshot invalidated, checkpoint cleared). No deactivation
    // cycle is required and no early healthy answer is possible before the barrier's synchronous catch-up.
    private void RecreateHostForFullRebuild()
    {
        ResetHostProgress();
        if (UsesExternalValues)
        {
            _externalRebuild = true;
            _durableSnapshotPosition = null;
            _lastPersistedSafeWindowThreshold = null;
            _catchUpStartPositions.Clear();
        }

        _host = CreateProjectionHost(GetProjectorName(), _mergedActorOptions ?? DefaultActorOptions);
        // Keep the stale host blocked if creation throws. After assignment, host identity blocks it.
        _staleCheckpointHost = null;
        _hostIsPristine = true;
        // Recreation is synchronous; friend observers for this notification must complete synchronously.
        CatchUpProductionTestHooks.PublishSynchronous(
            CatchUpProductionHookPoint.HostRecreated,
            new CatchUpProductionObservation(_serviceId, GetProjectorName(), null, null));
        VerifyPinnedProjectionStatusWriterIdentityAfterHostRecreation();
        _firstQueryGate.Arm();
    }

    private void ResetHostProgress()
    {
        _retryExternalReplay = false;
        _restoredEventsProcessed = 0;
        _rebuildWarningLogged = false;
        _eventsProcessed = 0;
        ClearProcessedEventCache();
        _unsafeEventIds.Clear();
        _eventBuffer.Clear();
        _pendingStreamEvents.Clear();
        _pendingExternalEvents.Clear();
        _pendingExternalById.Clear();
        CompactRetainedCollections();
        _liveLastPosition = null;
        lock (_projectionStatusCursorGate)
        {
            _lastAppliedSortableUniqueId = null;
            _lastTraversedSortableUniqueId = null;
        }
        Interlocked.Exchange(ref _projectionStatusDirty, 1);
        _projectionFault = null;
        _catchUpTimer?.Dispose();
        _catchUpTimer = null;
        _catchUpProgress = new CatchUpProgress { IsActive = false };
        ResetCatchUpPersistWindow(resetReadPath: true);
    }

    private void CaptureProjectionStatusWriterIdentity(string projectorName)
    {
        var host = _host ?? throw new InvalidOperationException("Projection status identity requires an actor host.");
        var identity = new ProjectionStatusWriterIdentity(
            _serviceId,
            projectorName,
            host.GetProjectorVersion(),
            string.IsNullOrWhiteSpace(_projectionStatusOptions.ClusterId)
                ? ProjectionStatusOptions.DefaultClusterId
                : _projectionStatusOptions.ClusterId);

        if (_projectionStatusWriterIdentity is null)
        {
            _projectionStatusWriterIdentity = identity;
            return;
        }

        if (!Equals(_projectionStatusWriterIdentity, identity))
        {
            _logger.LogWarning(
                "Projection status writer identity was already pinned; retaining {PinnedProjectorVersion} instead of {ObservedProjectorVersion}: {ProjectorName}",
                _projectionStatusWriterIdentity.ProjectorVersion,
                identity.ProjectorVersion,
                projectorName);
        }
    }

    private void VerifyPinnedProjectionStatusWriterIdentityAfterHostRecreation()
    {
        if (_projectionStatusWriterIdentity is not { } pinned || _host is null)
        {
            _logger.LogWarning("Projection host was recreated before a projection status writer identity was pinned: {ProjectorName}", GetProjectorName());
            return;
        }

        var recreatedVersion = _host.GetProjectorVersion();
        if (!string.Equals(pinned.ProjectorVersion, recreatedVersion, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Projection host recreation reported version {ObservedProjectorVersion}; retaining activation-pinned status version {PinnedProjectorVersion}: {ProjectorName}",
                recreatedVersion,
                pinned.ProjectorVersion,
                pinned.ProjectorName);
        }
    }

    // Clears the persisted fault descriptor AND the derived projection checkpoint on the candidate, so catch-up rebuilds
    // the projection from the beginning. Pure candidate mutation — no live actor side effect.
    private void ResetDerivedStateForFullRebuild(MultiProjectionGrainState s)
    {
        s.ProjectorName = GetProjectorName();
        s.SerializedState = null;
        s.LastPosition = null;
        s.SafeLastPosition = null;
        s.LastSortableUniqueId = null;
        s.EventsProcessed = 0;
        s.StateSize = 0;
        s.LastGoodSafeVersion = 0;
        s.LastGoodPayloadBytes = 0;
        s.LastGoodOriginalSizeBytes = 0;
        s.LastGoodEventsProcessed = 0;
        s.LastPersistTime = DateTime.UtcNow;
        ClearFaultFieldsOnCandidate(s);
    }

    private void MarkProjectionStatusDirty(
        string? traversedPosition = null,
        string? appliedPosition = null)
    {
        lock (_projectionStatusCursorGate)
        {
            if (!string.IsNullOrWhiteSpace(traversedPosition) &&
                (string.IsNullOrWhiteSpace(_lastTraversedSortableUniqueId) ||
                 string.Compare(traversedPosition, _lastTraversedSortableUniqueId, StringComparison.Ordinal) > 0))
            {
                _lastTraversedSortableUniqueId = traversedPosition;
            }

            if (!string.IsNullOrWhiteSpace(appliedPosition) &&
                (string.IsNullOrWhiteSpace(_lastAppliedSortableUniqueId) ||
                 string.Compare(appliedPosition, _lastAppliedSortableUniqueId, StringComparison.Ordinal) > 0))
            {
                _lastAppliedSortableUniqueId = appliedPosition;
            }
        }

        Interlocked.Exchange(ref _projectionStatusDirty, 1);
    }

    private async Task WriteProjectionStatusHeartbeatAsync()
    {
        if (_projectionStatusStore is null || !_projectionStatusOptions.Enabled ||
            Interlocked.Exchange(ref _projectionStatusWriteInProgress, 1) != 0)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_projectionStatusNextAttemptUtc > now)
            {
                return;
            }

            var writerIdentity = _projectionStatusWriterIdentity;
            if (writerIdentity is null)
            {
                _logger.LogDebug("Projection status writer identity has not been captured: {ProjectorName}", GetProjectorName());
                return;
            }

            var projectorName = writerIdentity.ProjectorName;
            var sequence = Volatile.Read(ref _projectionStatusSequence) + 1;
            string? lastAppliedPosition;
            string? lastTraversedPosition;
            lock (_projectionStatusCursorGate)
            {
                lastAppliedPosition = _lastAppliedSortableUniqueId;
                lastTraversedPosition = _lastTraversedSortableUniqueId;
            }

            var heartbeat = new ProjectionStatusHeartbeat(
                writerIdentity.ServiceId,
                writerIdentity.ProjectorName,
                writerIdentity.ProjectorVersion,
                writerIdentity.ClusterId,
                _activationId,
                sequence,
                _eventsProcessed,
                lastAppliedPosition ?? _liveLastPosition,
                lastTraversedPosition,
                now)
            {
                Phase = ResolveProjectionStatusPhase(),
                LeaseExpiresAtUtc = now + ResolveProjectionStatusLeaseDuration(),
                IsFaulted = IsProjectionStatusFaulted(),
                FaultMessage = ResolveProjectionStatusFaultMessage()
            };

            var writeTimeout = _projectionStatusOptions.HeartbeatWriteTimeout > TimeSpan.Zero
                ? _projectionStatusOptions.HeartbeatWriteTimeout
                : TimeSpan.FromSeconds(5);
            using var writeTimeoutCts = new CancellationTokenSource(writeTimeout);
            var expectedSequence = Volatile.Read(ref _projectionStatusSequence);
            var (outcome, writeFailure) = await TaskFailureCapture.CaptureAsync(_projectionStatusStore.UpsertAsync(
                heartbeat,
                expectedSequence,
                writeTimeoutCts.Token)).ConfigureAwait(false);
            if (writeFailure is not null)
            {
                ScheduleProjectionStatusRetry(now);
                if (ShouldLogProjectionStatusFailure(now, ref _projectionStatusLastFailureLogUtc))
                {
                    _logger.LogDebug(
                        writeFailure,
                        "[{ProjectorName}] Projection status heartbeat failed; projection execution is unaffected",
                        projectorName);
                }
                return;
            }

            if (outcome.Committed)
            {
                Volatile.Write(ref _projectionStatusSequence, outcome.Current?.Sequence ?? sequence);
                Interlocked.Exchange(ref _projectionStatusDirty, 0);
                _projectionStatusFailureAttempt = 0;
                _projectionStatusNextAttemptUtc = DateTimeOffset.MinValue;
            }
            else
            {
                // A missing row after an update attempt is a rebase, not an implicit create. Reset only the local fence;
                // the scheduled next operation will still use the provider-conditional expected=0 create path.
                if (outcome.ConflictDetails?.Reason == ProjectionStatusConflictReason.RowAbsent && expectedSequence > 0)
                {
                    Volatile.Write(ref _projectionStatusSequence, 0);
                }
                // Every other observed row is a normal CAS rebase. Adopt its exact sequence even when it moved backward
                // relative to this activation's stale local fence; the physical identity remains activation-pinned.
                else if (outcome.Current is { Sequence: var currentSequence })
                {
                    Volatile.Write(ref _projectionStatusSequence, currentSequence);
                }

                ScheduleProjectionStatusRetry(now);
                if (ShouldLogProjectionStatusFailure(now, ref _projectionStatusLastConflictLogUtc))
                {
                    _logger.LogWarning(
                        "[{ProjectorName}] Projection status heartbeat CAS conflict: {Reason}",
                        projectorName,
                        outcome.ConflictReason ?? "provider rejected stale sequence");
                }
            }
        }
        catch (Exception ex)
        {
            // Status is observability only.  Await the provider operation, but never allow an outage to fault or slow
            // the projection path.
            ScheduleProjectionStatusRetry(DateTimeOffset.UtcNow);
            var now = DateTimeOffset.UtcNow;
            if (ShouldLogProjectionStatusFailure(now, ref _projectionStatusLastFailureLogUtc))
            {
                _logger.LogDebug(
                    ex,
                    "[{ProjectorName}] Projection status heartbeat exception; projection execution is unaffected",
                    GetProjectorName());
            }
        }
        finally
        {
            Volatile.Write(ref _projectionStatusWriteInProgress, 0);
        }
    }

    private void ScheduleProjectionStatusRetry(DateTimeOffset now)
    {
        var attempt = Math.Min(6, ++_projectionStatusFailureAttempt);
        var retryBase = _projectionStatusOptions.HeartbeatRetryBase > TimeSpan.Zero
            ? _projectionStatusOptions.HeartbeatRetryBase
            : TimeSpan.FromSeconds(1);
        var retryCap = _projectionStatusOptions.HeartbeatRetryCap > TimeSpan.Zero
            ? _projectionStatusOptions.HeartbeatRetryCap
            : TimeSpan.FromSeconds(30);
        var candidateTicks = retryBase.Ticks * Math.Pow(2, attempt - 1);
        var delayTicks = Math.Min(retryCap.Ticks, Math.Max(1, (long)Math.Min(long.MaxValue, candidateTicks)));
        var delay = TimeSpan.FromTicks(delayTicks);
        _projectionStatusNextAttemptUtc = now + delay;
        Interlocked.Exchange(ref _projectionStatusDirty, 1);
    }

    private bool ShouldLogProjectionStatusFailure(DateTimeOffset now, ref DateTimeOffset lastLoggedUtc)
    {
        var interval = _projectionStatusOptions.HeartbeatFailureLogInterval > TimeSpan.Zero
            ? _projectionStatusOptions.HeartbeatFailureLogInterval
            : TimeSpan.FromSeconds(30);
        if (now - lastLoggedUtc < interval)
        {
            return false;
        }

        lastLoggedUtc = now;
        return true;
    }

    private string ResolveProjectionStatusPhase()
    {
        if (IsProjectionStatusFaulted())
        {
            return ProjectionStatusPhases.Faulted;
        }

        if (!_isInitialized)
        {
            return ProjectionStatusPhases.Starting;
        }

        return _catchUpProgress.IsActive
            ? ProjectionStatusPhases.CatchingUp
            : ProjectionStatusPhases.Active;
    }

    private bool IsProjectionStatusFaulted() =>
        _projectionFault is not null ||
        _stateStore.Committed.FaultEventId is not null ||
        !_activationHealthy;

    private string? ResolveProjectionStatusFaultMessage() =>
        _projectionFault?.Message ??
        _stateStore.Committed.FaultMessage ??
        _activationFailureReason;

    private TimeSpan ResolveProjectionStatusLeaseDuration()
    {
        var interval = _projectionStatusOptions.HeartbeatInterval > TimeSpan.Zero
            ? _projectionStatusOptions.HeartbeatInterval
            : TimeSpan.FromSeconds(30);
        return TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(1).Ticks, interval.Ticks * 2));
    }

    private async Task EnsureInitializedAsync()
    {
        if (_isInitialized) return;

        _isInitialized = true;

        ApplyPersistPolicySettings(GetProjectorName());

        // Set up periodic persistence timer
        if (_persistInterval > TimeSpan.Zero)
        {
            _persistTimer = this.RegisterGrainTimer(
                async () =>
                {
                    await PersistStateCoreAsync(isCompletionPersist: false);
                    if (_multiProjectionStateStore is IPersistTestObserver observer) observer.TimerAttemptFinished();
                },
                new GrainTimerCreationOptions
                {
                    DueTime = _persistInterval,
                    Period = _persistInterval,
                    Interleave = true
                });
        }

        // Set up fallback check timer
        if (FallbackSchedule(_fallbackCheckIntervalSeconds, Random.Shared.NextDouble()) is { } schedule)
            _fallbackTimer = this.RegisterGrainTimer(FallbackEventCheckAsync, schedule);

        // Set up batch flush timer
        _batchTimer = this.RegisterGrainTimer(
            async () => await FlushEventBufferAsync(),
            new GrainTimerCreationOptions
            {
                DueTime = _batchTimeout,
                Period = _batchTimeout,
                Interleave = true
            });

        if (_projectionStatusStore is not null && _projectionStatusOptions.Enabled)
        {
            var interval = _projectionStatusOptions.HeartbeatInterval > TimeSpan.Zero
                ? _projectionStatusOptions.HeartbeatInterval
                : TimeSpan.FromSeconds(30);
            _projectionStatusTimer = this.RegisterGrainTimer(
                async () => await WriteProjectionStatusHeartbeatAsync(),
                new GrainTimerCreationOptions
                {
                    DueTime = TimeSpan.Zero,
                    Period = interval,
                    Interleave = true,
                    KeepAlive = false
                });
        }
    }

    public Task RequestDeactivationAsync()
    {
        EndCatchUpDeactivationDelay();
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    private void BeginCatchUpDeactivationDelay()
    {
        DelayDeactivation(_catchUpDeactivationDelay);
        _catchUpDeactivationDelayActive = true;
    }

    private void RenewCatchUpDeactivationDelay()
    {
        if (!_catchUpDeactivationDelayActive)
        {
            return;
        }
        DelayDeactivation(_catchUpDeactivationDelay);
    }

    private void EndCatchUpDeactivationDelay()
    {
        if (!_catchUpDeactivationDelayActive)
        {
            return;
        }
        DelayDeactivation(TimeSpan.Zero);
        _catchUpDeactivationDelayActive = false;
    }

    private void ResetCatchUpFailureTracking()
    {
        _catchUpConsecutiveFailureCount = 0;
        _catchUpFailureWindowStartUtc = null;
    }

    /// <summary>
    ///     On the first query of a fresh activation that restored no fault, synchronously catches up to the event-store
    ///     head BEFORE the query can answer, and persists any fault that catch-up re-establishes. A fault whose
    ///     descriptor was lost (a crash while persistence was failing) is therefore re-established before any success,
    ///     closing the restart window. It is per-activation and runs once; an already-active projection's ordinary lag
    ///     is untouched, and it is a fast no-op when the projection is already at head.
    ///     Callers share ONE in-flight barrier task, so concurrent first callers all await the same work and all
    ///     observe the same outcome. A head/read/catch-up failure is never swallowed: the barrier throws (the original
    ///     exception is preserved) and is NOT marked complete, so the query fails closed and the next query retries —
    ///     no caller reaches empty/current state because a flag was cleared early.
    /// </summary>
    private Task EnsureFirstQuerySyncCatchUpAsync() => ReloadBlocked ? Task.CompletedTask : _firstQueryGate.EnsureAsync(RunFirstQuerySyncCatchUpAsync);

    private bool TombstoneFailClosedPending =>
        _tombstoneFailClosedArmGeneration != 0
        && _firstQueryGate.IsPending
        && _firstQueryGate.ArmGeneration == _tombstoneFailClosedArmGeneration;

    private static InvalidOperationException CreateTombstoneRebuildPendingException() =>
        new(
            MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix + " checkpoint tombstone force-full catch-up is still in progress; "
            + "the query fails closed rather than await the forced full replay.");

    private static bool IsTombstoneFailClosedException(Exception ex) =>
        ex is InvalidOperationException
        && ex.Message.StartsWith(MultiProjectionQueryFailClosedMessages.RebuildPendingPrefix, StringComparison.Ordinal)
        && ex.Message.Contains("checkpoint tombstone", StringComparison.Ordinal);

    private static bool IsQueryFailClosedException(Exception ex) =>
        IsTombstoneFailClosedException(ex) ||
        (ex is InvalidOperationException && ex.Message.StartsWith(
            MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix, StringComparison.Ordinal));

    // Generic activation may resume a durable marker. Other arm sites remain excluded unless
    // the runtime rebuild explicitly starts a fresh-host bounded replay episode.
    private void ArmActivationFirstQueryGate()
    {
        _firstQueryGate.Arm();
        if (_stateStore.Committed is IRebuildMarkerState { RebuildRequired: true })
        {
            ArmBoundedFullReplayEpisode();
        }
        else if (_firstQueryCatchUpMaxWaitMs > 0)
        {
            _boundedWaitArmGeneration = _firstQueryGate.ArmGeneration;
        }
    }

    private void ArmBoundedFullReplayEpisode()
    {
        if (_firstQueryCatchUpMaxWaitMs <= 0) return;
        _boundedWaitArmGeneration = _firstQueryGate.ArmGeneration;
        _boundedFullReplayArmGeneration = _firstQueryGate.ArmGeneration;
    }

    private bool IsBoundedWaitEpisode => _boundedWaitArmGeneration != 0 &&
        _boundedWaitArmGeneration == _firstQueryGate.ArmGeneration;
    private bool BoundedWaitPending => IsBoundedWaitEpisode && _firstQueryGate.IsPending;
    private bool HasLiveProjectionFault => _host?.CurrentFault is not null || _projectionFault is not null;
    private string? LastBackgroundCatchUpError => IsBoundedWaitEpisode &&
        _backgroundErrorArmGeneration == _boundedWaitArmGeneration ? _lastBackgroundCatchUpError : null;

    private void RecordBackgroundCatchUpFailure(Exception ex, int generation)
    {
        if (BoundedWaitPending && generation == _boundedWaitArmGeneration)
        {
            _backgroundErrorArmGeneration = generation;
            _lastBackgroundCatchUpError = $"{DateTime.UtcNow:O}: {ex.Message}";
        }
    }

    private async Task AwaitFirstQueryCatchUpAsync()
    {
        if (CanReadWhileReloading) return;
        if (!BoundedWaitPending)
        {
            while (_firstQueryGate.IsPending)
            {
                if (CanReadWhileReloading) return;
                if (await ResolveRebuildBeforeQueryAsync() is { } rebuildError) throw rebuildError;
                try { await EnsureFirstQuerySyncCatchUpAsync(); }
                catch (ExternalValueUnavailableException) when (CanReadWhileReloading)
                {
                    return;
                }
                if (BoundedWaitPending)
                {
                    await AwaitFirstQueryCatchUpAsync();
                    return;
                }
            }
            return;
        }

        var generation = _firstQueryGate.ArmGeneration;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        if (_boundedWaiters?.Generation != generation)
            _boundedWaiters = new BoundedWaiters(generation, _firstQueryCatchUpMaxWaitMs);
        var waiters = _boundedWaiters;
        try
        {
            waiters.Register(deadline, CreateBoundedHeadReader());
            if (!HasLiveProjectionFault)
            {
                KickGateProgressIfNeeded(forceFull: _boundedFullReplayArmGeneration == generation);
            }
            while (generation == _firstQueryGate.ArmGeneration && BoundedWaitPending && !HasLiveProjectionFault &&
                   deadline.ElapsedMilliseconds < _firstQueryCatchUpMaxWaitMs)
            {
                if (CanReadWhileReloading) return;
                await Task.Delay((int)Math.Max(1, Math.Min(20, _firstQueryCatchUpMaxWaitMs - deadline.ElapsedMilliseconds)));
            }
        }
        finally
        {
            waiters.Remove(deadline);
        }

        // A re-arm ends this episode; obey the replacement arm's own wait contract.
        if (generation != _firstQueryGate.ArmGeneration)
        {
            await AwaitFirstQueryCatchUpAsync();
            return;
        }
        if (HasLiveProjectionFault)
        {
            _firstQueryGate.SatisfyForFault(generation);
            return;
        }
        if (!BoundedWaitPending)
        {
            return;
        }
        throw new InvalidOperationException(
            $"{MultiProjectionQueryFailClosedMessages.CatchUpInProgressPrefix} projector '{GetProjectorName()}', " +
            $"current position '{_catchUpProgress.CurrentPosition?.Value ?? "beginning"}', " +
            $"target position '{_catchUpProgress.TargetPosition?.Value ?? "unknown"}', events processed {_eventsProcessed}" +
            (LastBackgroundCatchUpError is { } error ? $"; last background attempt failed: {error}" : "."));
    }

    private Exception? TryTombstoneFailClosedBlock()
    {
        if (!TombstoneFailClosedPending)
        {
            return null;
        }

        KickTombstoneGateProgressIfNeeded();
        return CreateTombstoneRebuildPendingException();
    }

    private bool ForcedCatchUpReachedAuthoritativeHead() =>
        _catchUpProgress.ConsecutiveEmptyBatches >= MaxConsecutiveEmptyBatches;

    private void KickTombstoneGateProgressIfNeeded() => KickGateProgressIfNeeded(forceFull: true);

    private void KickGateProgressIfNeeded(bool forceFull)
    {
        if (ReloadBlocked) return;
        // A busy owner will either start the run or leave the next poll to kick it.
        using var lease = _externalApplyGate?.TryEnter();
        if (_externalApplyGate != null && lease == null) return;
        // The idle Ensure owns progress while its authoritative read is pending, even with no timer.
        // Bounded polls must observe that attempt rather than recover it as stale and replace its run.
        if ((!forceFull || IsBoundedWaitEpisode) && (HasLiveProjectionFault ||
            (IsBoundedWaitEpisode && (_firstQueryGate.IsInFlight ||
                _boundedGateSettlement is { IsCompleted: false } ||
                _boundedCatchUpInitiation is { IsCompleted: false })))) return;

        if (!forceFull && BoundedWaitPending)
        {
            // The guards above exclude Ensure, settlement and initiation owners. A timer still owns an active
            // run; only timerless, ownerless progress may be released, even if its last attempt was recent.
            if (_catchUpProgress.IsActive && _catchUpTimer is null)
            {
                RecoverStaleCatchUpIfNeeded(GetProjectorName());
            }
            // The shared background Ensure resumes from the host's current position after a transient failure
            // or an invocation that exhausted its batch limit without reaching the authoritative head.
            if (!_catchUpProgress.IsActive) ObserveEnsureAsync(EnsureFirstQuerySyncCatchUpAsync);
            return;
        }

        RecoverStaleCatchUpIfNeeded(GetProjectorName());

        if (_catchUpProgress.IsActive)
        {
            return;
        }

        if (!ForcedCatchUpReachedAuthoritativeHead())
        {
            ObserveCatchUpRestart(CatchUpFromEventStoreAsync(forceFull && _hostIsPristine));
            return;
        }

        ObserveEnsureAsync(EnsureFirstQuerySyncCatchUpAsync);
    }

    private void ObserveEnsureAsync(Func<Task> ensureWork)
    {
        if (BoundedWaitPending)
        {
            // Cover the Task.Yield scheduling window before Ensure publishes the gate's in-flight task.
            if (_boundedGateSettlement is { IsCompleted: false } || _firstQueryGate.IsInFlight) return;
            _boundedGateSettlement = ObserveEnsureInnerAsync(ensureWork);
            return;
        }
        _ = ObserveEnsureInnerAsync(ensureWork);
    }

    private async Task ObserveEnsureInnerAsync(Func<Task> ensureWork)
    {
        var generation = _firstQueryGate.ArmGeneration;
        if (BoundedWaitPending)
        {
            // Even stores whose reads complete synchronously must not replay inline in the poll's kick.
            await Task.Yield();
            if (generation != _firstQueryGate.ArmGeneration) return;
        }
        try
        {
            await ensureWork();
        }
        catch (Exception ex)
        {
            RecordBackgroundCatchUpFailure(ex, generation);
            _logger.LogWarning(
                ex,
                "[{ProjectorName}] First-query fail-closed Ensure kick faulted",
                GetProjectorName());
        }
    }

    private void ObserveCatchUpRestart(Task catchUpTask)
    {
        // Initiation can be awaiting its checkpoint with no timer registered yet. Polls observe that run instead of
        // treating its temporarily missing timer as stale and starting another initiation.
        if (IsBoundedWaitEpisode) _boundedCatchUpInitiation = catchUpTask;
        _ = ObserveCatchUpRestartInnerAsync(catchUpTask);
    }

    private async Task ObserveCatchUpRestartInnerAsync(Task catchUpTask)
    {
        var generation = _firstQueryGate.ArmGeneration;
        try
        {
            await catchUpTask;
        }
        catch (Exception ex)
        {
            RecordBackgroundCatchUpFailure(ex, generation);
            _logger.LogWarning(
                ex,
                "[{ProjectorName}] First-query fail-closed catch-up restart faulted",
                GetProjectorName());
        }
    }

    private void KickTombstoneIdleEnsureIfNeededAfterTimerCompleteCatchUp()
    {
        if (TombstoneFailClosedPending || BoundedWaitPending)
        {
            ObserveEnsureAsync(EnsureFirstQuerySyncCatchUpAsync);
        }
    }

    private async Task RunFirstQuerySyncCatchUpAsync()
    {
        // Publish the gate's in-flight owner before a synchronous provider can signal a rebuild and
        // re-arm it. Otherwise the old Ensure assignment can overwrite the replacement's cleared owner.
        await Task.Yield();
        var generation = _firstQueryGate.ArmGeneration;
        if (_host is null)
        {
            return;
        }

        // Already faulted (a persisted descriptor was restored, or an earlier in-call refresh established it): the
        // query fails on the live fault regardless, so there is nothing to catch up.
        if (_host.CurrentFault is not null)
        {
            return;
        }

        // Read the AUTHORITATIVE event-store head. If we cannot read it, we cannot prove there is no poison in the
        // un-caught-up tail, so we must fail the query closed with the original exception rather than answer empty.
        var catchUpStore = GetCatchUpEventStore();
        var head = await catchUpStore.GetLatestSortableUniqueIdAsync();
        if (generation != _firstQueryGate.ArmGeneration) return;
        // A timer can latch the host during either await. Keep the gate pending and let
        // AwaitFirstQueryCatchUpAsync serve the current host only for an ordinary reload.
        if (ReloadBlocked) throw Unavailable();
        if (string.IsNullOrEmpty(head))
        {
            return; // empty store: nothing durable to be behind on.
        }

        // A non-empty head must be proven by this invocation's authoritative traversal. In particular, a safe-empty
        // host may already expose a later unsafe cursor received from the stream while an earlier durable event is
        // still missing. Shared unsafe metadata can neither skip this read nor serve as its START checkpoint.
        // Catch up IN-CALL (not on the background timer, which a non-reentrant grain turn held by the query would
        // deadlock waiting on). Refresh re-reads and re-folds the tail; a poison re-faults the actor.
        _catchUpReadException = null;

        CatchUpInvocationResult? invocation = null;
        try
        {
            invocation = await RefreshWithAuthoritativeCursorAsync(forceEvenIfCatchUpActive: true);
        }
        catch when (_host.CurrentFault is not null)
        {
            // A confirmed projection fault was established. The actor is faulted; the query surfaces it as an error.
            // The barrier's job is done — swallow the rethrown reject and complete.
        }

        if (ReloadBlocked) throw Unavailable();
        if (generation != _firstQueryGate.ArmGeneration) return;

        if (_host.CurrentFault is not null)
        {
            return; // fault established and (via RefreshAsync) persisted; the query will fail closed on it.
        }

        // No fault, but did THIS invocation actually REACH the fixed head? Only the cursor returned by its own store
        // reads is authoritative. The shared timer progress is observability state and may belong to a cancelled or
        // replacement Interleave=true run, so it is deliberately never consulted for this judgment.
        var reached = invocation?.AuthoritativeReachedPosition;
        if (reached is null || string.CompareOrdinal(reached.Value, head) < 0)
        {
            // Still behind: fail closed. Prefer the original read exception (a swallowed failed read) for context; the
            // field is a best-effort signal shared with the resilient background reader, so only trust it here, where
            // we have independently confirmed we did not reach the head.
            if (_catchUpReadException is not null)
            {
                var captured = _catchUpReadException;
                _catchUpReadException = null;
                ExceptionDispatchInfo.Capture(captured).Throw();
            }

            throw new InvalidOperationException(
                $"[{GetProjectorName()}] First-query catch-up did not reach the event-store head " +
                $"(reached '{reached?.Value ?? "beginning"}', head '{head}'); failing the query closed.");
        }

        // Reached the head with no fault: clear any stale read exception a resilient background read may have left.
        _catchUpReadException = null;
    }


    /// <summary>
    ///     Captures the actor's fault and DURABLY persists it before the caller treats the failure as handled. A
    ///     background apply that faulted but only kept the descriptor in memory could lose it to a silo crash before
    ///     the next timer/manual persist, and a fresh activation would then answer success until it re-reached the
    ///     poison. So this awaits the grain-state write.
    ///     If that write fails, it does NOT deactivate. Deactivating would be the worst move: the descriptor never
    ///     persisted, so discarding this activation throws away the only record of the fault, and the fresh activation
    ///     that replaces it — with nothing to restore — answers empty success until a background timer re-reaches the
    ///     poison. Instead this PINS the current activation (it already holds the live fault, so its queries already
    ///     fail) and keeps it alive, so the fault-closed state is retained rather than lost. The activation stays until
    ///     a later persist succeeds (store recovered) or the process is lost; a lost process re-reads the events on
    ///     restart and re-faults, which is the only fail-closed outcome available when the state store itself is down.
    /// </summary>
    private async Task CaptureAndPersistProjectionFaultIfAnyAsync()
    {
        if (_projectionFault is not null)
        {
            return;
        }

        var fault = _host?.CurrentFault;
        if (fault is null)
        {
            return;
        }

        _projectionFault = fault;

        try
        {
            await WriteWithRetryAsync(GrainStateWriteKind.FaultDescriptor, s => WriteFaultIntoState(s, fault));
        }
        catch (Exception writeEx)
        {
            _faultPersistFailed = true;
            _logger.LogCritical(
                writeEx,
                "[{ProjectorName}] Failed to persist projection fault descriptor; pinning this faulted activation and retrying persistence in the background until the descriptor is durable.",
                GetProjectorName());
            PinFaultedActivation();
            ScheduleFaultPersistRetry();
        }
    }

    /// <summary>
    ///     Keeps a faulted activation whose descriptor could not be persisted from being reclaimed and reactivated
    ///     empty. The load-bearing guarantee while pinned is the live in-memory fault, which fails every query; the pin
    ///     only stops that live state from being silently thrown away before the descriptor is made durable.
    /// </summary>
    private void PinFaultedActivation()
    {
        try
        {
            DelayDeactivation(TimeSpan.FromDays(3650));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{ProjectorName}] Could not pin faulted activation.", GetProjectorName());
        }
    }

    /// <summary>
    ///     Registers the product-owned retry: while the fault descriptor could not be persisted, the grain keeps trying
    ///     to write it. Once it succeeds the descriptor is durable — a subsequent fresh activation restores it and
    ///     fails closed — so the pin is released and this activation may be reclaimed normally.
    /// </summary>
    /// <summary>
    ///     Schedules the product-owned retry as a self-rescheduling one-shot with capped exponential backoff and
    ///     bounded jitter — never a fixed hot loop — so a store outage does not become unbounded write pressure or a
    ///     warning-per-tick log flood. The actual write goes through the single grain-state gate, so it cannot race a
    ///     normal persist.
    /// </summary>
    private void ScheduleFaultPersistRetry()
    {
        _faultPersistRetryTimer?.Dispose();

        var exponent = Math.Min(_faultPersistRetryAttempt, 16); // cap the exponent so the shift cannot overflow
        var backoffMs = Math.Min(
            FaultPersistRetryBase.TotalMilliseconds * Math.Pow(2, exponent),
            FaultPersistRetryCap.TotalMilliseconds);
        var jitter = 1.0 + ((_faultPersistRetryAttempt * 7 % 41) - 20) / 100.0; // +/-20%, deterministic per attempt
        var due = TimeSpan.FromMilliseconds(Math.Max(FaultPersistRetryBase.TotalMilliseconds, backoffMs * jitter));

        _faultPersistRetryTimer = this.RegisterGrainTimer(
            RetryFaultPersistAsync,
            new GrainTimerCreationOptions
            {
                DueTime = due,
                Period = Timeout.InfiniteTimeSpan, // one-shot; each attempt reschedules the next
                Interleave = false
            });
    }

    private async Task RetryFaultPersistAsync()
    {
        using var applyLease = await EnterApplyAsync();
        if (!_faultPersistFailed || _projectionFault is null)
        {
            _faultPersistRetryTimer?.Dispose();
            _faultPersistRetryTimer = null;
            return;
        }

        // Re-apply the descriptor and write again, with the assignment and write together under the gate.
        var fault = _projectionFault;

        try
        {
            if (await WriteWithRetryAsync(GrainStateWriteKind.FaultDescriptor, s => WriteFaultIntoState(s, fault))
                != GrainStateWriteOutcome.Committed) return;
        }
        catch (Exception ex)
        {
            _faultPersistRetryAttempt++;
            // The first failure was already logged at Critical by the caller; keep the retries at Debug so a long
            // outage does not flood the log, and back off before trying again.
            _logger.LogDebug(
                ex,
                "[{ProjectorName}] Fault-descriptor persistence retry {Attempt} still failing; backing off.",
                GetProjectorName(),
                _faultPersistRetryAttempt);
            ScheduleFaultPersistRetry();
            return;
        }

        // Durable now: a fresh activation would restore the fault and fail closed, so the fail-closed guarantee no
        // longer depends on THIS activation staying alive. Release the pin and stop retrying.
        _faultPersistFailed = false;
        _faultPersistRetryAttempt = 0;
        _faultPersistRetryTimer?.Dispose();
        _faultPersistRetryTimer = null;
        ReleaseStatePin();

        _logger.LogInformation(
            "[{ProjectorName}] Fault descriptor is now durable; pin released.",
            GetProjectorName());
    }

    // Mutates the passed persisted payload only; the caller runs this inside the store's gate so the assignment and the
    // write commit together.
    private void WriteFaultIntoState(MultiProjectionGrainState? state, ProjectionFaultDescriptor fault)
    {
        if (state is null)
        {
            return;
        }

        // Persist the projector name alongside the fault fields, so the reset token's projector name can be validated
        // against the persisted descriptor even when the fault is the first thing this grain ever persisted (no prior
        // checkpoint set ProjectorName).
        if (!string.IsNullOrEmpty(fault.ProjectorName))
        {
            state.ProjectorName = fault.ProjectorName;
        }

        // A version-scoped restore can only distinguish A from B if the first-ever fault write carries the running
        // version too. Fault persistence is often the first metadata write for a projection, so relying on a later
        // checkpoint to populate this field would silently turn every fresh fault into an unversioned mismatch.
        var projectorVersion = _host?.GetProjectorVersion();
        if (!string.IsNullOrWhiteSpace(projectorVersion))
        {
            state.ProjectorVersion = projectorVersion;
        }

        state.FaultEventId = fault.EventId.ToString();
        state.FaultEventType = fault.EventType;
        state.FaultPosition = fault.Position;
        state.FaultMessage = fault.Message;
        state.FaultedAtUtcTicks = fault.FaultedAtUtc;
    }

    // Clears ONLY the persisted fault fields on the candidate payload — a pure mutation with no live actor side effect,
    // so it is safe to run inside the store's gate on a candidate that may be rolled back. The live actor fault is
    // cleared separately, only after the durable reset write commits (see ClearLiveProjectionFault).
    private static void ClearFaultFieldsOnCandidate(MultiProjectionGrainState state)
    {
        state.FaultEventId = null;
        state.FaultEventType = null;
        state.FaultPosition = null;
        state.FaultMessage = null;
        state.FaultedAtUtcTicks = 0;
    }

    // Non-throwing, idempotent live-fault clear. Called ONLY after the durable reset write has committed. It never
    // throws, so a hiccup here cannot make the caller reinterpret the already-durable write as failed; clearing an
    // already-clear fault is a no-op.
    private void ClearLiveProjectionFault()
    {
        _projectionFault = null;
        try
        {
            _host?.ClearFaultForRebuild();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[{ProjectorName}] Live fault clear after a durable reset raised; the persisted reset already committed.", GetProjectorName());
        }

        _liveLastPosition = null;
        lock (_projectionStatusCursorGate)
        {
            _lastAppliedSortableUniqueId = null;
            _lastTraversedSortableUniqueId = null;
        }
        Interlocked.Exchange(ref _projectionStatusDirty, 1);
    }

    /// <summary>
    ///     Re-establishes a persisted fault into the freshly-activated host so the first query fails closed. A fault is
    ///     scoped to the projector version that produced it: if the persisted and running versions differ, clear ONLY
    ///     the descriptor through one awaited metadata commit before catch-up, query/reset, or the admin read can run.
    ///     A failed write deliberately escapes activation; an in-memory-only clear would expose a false healthy state.
    /// </summary>
    private async Task RestoreProjectionFaultIfPersistedAsync()
    {
        var state = _stateStore.Committed;
        if (state?.FaultEventId is null || _host is null)
        {
            return;
        }

        var persistedProjectorVersion = state.ProjectorVersion;
        var runningProjectorVersion = _host.GetProjectorVersion();
        if (!string.Equals(persistedProjectorVersion, runningProjectorVersion, StringComparison.Ordinal))
        {
            try
            {
                var outcome = await WriteWithRetryAsync(
                    GrainStateWriteKind.OperatorReset,
                    ClearFaultFieldsOnCandidate);
                if (outcome != GrainStateWriteOutcome.Committed)
                {
                    throw new InvalidOperationException(
                        $"Projection-fault version transition did not commit (outcome: {outcome}).");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    MultiProjectionLogEvents.ProjectionFaultVersionClearFailed,
                    ex,
                    "Projection-fault version transition failed before activation could serve: {ProjectorName}, PersistedProjectorVersion: {PersistedProjectorVersion}, RunningProjectorVersion: {RunningProjectorVersion}",
                    GetProjectorName(),
                    persistedProjectorVersion,
                    runningProjectorVersion);
                throw new InvalidOperationException(
                    $"Projection-fault version transition failed for projector '{GetProjectorName()}' from persisted version "
                    + $"'{persistedProjectorVersion ?? "(none)"}' to running version '{runningProjectorVersion}'.",
                    ex);
            }

            _logger.LogInformation(
                MultiProjectionLogEvents.ProjectionFaultVersionCleared,
                "Projection-fault version transition durably cleared the persisted fault: {ProjectorName}, PersistedProjectorVersion: {PersistedProjectorVersion}, RunningProjectorVersion: {RunningProjectorVersion}",
                GetProjectorName(),
                persistedProjectorVersion,
                runningProjectorVersion);
            return;
        }

        if (!Guid.TryParse(state.FaultEventId, out var eventId))
        {
            return;
        }

        var fault = new ProjectionFaultDescriptor(
            eventId,
            state.FaultEventType ?? string.Empty,
            GetProjectorName(),
            state.FaultPosition ?? string.Empty,
            state.FaultMessage ?? string.Empty,
            state.FaultedAtUtcTicks);

        _projectionFault = fault;
        _host.RestoreFault(fault);
    }

    private async Task HandleCatchUpBatchFailureAsync(Exception ex, string projectorName)
    {
        await CaptureAndPersistProjectionFaultIfAnyAsync();
        _catchUpConsecutiveFailureCount++;
        _catchUpFailureWindowStartUtc ??= DateTime.UtcNow;

        var failureElapsed = DateTime.UtcNow - _catchUpFailureWindowStartUtc.Value;
        var shouldAbort =
            _catchUpConsecutiveFailureCount >= _catchUpMaxConsecutiveFailures ||
            failureElapsed >= _catchUpMaxFailureDuration;

        _lastError = $"Catch-up batch failed: {ex.Message}";
        _logger.LogError(
            ex,
            "[{ProjectorName}] Catch-up batch error. BatchNumber={BatchNumber}, CurrentPosition={CurrentPosition}, TargetPosition={TargetPosition}, PendingStreamEvents={PendingStreamEvents}, FailureCount={FailureCount}, FailureElapsedSeconds={FailureElapsedSeconds:F1}",
            projectorName,
            _catchUpProgress.BatchesProcessed + 1,
            _catchUpProgress.CurrentPosition?.Value ?? "beginning",
            _catchUpProgress.TargetPosition?.Value ?? "unknown",
            PendingStreamCount,
            _catchUpConsecutiveFailureCount,
            failureElapsed.TotalSeconds);

        if (!shouldAbort)
        {
            return;
        }

        _catchUpProgress.IsActive = false;
        _catchUpTimer?.Dispose();
        _catchUpTimer = null;
        EndCatchUpDeactivationDelay();

        _logger.LogWarning(
            "[{ProjectorName}] Catch-up stopped after repeated failures (consecutive failures: {FailureCount}, elapsed: {FailureElapsedSeconds:F1}s)",
            projectorName,
            _catchUpConsecutiveFailureCount,
            failureElapsed.TotalSeconds);
    }

    public async Task<bool> OverwritePersistedStateVersionAsync(string newVersion)
    {
        using var applyLease = await EnterApplyAsync();
        if (ReloadBlocked || newVersion == _host?.GetProjectorVersion()) return false;
        try
        {
            var projectorName = GetProjectorName();
            var currentVersion = _stateStore.Committed.ProjectorVersion;
            bool updated = false;

            // Update external store (Postgres/Cosmos) via host
            if (_multiProjectionStateStore != null && !string.IsNullOrEmpty(currentVersion) && _host != null)
            {
                // An unreadable latest record leaves the version unchanged without reporting an error.
                var (latestRecord, _) = await TaskFailureCapture.CaptureAsync(
                    _multiProjectionStateStore.GetLatestForVersionAsync(projectorName, currentVersion));

                if (latestRecord is { } record)
                {

                    // Only envelope format supported
                    if (record.PayloadType != typeof(SerializableMultiProjectionStateEnvelope).FullName)
                    {
                        throw new InvalidOperationException(
                            $"Legacy format not supported. PayloadType: {record.PayloadType}. Please delete old snapshots and rebuild.");
                    }

                    await using var sourceStream = await _multiProjectionStateStore.OpenStateDataReadStreamAsync(
                        record,
                        CancellationToken.None);
                    await using var targetStream = new MemoryStream();
                    await _host.RewriteSnapshotVersionAsync(
                        sourceStream,
                        targetStream,
                        newVersion,
                        CancellationToken.None);

                    targetStream.Position = 0;
                    var writeRequest = new MultiProjectionStateWriteRequest(
                        ProjectorName: record.ProjectorName,
                        ProjectorVersion: newVersion,
                        PayloadType: typeof(SerializableMultiProjectionStateEnvelope).FullName!,
                        LastSortableUniqueId: record.LastSortableUniqueId,
                        EventsProcessed: record.EventsProcessed,
                        IsOffloaded: false,
                        OffloadKey: null,
                        OffloadProvider: null,
                        OriginalSizeBytes: targetStream.Length,
                        CompressedSizeBytes: targetStream.Length,
                        SafeWindowThreshold: record.SafeWindowThreshold,
                        CreatedAt: record.CreatedAt,
                        UpdatedAt: DateTime.UtcNow,
                        BuildSource: record.BuildSource,
                        BuildHost: record.BuildHost);

                    var saveResult = await UpsertExternalStateCoordinatedAsync(
                        writeRequest,
                        targetStream,
                        null,
                        _injectedActorOptions?.MaxSnapshotSerializedSizeBytes ?? 2 * 1024 * 1024);
                    // A fault-block returns a failed outcome, so updated stays false and the MetadataMaintenance
                    // ProjectorVersion write below is skipped: no projector-version mutation may happen after rejection.
                    if (saveResult.IsSuccess)
                    {
                        updated = true;
                    }
                }
            }

            // Update Orleans ProjectorVersion field
            if (updated)
            {
                var version = newVersion;
                return await WriteWithRetryAsync(GrainStateWriteKind.ProjectorVersion, s => s.ProjectorVersion = version)
                    == GrainStateWriteOutcome.Committed;
            }

            return updated;
        }
        catch (Exception ex)
        {
            _lastError = $"OverwritePersistedStateVersion failed: {ex.Message}";
            return false;
        }
    }

    public async Task<bool> DeleteExternalStateAsync()
    {
        using var applyLease = await EnterApplyAsync();
        if (ReloadBlocked) return false;
        if (_multiProjectionStateStore == null || _host == null) return false;
        // SEK-G20: admin delete is routed through the SAME capability-aware invalidation as a retrograde rebuild — on a
        // capable shared store it is a durable bump+tombstone (a stale peer cannot recreate/re-contaminate outside the
        // tombstone protocol), NOT an unconditional DeleteAsync. Non-capable stores keep the legacy hard delete. Always
        // through the coordinator, so it waits for any parked/in-flight upsert and never runs concurrently with one.
        var ok = true;
        await _externalStore.InvalidateAsync(async () =>
        {
            try
            {
                await PerformCheckpointInvalidationCoreAsync();
            }
            catch
            {
                ok = false;
                throw;
            }
        });
        return ok;
    }

    public async Task SeedEventsAsync(IReadOnlyList<SerializableEvent> events)
    {
        if (_eventStore == null) return;
        await _eventStore.WriteSerializableEventsAsync(events);
    }

    internal static GrainTimerCreationOptions? FallbackSchedule(int seconds, double sample) =>
        seconds == 0 ? null : new GrainTimerCreationOptions
        {
            DueTime = TimeSpan.FromSeconds(seconds * (0.5 + sample)),
            Period = TimeSpan.FromSeconds(seconds),
            Interleave = true
        };

    // Interleaved ticks must validate the same live host after reads and under both refresh gates.
    private bool CanRunFallback(IProjectionActorHost host) =>
        ReferenceEquals(host, _host) && !_catchUpProgress.IsActive && !_isDeactivating &&
        !_restoreRetirementFailed && !ReloadBlocked && !HasLiveProjectionFault &&
        !(UsesExternalValues && (_retryExternalReplay || _reloadTimer != null));

    // An inherited failed persist or a rebuilt tombstone still needs completion even at the safe head.
    private bool NeedsCompletionPersist(bool hadNewEvents) =>
        hadNewEvents || (_checkpointMutation is { PendingRebuiltCommit: true, AdoptedSlot.IsTombstoned: true } &&
            !_hostIsPristine && _host is not IRebuildSignalingHost { RebuildRequired: true });

    private async Task FallbackEventCheckAsync()
    {
        if (_fallbackInFlight || _host is not { } host) return;
        _fallbackInFlight = true;
        try
        {
            if (!CanRunFallback(host)) return;
            _fallbackChecks++;
            _lastFallbackCheckTime = DateTime.UtcNow;
            string? head;
            try
            {
                head = await GetCatchUpEventStore().GetLatestSortableUniqueIdAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[{ProjectorName}] Fallback store head unavailable", GetProjectorName());
                return;
            }

            if (!CanRunFallback(host)) return;
            // Only the safe head proves there is no unsafe range to verify. The current head can hide gaps.
            bool caughtUp;
            try
            {
                var status = await host.GetProjectionHeadStatusAsync();
                caughtUp = string.IsNullOrEmpty(head) ||
                    string.CompareOrdinal(head, status.Consistent?.LastSortableUniqueId) <= 0;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[{ProjectorName}] Cannot establish safe head, attempting refresh", GetProjectorName());
                caughtUp = false;
            }

            if (!CanRunFallback(host) || (caughtUp && !NeedsCompletionPersist(_catchUpProgress.HadNewEvents))) return;
            await RunRefreshAsync(forceEvenIfCatchUpActive: false, fallbackHost: host);
        }
        finally
        {
            try
            {
                // Promotion in the head read can fault the host before refresh gets to its own finally.
                if (ReferenceEquals(host, _host) && host.CurrentFault != null)
                    await CaptureAndPersistProjectionFaultIfAnyAsync();
            }
            finally { _fallbackInFlight = false; }
        }
    }

    private async Task CatchUpFromEventStoreAsync(bool forceFull = false)
    {
        using var applyLease = await EnterApplyAsync();
        if (ReloadBlocked || (UsesExternalValues && _isDeactivating)) return;
        if (_restoreRetirementFailed || (IsBoundedWaitEpisode && HasLiveProjectionFault))
        {
            return;
        }

        // Legacy method for compatibility - now triggers timer-based catch-up
        if (_host == null || _eventStore == null) return;

        RecoverStaleCatchUpIfNeeded(GetProjectorName());

        // If catch-up is already active, skip
        if (_catchUpProgress.IsActive)
        {
            return;
        }

        // Start timer-based catch-up if needed
        await InitiateCatchUpIfNeeded(forceFull);
    }

    private async Task InitiateCatchUpIfNeeded(bool forceFull = false)
    {
        var projectorName = GetProjectorName();

        RecoverStaleCatchUpIfNeeded(projectorName);

        // Double-check: If catch-up is already active, skip immediately
        // This prevents race conditions when multiple requests arrive concurrently
        if (_catchUpProgress.IsActive)
        {
            _logger.LogDebug("[{ProjectorName}] Catch-up already active, skipping initiation", projectorName);
            return;
        }

        // Mark as initiating early to prevent concurrent initiations
        var initiatingHost = _host;
        _catchUpProgress.IsActive = true;

        try
        {
            BeginCatchUpDeactivationDelay();

            // Both background and first-query paths acquire START from the same one-shot resolver. The restored record
            // wins over host-payload inference and is consumed exactly once.
            // Forced replay is valid only on a fresh host. With no safe checkpoint a non-pristine host still
            // starts at null (InferredCheckpoint), relying on native host deduplication.
            var startLease = await _catchUpStartPositions.AcquireAsync(forceFull && _hostIsPristine, GetCurrentPositionAsync);
            if (!ReferenceEquals(initiatingHost, _host)) return;
            var currentPosition = startLease.StartPosition;
            MarkProjectionStatusDirty(currentPosition?.Value);

            // NOTE: We intentionally skip reading all events to determine target position.
            // Reading 200k+ events just to find the latest position causes activation timeout.
            // Instead, we start catch-up immediately and let it run until no new events are found.
            // The target position will be updated dynamically during catch-up batches.

            // Initialize catch-up progress (TargetPosition will be set during first batch)
            var inheritedNewEvents = _catchUpProgress.HadNewEvents;
            _catchUpProgress = new CatchUpProgress
            {
                StartLease = startLease,
                InitialPosition = currentPosition,
                CurrentPosition = currentPosition,
                TargetPosition = null, // Will be determined during catch-up
                IsActive = true,
                HadNewEvents = inheritedNewEvents,
                ConsecutiveEmptyBatches = 0,
                BatchesProcessed = 0,
                StartTime = DateTime.UtcNow,
                LastAttempt = DateTime.MinValue
            };
            ResetHybridCatchUpLogging();
            ResetCatchUpFailureTracking();
            if (!inheritedNewEvents) ResetCatchUpPersistWindow(resetReadPath: true);
            _catchUpBatchSkipCount = 0;

            await MoveBufferedStreamEventsToPendingAsync(currentPosition);
            if (!ReferenceEquals(initiatingHost, _host)) return;
            if (ReloadBlocked) throw Unavailable();

            _logger.LogInformation(
                MultiProjectionLogEvents.CatchUpStarted,
                "[{ProjectorName}] Starting catch-up. StartPosition={StartPosition}, CurrentPosition={CurrentPosition}, PendingStreamEvents={PendingStreamEvents}, RequestedBatchSize={RequestedBatchSize}, ServiceId={ServiceId}",
                projectorName,
                currentPosition?.Value ?? "beginning",
                currentPosition?.Value ?? "beginning",
                PendingStreamCount,
                _catchUpBatchSize,
                _serviceId);

            // Start catch-up timer
            StartCatchUpTimer();
            await CatchUpProductionTestHooks.PublishAsync(
                CatchUpProductionHookPoint.BackgroundStarted,
                new CatchUpProductionObservation(_serviceId, projectorName, startLease, currentPosition));
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(initiatingHost, _host)) return;
            _logger.LogError(ex, "[{ProjectorName}] Error during catch-up initiation", projectorName);
            _catchUpProgress.IsActive = false;
            EndCatchUpDeactivationDelay();
            throw;
        }
    }

    private void StartCatchUpTimer()
    {
        if (_catchUpTimer != null)
        {
            return; // Timer already running
        }

        var projectorName = GetProjectorName();
        _logger.LogDebug(
            "[{ProjectorName}] Starting catch-up timer with interval: {IntervalMs}ms",
            projectorName,
            _catchUpInterval.TotalMilliseconds);

        if (_testCatchUpTimer != null)
        {
            _catchUpTimer = _testCatchUpTimer();
            return;
        }

        _catchUpTimer = this.RegisterGrainTimer(
            async () => await ProcessCatchUpBatchAsync(),
            new GrainTimerCreationOptions
            {
                DueTime = TimeSpan.Zero, // Start immediately
                Period = _catchUpInterval,
                Interleave = true
            });
    }

    private async Task ProcessCatchUpBatchAsync()
    {
        if (ReloadBlocked) return;
        var generation = _firstQueryGate.ArmGeneration;
        var scheduledRun = _catchUpProgress;
        if (!scheduledRun.IsActive)
        {
            _catchUpTimer?.Dispose();
            _catchUpTimer = null;
            EndCatchUpDeactivationDelay();
            return;
        }

        RenewCatchUpDeactivationDelay();

        var projectorName = GetProjectorName();
        var external = UsesExternalValues;
        var wait = !external && BoundedWaitPending
            ? _boundedWaiters?.SemaphoreWait(generation) ?? TimeSpan.Zero
            : TimeSpan.Zero;
        var lockAcquired = external || await CatchUpBatchSemaphore.WaitAsync(wait);
        if (!lockAcquired)
        {
            _catchUpBatchSkipCount++;
            _logger.LogInformation(
                MultiProjectionLogEvents.CatchUpBatchSkipped,
                "[{ProjectorName}] Catch-up batch skipped due to global catch-up concurrency limit. NextBatchNumber={NextBatchNumber}, SkipCount={SkipCount}, WaitElapsedMs={WaitElapsedMs}, CurrentPosition={CurrentPosition}, TargetPosition={TargetPosition}, PendingStreamEvents={PendingStreamEvents}",
                projectorName,
                _catchUpProgress.BatchesProcessed + 1,
                _catchUpBatchSkipCount,
                (long)wait.TotalMilliseconds,
                _catchUpProgress.CurrentPosition?.Value ?? "beginning",
                _catchUpProgress.TargetPosition?.Value ?? "unknown",
                PendingStreamCount);
            return;
        }

        try
        {
            await CatchUpProductionTestHooks.PublishAsync(
                CatchUpProductionHookPoint.BackgroundBeforeGate,
                new CatchUpProductionObservation(_serviceId, projectorName, scheduledRun.StartLease, scheduledRun.CurrentPosition));
            await using var runLease = await _catchUpExecutionGate.EnterAsync();
            using var applyLease = await EnterApplyAsync();
            if (ReloadBlocked) return;
            await CatchUpProductionTestHooks.PublishAsync(
                CatchUpProductionHookPoint.BackgroundEnteredGate,
                new CatchUpProductionObservation(_serviceId, projectorName, scheduledRun.StartLease, scheduledRun.CurrentPosition));
            if (!ReferenceEquals(_catchUpProgress, scheduledRun) || !scheduledRun.IsActive)
            {
                await CatchUpProductionTestHooks.PublishAsync(
                    CatchUpProductionHookPoint.BackgroundRejectedAsSuperseded,
                    new CatchUpProductionObservation(_serviceId, projectorName, scheduledRun.StartLease, scheduledRun.CurrentPosition));
                return;
            }

            // Process one batch
            _catchUpReadException = null;
            var batch = await ProcessBatchUnderGateAsync(applyLease);
            if (external && (ReloadBlocked || !scheduledRun.IsActive)) return;
            if (!ReferenceEquals(scheduledRun, _catchUpProgress)) return;
            if (_catchUpReadException is { } readError)
            {
                RecordBackgroundCatchUpFailure(readError, generation);
                return; // Retry on the next tick without counting an empty tail.
            }
            ResetCatchUpFailureTracking();

            if (batch.FetchedCount == 0 && !_catchUpProgress.EmptyReadMissedEviction)
            {
                _catchUpProgress.ConsecutiveEmptyBatches++;
                // A clean empty read at the captured head only advances the timer to
                // normal completion. Ensure still has to prove its own traversal.
                if (BoundedWaitPending &&
                    generation == _firstQueryGate.ArmGeneration &&
                    _boundedWaiters?.ReachedHead(generation, scheduledRun.CurrentPosition?.Value) == true)
                {
                    scheduledRun.ConsecutiveEmptyBatches = MaxConsecutiveEmptyBatches;
                }
                if (_catchUpProgress.ConsecutiveEmptyBatches >= MaxConsecutiveEmptyBatches)
                {
                    // Catch-up complete
                    await CompleteCatchUp();
                    if (ReferenceEquals(scheduledRun, _catchUpProgress))
                        KickTombstoneIdleEnsureIfNeededAfterTimerCompleteCatchUp();
                }
            }
            else
            {
                _catchUpProgress.ConsecutiveEmptyBatches = 0;
                // BatchesProcessed is now incremented inside UpdateCatchUpProgressAfterBatch
                // so that progress logging within that method sees the correct batch number.
            }
        }
        catch (ExternalValueUnavailableException) when (external && ReloadBlocked) { }
        catch (Exception ex)
        {
            using var applyLease = await EnterApplyAsync();
            if (ReloadBlocked) return;
            // A read superseded by an interleaving rebuild must not count against, or stop, the replacement run.
            if (!ReferenceEquals(scheduledRun, _catchUpProgress)) return;
            RecordBackgroundCatchUpFailure(ex, generation);
            await HandleCatchUpBatchFailureAsync(ex, projectorName);
        }
        finally
        {
            if (!external) CatchUpBatchSemaphore.Release();
        }
    }

    private Task<int> ApplyHostEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp) =>
        UsesExternalValues ? ApplyExternalAsync(events, finishedCatchUp) : ApplyToHostAsync(events, finishedCatchUp);

    private async Task<int> ApplyExternalAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp)
    {
        try
        {
            if (ReloadBlocked) throw Unavailable();
            var count = await ApplyToHostAsync(events, finishedCatchUp);
            if (ReloadBlocked) throw Unavailable();
            return count;
        }
        catch (Exception ex) when (ex is ExternalValueUnavailableException || ReloadBlocked)
        {
            if (_reloadInProgress) throw;
            _unavailable = ex as ExternalValueUnavailableException ?? Unavailable();
            await ScheduleReloadAsync(events);
            throw _unavailable;
        }
    }

    private ExternalValueUnavailableException Unavailable() => _unavailable ??
        new(new ExternalValueRef(GetProjectorName(), "state"), new InvalidOperationException("Reload required"));

    private void LogIncludedEvents(IProjectionActorHost host)
    {
        if (host is not NativeProjectionActorHost native) return;
        var (head, earlier) = native.TakeIncludedEventCounts();
        _eventsSkippedBeforeSafeHead += earlier;
        if (head > 0)
            _logger.LogDebug("[{ProjectorName}] Skipped {Count} redeliveries at the safe head", GetProjectorName(), head);
        if (earlier > 0)
            _logger.LogWarning("[{ProjectorName}] Skipped {Count} events before the safe head. Late commits outside the safe window require an explicit rebuild.",
                GetProjectorName(), earlier);
    }

    private async Task<int> ApplyToHostAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp)
    {
        var host = _host;
        if (host is NativeProjectionActorHost native)
        {
            using var receipts = ProjectionEventApplicationScope.Begin(() =>
            {
                if (ReferenceEquals(host, _host)) _hostIsPristine = false;
            });
            try
            {
                await host.AddSerializableEventsAsync(events, finishedCatchUp);
                CatchUpProductionTestHooks.CheckRebuildReceipt(native, events);
            }
            finally
            {
                LogIncludedEvents(native);
            }
            // Native wrapper receipts clear pristine on each successful apply. Custom accessors
            // have no receipts and retain submitted-count semantics for successful batches.
            if (!receipts.ObservedNativeWrapper && ReferenceEquals(host, _host) && events.Count > 0)
                _hostIsPristine = false;
            return receipts.ObservedNativeWrapper ? receipts.AppliedCount : events.Count;
        }

        // Non-native hosts retain their existing submitted-count semantics.
        await host!.AddSerializableEventsAsync(events, finishedCatchUp);
        if (ReferenceEquals(host, _host) && events.Count > 0) _hostIsPristine = false;
        return events.Count;
    }

    private async Task<CatchUpBatchResult> ProcessSingleCatchUpBatch()
    {
        using var applyLease = await EnterApplyAsync();
        return await ProcessBatchUnderGateAsync(applyLease);
    }

    private async Task<CatchUpBatchResult> ProcessBatchUnderGateAsync(ExternalValueApplyGate.Lease? lease)
    {
        if (_host == null) return new CatchUpBatchResult(0, 0, null, null);
        _catchUpProgress.LastAttempt = DateTime.UtcNow;
        return await ProcessSerializableBatch(lease);
    }

    private void RecoverStaleCatchUpIfNeeded(string projectorName)
    {
        if (!_catchUpProgress.IsActive || ReferenceEquals(_readingRun, _catchUpProgress))
        {
            return;
        }

        var lastProgressAt =
            _catchUpProgress.LastAttempt == DateTime.MinValue
                ? _catchUpProgress.StartTime
                : _catchUpProgress.LastAttempt;
        var hasProgressTimestamp = lastProgressAt != DateTime.MinValue;
        var isStalled =
            _catchUpTimer == null ||
            (hasProgressTimestamp && DateTime.UtcNow - lastProgressAt > CatchUpStallThreshold);

        if (!isStalled)
        {
            return;
        }

        _logger.LogWarning(
            "[{ProjectorName}] Recovering stale catch-up state. LastAttempt={LastAttempt}, StartTime={StartTime}, TimerPresent={HasTimer}",
            projectorName,
            _catchUpProgress.LastAttempt,
            _catchUpProgress.StartTime,
            _catchUpTimer is not null);

        _catchUpProgress.IsActive = false;
        _catchUpTimer?.Dispose();
        _catchUpTimer = null;
        ResetCatchUpFailureTracking();
        EndCatchUpDeactivationDelay();
    }

    /// <summary>
    ///     Catch-up via ReadAllSerializableEventsAsync (cold/hot merge path).
    /// </summary>
    private async Task<CatchUpBatchResult> ProcessSerializableBatch(ExternalValueApplyGate.Lease? lease)
    {
        var run = _catchUpProgress;
        var host = _host;
        var projectorName = GetProjectorName();
        var catchUpStore = GetCatchUpEventStore();
        var hybridCatchUpStore = catchUpStore as HybridEventStore;
        var isHybridCatchUp = hybridCatchUpStore is not null;
        var batchSize = ResolveCatchUpBatchSize(hybridCatchUpStore);
        var startPosition = _catchUpProgress.CurrentPosition?.Value ?? "beginning";
        var pendingStreamEventsBefore = PendingStreamCount;
        var batchNumber = _catchUpProgress.BatchesProcessed + 1;

        if (isHybridCatchUp && !_hybridCatchUpCheckLogged)
        {
            _logger.LogInformation(
                "[{ProjectorName}] Catch-up is checking cold storage via hybrid event store (ServiceId={ServiceId}, StartPosition={StartPosition}, RequestedMaxEvents={RequestedMaxEvents})",
                projectorName,
                _serviceId,
                startPosition,
                batchSize);
            _hybridCatchUpCheckLogged = true;
        }

        if (lease is null && catchUpStore is IStreamingSerializableEventStore streamingCatchUpStore)
        {
            return await ProcessStreamingSerializableBatch(
                run,
                host,
                streamingCatchUpStore,
                hybridCatchUpStore,
                isHybridCatchUp,
                batchSize,
                startPosition,
                projectorName);
        }

        _logger.LogDebug(
            "[{ProjectorName}] Catch-up batch starting. BatchNumber={BatchNumber}, StartPosition={StartPosition}, CurrentPosition={CurrentPosition}, TargetPosition={TargetPosition}, RequestedMaxCount={RequestedMaxCount}, PendingStreamEventsBefore={PendingStreamEventsBefore}",
            projectorName,
            batchNumber,
            startPosition,
            _catchUpProgress.CurrentPosition?.Value ?? "beginning",
            _catchUpProgress.TargetPosition?.Value ?? "unknown",
            batchSize,
            pendingStreamEventsBefore);

        IEnumerable<SerializableEvent> eventsEnumerable;
        Exception? readFailure;
        HybridReadBatchMetadata? hybridReadBatchMetadata = null;
        var readStopwatch = System.Diagnostics.Stopwatch.StartNew();
        Dictionary<Guid, string>? evictions = null;
        var retryAlreadyPending = _retryExternalReplay;
        if (lease != null)
        {
            _readingRun = run;
            lease.YieldForRead();
        }
        var acquired = false;
        try
        {
            if (lease != null)
            {
                // First-query catch-up for external values can also wait here for the silo-wide read permit.
                // The enumerable may perform lazy store I/O. Materialize it before returning the silo permit.
                await CatchUpBatchSemaphore.WaitAsync();
                acquired = true;
            }
            using var projectionContext = HybridReadProjectionContext.Push(projectorName);
            async Task<IEnumerable<SerializableEvent>> ReadExternalBatchAsync() =>
                (await catchUpStore.ReadAllSerializableEventsAsync(run.CurrentPosition, batchSize)).ToList();

            (eventsEnumerable, readFailure) = await TaskFailureCapture.CaptureAsync(
                lease != null ? ReadExternalBatchAsync() :
                    catchUpStore.ReadAllSerializableEventsAsync(run.CurrentPosition, batchSize));
            hybridReadBatchMetadata = HybridReadProjectionContext.BatchMetadata;
        }
        catch (NotSupportedException)
        {
            throw new InvalidOperationException(
                $"[{projectorName}] Serializable catch-up is required but the configured event store does not support ReadAllSerializableEventsAsync.");
        }
        finally
        {
            readStopwatch.Stop();
            if (acquired) CatchUpBatchSemaphore.Release();
            if (lease != null)
            {
                await lease.ResumeAsync();
                evictions = _evictedDuringRead;
                _evictedDuringRead = null;
                _readingRun = null;
            }
        }

        // A replacement or latch can supersede this read while the apply lease is yielded.
        if (!IsCurrentCatchUpBatch(run, host) || (lease != null && (ReloadBlocked || !run.IsActive)))
            return new CatchUpBatchResult(0, 0, null, null);

        // Only a missing receipt covered by this batch can be skipped by advancing the cursor.
        // Later receipts remain reachable on the next read.
        if (evictions != null && readFailure is null && eventsEnumerable is IReadOnlyList<SerializableEvent> { Count: > 0 } batch)
        {
            foreach (var fetched in batch) evictions.Remove(fetched.Id);
            var end = batch[^1].SortableUniqueIdValue;
            if (evictions.Values.Any(position => string.CompareOrdinal(position, end) <= 0))
                _retryExternalReplay = true;
        }

        if (lease != null && !retryAlreadyPending && _retryExternalReplay)
        {
            await ScheduleReloadAsync();
            return new CatchUpBatchResult(0, 0, null, null);
        }

        if (readFailure is { } exception)
        {
            if (exception is NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"[{projectorName}] Serializable catch-up is required but the configured event store returned NotSupported for ReadAllSerializableEventsAsync.",
                    exception);
            }

            _logger.LogError(
                exception,
                "[{ProjectorName}] Failed to read serializable events for catch-up",
                projectorName);
            // The background catch-up path is deliberately resilient (return an empty batch and retry later), but the
            // failure must not be lost: the first-query barrier reads this to fail closed with the original exception
            // rather than treat a failed read as "caught up to an empty tail".
            _catchUpReadException = exception;
            return new CatchUpBatchResult(0, 0, null, null);
        }

        _logger.LogDebug(
            "[{ProjectorName}] Catch-up using serializable path (cold/hot merge)",
            projectorName);

        var events = eventsEnumerable as IReadOnlyList<SerializableEvent> ?? eventsEnumerable.ToList();
        // An empty snapshot can predate a durable receipt evicted while the lease was yielded.
        // Both catch-up loops must reread this cursor before draining newer pending receipts.
        if (lease != null)
            run.EmptyReadMissedEviction = events.Count == 0 && evictions is { Count: > 0 };
        if (events.Count == 0)
        {
            LogCatchUpBatchSummary(
                projectorName,
                new CatchUpBatchTelemetry(
                    BatchNumber: batchNumber,
                    StartPosition: startPosition,
                    CurrentPosition: _catchUpProgress.CurrentPosition?.Value ?? "beginning",
                    LastAppliedPosition: EmptyLogValue,
                    TargetPosition: _catchUpProgress.TargetPosition?.Value ?? "unknown",
                    RequestedMaxCount: batchSize,
                    FetchedCount: 0,
                    FilteredCount: 0,
                    AppliedCount: 0,
                    PendingStreamEventsBefore: pendingStreamEventsBefore,
                    PendingStreamEventsAfter: PendingStreamCount,
                    ReadElapsedMs: readStopwatch.ElapsedMilliseconds,
                    ApplyElapsedMs: 0,
                    PersistElapsedMs: 0,
                    SafePromotionElapsedMs: 0,
                    TotalElapsedMs: readStopwatch.ElapsedMilliseconds,
                    ReadSource: hybridReadBatchMetadata?.Source ?? (isHybridCatchUp ? "hybrid_no_result" : catchUpStore.GetType().Name),
                    ColdEventsRead: hybridReadBatchMetadata?.ColdEventsRead ?? 0,
                    HotEventsRead: hybridReadBatchMetadata?.HotEventsRead ?? 0,
                    ReachedColdSegmentBoundary: hybridReadBatchMetadata?.ReachedColdSegmentBoundary ?? false,
                    SegmentCount: hybridReadBatchMetadata?.SegmentCount ?? 0,
                    PersistTriggered: false,
                    PersistReason: "none",
                    EventTypeSummary: EmptyLogValue));
            return new CatchUpBatchResult(0, 0, _catchUpProgress.CurrentPosition, null);
        }

        UpdateTargetPosition(events[^1].SortableUniqueIdValue);
        // Track catch-up deliveries as fetched (before dedupe) for the event statistics.
        RecordEventDeliveries(events, fromStream: false);
        // The registry cursor is the last event fetched, including events filtered out before projector application.
        // It is intentionally distinct from the applied-event count and checkpoint cursor.
        // External batches publish traversal only on success in UpdateCatchUpProgressAfterBatch.
        if (!UsesExternalValues) MarkProjectionStatusDirty(events[^1].SortableUniqueIdValue);

        var filtered = FilterByPositionAndProcessed(events, e => e.Id, e => e.SortableUniqueIdValue);
        var filteredCount = Math.Max(0, events.Count - filtered.Count);
        if (filtered.Count == 0)
        {
            await UpdateCatchUpProgressAfterBatch(
                run, host,
                batchNumber,
                startPosition,
                Array.Empty<Guid>(),
                events[^1].SortableUniqueIdValue,
                null,
                batchSize,
                fetchedCount: events.Count,
                filteredCount,
                appliedCount: 0,
                readElapsedMs: readStopwatch.ElapsedMilliseconds,
                applyElapsedMs: 0,
                pendingStreamEventsBefore,
                hybridCatchUpStore,
                hybridReadBatchMetadata,
                BuildCatchUpEventTypeSummary(events.Select(e => e.EventPayloadName)));
            if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
            return new CatchUpBatchResult(
                events.Count,
                0,
                new SortableUniqueId(events[^1].SortableUniqueIdValue),
                null);
        }

        if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);

        int appliedCount;
        var applyStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            appliedCount = await ApplyHostEventsAsync(filtered, finishedCatchUp: false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Unknown event type", StringComparison.Ordinal))
        {
            _logger.LogError(
                ex,
                "[{ProjectorName}] Serializable catch-up failed due to unknown event type",
                projectorName);
            throw;
        }
        finally
        {
            applyStopwatch.Stop();
        }

        if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);

        await UpdateCatchUpProgressAfterBatch(
            run, host,
            batchNumber,
            startPosition,
            filtered.Select(e => e.Id),
            events[^1].SortableUniqueIdValue,
            filtered[^1].SortableUniqueIdValue,
            batchSize,
            fetchedCount: events.Count,
            filteredCount,
            appliedCount: appliedCount,
            readElapsedMs: readStopwatch.ElapsedMilliseconds,
            applyElapsedMs: applyStopwatch.ElapsedMilliseconds,
            pendingStreamEventsBefore,
            hybridCatchUpStore,
            hybridReadBatchMetadata,
            BuildCatchUpEventTypeSummary(filtered.Select(e => e.EventPayloadName)));

        if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
        return new CatchUpBatchResult(
            events.Count,
            appliedCount,
            new SortableUniqueId(events[^1].SortableUniqueIdValue),
            new SortableUniqueId(filtered[^1].SortableUniqueIdValue));
    }

    // Interleaving timers may replace both while a store read or host application is awaiting.
    private bool IsCurrentCatchUpBatch(CatchUpProgress run, IProjectionActorHost? host) =>
        ReferenceEquals(run, _catchUpProgress) && ReferenceEquals(host, _host);

    private async Task<CatchUpBatchResult> ProcessStreamingSerializableBatch(
        CatchUpProgress run,
        IProjectionActorHost? host,
        IStreamingSerializableEventStore streamingCatchUpStore,
        HybridEventStore? hybridCatchUpStore,
        bool isHybridCatchUp,
        int batchSize,
        string startPosition,
        string projectorName)
    {
        if (_host == null)
        {
            return new CatchUpBatchResult(0, 0, null, null);
        }

        var buffer = new List<SerializableEvent>(Math.Min(batchSize, StreamingCatchUpApplyChunkSize));
        string? lastFetchedSortableUniqueId = null;
        string? lastProcessedSortableUniqueId = null;
        var fetchedCount = 0;
        var appliedCount = 0;
        long applyElapsedMs = 0;
        HybridReadBatchMetadata? hybridReadBatchMetadata = null;
        var pendingStreamEventsBefore = PendingStreamCount;
        var batchNumber = _catchUpProgress.BatchesProcessed + 1;
        var eventTypeNames = new List<string>(Math.Min(batchSize, StreamingCatchUpApplyChunkSize));

        _logger.LogDebug(
            "[{ProjectorName}] Catch-up batch starting. BatchNumber={BatchNumber}, StartPosition={StartPosition}, CurrentPosition={CurrentPosition}, TargetPosition={TargetPosition}, RequestedMaxCount={RequestedMaxCount}, PendingStreamEventsBefore={PendingStreamEventsBefore}",
            projectorName,
            batchNumber,
            startPosition,
            _catchUpProgress.CurrentPosition?.Value ?? "beginning",
            _catchUpProgress.TargetPosition?.Value ?? "unknown",
            batchSize,
            pendingStreamEventsBefore);

        async Task FlushBufferAsync()
        {
            if (!IsCurrentCatchUpBatch(run, host) || buffer.Count == 0)
            {
                return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var chunkAppliedCount = await ApplyHostEventsAsync(buffer, finishedCatchUp: false);
            if (!IsCurrentCatchUpBatch(run, host)) return;
            sw.Stop();
            applyElapsedMs += sw.ElapsedMilliseconds;

            foreach (var item in buffer)
            {
                TrackProcessedEventId(item.Id);
            }

            // Account only deduplicated store chunks, never pending stream drains.
            if (run.IsFallback) _fallbackAppliedEvents += chunkAppliedCount;
            _eventsProcessed += chunkAppliedCount;
            _eventsProcessedSinceLastCatchUpPersist += chunkAppliedCount;
            _catchUpProgress.HadNewEvents |= chunkAppliedCount > 0;
            appliedCount += chunkAppliedCount;
            lastProcessedSortableUniqueId = buffer[^1].SortableUniqueIdValue;
            buffer.Clear();
        }

        try
        {
            var readStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            using var projectionContext = HybridReadProjectionContext.Push(projectorName);
            // Only a failure of the store read is a stream read failure. An exception thrown by this grain's own
            // callback (for example an event the host cannot apply) propagates to the batch failure handling, as it
            // did when the store reported read failures as a failed result and let callback exceptions through.
            Exception? callbackFailure = null;
            Exception? streamFailure = null;
            try
            {
                await streamingCatchUpStore.StreamAllSerializableEventsAsync(
                    _catchUpProgress.CurrentPosition,
                    batchSize,
                    async ev =>
                    {
                        try
                        {
                            if (!IsCurrentCatchUpBatch(run, host)) return;
                            fetchedCount++;
                            if (_eventStatsEnabled) RecordEventDeliveries([ev], fromStream: false);
                            lastFetchedSortableUniqueId = ev.SortableUniqueIdValue;
                            UpdateTargetPosition(ev.SortableUniqueIdValue);
                            MarkProjectionStatusDirty(ev.SortableUniqueIdValue);

                            if (_processedEventIds.Contains(ev.Id))
                            {
                                return;
                            }

                            if (_catchUpProgress.CurrentPosition != null &&
                                string.Compare(ev.SortableUniqueIdValue, _catchUpProgress.CurrentPosition.Value, StringComparison.Ordinal) <= 0)
                            {
                                return;
                            }

                            buffer.Add(ev);
                            eventTypeNames.Add(ev.EventPayloadName);
                            if (buffer.Count >= StreamingCatchUpApplyChunkSize)
                            {
                                await FlushBufferAsync();
                            }
                        }
                        catch (Exception ex)
                        {
                            callbackFailure = ex;
                            throw;
                        }
                    });
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ReferenceEquals(ex, callbackFailure))
            {
                streamFailure = ex;
            }
            if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
            hybridReadBatchMetadata = HybridReadProjectionContext.BatchMetadata;
            var streamElapsedMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(readStartedAt).TotalMilliseconds;
            var readElapsedMs = Math.Max(0, streamElapsedMs - applyElapsedMs);

            if (streamFailure is { } exception)
            {
                _logger.LogError(
                    exception,
                    "[{ProjectorName}] Failed to stream serializable events for catch-up",
                    projectorName);
                // Match the enumerable path: the resilient background reader may retry later, but a first-query
                // invocation must retain and rethrow this exact provider exception when its cursor did not reach head.
                _catchUpReadException = exception;
                return new CatchUpBatchResult(0, 0, null, null);
            }
            if (fetchedCount == 0)
            {
                LogCatchUpBatchSummary(
                    projectorName,
                    new CatchUpBatchTelemetry(
                        BatchNumber: batchNumber,
                        StartPosition: startPosition,
                        CurrentPosition: _catchUpProgress.CurrentPosition?.Value ?? "beginning",
                        LastAppliedPosition: EmptyLogValue,
                        TargetPosition: _catchUpProgress.TargetPosition?.Value ?? "unknown",
                        RequestedMaxCount: batchSize,
                        FetchedCount: 0,
                        FilteredCount: 0,
                        AppliedCount: 0,
                        PendingStreamEventsBefore: pendingStreamEventsBefore,
                        PendingStreamEventsAfter: PendingStreamCount,
                        ReadElapsedMs: readElapsedMs,
                        ApplyElapsedMs: applyElapsedMs,
                        PersistElapsedMs: 0,
                        SafePromotionElapsedMs: 0,
                        TotalElapsedMs: readElapsedMs + applyElapsedMs,
                        ReadSource: hybridReadBatchMetadata?.Source ?? (isHybridCatchUp ? "hybrid_no_result" : streamingCatchUpStore.GetType().Name),
                        ColdEventsRead: hybridReadBatchMetadata?.ColdEventsRead ?? 0,
                        HotEventsRead: hybridReadBatchMetadata?.HotEventsRead ?? 0,
                        ReachedColdSegmentBoundary: hybridReadBatchMetadata?.ReachedColdSegmentBoundary ?? false,
                        SegmentCount: hybridReadBatchMetadata?.SegmentCount ?? 0,
                        PersistTriggered: false,
                        PersistReason: "none",
                        EventTypeSummary: EmptyLogValue));
                return new CatchUpBatchResult(0, 0, _catchUpProgress.CurrentPosition, null);
            }

            await FlushBufferAsync();
            if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
            var filteredCount = Math.Max(0, fetchedCount - appliedCount);
            if (appliedCount == 0)
            {
                await UpdateCatchUpProgressAfterBatch(
                    run, host,
                    batchNumber,
                    startPosition,
                    Array.Empty<Guid>(),
                    lastFetchedSortableUniqueId!,
                    null,
                    batchSize,
                    fetchedCount,
                    filteredCount,
                    appliedCount: 0,
                    readElapsedMs,
                    applyElapsedMs,
                    pendingStreamEventsBefore,
                    hybridCatchUpStore,
                    hybridReadBatchMetadata,
                    BuildCatchUpEventTypeSummary(eventTypeNames));
                if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
                return new CatchUpBatchResult(
                    fetchedCount,
                    0,
                    new SortableUniqueId(lastFetchedSortableUniqueId!),
                    null);
            }

            await UpdateCatchUpProgressAfterBatch(
                run, host,
                batchNumber,
                startPosition,
                Array.Empty<Guid>(),
                lastFetchedSortableUniqueId!,
                lastProcessedSortableUniqueId,
                batchSize,
                fetchedCount,
                filteredCount,
                appliedCount,
                readElapsedMs,
                applyElapsedMs,
                pendingStreamEventsBefore,
                hybridCatchUpStore,
                hybridReadBatchMetadata,
                BuildCatchUpEventTypeSummary(eventTypeNames),
                appliedChunksAccounted: true);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Unknown event type", StringComparison.Ordinal))
        {
            _logger.LogError(
                ex,
                "[{ProjectorName}] Serializable catch-up failed due to unknown event type",
                projectorName);
            throw;
        }

        if (!IsCurrentCatchUpBatch(run, host)) return new CatchUpBatchResult(0, 0, null, null);
        return new CatchUpBatchResult(
            fetchedCount,
            appliedCount,
            lastFetchedSortableUniqueId is null
                ? _catchUpProgress.CurrentPosition
                : new SortableUniqueId(lastFetchedSortableUniqueId),
            lastProcessedSortableUniqueId is null
                ? null
                : new SortableUniqueId(lastProcessedSortableUniqueId));
    }

    private int ResolveCatchUpBatchSize(HybridEventStore? hybridCatchUpStore)
    {
        if (hybridCatchUpStore is null)
        {
            return _catchUpBatchSize;
        }

        if (_lastHybridReadBatchMetadata?.UsedCold == true)
        {
            return Math.Max(_catchUpBatchSize, hybridCatchUpStore.GetPreferredCatchUpBatchSize());
        }

        return _catchUpBatchSize;
    }

    private IReadOnlyList<T> FilterByPositionAndProcessed<T>(
        IReadOnlyList<T> events,
        Func<T, Guid> idSelector,
        Func<T, string> sortableIdSelector)
    {
        List<T>? filtered = null;
        for (var index = 0; index < events.Count; index++)
        {
            var ev = events[index];
            if (_processedEventIds.Contains(idSelector(ev)))
            {
                if (filtered == null)
                {
                    filtered = new List<T>(events.Count);
                    for (var copyIndex = 0; copyIndex < index; copyIndex++)
                    {
                        filtered.Add(events[copyIndex]);
                    }
                }
                continue;
            }
            if (_catchUpProgress.CurrentPosition != null &&
                string.Compare(sortableIdSelector(ev), _catchUpProgress.CurrentPosition.Value, StringComparison.Ordinal) <= 0)
            {
                if (filtered == null)
                {
                    filtered = new List<T>(events.Count);
                    for (var copyIndex = 0; copyIndex < index; copyIndex++)
                    {
                        filtered.Add(events[copyIndex]);
                    }
                }
                continue;
            }
            filtered?.Add(ev);
        }
        return filtered ?? events;
    }

    private void UpdateTargetPosition(string latestSortableUniqueIdValue)
    {
        if (_catchUpProgress.TargetPosition == null ||
            string.Compare(latestSortableUniqueIdValue, _catchUpProgress.TargetPosition.Value, StringComparison.Ordinal) > 0)
        {
            _catchUpProgress.TargetPosition = new SortableUniqueId(latestSortableUniqueIdValue);
        }
    }

    private async Task UpdateCatchUpProgressAfterBatch(
        CatchUpProgress run,
        IProjectionActorHost? host,
        int batchNumber,
        string startPosition,
        IEnumerable<Guid> processedIds,
        string lastFetchedSortableUniqueIdValue,
        string? lastAppliedSortableUniqueIdValue,
        int requestedMaxCount,
        int fetchedCount,
        int filteredCount,
        int appliedCount,
        long readElapsedMs,
        long applyElapsedMs,
        int pendingStreamEventsBefore,
        HybridEventStore? hybridCatchUpStore,
        HybridReadBatchMetadata? hybridReadBatchMetadata,
        string eventTypeSummary,
        bool appliedChunksAccounted = false)
    {
        if (!IsCurrentCatchUpBatch(run, host)) return;
        var projectorName = GetProjectorName();

        ObserveCatchUpReadPath(hybridReadBatchMetadata);
        _catchUpProgress.BatchesProcessed++;
        if (!appliedChunksAccounted)
        {
            _catchUpProgress.HadNewEvents |= appliedCount > 0;
            if (run.IsFallback) _fallbackAppliedEvents += appliedCount;
            _eventsProcessed += appliedCount;
            _eventsProcessedSinceLastCatchUpPersist += appliedCount;
        }
        _eventsFetchedSinceLastCatchUpPersist += fetchedCount;
        _lastHybridReadBatchMetadata = hybridReadBatchMetadata;

        foreach (var id in processedIds)
        {
            TrackProcessedEventId(id);
        }

        _catchUpProgress.CurrentPosition = new SortableUniqueId(lastFetchedSortableUniqueIdValue);
        MarkProjectionStatusDirty(lastFetchedSortableUniqueIdValue, lastAppliedSortableUniqueIdValue);

        var persistDecision = GetCatchUpPersistDecision(hybridCatchUpStore, hybridReadBatchMetadata);
        long persistElapsedMs = 0;
        var persistOutcome = PersistOutcomeNotAttempted;
        if (persistDecision.ShouldPersist)
        {
            var persistStopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await PersistStateUnderGateAsync(isCompletionPersist: false);
                persistOutcome = _lastPersistOutcome;
            }
            finally
            {
                persistStopwatch.Stop();
                persistElapsedMs = persistStopwatch.ElapsedMilliseconds;
                // A completed persist attempt, including a short-circuit or a failed attempt, closes this logical
                // threshold window. Applied, fetched, and time tracking must reset as one unit.
                if (IsCurrentCatchUpBatch(run, host)) ResetCatchUpPersistWindow();
            }
            if (!IsCurrentCatchUpBatch(run, host)) return;
        }

        var totalElapsedMs = readElapsedMs + applyElapsedMs + persistElapsedMs;
        LogCatchUpBatchSummary(
            projectorName,
            new CatchUpBatchTelemetry(
                BatchNumber: batchNumber,
                StartPosition: startPosition,
                CurrentPosition: _catchUpProgress.CurrentPosition?.Value ?? lastFetchedSortableUniqueIdValue,
                LastAppliedPosition: lastAppliedSortableUniqueIdValue ?? EmptyLogValue,
                TargetPosition: _catchUpProgress.TargetPosition?.Value ?? lastFetchedSortableUniqueIdValue,
                RequestedMaxCount: requestedMaxCount,
                FetchedCount: fetchedCount,
                FilteredCount: filteredCount,
                AppliedCount: appliedCount,
                PendingStreamEventsBefore: pendingStreamEventsBefore,
                PendingStreamEventsAfter: PendingStreamCount,
                ReadElapsedMs: readElapsedMs,
                ApplyElapsedMs: applyElapsedMs,
                PersistElapsedMs: persistElapsedMs,
                SafePromotionElapsedMs: 0,
                TotalElapsedMs: totalElapsedMs,
                ReadSource: hybridReadBatchMetadata?.Source ?? (hybridCatchUpStore is not null ? "hybrid_unknown" : GetCatchUpEventStore().GetType().Name),
                ColdEventsRead: hybridReadBatchMetadata?.ColdEventsRead ?? 0,
                HotEventsRead: hybridReadBatchMetadata?.HotEventsRead ?? 0,
                ReachedColdSegmentBoundary: hybridReadBatchMetadata?.ReachedColdSegmentBoundary ?? false,
                SegmentCount: hybridReadBatchMetadata?.SegmentCount ?? 0,
                PersistTriggered: persistDecision.ShouldPersist,
                PersistReason: persistDecision.Reason,
                EventTypeSummary: eventTypeSummary)
            {
                PersistOutcome = persistOutcome
            });

        if (_catchUpProgress.BatchesProcessed % 10 == 0)
        {
            var elapsed = DateTime.UtcNow - _catchUpProgress.StartTime;
            var eventsPerSecond = _eventsProcessed > 0 && elapsed.TotalSeconds > 0
                ? (_eventsProcessed / elapsed.TotalSeconds).ToString("F0")
                : "0";
            _logger.LogDebug(
                "[{ProjectorName}] Catch-up: Batch #{BatchNumber}, {EventsProcessed:N0} events ({EventsPerSecond}/sec), elapsed: {ElapsedSeconds:F1}s",
                projectorName,
                _catchUpProgress.BatchesProcessed,
                _eventsProcessed,
                eventsPerSecond,
                elapsed.TotalSeconds);
        }
    }

    private CatchUpPersistDecision GetCatchUpPersistDecision(
        HybridEventStore? hybridCatchUpStore,
        HybridReadBatchMetadata? hybridReadBatchMetadata)
    {
        if (hybridReadBatchMetadata?.UsedCold == true)
        {
            if (hybridCatchUpStore is null)
            {
                return new CatchUpPersistDecision(false, "none");
            }

            if (hybridCatchUpStore.ShouldPersistSnapshotOnColdSegmentBoundary()
                && hybridReadBatchMetadata.ReachedColdSegmentBoundary)
            {
                return new CatchUpPersistDecision(true, "cold_segment_boundary");
            }

            if (_eventsProcessedSinceLastCatchUpPersist >= hybridCatchUpStore.GetCatchUpPersistMaxEventsWithoutSnapshot())
            {
                return new CatchUpPersistDecision(true, "max_events_since_last_persist");
            }

            if (DateTime.UtcNow - _lastCatchUpPersistUtc >= hybridCatchUpStore.GetCatchUpPersistMaxInterval())
            {
                return new CatchUpPersistDecision(true, "max_interval_since_last_persist");
            }

            if (_eventsFetchedSinceLastCatchUpPersist >= hybridCatchUpStore.GetCatchUpPersistMaxEventsWithoutSnapshot())
            {
                return new CatchUpPersistDecision(true, "fetched_count_checkpoint");
            }

            return new CatchUpPersistDecision(false, "none");
        }

        if (_hotCatchUpPersistMaxFetchedEvents > 0 && _eventsProcessed > 0 &&
            _eventsProcessed % _hotCatchUpPersistMaxFetchedEvents == 0)
        {
            return new CatchUpPersistDecision(true, "event_count_checkpoint");
        }

        if (_hotCatchUpPersistMaxFetchedEvents > 0 &&
            _eventsFetchedSinceLastCatchUpPersist >= _hotCatchUpPersistMaxFetchedEvents)
        {
            return new CatchUpPersistDecision(true, "fetched_count_checkpoint");
        }

        if (_hotCatchUpPersistMaxInterval > TimeSpan.Zero &&
            DateTime.UtcNow - _lastCatchUpPersistUtc >= _hotCatchUpPersistMaxInterval)
        {
            return new CatchUpPersistDecision(true, "time_checkpoint");
        }

        return new CatchUpPersistDecision(false, "none");
    }

    private async Task CompleteCatchUp()
    {
        var progress = _catchUpProgress;
        var projectorName = GetProjectorName();
        var pendingStreamEventsBefore = PendingStreamCount;
        long safePromotionElapsedMs = 0;
        long persistElapsedMs = 0;

        try
        {
            // Stop timer
            _catchUpTimer?.Dispose();
            _catchUpTimer = null;

            // Coalesce late evictions into one retry at the end of this replay.
            // The durable rebuild marker remains armed until a complete pass succeeds.
            if (_retryExternalReplay)
            {
                await ScheduleReloadAsync();
                return;
            }

            // Process all buffered events first. Event-bearing work stays in an in-progress host state; the single
            // empty completion pulse below is the only operation that marks this catch-up complete. The completion
            // path is explicitly allowed to drain while catch-up is active; timer re-entry remains guarded.
            await FlushUnderGateAsync(
                failOnSafePromotion: true,
                allowDuringCatchUp: true);
            if (!ReferenceEquals(progress, _catchUpProgress) ||
                _host is IRebuildSignalingHost { RebuildRequired: true }) return;

            // Pending stream receipts are event-bearing work too. Drain them before the final promotion so the
            // completion decision covers every state mutation accepted during this catch-up window.
            await ProcessPendingStreamEvents();
            if (!ReferenceEquals(progress, _catchUpProgress)) return;
            if (_host is IRebuildSignalingHost { RebuildRequired: true })
            {
                // A pending receipt signaled a rebuild. Start the rebuild in this turn so a
                // query waiting on this catch-up cannot settle on the incomplete host.
                await TriggerDurableFullRebuildAsync("catch-up completion");
                return;
            }

            // Fallback's own deliveries follow normal persist policy. Preserve prior obligations.
            var shouldPersist = NeedsCompletionPersist(progress.IsFallback ? progress.InheritedNewEvents : progress.HadNewEvents);

            // Every successful completion, including empty and duplicate-only refreshes, must perform the final
            // promotion stage while catch-up is still active. No later stage may run after promotion fails.
            var safePromotionStopwatch = System.Diagnostics.Stopwatch.StartNew();
            await TriggerSafePromotion(failOnFailure: true, observingPath: "catch-up completion");
            if (!ReferenceEquals(progress, _catchUpProgress) ||
                _host is IRebuildSignalingHost { RebuildRequired: true }) return;
            safePromotionStopwatch.Stop();
            safePromotionElapsedMs = safePromotionStopwatch.ElapsedMilliseconds;

            if (shouldPersist)
            {
                // Final persistence
                var persistStopwatch = System.Diagnostics.Stopwatch.StartNew();
                var persistResult = await PersistStateUnderGateAsync(isCompletionPersist: true);
                if (!ReferenceEquals(progress, _catchUpProgress) ||
                    _host is IRebuildSignalingHost { RebuildRequired: true }) return;
                if (persistResult.Failure is { } persistFailure)
                {
                    throw new InvalidOperationException(
                        $"Catch-up final persistence failed for projector '{projectorName}'.",
                        persistFailure);
                }

                if (!persistResult.Value)
                {
                    throw new InvalidOperationException(
                        $"Catch-up final persistence failed for projector '{projectorName}': no durable result.");
                }

                persistStopwatch.Stop();
                persistElapsedMs = persistStopwatch.ElapsedMilliseconds;
            }

            // Only a successful completion may clear the host's catch-up flag. Keep this pulse empty so it cannot
            // mutate event counts, ordering, positions, or persistence; event-bearing calls above deliberately use
            // finishedCatchUp:false.
            if (_host is not null)
            {
                await ApplyHostEventsAsync([], finishedCatchUp: true);
                if (!ReferenceEquals(progress, _catchUpProgress)) return;
            }

            CompactRetainedCollections();

            // An unfinished read retains this obligation across retries, including timerless refreshes.
            // Clear it only after all completion stages succeeded.
            if (UsesExternalValues)
            {
                _retrySeconds = InitialRetrySeconds;
                _externalRebuild = false;
                _restoredCatchUpPending = false;
            }
            _catchUpProgress.HadNewEvents = false;
            _catchUpProgress.IsActive = false;

            var elapsed = DateTime.UtcNow - _catchUpProgress.StartTime;
            _logger.LogInformation(
                MultiProjectionLogEvents.CatchUpCompleted,
                "[{ProjectorName}] Catch-up completed. BatchCount={BatchCount}, EventsProcessed={EventsProcessed}, StartPosition={StartPosition}, CurrentPosition={CurrentPosition}, TargetPosition={TargetPosition}, PendingStreamEventsBefore={PendingStreamEventsBefore}, PendingStreamEventsAfter={PendingStreamEventsAfter}, SafePromotionElapsedMs={SafePromotionElapsedMs}, PersistElapsedMs={PersistElapsedMs}, TotalElapsedMs={TotalElapsedMs}, PersistReason={PersistReason}, GlobalConcurrencySkipCount={GlobalConcurrencySkipCount}",
                projectorName,
                _catchUpProgress.BatchesProcessed,
                _eventsProcessed,
                _catchUpProgress.InitialPosition?.Value ?? "beginning",
                _catchUpProgress.CurrentPosition?.Value ?? "beginning",
                _catchUpProgress.TargetPosition?.Value ?? "unknown",
                pendingStreamEventsBefore,
                PendingStreamCount,
                safePromotionElapsedMs,
                persistElapsedMs,
                (long)elapsed.TotalMilliseconds,
                shouldPersist ? "catch_up_complete" : "none",
                _catchUpBatchSkipCount);
        }
        finally
        {
            if (ReferenceEquals(progress, _catchUpProgress))
            {
                progress.IsActive = false;
                ResetCatchUpPersistWindow(resetReadPath: true);
                ResetCatchUpFailureTracking();
                EndCatchUpDeactivationDelay();
            }
        }
    }

    private async Task TriggerSafePromotion(bool failOnFailure = false, string observingPath = "timer/empty-flush")
    {
        if (ReloadBlocked) return;
        try
        {
            if (_host != null)
            {
                var projectorName = GetProjectorName();
                _logger.LogDebug(
                    "[{ProjectorName}] Triggering safe promotion check after catch-up",
                    projectorName);

                var promotionHost = _host;
                // Get the current safe state to trigger promotion
                var (state, safeStateFailure) = await TaskFailureCapture.CaptureAsync(_host.GetStateAsync(canGetUnsafeState: false));
                if (!ReferenceEquals(promotionHost, _host)) return;
                LogIncludedEvents(_host);
                await RebuildProjectionIfSignaledAsync(observingPath);
                if (safeStateFailure is null && state is not null)
                {
                    _logger.LogDebug(
                        "[{ProjectorName}] Safe state after promotion: version={StateVersion}",
                        projectorName,
                        state.Version);
                }
                else if (failOnFailure)
                {
                    throw new InvalidOperationException(
                        $"Catch-up safe promotion failed for projector '{projectorName}'.",
                        safeStateFailure);
                }
            }
        }
        catch (Exception ex) when (!failOnFailure)
        {
            _logger.LogError(ex, "[{ProjectorName}] Error during safe promotion", GetProjectorName());
        }
    }

    private SerializableEvent DequeuePendingReceipt()
    {
        if (_pendingExternalEvents.First is not { } first) return _pendingStreamEvents.Dequeue();
        _pendingExternalEvents.RemoveFirst();
        _pendingExternalById.Remove(first.Value.Id);
        return first.Value;
    }

    private async Task ProcessPendingStreamEvents()
    {
        if (PendingStreamCount == 0) return;

        var projectorName = GetProjectorName();
        var events = new List<SerializableEvent>();
        var pendingEventIds = new HashSet<Guid>();

        while (PendingStreamCount > 0)
        {
            var ev = DequeuePendingReceipt();
            if (!IsNewDelivery(ev) || !pendingEventIds.Add(ev.Id))
            {
                continue;
            }
            events.Add(ev);
        }

        if (events.Count == 0)
        {
            return;
        }

        _logger.LogDebug(
            "[{ProjectorName}] Processing {EventCount} pending stream events",
            projectorName,
            events.Count);

        // Process all events via host - host handles safe/unsafe internally
        var allEvents = events.OrderBy(e => e.SortableUniqueIdValue).ToList();
        if (allEvents.Count > 0 && _host != null)
        {
            var external = UsesExternalValues;
            var deliveryHost = _host;
            var accepted = await ApplyHostEventsAsync(allEvents, finishedCatchUp: false);
            if (IsStaleCheckpointHost(deliveryHost)) return;
            _eventsProcessed += accepted;
            _catchUpProgress.HadNewEvents |= _catchUpProgress.IsActive && accepted > 0;
            foreach (var ev in allEvents)
            {
                TrackProcessedEventId(ev.Id);
            }
            _lastEventTime = DateTime.UtcNow;
            var last = allEvents[^1].SortableUniqueIdValue;
            if (!external || string.CompareOrdinal(last, _liveLastPosition) > 0)
                _liveLastPosition = last;
            MarkProjectionStatusDirty(_liveLastPosition, _liveLastPosition);
        }
    }

    private async Task<SortableUniqueId?> GetCurrentPositionAsync()
    {
        if (_host == null) return null;

        // START is derived only from the safe checkpoint. Unsafe metadata is observability/served-state information,
        // not proof that every earlier durable event was traversed; using it here can skip a missing earlier event.
        // Prefer the full safe state when available, but fall back to primitive safe metadata so catch-up progress
        // tracking does not depend on payload deserialization succeeding.
        var (state, stateFailure) = await TaskFailureCapture.CaptureAsync(_host.GetStateAsync(canGetUnsafeState: false));
        if (stateFailure is null && state is not null)
        {
            if (!string.IsNullOrEmpty(state.LastSortableUniqueId))
            {
                return new SortableUniqueId(state.LastSortableUniqueId);
            }
        }

        var (value, metadataFailure) = await TaskFailureCapture.CaptureAsync(_host.GetStateMetadataAsync(includeUnsafe: true));
        if (metadataFailure is null && value is not null)
        {
            if (!string.IsNullOrWhiteSpace(value.SafeLastSortableUniqueId))
            {
                return new SortableUniqueId(value.SafeLastSortableUniqueId);
            }
        }

        return null;
    }

    private SortableUniqueId GetSafeWindowThreshold()
    {
        // Use actor's safe window calculation if available
        var now = DateTime.UtcNow;
        var safeWindowMs = _injectedActorOptions?.SafeWindowMs ?? 20000;
        var threshold = now.AddMilliseconds(-safeWindowMs);
        return SortableUniqueId.Generate(threshold, Guid.Empty);
    }

    private async Task EnqueuePendingStreamEventsAsync(IEnumerable<SerializableEvent> events, SortableUniqueId? currentPosition)
    {
        // A late commit can appear behind the cursor. Let the external-value actor
        // resolve ordering after catch-up, with another ID check at drain time.
        var usesExternalValues = UsesExternalValues;
        var buffered = 0;
        foreach (var ev in events)
        {
            if (usesExternalValues)
            {
                if (!IsNewDelivery(ev) || _pendingExternalById.ContainsKey(ev.Id)) continue;
                _pendingExternalById.Add(ev.Id, _pendingExternalEvents.AddLast(ev));
                buffered++;
                continue;
            }
            if (currentPosition != null)
            {
                var eventPos = new SortableUniqueId(ev.SortableUniqueIdValue);
                if (!eventPos.IsLaterThan(currentPosition))
                {
                    continue;
                }
            }
            _pendingStreamEvents.Enqueue(ev);
            buffered++;
        }

        if (buffered > 0)
        {
            _logger.LogDebug(
                "[{ProjectorName}] Buffered {BufferedCount} stream events during catch-up (queue size: {QueueSize})",
                GetProjectorName(),
                buffered,
                PendingStreamCount);
        }

        if (_maxPendingStreamEvents > 0)
        {
            while (PendingStreamCount > _maxPendingStreamEvents)
            {
                var evicted = DequeuePendingReceipt();
                if (!usesExternalValues || ExternalRecoveryBlockedByFault || !IsNewDelivery(evicted))
                    continue;

                var reading = ReferenceEquals(_readingRun, _catchUpProgress);
                if (currentPosition != null && !new SortableUniqueId(evicted.SortableUniqueIdValue).IsLaterThan(currentPosition))
                {
                    if (_externalRebuild || reading)
                    {
                        _retryExternalReplay = true;
                        continue;
                    }
                    // A late receipt behind the cursor cannot be recovered by continuing this run.
                    await ScheduleReloadAsync([evicted], forceRebuild: true);
                    return;
                }
                if (reading) (_evictedDuringRead ??= new())[evicted.Id] = evicted.SortableUniqueIdValue;
            }
        }
    }

    private async Task MoveBufferedStreamEventsToPendingAsync(SortableUniqueId? currentPosition)
    {
        List<SerializableEvent> buffered;
        lock (_eventBuffer)
        {
            if (_eventBuffer.Count == 0) return;
            buffered = new List<SerializableEvent>(_eventBuffer);
            _eventBuffer.Clear();
            _unsafeEventIds.Clear();
        }

        if (UsesExternalValues && await HandleExternalDeliveryAsync(buffered)) return;
        await EnqueuePendingStreamEventsAsync(buffered, currentPosition);
    }

    private void TrackProcessedEventId(Guid eventId)
    {
        if (_pendingExternalById.Count > 0 && _pendingExternalById.Remove(eventId, out var node))
            _pendingExternalEvents.Remove(node);

        if (!_processedEventIds.Add(eventId))
        {
            return;
        }

        _processedEventIdOrder.Enqueue(eventId);
        TrimProcessedEventCacheIfNeeded();
    }

    private void TrimProcessedEventCacheIfNeeded()
    {
        while (_processedEventIdCacheSize > 0 && _processedEventIdOrder.Count > _processedEventIdCacheSize)
        {
            var oldest = _processedEventIdOrder.Dequeue();
            _processedEventIds.Remove(oldest);
        }
    }

    private void ClearProcessedEventCache()
    {
        _processedEventIds.Clear();
        _processedEventIds.TrimExcess();
        _processedEventIdOrder.Clear();
        _processedEventIdOrder.TrimExcess();
    }

    private void CompactRetainedCollections()
    {
        _processedEventIds.TrimExcess();
        _processedEventIdOrder.TrimExcess();

        lock (_eventBuffer)
        {
            _eventBuffer.TrimExcess();
        }

        _unsafeEventIds.TrimExcess();
        _pendingStreamEvents.TrimExcess();
        _pendingExternalById.TrimExcess();
    }

    private void TryCompactAfterLargePersist(string projectorName, long persistedBytes)
    {
        try
        {
            _logger.LogInformation(
                "[{ProjectorName}] Triggering post-persist GC compaction for large snapshot ({PersistedBytes:N0} bytes)",
                projectorName,
                persistedBytes);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                ex,
                "[{ProjectorName}] Post-persist GC compaction failed",
                projectorName);
        }
    }

    /// <summary>
    ///     Process a batch of serializable events from the stream
    /// </summary>
    internal async Task ProcessEventBatch(IReadOnlyList<SerializableEvent> events)
    {
        if (!_isInitialized || _host == null)
        {
            await EnsureInitializedAsync();
        }

        if (_host == null || events.Count == 0) return;
        using var applyLease = await EnterApplyAsync();
        if (UsesExternalValues && await HandleExternalDeliveryAsync(events))
        {
            return;
        }

        try
        {
            _logger.LogDebug(
                "[{ProjectorName}] Stream batch received: {EventCount} events",
                GetProjectorName(),
                events.Count);

            // If catch-up is active, buffer events for later
            if (BufferDirectDeliveries)
            {
                await EnqueuePendingStreamEventsAsync(events, _catchUpProgress.CurrentPosition);
                return;
            }

            // Normal processing mode - filter and process
            var newEvents = events.Where(IsNewDelivery).ToList();

            if (newEvents.Count > 0)
            {
                // Delegate to host - host handles safe/unsafe internally
                var deliveryHost = _host;
                var applied = await ApplyHostEventsAsync(newEvents, true);
                if (IsStaleCheckpointHost(deliveryHost)) return;
                _eventsProcessed += applied;

                // Mark all events as processed
                foreach (var ev in newEvents)
                {
                    TrackProcessedEventId(ev.Id);
                }

                _lastEventTime = DateTime.UtcNow;

                // SEK-G18: live events can arrive out of global order; rebuild from the authoritative store if signaled.
                if (_host is IRebuildSignalingHost { RebuildRequired: true })
                {
                    await TriggerDurableFullRebuildAsync();
                    return;
                }
            }

            // Update position to the maximum SortableUniqueId in the batch (monotonic)
            var maxSortableId = events
                .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
                .Last()
                .SortableUniqueIdValue;
            _liveLastPosition = maxSortableId;
            MarkProjectionStatusDirty(maxSortableId, newEvents.Count > 0 ? maxSortableId : null);

            _logger.LogDebug(
                "[{ProjectorName}] Processed {EventCount} events - Total: {EventsProcessed:N0} events",
                GetProjectorName(),
                newEvents.Count,
                _eventsProcessed);

            // Persist state after processing a batch if it's large enough
            if (_persistBatchSize > 0 && newEvents.Count >= _persistBatchSize)
            {
                await PersistStateUnderGateAsync(isCompletionPersist: false);
            }
        }
        catch (ExternalValueUnavailableException) when (ReloadBlocked) { }
        catch (Exception ex)
        {
            await CaptureAndPersistProjectionFaultIfAnyAsync();
            _lastError = $"Failed to process event batch: {ex.Message}";
            _logger.LogError(ex, "[{ProjectorName}] Error processing event batch", GetProjectorName());

            // Log inner exception for better debugging
            if (ex.InnerException != null)
            {
                _logger.LogError(
                    ex.InnerException,
                    "[{ProjectorName}] Inner exception during event batch processing",
                    GetProjectorName());
                _lastError += $" Inner: {ex.InnerException.Message}";
            }
        }
    }

    /// <summary>
    ///     Process buffered events - called by timer
    /// </summary>
    private async Task FlushEventBufferAsync(
        bool failOnSafePromotion = false,
        bool allowDuringCatchUp = false)
    {
        using var applyLease = await EnterApplyAsync();
        await FlushUnderGateAsync(failOnSafePromotion, allowDuringCatchUp);
    }

    private async Task FlushUnderGateAsync(bool failOnSafePromotion = false, bool allowDuringCatchUp = false)
    {
        if (ReloadBlocked) return;
        if (BufferDirectDeliveries && !allowDuringCatchUp)
        {
            return;
        }

        List<SerializableEvent> eventsToProcess;
        lock (_eventBuffer)
        {
            if (_eventBuffer.Count == 0)
            {
                // Even if buffer is empty, trigger safe promotion periodically
                // to ensure events transition from unsafe to safe over time
                eventsToProcess = new List<SerializableEvent>();
            }
            else
            {
                eventsToProcess = new List<SerializableEvent>(_eventBuffer);
                _eventBuffer.Clear();
                _unsafeEventIds.Clear();
                _lastBufferFlush = DateTime.UtcNow;
            }
        }

        if (eventsToProcess.Count > 0)
        {
            await ProcessBufferedSerializableEvents(
                eventsToProcess,
                finishedCatchUp: !failOnSafePromotion,
                failOnFailure: failOnSafePromotion);
        }
        else
        {
            // Even if no events to process, trigger safe promotion
            await TriggerSafePromotion(failOnFailure: failOnSafePromotion);
        }
    }

    /// <summary>
    ///     Process buffered serializable events via host
    /// </summary>
    private async Task ProcessBufferedSerializableEvents(
        List<SerializableEvent> events,
        bool finishedCatchUp = true,
        bool failOnFailure = false)
    {
        if (_host == null || events.Count == 0) return;
        if (UsesExternalValues)
        {
            events.RemoveAll(ev => BehindSnapshot(ev.SortableUniqueIdValue));
            if (events.Count == 0) return;
        }

        try
        {
            var projectorName = GetProjectorName();

            // Delegate to host - host handles safe/unsafe internally
            _logger.LogDebug(
                "[{ProjectorName}] Processing {EventCount} buffered events",
                projectorName,
                events.Count);
            var deliveryHost = _host;
            var applied = await ApplyHostEventsAsync(events, finishedCatchUp);
            if (IsStaleCheckpointHost(deliveryHost)) return;
            _eventsProcessed += applied;
            _catchUpProgress.HadNewEvents |= _catchUpProgress.IsActive && applied > 0;
            _lastEventTime = DateTime.UtcNow;

            foreach (var ev in events)
            {
                TrackProcessedEventId(ev.Id);
            }

            // SEK-G18: live events can arrive out of global order; rebuild from the authoritative store if signaled.
            if (_host is IRebuildSignalingHost { RebuildRequired: true })
            {
                await TriggerDurableFullRebuildAsync();
                return;
            }

            // Update position
            var maxSortableId = events
                .OrderBy(e => e.SortableUniqueIdValue, StringComparer.Ordinal)
                .Last()
                .SortableUniqueIdValue;
            _liveLastPosition = maxSortableId;
            MarkProjectionStatusDirty(maxSortableId, maxSortableId);

            _logger.LogDebug(
                "[{ProjectorName}] Processed {EventCount} buffered events - Total: {EventsProcessed:N0} events",
                projectorName,
                events.Count,
                _eventsProcessed);

            if (!_catchUpProgress.IsActive)
            {
                // Trigger safe promotion after processing buffered events.
                // During catch-up, this path contends with projection apply on the same host instance.
                await TriggerSafePromotion();
            }
        }
        catch (ExternalValueUnavailableException) when (!failOnFailure && ReloadBlocked) { }
        catch (Exception ex) when (!failOnFailure)
        {
            await CaptureAndPersistProjectionFaultIfAnyAsync();
            _lastError = $"Failed to process buffered events: {ex.Message}";
            _logger.LogError(ex, "[{ProjectorName}] Error processing buffered events", GetProjectorName());
        }
    }

    // Orleans stream batch observer - passes SerializableEvent directly to the Grain without deserialization
    private class StreamBatchObserver : IAsyncBatchObserver<SerializableEvent>
    {
        private readonly MultiProjectionGrain _grain;

        public StreamBatchObserver(MultiProjectionGrain grain) => _grain = grain;

        // Batch processing method - Orleans v9.0+ uses IList<SequentialItem<T>>
        public Task OnNextAsync(IList<SequentialItem<SerializableEvent>> batch)
        {
            var events = batch.Select(item => item.Item).ToList();
            _grain._logger.LogDebug(
                "[StreamBatchObserver-{ProjectorName}] Received batch of {EventCount} events",
                _grain.GetProjectorName(),
                events.Count);
            return _grain.EnqueueStreamEventsAsync(events);
        }

        // Legacy batch method for compatibility
        public Task OnNextBatchAsync(IEnumerable<SerializableEvent> batch, StreamSequenceToken? token = null)
        {
            var events = batch.ToList();
            _grain._logger.LogDebug(
                "[StreamBatchObserver-{ProjectorName}] Received legacy batch of {EventCount} events",
                _grain.GetProjectorName(),
                events.Count);
            return _grain.EnqueueStreamEventsAsync(events);
        }

        public Task OnNextAsync(SerializableEvent item, StreamSequenceToken? token = null)
        {
            _grain._logger.LogDebug(
                "[StreamBatchObserver-{ProjectorName}] Received single event {EventType}, ID: {EventId}",
                _grain.GetProjectorName(),
                item.EventPayloadName,
                item.Id);
            return _grain.EnqueueStreamEventsAsync(new[] { item });
        }

        public Task OnCompletedAsync()
        {
            _grain._logger.LogDebug(
                "[StreamBatchObserver-{ProjectorName}] Stream completed",
                _grain.GetProjectorName());
            return Task.CompletedTask;
        }

        public Task OnErrorAsync(Exception ex)
        {
            _grain._logger.LogError(
                ex,
                "[StreamBatchObserver-{ProjectorName}] Stream error",
                _grain.GetProjectorName());
            _grain._lastError = $"Stream error: {ex.Message}";
            return Task.CompletedTask;
        }
    }

    // (removed test-only projector tag scoping)

    internal Task EnqueueStreamEventsAsync(IEnumerable<SerializableEvent> events) =>
        UsesExternalValues ? DeliverStreamAsync(events) : BufferStreamEventsAsync(events);

    private Task BufferStreamEventsAsync(IEnumerable<SerializableEvent> events)
    {
        var list = events as IList<SerializableEvent> ?? events.ToList();
        if (list.Count == 0) return Task.CompletedTask;

        // Track stream deliveries as they arrive (before dedupe) for the event statistics.
        RecordEventDeliveries(list, fromStream: true);

        if (BufferDirectDeliveries)
        {
            return EnqueuePendingStreamEventsAsync(list, _catchUpProgress.CurrentPosition);
        }

        var newEvents = list.Where(IsNewDelivery).ToList();
        if (newEvents.Count == 0) return Task.CompletedTask;
        list = newEvents;

        lock (_eventBuffer)
        {
            foreach (var ev in list)
            {
                _eventBuffer.Add(ev);
            }
        }

        // Schedule a near-immediate flush to avoid long lag before first timer tick
        if (_immediateFlushTimer == null)
        {
            _immediateFlushTimer = this.RegisterGrainTimer(
                async () =>
                {
                    try { await FlushEventBufferAsync(); }
                    finally
                    {
                        _immediateFlushTimer?.Dispose();
                        _immediateFlushTimer = null;
                    }
                },
                new GrainTimerCreationOptions
                {
                    DueTime = TimeSpan.FromMilliseconds(5),
                    Period = Timeout.InfiniteTimeSpan,
                    Interleave = true
                });
        }
        return Task.CompletedTask;
    }

    #region ILifecycleParticipant
    public void Participate(IGrainLifecycle lifecycle)
    {
        _logger.LogDebug("[SimplifiedPureGrain] Participate called - registering lifecycle stage");
        var stage = GrainLifecycleStage.Activate + 100;
        lifecycle.Subscribe(GetType().FullName!, stage, InitStreamsAsync, CloseStreamsAsync);
        _logger.LogDebug("[SimplifiedPureGrain] Lifecycle stage registered at {Stage}", stage);
    }

    private async Task InitStreamsAsync(CancellationToken ct)
    {
        var grainKey = GetGrainKey();
        var projectorName = GetProjectorName();
        await CatchUpProductionTestHooks.PublishAsync(
            CatchUpProductionHookPoint.ActivationLifecycleStarted,
            new CatchUpProductionObservation(_serviceId, projectorName, null, null));
        _logger.LogDebug("[SimplifiedPureGrain-{ProjectorName}] InitStreamsAsync called in lifecycle stage", projectorName);

        var streamInfo = _subscriptionResolver.Resolve(grainKey);
        if (streamInfo is not OrleansSekibanStream orleansStream)
        {
            throw new InvalidOperationException($"Invalid stream type: {streamInfo?.GetType().Name}");
        }

        var streamProvider = this.GetStreamProvider(orleansStream.ProviderName);
        _orleansStream = streamProvider.GetStream<SerializableEvent>(
            StreamId.Create(orleansStream.StreamNamespace, orleansStream.StreamId));
        _logger.LogDebug("[SimplifiedPureGrain-{ProjectorName}] Stream prepared", projectorName);
    }

    private async Task CloseStreamsAsync(CancellationToken ct)
    {
        try
        {
            if (_orleansStream != null)
            {
                var handles = await _orleansStream.GetAllSubscriptionHandles();
                foreach (var h in handles)
                {
                    try { await h.UnsubscribeAsync(); }
                    catch { /* ignore */ }
                }
            }
            else if (_orleansStreamHandle != null)
            {
                await _orleansStreamHandle.UnsubscribeAsync();
            }
        }
        finally
        {
            _orleansStreamHandle = null;
        }
    }
    #endregion
}
