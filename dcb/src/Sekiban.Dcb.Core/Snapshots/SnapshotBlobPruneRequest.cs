using System.Text.Json;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.Snapshots;

/// <summary>A state store in its ServiceId scope and the serializer options used by its writers.</summary>
public sealed record SnapshotPruneStore(IMultiProjectionStateStore Store, JsonSerializerOptions? JsonOptions = null);

/// <summary>Explicit maintenance-window inventory. Include every store and ServiceId sharing the container.</summary>
public sealed class SnapshotBlobPruneRequest
{
    public required IReadOnlyList<SnapshotPruneStore> Stores { get; init; }
    public required IBlobStorageSnapshotMaintenance Accessor { get; init; }
    /// <summary>Known projector names. Projectors named control or segments are never pruned, regardless of listing prefixes.</summary>
    public required IReadOnlyCollection<string> KnownProjectorNames { get; init; }
    /// <summary>Null selects the accessor prefix and the unprefixed root. Prefixes end at path segment boundaries.</summary>
    public IReadOnlyList<string?>? ListingPrefixes { get; init; }
    public required TimeSpan GracePeriod { get; init; }
    public bool DryRun { get; init; }
    /// <summary>Confirm that writers, readers and builders using the container have stopped.</summary>
    public bool WritersStopped { get; init; }
}

public enum SnapshotBlobPruneOutcome { Completed, DryRun, Aborted, VerificationFailed }

public sealed record SnapshotBlobPruneResult(
    SnapshotBlobPruneOutcome Outcome,
    string? Reason,
    IReadOnlyList<SnapshotBlobListing> Candidates,
    IReadOnlyList<string> DeletedKeys,
    IReadOnlyList<string> MissingKeys);

public sealed record SnapshotVersion(string ProjectorName, string ProjectorVersion);

/// <summary>Null position/count means the row was seen only by the reference enumeration.</summary>
public sealed record SnapshotInventoryEntry(
    string ProjectorName,
    string ProjectorVersion,
    string? LastSortableUniqueId,
    long? EventsProcessed,
    IReadOnlyList<OffloadKeyReference> References,
    bool Undecodable,
    string? Detail);
