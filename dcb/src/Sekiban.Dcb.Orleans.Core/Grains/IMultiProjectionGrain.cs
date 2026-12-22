using Orleans.Concurrency;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.MultiProjections;
using Sekiban.Dcb.Snapshots;
using Sekiban.Dcb.Queries;
using Sekiban.Dcb.Orleans.Serialization;
namespace Sekiban.Dcb.Orleans.Grains;

/// <summary>
///     Orleans grain interface for multi-projection
/// </summary>
public interface IMultiProjectionGrain : IGrainWithStringKey
{
    /// <summary>
    ///     Get the current state of the multi-projection
    /// </summary>
    /// <param name="canGetUnsafeState">Whether to return unsafe state (default: true)</param>
    /// <param name="waitForCatchUp">Whether to wait for catch-up completion.
    /// If false (default), returns immediately with current state and catch-up progress info.
    /// If true, waits up to 30 seconds for catch-up to complete before returning.</param>
    /// <returns>
    ///     The current multi-projection state, including catch-up progress if in progress. A state that cannot be served
    ///     (a projection fault, a pending rebuild, a failed activation) faults the returned task.
    /// </returns>
    Task<MultiProjectionState> GetStateAsync(bool canGetUnsafeState = true, bool waitForCatchUp = false);

    /// <summary>
    ///     Get snapshot envelope (inline or offloaded) as JSON according to actor policy. A snapshot that cannot be
    ///     served faults the returned task.
    /// </summary>
    Task<string> GetSnapshotJsonAsync(bool canGetUnsafeState = true);

    /// <summary>
    ///     Manually add events to the projection (mainly for testing)
    ///     For projectors using external values, deliveries must already be durable in the event store. Reload replays only durable events.
    /// </summary>
    /// <param name="events">Events to add</param>
    /// <param name="finishedCatchUp">Whether catch-up is complete</param>
    Task AddEventsAsync(IReadOnlyList<SerializableEvent> events, bool finishedCatchUp = true);

    /// <summary>
    ///     Get the status of the grain
    /// </summary>
    /// <returns>Status information</returns>
    [AlwaysInterleave]
    Task<MultiProjectionGrainStatus> GetStatusAsync();

    /// <summary>
    ///     Force persist the current state
    /// </summary>
    /// <returns>
    ///     True can include a skipped save (such as a stale host) or a logged external save failure
    ///     followed by a successful grain metadata write. It does not prove an external snapshot was
    ///     written or is durable. Some skips, including a blocked reload, return false. A faulted task
    ///     reports a failure.
    /// </returns>
    Task<bool> PersistStateAsync();

    /// <summary>
    ///     Stop the event subscription
    /// </summary>
    Task StopSubscriptionAsync();

    /// <summary>
    ///     Start or restart the event subscription
    /// </summary>
    Task StartSubscriptionAsync();

    /// <summary>
    ///     Execute a single-result query against the projection
    /// </summary>
    /// <param name="query">The query to execute</param>
    /// <returns>The query result wrapped in QueryResultGeneral for serialization</returns>
    Task<SerializableQueryResult> ExecuteQueryAsync(SerializableQueryParameter query);

    /// <summary>
    ///     Execute a single-result query against the projection
    /// </summary>
    /// <param name="query">The query to execute</param>
    /// <param name="waitForCatchUp">Whether to wait for catch-up completion before executing the query.
    /// If true, waits up to 30 seconds for catch-up to complete.</param>
    /// <returns>The query result with IsCatchUpInProgress indicating whether catch-up is still active</returns>
    Task<SerializableQueryResult> ExecuteQueryAsync(SerializableQueryParameter query, bool waitForCatchUp);

    /// <summary>
    ///     Execute a list query against the projection
    /// </summary>
    /// <param name="query">The list query to execute</param>
    /// <returns>The paginated query result wrapped in ListQueryResultGeneral for serialization</returns>
    Task<SerializableListQueryResult> ExecuteListQueryAsync(SerializableQueryParameter query);

    /// <summary>
    ///     Execute a list query against the projection
    /// </summary>
    /// <param name="query">The list query to execute</param>
    /// <param name="waitForCatchUp">Whether to wait for catch-up completion before executing the query.
    /// If true, waits up to 30 seconds for catch-up to complete.</param>
    /// <returns>The paginated query result with IsCatchUpInProgress indicating whether catch-up is still active</returns>
    Task<SerializableListQueryResult> ExecuteListQueryAsync(SerializableQueryParameter query, bool waitForCatchUp);

