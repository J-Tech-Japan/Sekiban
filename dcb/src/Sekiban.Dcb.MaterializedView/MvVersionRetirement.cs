namespace Sekiban.Dcb.MaterializedView;

/// <summary>
/// Permanently retires a classic version for one service. Remove its projector registration on all
/// hosts first. Enable only after every host sharing the database has upgraded, uses a built-in
/// executor and an apply-locking store, and preserves transactions in all apply and query statements
/// (including avoiding implicit commits from MySQL DDL). Legacy decorators without apply locking
/// can still execute in-flight DML. Unsafe-window views and status heartbeats are outside this API.
/// Tables remain in place. Final query validation decides issuance and previously issued contexts
/// remain usable. Before manual cleanup stop readers and check for references from other services
/// and registries. Stream receipts, positions and target checkpoints may still update non-status columns.
/// VerifyAndExecute requires Enforced policy even though retirement runs no projector SQL.
/// </summary>
public interface IMvVersionRetirement
{
    /// <summary>
    /// Rechecks the active fence even for a tombstone. After CommitUnknown retry with the current
    /// active version or inspect registry status. A stale fence can fail even after a successful commit.
    /// </summary>
    Task<MvRetirementResult> RetireAsync(string viewName, int viewVersion, int expectedActiveVersion,
        string? serviceId = null, CancellationToken cancellationToken = default);
}

public enum MvRetirementOutcome
{
    Retired = 0,
    RejectedNotEnabled = 1,
    NotSupported = 2,
    RejectedActiveVersion = 3,
    RejectedActiveMismatch = 4,
    RejectedNoActiveVersion = 5,
    NotFound = 6,
    Aborted = 7,
    CommitUnknown = 8
}

[Serializable]
public sealed record MvRetirementResult(MvRetirementOutcome Outcome, string Message)
{
    internal static MvRetirementResult From(MvRetirementOutcome outcome) => new(outcome, outcome switch
    {
        MvRetirementOutcome.Retired => "The version is retired. Physical tables remain in place.",
        MvRetirementOutcome.RejectedNotEnabled => "Version retirement is disabled.",
        MvRetirementOutcome.NotSupported => "This host does not support version retirement.",
        MvRetirementOutcome.RejectedActiveVersion => "The active version cannot be retired.",
        MvRetirementOutcome.RejectedActiveMismatch => "The active version differs from the expected version.",
        MvRetirementOutcome.RejectedNoActiveVersion => "The view has no active version.",
        MvRetirementOutcome.NotFound => "The version has no registry entries.",
        MvRetirementOutcome.Aborted => "Retirement aborted before commit. Retry the operation.",
        MvRetirementOutcome.CommitUnknown => "Commit was not acknowledged. Check registry status or retry with the current active version.",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    });
}

public sealed class MvVersionRetiredException() : InvalidOperationException("The materialized-view version is retired.")
{
    internal static void ThrowIfRetired(IEnumerable<MvRegistryEntry> entries)
    {
        if (entries.Any(entry => entry.Status == MvStatus.Retired))
            throw new MvVersionRetiredException();
    }
}

internal interface IMvRetirementExecutor
{
    MvDbType Provider { get; }
    bool SupportsRetirement { get; }
    Task<MvRetirementResult> RetireAsync(MvTransitionIdentity identity, int expectedActiveVersion, CancellationToken ct);
}

internal sealed class UnsupportedMvRetirement(MvOptions options) : IMvVersionRetirement
{
    internal static MvRetirementResult? CheckMode(MvOptions options, MvTransitionIdentity identity)
    {
        if (!options.EnableVersionRetirement)
            return MvRetirementResult.From(MvRetirementOutcome.RejectedNotEnabled);

        if (!MvModeCapabilities.ResolveAndValidate(options, MvTransition.Retire, identity).AllowsLifecycleDml)
            throw MvModeCapabilities.CreateRefusal(options.InitializationMode, MvTransition.Retire, identity);
        return null;
    }

    public Task<MvRetirementResult> RetireAsync(string viewName, int viewVersion, int expectedActiveVersion,
        string? serviceId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(CheckMode(options, new(serviceId ?? options.ServiceId ?? "unknown", viewName, viewVersion))
            ?? MvRetirementResult.From(MvRetirementOutcome.NotSupported));
}