    /// <summary>
    ///     Check if a specific sortable unique ID has been received and processed.
    /// </summary>
    /// <param name="sortableUniqueId">The sortable unique ID to check for.</param>
    /// <returns>True if the event with this ID has been processed, false otherwise.</returns>
    Task<bool> IsSortableUniqueIdReceived(string sortableUniqueId);

    /// <summary>
    ///     Manually refresh the projection by catching up from the event store
    /// </summary>
    Task RefreshAsync();

    /// <summary>
    ///     Testing aid: request deactivation to simulate restart/activation cycle.
    /// </summary>
    Task RequestDeactivationAsync();

    /// <summary>
    ///     Testing aid: overwrite persisted snapshot's ProjectorVersion to simulate mismatch.
    ///     Returns false if there is no persisted state to overwrite.
    /// </summary>
    Task<bool> OverwritePersistedStateVersionAsync(string newVersion);

    /// <summary>
    ///     Testing aid: seed events into the backing event store to support catch-up tests.
    /// </summary>
    Task SeedEventsAsync(IReadOnlyList<SerializableEvent> events);

    /// <summary>
    ///     Get event delivery statistics for debugging duplicate/missing events
    /// </summary>
    [AlwaysInterleave]
    Task<EventDeliveryStatistics> GetEventDeliveryStatisticsAsync();

    /// <summary>
    ///     Get catch-up progress/status for operational checks.
    /// </summary>
    Task<MultiProjectionCatchUpStatus> GetCatchUpStatusAsync();

    /// <summary>
    ///     Get lightweight projection head status without serializing projector payloads.
    /// </summary>
    [AlwaysInterleave]
    Task<MultiProjectionHeadStatusSnapshot> GetProjectionHeadStatusAsync();

    /// <summary>
    ///     Get health status for monitoring and diagnostics.
    ///     This method is safe to call even before initialization completes.
    /// </summary>
    [AlwaysInterleave]
    Task<MultiProjectionHealthStatus> GetHealthStatusAsync();

    /// <summary>
    ///     Operator action for one cluster per service ID. Durably invalidate this projection and start
    ///     a full event-store replay. Returns before replay completes. A fault requires
    ///     <see cref="ResetProjectionFaultAsync"/> first.
    /// </summary>
    Task RebuildFromEventsAsync() =>
        Task.FromException(new NotSupportedException(
            "RebuildFromEventsAsync is not supported by this IMultiProjectionGrain implementation."));

    /// <summary>
    ///     Testing aid: delete external state to simulate snapshot loss.
    ///     Operators should use <see cref="RebuildFromEventsAsync"/>.
    /// </summary>
    Task<bool> DeleteExternalStateAsync();

    /// <summary>
    ///     Reads the committed projection-fault reset token for an upgraded serving silo. A successful empty value means
    ///     only that no committed descriptor exists; a faulted task means either this legacy implementation does not
    ///     support the read surface or the committed descriptor could not be read. The default body is deliberately
    ///     explicit unsupported rather than a false healthy/no-fault answer, while generated Orleans proxies invoke the
    ///     grain's real implementation.
    /// </summary>
    Task<ProjectionFaultReadResult> TryGetProjectionFaultAsync() =>
        Task.FromException<ProjectionFaultReadResult>(
            new NotSupportedException(
                "TryGetProjectionFaultAsync is not supported by this IMultiProjectionGrain implementation. "
                + "Use an upgraded serving silo that implements the committed projection-fault read surface."));

    /// <summary>
    ///     Operator-only admin surface: clear a persisted projection fault and rebuild. The request carries the exact
    ///     current fault identity (projector name, fault event id, fault stream position) as a concurrency token,
    ///     validated inside the single-writer gate against the CURRENT persisted descriptor. A mismatch, stale token,
    ///     missing fault, or projector mismatch faults the returned task with no write and no fault clear. On a
    ///     correct token the persisted descriptor and derived checkpoint are durably cleared for a full rebuild; only
    ///     after that durable commit is the live actor fault cleared and a rebuild triggered. If the persisted clear
    ///     write fails, the descriptor and the live fault are retained and queries stay rejected. This surface is never
    ///     invoked automatically and is not exposed through <c>ISekibanExecutor</c>.
    /// </summary>
    Task<bool> ResetProjectionFaultAsync(ResetProjectionFaultRequest request);
}
