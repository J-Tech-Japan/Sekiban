using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sekiban.Dcb.Common;
using Sekiban.Dcb.Events;
using Sekiban.Dcb.ServiceId;
using Sekiban.Dcb.Storage;

namespace Sekiban.Dcb.MaterializedView;

/// <summary>
/// Database-neutral materialized-view execution workflow.
/// Provider executors retain their own event-store factory and perform service validation/source selection
/// at each public operation boundary before delegating database work here.
/// </summary>
public abstract partial class MvExecutorBase<TConnection> : IMvExecutor, IMvOrleansCatchUpExecutor, IMvActivationExecutor, IMvInitializationVerifier
    where TConnection : DbConnection
{
    private readonly IMvRegistryStore _registryStore;
    private readonly ILogger _logger;
    private readonly MvOptions _options;
    private readonly string _connectionString;
    private readonly IServiceIdProvider? _legacyServiceIdProvider;
    private readonly IMvExecutionObserver? _executionObserver;

    protected MvExecutorBase(
        IMvRegistryStore registryStore,
        IOptions<MvOptions> options,
        ILogger logger,
        string connectionString,
        IServiceIdProvider? legacyServiceIdProvider = null)
    {
        _registryStore = registryStore;
        _logger = logger;
        _options = options.Value;
        _connectionString = connectionString;
        _legacyServiceIdProvider = legacyServiceIdProvider;
        _executionObserver = _options.ExecutionObserver;
    }

    private IsolationLevel LifecycleIsolation =>
        MvLifecycleSql.Isolation(SupportsVersionRetirement ? DatabaseType : null);

    protected IMvRegistryStore RegistryStore => _registryStore;

    protected MvOptions Options => _options;

    protected string ConnectionString => _connectionString;

    /// <summary>Provider executors override this so policy decisions carry the concrete database type.</summary>
    protected virtual MvDbType DatabaseType => MvDbType.Postgres;

    private void RecordProjectorCommandExecutionAttempt(string sql) =>
        _executionObserver?.OnProjectorCommandExecutionAttempt(sql);

    private void RecordTransactionCommitted() => _executionObserver?.OnTransactionCommitted();

    private MvModeCapabilities ResolveCapabilities(
        IMvApplyHost host,
        string serviceId,
        MvTransition transition) =>
        MvModeCapabilities.ResolveAndValidate(
            _options,
            transition,
            new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));

    private static void ThrowIfProjectorApplyIsNotAllowed(
        MvModeCapabilities capabilities,
        MvInitializationMode mode,
        MvTransition transition,
        MvTransitionIdentity identity)
    {
        if (!capabilities.AllowsProjectorApply)
        {
            throw MvModeCapabilities.CreateRefusal(mode, transition, identity);
        }
    }

    private static void ThrowIfLifecycleDmlIsNotAllowed(
        MvModeCapabilities capabilities,
        MvInitializationMode mode,
        MvTransition transition,
        MvTransitionIdentity identity)
    {
        if (!capabilities.AllowsLifecycleDml)
        {
            throw MvModeCapabilities.CreateRefusal(mode, transition, identity);
        }
    }

    // These helpers validate dependencies and move database-neutral workflow only. They never resolve or cache an
    // event store; each provider executor keeps its own factory field and selects its service-scoped source.
    protected static (IEventStore EventStore, IServiceIdProvider ServiceIdProvider) RequireLegacyCompatibilityDependencies(
        IEventStore eventStore,
        IServiceIdProvider serviceIdProvider)
    {
        return (
            eventStore ?? throw new ArgumentNullException(nameof(eventStore)),
            serviceIdProvider ?? throw new ArgumentNullException(nameof(serviceIdProvider)));
    }

    protected static IEventStoreFactory RequireEventStoreFactory(IEventStoreFactory eventStoreFactory) =>
        eventStoreFactory ?? throw new ArgumentNullException(nameof(eventStoreFactory));

    protected static IEventStore RequireSelectedEventStore(
        IEventStore? eventStore,
        string exactServiceId,
        bool selectedFromFactory)
    {
        if (eventStore is not null)
        {
            return eventStore;
        }

        throw selectedFromFactory
            ? new InvalidOperationException($"The event-store factory returned null for ServiceId '{exactServiceId}'.")
            : new InvalidOperationException("No legacy event store is registered for materialized views.");
    }

    protected string ValidateServiceId(
        string? requestedServiceId,
        IServiceIdProvider? legacyServiceIdProvider,
        string executorName) =>
        MvServiceIdValidation.Validate(requestedServiceId, _options, legacyServiceIdProvider, executorName);

    protected Task InitializeAtBoundaryAsync(
        IMvApplyHost host,
        string? requestedServiceId,
        CancellationToken cancellationToken)
    {
        var serviceId = ValidateServiceId(requestedServiceId, _legacyServiceIdProvider, GetType().Name);
        _ = ResolveCapabilities(host, serviceId, MvTransition.Initialize);
        return InitializeCoreAsync(host, serviceId, cancellationToken);
    }

    protected Task<int> ApplySerializableEventsAtBoundaryAsync(
        IMvApplyHost host,
        IReadOnlyList<SerializableEvent> events,
        string? requestedServiceId,
        CancellationToken cancellationToken)
    {
        var serviceId = ValidateServiceId(requestedServiceId, _legacyServiceIdProvider, GetType().Name);
        var identity = new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion);
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.Apply);
        ThrowIfProjectorApplyIsNotAllowed(capabilities, _options.InitializationMode, MvTransition.Apply, identity);
        return ApplyStreamEventsAtBoundaryAsync(host, events, serviceId, cancellationToken);
    }

    protected string ValidateServiceIdAtBoundary(string? requestedServiceId) =>
        ValidateServiceId(requestedServiceId, _legacyServiceIdProvider, GetType().Name);

    /// <summary>Provider executors call this before selecting an event store for a catch-up command.</summary>
    protected void EnsureCatchUpIsAllowedAtBoundary(IMvApplyHost host, string serviceId)
    {
        var identity = new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion);
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.CatchUp);
        ThrowIfProjectorApplyIsNotAllowed(capabilities, _options.InitializationMode, MvTransition.CatchUp, identity);
        ThrowIfLifecycleDmlIsNotAllowed(capabilities, _options.InitializationMode, MvTransition.CatchUp, identity);
    }

    public Task InitializeAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        InitializeAtBoundaryAsync(host, serviceId, cancellationToken);

    public async Task<MvSchemaVerificationResult> VerifyInitializationAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        var exactServiceId = ValidateServiceIdAtBoundary(serviceId);
        _ = ResolveCapabilities(host, exactServiceId, MvTransition.VerifyInitialization);
        var bindings = new MvTableBindings(host.ViewName, host.ViewVersion, _options);
        return await VerifyOnlyCoreAsync(host, exactServiceId, bindings, cancellationToken).ConfigureAwait(false);
    }

    public Task<int> ApplySerializableEventsAsync(
        IMvApplyHost host,
        IReadOnlyList<SerializableEvent> events,
        string? serviceId = null,
        CancellationToken cancellationToken = default) =>
        ApplySerializableEventsAtBoundaryAsync(host, events, serviceId, cancellationToken);

    public abstract Task<MvCatchUpResult> CatchUpOnceAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default);

    async Task<MvCatchUpResult> IMvOrleansCatchUpExecutor.CatchUpOnceForOrleansAsync(
        IMvApplyHost host,
        string? serviceId,
        CancellationToken cancellationToken)
    {
        var exactServiceId = ValidateServiceIdAtBoundary(serviceId);
        EnsureCatchUpIsAllowedAtBoundary(host, exactServiceId);
        return await CatchUpFromStoreAsync(
                host,
                exactServiceId,
                SelectEventStoreForService(exactServiceId),
                selectedFromFactory: true,
                cancellationToken,
                classifyFailures: true,
                applyLifecycleOverlay: false)
            .ConfigureAwait(false);
    }

    // Keep the lock and its check in the same explicit lifecycle transaction.
    private Task<TConnection> OpenLifecycleConnectionAsync(CancellationToken ct) =>
        SupportsVersionRetirement ? MvQueryRead.RunAsync(() => OpenConnectionAsync(ct)) : OpenConnectionAsync(ct);

    protected abstract Task<TConnection> OpenConnectionAsync(CancellationToken cancellationToken);

    internal virtual Task<IAsyncDisposable?> AcquireSessionLockAsync(
        TConnection connection, CancellationToken ct) => throw new NotSupportedException();

    internal virtual Task<IAsyncDisposable?> AcquireInitializationLockAsync(
        TConnection connection, IDbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult<IAsyncDisposable?>(null);

    protected abstract IMvApplyQueryPort CreateQueryPort(
        TConnection connection,
        IDbTransaction transaction);

    protected abstract Task<int> ExecuteSqlAsync(
        TConnection connection,
        string sql,
        IReadOnlyList<MvParam> parameters,
        IDbTransaction transaction,
        CancellationToken cancellationToken);

    /// <summary>
    ///     Provider-owned service selection. The caller validates the identity before this method is reached; each
    ///     concrete executor keeps the factory field and performs its direct CreateForService call here.
    /// </summary>
    protected abstract IEventStore SelectEventStoreForService(string exactServiceId);

    public async Task<MvCheckpointTruth> CaptureTargetCheckpointAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        var exactServiceId = ValidateServiceIdAtBoundary(serviceId);
        var identity = new MvTransitionIdentity(exactServiceId, host.ViewName, host.ViewVersion);
        var capabilities = ResolveCapabilities(host, exactServiceId, MvTransition.CaptureTargetCheckpoint);
        ThrowIfLifecycleDmlIsNotAllowed(
            capabilities,
            _options.InitializationMode,
            MvTransition.CaptureTargetCheckpoint,
            identity);
        await ReadRegistryEntriesAtOperationBoundaryAsync(
                host,
                exactServiceId,
                cancellationToken)
            .ConfigureAwait(false);

        var target = await CaptureTargetCheckpointFromStoreAsync(SelectEventStoreForService(exactServiceId))
            .ConfigureAwait(false);
        await _registryStore.SetTargetCheckpointAsync(
                exactServiceId,
                host.ViewName,
                host.ViewVersion,
                target,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return target;
    }

    public async Task<MvActivationResult> TryActivateAsync(
        IMvApplyHost host,
        string? serviceId = null,
        CancellationToken cancellationToken = default)
    {
        var exactServiceId = ValidateServiceIdAtBoundary(serviceId);
        var identity = new MvTransitionIdentity(exactServiceId, host.ViewName, host.ViewVersion);
        var capabilities = ResolveCapabilities(host, exactServiceId, MvTransition.Activate);
        if (!capabilities.AllowsLifecycleDml)
        {
            var refusal = MvModeCapabilities.CreateRefusal(_options.InitializationMode, MvTransition.Activate, identity);
            return MvActivationResult.Rejected(MvActivationFailureReason.TransitionNotAllowed, refusal.Message);
        }
        var entries = await ReadRegistryEntriesAtOperationBoundaryAsync(
                host,
                exactServiceId,
                cancellationToken,
                initializeWhenEmpty: false)
            .ConfigureAwait(false);
        var active = await ReadActiveAsync(exactServiceId, host.ViewName, cancellationToken).ConfigureAwait(false);
        var (eligibility, request) = MvActivationEligibility.Evaluate(
            exactServiceId,
            host.ViewName,
            host.ViewVersion,
            entries,
            active);
        if (!eligibility.IsEligible || request is null)
        {
            return MvActivationResult.Rejected(eligibility.FailureReason, eligibility.Message);
        }

        try
        {
            return await _registryStore.TryActivateAsync(
                    request,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            _logger.LogWarning(
                ex,
                "Atomic materialized-view activation is not available for {ViewName}/{ViewVersion}.",
                host.ViewName,
                host.ViewVersion);
            return MvActivationResult.Rejected(MvActivationFailureReason.ProviderFailure, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Atomic materialized-view activation failed without changing the candidate contract for {ViewName}/{ViewVersion}.",
                host.ViewName,
                host.ViewVersion);
            return MvActivationResult.Rejected(MvActivationFailureReason.ProviderFailure, ex.Message);
        }
    }

    protected async Task InitializeCoreAsync(
        IMvApplyHost host,
        string serviceId,
        CancellationToken cancellationToken)
    {
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.Initialize);
        var bindings = new MvTableBindings(host.ViewName, host.ViewVersion, _options);
        if (capabilities.RequiresVerification)
        {
            var verification = await VerifyOnlyCoreAsync(host, serviceId, bindings, cancellationToken).ConfigureAwait(false);
            ThrowIfInitializationVerificationFailed(verification);
            return;
        }

        if (!capabilities.AllowsInfrastructureEnsure)
        {
            throw MvModeCapabilities.CreateRefusal(
                _options.InitializationMode,
                MvTransition.Initialize,
                new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));
        }

        if (SupportsVersionRetirement)
        {
            IReadOnlyList<MvRegistryEntry>? entries = null;
            try
            {
                // Avoid creating a SQLite file on a probe. CreateOrEnsure does not require a
                // separate SQL Server inspection principal.
                entries = DatabaseType != MvDbType.SqlServer && _registryStore is IMvReadOnlyMvInspector inspector
                    ? await inspector.InspectCommittedEntriesAsync(
                        serviceId, host.ViewName, host.ViewVersion, cancellationToken, MvQueryRead.ReadKind.TombstonesOnly).ConfigureAwait(false)
                    : await _registryStore.GetCommittedEntriesAsync(
                        serviceId, host.ViewName, host.ViewVersion, cancellationToken, MvQueryRead.ReadKind.TombstonesOnly).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Infrastructure may not exist yet. The check under the initialization lock is authoritative.
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (entries is not null) MvVersionRetiredException.ThrowIfRetired(entries);
        }

        var statements = await host.InitializeAsync(bindings, cancellationToken).ConfigureAwait(false);
        await AuthorizeStatementsAsync(
                serviceId,
                host,
                bindings,
                statements,
                MvSqlStatementPhase.Initialization,
                cancellationToken,
                MvSqlStatementOrigin.ProjectorInitialize)
            .ConfigureAwait(false);

        await _registryStore.EnsureInfrastructureAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenLifecycleConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(LifecycleIsolation, cancellationToken).ConfigureAwait(false);
        await using var initializationLock = await AcquireInitializationLockAsync(
            connection, transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            using var owner = SupportsVersionRetirement && initializationLock is not null
                ? MvLifecycleSql.EnterSession(DatabaseType, transaction) : null;
            if (SupportsVersionRetirement && await MvLifecycleSql.IsRetiredAsync(transaction, DatabaseType,
                    new(serviceId, host.ViewName, host.ViewVersion), cancellationToken).ConfigureAwait(false))
                throw new MvVersionRetiredException();

            foreach (var statement in statements)
            {
                RecordProjectorCommandExecutionAttempt(statement.Sql);
                await ExecuteSqlAsync(
                        connection,
                        statement.Sql,
                        statement.Parameters,
                        transaction,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var table in bindings.Tables)
            {
                await _registryStore.RegisterAsync(
                        new MvRegistryEntry
                        {
                            ServiceId = serviceId,
                            ViewName = host.ViewName,
                            ViewVersion = host.ViewVersion,
                            LogicalTable = table.LogicalName,
                            PhysicalTable = table.PhysicalName,
                            Status = MvStatus.CatchingUp,
                            CurrentCheckpointTruth = MvCheckpointTruth.Unknown(MvCheckpointUnknownReason.NotObserved),
                            TargetCheckpointTruth = MvCheckpointTruth.Unknown(MvCheckpointUnknownReason.NotObserved),
                            AppliedEventVersion = 0,
                            LastUpdated = DateTimeOffset.UtcNow
                        },
                        transaction,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Keep the MySQL session lock through rollback, even after an implicit DDL commit.
            if (initializationLock is not null && transaction.Connection is not null)
                await RollbackPreservingFailureAsync(transaction).ConfigureAwait(false);
            throw;
        }
        RecordTransactionCommitted();
    }

    private async Task<MvSchemaVerificationResult> VerifyOnlyCoreAsync(
        IMvApplyHost host,
        string serviceId,
        MvTableBindings bindings,
        CancellationToken cancellationToken)
    {
        if (_registryStore is not IMvReadOnlyMvInspector inspector)
        {
            return MvSchemaVerificationResult.Failed(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "The configured materialized-view provider does not expose a dedicated read-only inspector.");
        }

        IReadOnlyList<MvRegistryEntry>? existingEntries;
        try
        {
            existingEntries = await inspector.InspectCommittedEntriesAsync(
                serviceId, host.ViewName, host.ViewVersion, cancellationToken, MvQueryRead.ReadKind.CheckRetirementFirst).ConfigureAwait(false);
        }
        catch (MvInitializationException ex)
        {
            return MvSchemaVerificationResult.Failed(ex.Failure.Reason, ex.Failure.Message);
        }
        catch (DbException)
        {
            // Let schema verification diagnose missing infrastructure before retrying the required read.
            cancellationToken.ThrowIfCancellationRequested();
            existingEntries = null;
        }
        if (existingEntries is not null) MvVersionRetiredException.ThrowIfRetired(existingEntries);

        // The declarative schema provider is the only binding source in VerifyOnly. Calling projector initialization
        // here would execute arbitrary projector code and would reintroduce the DDL/host side-effect boundary.
        var contract = host.GetSchemaContract(bindings);
        if (contract is not null && contract.FormatVersion != MvSchemaContract.CurrentFormatVersion)
        {
            return MvSchemaVerificationResult.Failed(
                MvInitializationFailureReason.SchemaContractUnavailable,
                $"Materialized-view schema contract format version '{contract.FormatVersion}' is not supported.");
        }

        var requirements = contract?.Tables ?? host.GetSchemaRequirements(bindings);
        if (contract is null && bindings.Tables.Count > 0 && requirements.Count == 0)
        {
            return MvSchemaVerificationResult.Failed(
                MvInitializationFailureReason.SchemaContractUnavailable,
                "Verify-only initialization requires a declarative materialized-view schema contract.");
        }

        var contractResult = MvSchemaRequirements.ValidateContract(bindings.Tables, requirements);
        if (!contractResult.IsCompatible)
        {
            return contractResult;
        }

        var verificationResult = await inspector.VerifySchemaAsync(
                [.. MvSchemaRequirements.RegistryTables(), .. requirements],
                cancellationToken)
            .ConfigureAwait(false);
        if (!verificationResult.IsCompatible)
        {
            return verificationResult;
        }

        if (existingEntries is null)
        {
            existingEntries = await inspector.InspectCommittedEntriesAsync(
                serviceId, host.ViewName, host.ViewVersion, cancellationToken, MvQueryRead.ReadKind.CheckRetirementFirst).ConfigureAwait(false);
            MvVersionRetiredException.ThrowIfRetired(existingEntries);
        }

        var expectedTables = bindings.Tables.ToDictionary(table => table.LogicalName, StringComparer.Ordinal);
        var observedLogicalTables = new HashSet<string>(StringComparer.Ordinal);
        var registryMismatches = new List<MvSchemaMismatch>();
        foreach (var entry in existingEntries)
        {
            if (!expectedTables.TryGetValue(entry.LogicalTable, out var expectedTable) ||
                !string.Equals(entry.PhysicalTable, expectedTable.PhysicalName, StringComparison.Ordinal) ||
                !observedLogicalTables.Add(entry.LogicalTable))
            {
                registryMismatches.Add(
                    new MvSchemaMismatch(
                        MvSchemaMismatchCode.BindingMismatch,
                        $"The existing materialized-view registry binding for logical table '{entry.LogicalTable}' is incompatible with the projector contract.",
                        entry.LogicalTable,
                        entry.PhysicalTable));
            }
        }

        foreach (var table in bindings.Tables.Where(table => !observedLogicalTables.Contains(table.LogicalName)))
        {
            registryMismatches.Add(
                new MvSchemaMismatch(
                    MvSchemaMismatchCode.BindingMismatch,
                    $"The materialized-view registry has no binding for logical table '{table.LogicalName}'.",
                    table.LogicalName,
                    table.PhysicalName));
        }

        return registryMismatches.Count == 0
            ? MvSchemaVerificationResult.Compatible()
            : MvSchemaVerificationResult.FailedWithMismatches(
                MvInitializationFailureReason.MissingSchemaContract,
                registryMismatches);
    }

    private async Task AuthorizeStatementsAsync(
        string serviceId,
        IMvApplyHost host,
        MvTableBindings bindings,
        IReadOnlyList<MvSqlStatementDto> statements,
        MvSqlStatementPhase phase,
        CancellationToken cancellationToken,
        MvSqlStatementOrigin? origin = null)
    {
        var policy = _options.SqlStatementPolicyMode == MvSqlStatementPolicyMode.Enforced
            ? _options.SqlStatementPolicy
            : _options.SqlStatementPolicy ?? MvAllowAllSqlStatementPolicy.Instance;
        var tables = bindings.Tables.ToList();
        var batch = statements.ToList();
        for (var statementIndex = 0; statementIndex < batch.Count; statementIndex++)
        {
            var statement = batch[statementIndex];
            await MvSqlPolicyEvaluator.AuthorizeAsync(
                    policy,
                    new MvSqlStatementContext(
                        serviceId,
                        host.ViewName,
                        host.ViewVersion,
                        phase,
                        tables,
                        statement.Sql,
                        statement.Parameters.Select(parameter => parameter with { ValueJson = null }).ToList())
                    {
                        DatabaseType = DatabaseType,
                        Origin = origin ?? (phase == MvSqlStatementPhase.Initialization
                            ? MvSqlStatementOrigin.ProjectorInitialize
                            : MvSqlStatementOrigin.ProjectorApply),
                        StatementIndex = statementIndex,
                        BatchSize = batch.Count
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void ThrowIfInitializationVerificationFailed(MvSchemaVerificationResult result)
    {
        if (!result.IsCompatible)
        {
            var failure = result.Failure ?? new MvInitializationFailure(
                MvInitializationFailureReason.UnsupportedProviderCapability,
                "Materialized-view schema verification failed without a typed reason.");
            if (result.Mismatches.Count > 0)
            {
                failure = failure with { Mismatches = result.Mismatches };
            }
            throw new MvInitializationException(
                failure);
        }
    }

    private Task<IReadOnlyList<MvRegistryEntry>> ReadRegistryEntriesAsync(
        string serviceId,
        string viewName,
        int viewVersion,
        CancellationToken cancellationToken)
    {
        var capabilities = MvModeCapabilities.ResolveAndValidate(
            _options,
            MvTransition.VerifyInitialization,
            new MvTransitionIdentity(serviceId, viewName, viewVersion));
        if (capabilities.UsesReadOnlyInspection)
        {
            if (_registryStore is not IMvReadOnlyMvInspector inspector)
            {
                throw new MvInitializationException(
                    new MvInitializationFailure(
                        MvInitializationFailureReason.UnsupportedProviderCapability,
                        "The configured materialized-view provider does not expose a dedicated read-only inspector."));
            }

            return inspector.InspectCommittedEntriesAsync(serviceId, viewName, viewVersion, cancellationToken, MvQueryRead.ReadKind.CheckRetirementFirst);
        }

        return _registryStore.GetCommittedEntriesAsync(serviceId, viewName, viewVersion, cancellationToken, MvQueryRead.ReadKind.CheckRetirementFirst);
    }

    private Task<MvActiveEntry?> ReadActiveAsync(
        string serviceId,
        string viewName,
        CancellationToken cancellationToken)
    {
        var capabilities = MvModeCapabilities.ResolveAndValidate(
            _options,
            MvTransition.VerifyInitialization,
            new MvTransitionIdentity(serviceId, viewName, -1));
        if (capabilities.UsesReadOnlyInspection)
        {
            if (_registryStore is not IMvReadOnlyMvInspector inspector)
            {
                throw new MvInitializationException(
                    new MvInitializationFailure(
                        MvInitializationFailureReason.UnsupportedProviderCapability,
                        "The configured materialized-view provider does not expose a dedicated read-only active-pointer inspector."));
            }

            return inspector.ReadActiveAsync(serviceId, viewName, cancellationToken);
        }

        return _registryStore.GetActiveAsync(serviceId, viewName, cancellationToken);
    }

    /// <summary>
    ///     All operation paths that may discover an empty registry converge here. VerifyOnly runs the dedicated
    ///     read-only schema/contract gate before the first registry-row query, so a missing framework table produces a
    ///     typed failure instead of a provider write/read fallback. Legacy mode retains its lazy initialize behavior.
    /// </summary>
    private async Task<IReadOnlyList<MvRegistryEntry>> ReadRegistryEntriesAtOperationBoundaryAsync(
        IMvApplyHost host,
        string serviceId,
        CancellationToken cancellationToken,
        bool initializeWhenEmpty = true)
    {
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.Initialize);
        if (capabilities.RequiresVerification)
        {
            await InitializeCoreAsync(host, serviceId, cancellationToken).ConfigureAwait(false);
        }

        var entries = await ReadRegistryEntriesAsync(
                serviceId,
                host.ViewName,
                host.ViewVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (entries.Count == 0 && initializeWhenEmpty && capabilities.AllowsInfrastructureEnsure)
        {
            await InitializeCoreAsync(host, serviceId, cancellationToken).ConfigureAwait(false);
            entries = await ReadRegistryEntriesAsync(
                    serviceId,
                    host.ViewName,
                    host.ViewVersion,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        MvVersionRetiredException.ThrowIfRetired(entries);
        return entries;
    }

    protected async Task<MvProjectionStatusSnapshot> GetCurrentStatusAsync(
        IMvApplyHost host,
        string serviceId,
        CancellationToken cancellationToken)
    {
        var entries = await ReadRegistryEntriesAtOperationBoundaryAsync(
                host,
                serviceId,
                cancellationToken)
            .ConfigureAwait(false);

        return MvProjectionStatusSnapshot.FromEntries(entries);
    }

    // Keep the original protected signature for derived executors and binary consumers. The typed outcome path is an
    // additive overload because protected members are part of the published executor surface.
    protected Task<MvCatchUpResult> CatchUpFromStoreAsync(
        IMvApplyHost host,
        string serviceId,
        IEventStore? eventStore,
        bool selectedFromFactory,
        CancellationToken cancellationToken) =>
        CatchUpFromStoreAsync(
            host,
            serviceId,
            eventStore,
            selectedFromFactory,
            cancellationToken,
            classifyFailures: false,
            applyLifecycleOverlay: true);

    protected async Task<MvCatchUpResult> CatchUpFromStoreAsync(
        IMvApplyHost host,
        string serviceId,
        IEventStore? eventStore,
        bool selectedFromFactory,
        CancellationToken cancellationToken,
        bool classifyFailures,
        bool applyLifecycleOverlay)
    {
        var completed = false;
        try
        {
            var selectedEventStore = RequireSelectedEventStore(eventStore, serviceId, selectedFromFactory);
            await EnsureTargetCheckpointCapturedAsync(
                    host,
                    serviceId,
                    selectedEventStore,
                    cancellationToken)
                .ConfigureAwait(false);
            var originalEntries = await ReadRegistryEntriesAtOperationBoundaryAsync(host, serviceId, cancellationToken).ConfigureAwait(false);
            var currentStatus = MvProjectionStatusSnapshot.FromEntries(originalEntries);
            // Never use the nullable legacy position for a decisive read boundary. Old rows may contain a position but
            // have no provenance, so they remain Unknown and are replayed fail-closed from the beginning.
            var currentPosition = currentStatus.CurrentCheckpointTruth.IsKnown
                ? currentStatus.CurrentCheckpointTruth.PositionValue
                : null;
            // A failed read is classified by the catch-up below, after the lifecycle checks, as it always was.
            IEnumerable<SerializableEvent>? readEvents = null;
            Exception? readFailure = null;
            try
            {
                readEvents = await selectedEventStore.ReadAllSerializableEventsAsync(
                        SortableUniqueId.NullableValue(currentPosition),
                        _options.BatchSize)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                readFailure = ex;
            }

            var result = await CompleteCatchUpInternalAsync(
                    host,
                    serviceId,
                    readEvents,
                    readFailure,
                    currentStatus,
                    cancellationToken,
                    classifyFailures,
                    originalEntries)
                .ConfigureAwait(false);
            if (applyLifecycleOverlay &&
                result.Outcome is MvCatchUpOutcome.Empty or MvCatchUpOutcome.UnsafeWindow)
            {
                var status = await TryActivateIfEligibleAsync(host, serviceId, cancellationToken).ConfigureAwait(false);
                result = result with
                {
                    ProjectionStatus = result.ProjectionStatus is { } snapshot
                        ? snapshot with { Status = status }
                        : currentStatus with { Status = status }
                };
            }

            completed = true;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (MvVersionRetiredException) when (classifyFailures)
        {
            return new MvCatchUpResult(0, false)
            {
                Outcome = MvCatchUpOutcome.Retired,
                ProjectionStatus = MvProjectionStatusSnapshot.Unknown(MvStatus.Retired)
            };
        }
        catch (MvProviderNotRegisteredException) when (classifyFailures)
        {
            return CatchUpFailure(MvCatchUpOutcome.PermanentUnsupported, "external-value-provider-not-registered",
                "An external value provider is not registered.", isRetryable: false);
        }
        catch (Exception ex) when (classifyFailures && MvExternalRetry.UnavailableMessage(ex) is { } message)
        {
            return ExternalValueUnavailable(message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MvStateReadingBatchNotSupportedException ex)
        {
            if (!classifyFailures)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Materialized-view catch-up state-reading projector is unsupported for a batch of {EventCount} events; the operation will halt.",
                ex.EventCount);
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                MvStateReadingBatchNotSupportedException.CatchUpErrorCode,
                MvStateReadingBatchNotSupportedException.CatchUpErrorMessage,
                isRetryable: false,
                eventCount: ex.EventCount);
        }
        catch (NotSupportedException ex)
        {
            if (!classifyFailures)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Materialized-view catch-up is unsupported for {ViewName}/{ViewVersion}; the operation will halt.",
                host.ViewName,
                host.ViewVersion);
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                "unsupported",
                "Catch-up is unsupported by the configured provider or policy.",
                isRetryable: false);
        }
        catch (MvTransitionNotAllowedException ex)
        {
            if (!classifyFailures)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Materialized-view catch-up policy rejected {ViewName}/{ViewVersion}; the operation will halt.",
                host.ViewName,
                host.ViewVersion);
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                "transition-not-allowed",
                "Catch-up is not allowed by the configured lifecycle transition.",
                isRetryable: false);
        }
        catch (MvSqlPolicyRejectedException ex)
        {
            if (!classifyFailures)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Materialized-view catch-up SQL policy rejected {ViewName}/{ViewVersion}; the operation will halt.",
                host.ViewName,
                host.ViewVersion);
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                "sql-policy-rejected",
                "Catch-up SQL was rejected by the configured policy.",
                isRetryable: false);
        }
        catch (Exception ex)
        {
            if (!classifyFailures)
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Materialized-view catch-up failed for {ViewName}/{ViewVersion}; the bounded retry policy will decide whether to continue.",
                host.ViewName,
                host.ViewVersion);
            return CatchUpFailure(
                MvCatchUpOutcome.RetryableFailure,
                "catch-up-failed",
                "Catch-up failed and is eligible for bounded retry.",
                isRetryable: true);
        }
        finally
        {
            if (!completed) ResetSuperseded(host, serviceId);
        }
    }

    private static MvCatchUpResult CatchUpFailure(
        MvCatchUpOutcome outcome,
        string errorCode,
        string errorMessage,
        bool isRetryable,
        int? eventCount = null) =>
        new(0, false)
        {
            Outcome = outcome,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            IsRetryable = isRetryable,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            EventCount = eventCount
        };

    /// <summary>
    ///     Captures the source head once for a candidate until it has authoritative target provenance. A failed
    ///     capture is persisted as Unknown and retried on the next catch-up turn; it never authorizes activation.
    /// </summary>
    private async Task EnsureTargetCheckpointCapturedAsync(
        IMvApplyHost host,
        string serviceId,
        IEventStore eventStore,
        CancellationToken cancellationToken)
    {
        var entries = await ReadRegistryEntriesAtOperationBoundaryAsync(
                host,
                serviceId,
                cancellationToken)
            .ConfigureAwait(false);

        if (entries.Count == 0 || entries.All(entry =>
                entry.TargetCheckpointTruth.IsKnown &&
                entry.TargetCheckpointTruth.Provenance?.Kind == MvCheckpointProvenanceKind.AuthoritativeTargetCapture))
        {
            return;
        }

        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.CatchUp);
        ThrowIfLifecycleDmlIsNotAllowed(
            capabilities,
            _options.InitializationMode,
            MvTransition.CatchUp,
            new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));

        var target = await CaptureTargetCheckpointFromStoreAsync(eventStore).ConfigureAwait(false);
        await _registryStore.SetTargetCheckpointAsync(
                serviceId,
                host.ViewName,
                host.ViewVersion,
                target,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     The direct executor/worker path and the Orleans path share this promotion boundary. A candidate may move
    ///     from CatchingUp to Ready only after all non-lifecycle eligibility predicates pass. The final pointer write
    ///     is always the provider transaction's expected-active/generation CAS.
    /// </summary>
    private async Task<MvStatus> TryActivateIfEligibleAsync(
        IMvApplyHost host,
        string serviceId,
        CancellationToken cancellationToken)
    {
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.Activate);
        if (!capabilities.AllowsLifecycleDml)
        {
            return MvStatus.CatchingUp;
        }
        var entries = await ReadRegistryEntriesAsync(
                serviceId,
                host.ViewName,
                host.ViewVersion,
                cancellationToken)
            .ConfigureAwait(false);
        MvVersionRetiredException.ThrowIfRetired(entries);
        var active = await ReadActiveAsync(serviceId, host.ViewName, cancellationToken).ConfigureAwait(false);

        if (active?.ActiveVersion == host.ViewVersion)
        {
            if (entries.Count == 0)
            {
                return MvStatus.Initializing;
            }

            var restoreRequest = MvActiveStatusRestoreRequest.FromEntries(
                serviceId,
                host.ViewName,
                host.ViewVersion,
                active.Generation,
                entries);
            try
            {
                var restoration = await _registryStore.TryRestoreActiveStatusAsync(
                        restoreRequest,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (restoration.Succeeded)
                {
                    return MvStatus.Active;
                }

                _logger.LogWarning(
                    "Serving materialized-view status restoration was rejected for {ViewName}/{ViewVersion}: {Reason} ({Message})",
                    host.ViewName,
                    host.ViewVersion,
                    restoration.FailureReason,
                    restoration.Message);
                return StatusAfterUnsuccessfulActiveRestore(entries);
            }
            catch (NotSupportedException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Serving materialized-view status restoration is unavailable for {ViewName}/{ViewVersion}; no lifecycle fallback will be attempted.",
                    host.ViewName,
                    host.ViewVersion);
                return StatusAfterUnsuccessfulActiveRestore(entries);
            }
        }

        // Retired and faulted rows are terminal lifecycle states. Only the normal catch-up/ready transition may be
        // promoted by this automatic initial-activation path.
        if (entries.Count == 0 || entries.Any(entry =>
                entry.Status is not (MvStatus.CatchingUp or MvStatus.Ready)))
        {
            return entries.FirstOrDefault()?.Status ?? MvStatus.Initializing;
        }

        // Evaluate the full contract before changing lifecycle state. The evaluator itself intentionally accepts
        // only Ready, so use an immutable Ready projection only for this preflight; the real request is re-read after
        // the status mutation and is checked again by the provider transaction.
        var readyEntries = entries
            .Select(entry => entry with { Status = MvStatus.Ready })
            .ToList();
        var (preflight, _) = MvActivationEligibility.Evaluate(
            serviceId,
            host.ViewName,
            host.ViewVersion,
            readyEntries,
            active);
        if (!preflight.IsEligible)
        {
            return entries[0].Status;
        }

        if (entries.Any(entry => entry.Status != MvStatus.Ready))
        {
            await _registryStore.UpdateStatusAsync(
                    serviceId,
                    host.ViewName,
                    host.ViewVersion,
                    MvStatus.Ready,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        // Catch-up may authorize the first generation, but a prepared parallel generation never moves the serving
        // pointer implicitly. Forward and reverse transitions are explicit coordinator operations.
        if (active is not null)
        {
            return MvStatus.Ready;
        }

        var result = await TryActivateAsync(host, serviceId, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded && !result.IsConflict && result.FailureReason != MvActivationFailureReason.AlreadyActive)
        {
            _logger.LogWarning(
                "Materialized-view candidate was not activated for {ViewName}/{ViewVersion}: {Reason} ({Message})",
                host.ViewName,
                host.ViewVersion,
                result.FailureReason,
                result.Message);
        }

        return result.Succeeded || result.FailureReason == MvActivationFailureReason.AlreadyActive
            ? MvStatus.Active
            : MvStatus.Ready;
    }

    private static MvStatus StatusAfterUnsuccessfulActiveRestore(IReadOnlyList<MvRegistryEntry> entries)
    {
        return MvProjectionStatusSnapshot.FromEntries(entries).Status;
    }

    protected Task<int> ApplyStreamEventsAtBoundaryAsync(
        IMvApplyHost host,
        IReadOnlyList<SerializableEvent> events,
        string exactServiceId,
        CancellationToken cancellationToken)
    {
        return ApplySerializableEventsCoreAsync(
            host,
            events,
            exactServiceId,
            MvApplySource.Stream,
            cancellationToken);
    }

    // Preserve the pre-prerequisite protected helper shape. New callers that need typed failure classification select
    // the additive overload below explicitly.
    protected Task<MvCatchUpResult> CompleteCatchUpAsync(
        IMvApplyHost host,
        string serviceId,
        IEnumerable<SerializableEvent> readResult,
        MvProjectionStatusSnapshot currentStatus,
        CancellationToken cancellationToken) =>
        CompleteCatchUpAsync(
            host,
            serviceId,
            readResult,
            currentStatus,
            cancellationToken,
            classifyFailures: true);

    // FromEntries retains the observed registry rows. A manually constructed legacy status still supplies
    // its observed checkpoint as the expectation; never replace it with a fresh read after the empty decision.
    protected async Task<MvCatchUpResult> CompleteCatchUpAsync(
        IMvApplyHost host,
        string serviceId,
        IEnumerable<SerializableEvent> readResult,
        MvProjectionStatusSnapshot currentStatus,
        CancellationToken cancellationToken,
        bool classifyFailures) => await CompleteCatchUpInternalAsync(
            host, serviceId, readResult, null, currentStatus, cancellationToken, classifyFailures,
            LegacyOriginalEntries(host, serviceId, currentStatus)).ConfigureAwait(false);

    private static IReadOnlyList<MvRegistryEntry> LegacyOriginalEntries(
        IMvApplyHost host,
        string serviceId,
        MvProjectionStatusSnapshot currentStatus) =>
        currentStatus.OriginalEntries ?? [new MvRegistryEntry
        {
            ServiceId = serviceId, ViewName = host.ViewName, ViewVersion = host.ViewVersion,
            LogicalTable = string.Empty, PhysicalTable = string.Empty, Status = currentStatus.Status,
            CurrentCheckpointTruth = currentStatus.CurrentCheckpointTruth
        }];

    // Exactly one of readEvents and readFailure is set: the events read for this catch-up, or why the read failed.
    /// <summary>
    ///     Completes a catch-up whose event read failed. The failure is classified exactly as a failed read inside
    ///     <see cref="CatchUpOnceAsync" /> is (after the same lifecycle checks), so a derived executor that performs its
    ///     own read reports it the same way.
    /// </summary>
    protected async Task<MvCatchUpResult> CompleteCatchUpAsync(
        IMvApplyHost host,
        string serviceId,
        Exception readFailure,
        MvProjectionStatusSnapshot currentStatus,
        CancellationToken cancellationToken,
        bool classifyFailures = true)
    {
        ArgumentNullException.ThrowIfNull(readFailure);
        return await CompleteCatchUpInternalAsync(
            host, serviceId, null, readFailure, currentStatus, cancellationToken, classifyFailures,
            LegacyOriginalEntries(host, serviceId, currentStatus)).ConfigureAwait(false);
    }

    internal async Task<MvCatchUpResult> CompleteCatchUpInternalAsync(
        IMvApplyHost host, string serviceId, IEnumerable<SerializableEvent>? readEvents, Exception? readFailure,
        MvProjectionStatusSnapshot currentStatus, CancellationToken cancellationToken,
        bool classifyFailures, IReadOnlyList<MvRegistryEntry>? originalEntries)
    {
        var result = await CompleteCatchUpCoreAsync(host, serviceId, readEvents, readFailure, currentStatus,
            cancellationToken, classifyFailures, originalEntries).ConfigureAwait(false);
        if (result.Outcome != MvCatchUpOutcome.Superseded && result.ErrorCode != "apply-superseded-without-progress")
        {
            ResetSuperseded(host, serviceId);
        }
        return result;
    }

    private async Task<MvCatchUpResult> CompleteCatchUpCoreAsync(
        IMvApplyHost host, string serviceId, IEnumerable<SerializableEvent>? readEvents, Exception? readFailure,
        MvProjectionStatusSnapshot currentStatus, CancellationToken cancellationToken,
        bool classifyFailures, IReadOnlyList<MvRegistryEntry>? originalEntries)
    {
        var capabilities = ResolveCapabilities(host, serviceId, MvTransition.CatchUp);
        ThrowIfLifecycleDmlIsNotAllowed(
            capabilities,
            _options.InitializationMode,
            MvTransition.CatchUp,
            new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));
        if (readFailure is not null)
        {
            if (readFailure is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw readFailure;
            if (classifyFailures && MvExternalRetry.UnavailableMessage(readFailure) is { } message)
                return ExternalValueUnavailable(message);

            return HandleCatchUpReadFailure(host, readFailure, currentStatus, classifyFailures);
        }

        var safeThreshold = CreateSafeThreshold(_options.SafeWindowMs);
        var currentPosition = currentStatus.CurrentCheckpointTruth.IsKnown
            ? currentStatus.CurrentCheckpointTruth.PositionValue
            : null;
        var batch = readEvents!
            .Where(serializable =>
                string.IsNullOrWhiteSpace(currentPosition) ||
                string.Compare(serializable.SortableUniqueIdValue, currentPosition, StringComparison.Ordinal) > 0)
            .OrderBy(serializable => serializable.SortableUniqueIdValue, StringComparer.Ordinal)
            .Take(_options.BatchSize)
            .ToList();
        var catchUpStatus = currentStatus.Status is MvStatus.Active or MvStatus.Faulted
            ? currentStatus.Status
            : MvStatus.CatchingUp;

        if (batch.Count == 0)
        {
            return await CompleteEmptyCatchUpAsync(host, serviceId, currentStatus, catchUpStatus,
                originalEntries, cancellationToken).ConfigureAwait(false);
        }

        var (safeBatch, reachedUnsafeWindow) = GetSafeCatchUpBatch(batch, safeThreshold);

        if (safeBatch.Count == 0)
        {
            return new MvCatchUpResult(0, reachedUnsafeWindow)
            {
                Outcome = MvCatchUpOutcome.UnsafeWindow,
                ProjectionStatus = currentStatus with { Status = catchUpStatus }
            };
        }

        var applyResult = await ApplySerializableEventsInternalAsync(
                host,
                safeBatch,
                serviceId,
                MvApplySource.CatchUp,
                cancellationToken, originalEntries)
            .ConfigureAwait(false);
        var appliedEvents = applyResult.Applied;
        var lastAppliedSortableUniqueId = applyResult.LastApplied;
        if (applyResult.StoppedByConflict && appliedEvents == 0)
        {
            return Superseded(host, serviceId, NormalizeRegistryPosition(originalEntries ?? []), currentStatus);
        }

        var stoppedBeforeBatchEnd = appliedEvents < safeBatch.Count;
        var truth = !string.IsNullOrWhiteSpace(lastAppliedSortableUniqueId)
            ? MvCheckpointTruth.Known(
                new SortableUniqueId(lastAppliedSortableUniqueId),
                MvCheckpointProvenance.AppliedEvent(MvApplySource.CatchUp))
            : currentStatus.CurrentCheckpointTruth;
        return new MvCatchUpResult(appliedEvents, reachedUnsafeWindow, lastAppliedSortableUniqueId)
        {
            Outcome = stoppedBeforeBatchEnd && appliedEvents == 0
                ? MvCatchUpOutcome.NoProgress
                : appliedEvents > 0
                    ? MvCatchUpOutcome.Progressed
                    : MvCatchUpOutcome.Empty,
            ProjectionStatus = currentStatus with
            {
                CurrentCheckpointTruth = truth,
                Status = catchUpStatus,
                AppliedEventCount = currentStatus.AppliedEventCount + appliedEvents
            }
        };
    }

    private static (List<SerializableEvent> SafeBatch, bool ReachedUnsafeWindow) GetSafeCatchUpBatch(
        IReadOnlyList<SerializableEvent> batch, SortableUniqueId safeThreshold)
    {
        var reachedUnsafeWindow = false;
        var safeBatch = new List<SerializableEvent>(batch.Count);
        foreach (var serializableEvent in batch)
        {
            if (!new SortableUniqueId(serializableEvent.SortableUniqueIdValue).IsEarlierThanOrEqual(safeThreshold))
            {
                reachedUnsafeWindow = true;
                break;
            }

            safeBatch.Add(serializableEvent);
        }

        return (safeBatch, reachedUnsafeWindow);
    }

    private async Task<MvCatchUpResult> CompleteEmptyCatchUpAsync(
        IMvApplyHost host, string serviceId, MvProjectionStatusSnapshot currentStatus, MvStatus catchUpStatus,
        IReadOnlyList<MvRegistryEntry>? originalEntries, CancellationToken cancellationToken)
    {
        var emptyTruth = currentStatus.CurrentCheckpointTruth.IsKnown &&
            !currentStatus.CurrentCheckpointTruth.IsKnownZero
                ? currentStatus.CurrentCheckpointTruth
                : MvCheckpointTruth.KnownZero();
        // An empty read only establishes known-zero when no authoritative current checkpoint exists. Replaying
        // an already caught-up projection must be a pure observation: writing MinValue here would update the
        // registry timestamp and can make a valid non-zero checkpoint look like a silent-zero transition.
        if (!currentStatus.CurrentCheckpointTruth.IsKnown)
        {
            await using var connection = await OpenLifecycleConnectionAsync(cancellationToken).ConfigureAwait(false);
            await MvLifecycleTestHooks.InvokeBeforeApplyTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(LifecycleIsolation, cancellationToken).ConfigureAwait(false);
            if (!await LockAndCheckApplyAsync(host, serviceId, transaction,
                    NormalizeRegistryPosition(originalEntries ?? []), originalEntries is not null, cancellationToken).ConfigureAwait(false))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return Superseded(host, serviceId, NormalizeRegistryPosition(originalEntries ?? []), currentStatus);
            }
            await _registryStore.UpdatePositionAsync(
                    new MvPositionUpdate(
                        serviceId,
                        host.ViewName,
                        host.ViewVersion,
                        SortableUniqueId.MinValue.Value,
                        MvApplySource.CatchUp,
                        AppliedEventVersionDelta: 0)
                    {
                        CheckpointTruth = emptyTruth
                    },
                    transaction, cancellationToken)
                .ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        return new MvCatchUpResult(0, false)
        {
            Outcome = MvCatchUpOutcome.Empty,
            ProjectionStatus = currentStatus with
            {
                CurrentCheckpointTruth = emptyTruth,
                Status = catchUpStatus
            }
        };
    }

    private MvCatchUpResult ExternalValueUnavailable(string message)
    {
        _logger.LogWarning("{Unavailable}", message);
        return CatchUpFailure(MvCatchUpOutcome.ExternalValueUnavailable, "external-value-unavailable",
            message, isRetryable: true);
    }

    private MvCatchUpResult HandleCatchUpReadFailure(
        IMvApplyHost host, Exception exception, MvProjectionStatusSnapshot currentStatus, bool classifyFailures)
    {
        if (!classifyFailures)
        {
            throw exception;
        }

        if (exception is MvStateReadingBatchNotSupportedException batchException)
        {
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                MvStateReadingBatchNotSupportedException.CatchUpErrorCode,
                MvStateReadingBatchNotSupportedException.CatchUpErrorMessage,
                isRetryable: false,
                eventCount: batchException.EventCount);
        }

        if (exception is NotSupportedException)
        {
            return CatchUpFailure(
                MvCatchUpOutcome.PermanentUnsupported,
                "unsupported-read",
                "The event store does not support the required catch-up read.",
                isRetryable: false);
        }

        _logger.LogWarning(
            exception,
            "Failed to read events for materialized view {ViewName}/{ViewVersion}.",
            host.ViewName,
            host.ViewVersion);
        return new MvCatchUpResult(0, false)
        {
            Outcome = MvCatchUpOutcome.FailedRead,
            ErrorCode = "event-read-failed",
            ErrorMessage = "The event store read failed; the catch-up cycle remains incomplete.",
            IsRetryable = true,
            ObservedAtUtc = DateTimeOffset.UtcNow,
            ProjectionStatus = currentStatus with { Status = MvStatus.Faulted }
        };
    }

    protected async Task<int> ApplySerializableEventsCoreAsync(
        IMvApplyHost host,
        IReadOnlyList<SerializableEvent> events,
        string serviceId,
        MvApplySource source,
        CancellationToken cancellationToken)
        => (await ApplySerializableEventsInternalAsync(host, events, serviceId, source, cancellationToken).ConfigureAwait(false)).Applied;

    internal readonly record struct ApplyResult(int Applied, string? LastApplied, bool StoppedByConflict = false);

    internal async Task<ApplyResult> ApplySerializableEventsInternalAsync(
        IMvApplyHost host, IReadOnlyList<SerializableEvent> events, string serviceId, MvApplySource source,
        CancellationToken cancellationToken, IReadOnlyList<MvRegistryEntry>? originalEntries = null)
    {
        var transition = source == MvApplySource.CatchUp ? MvTransition.CatchUp : MvTransition.Apply;
        var identity = new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion);
        var capabilities = ResolveCapabilities(host, serviceId, transition);
        ThrowIfProjectorApplyIsNotAllowed(capabilities, _options.InitializationMode, transition, identity);
        if (source == MvApplySource.CatchUp)
        {
            ThrowIfLifecycleDmlIsNotAllowed(capabilities, _options.InitializationMode, transition, identity);
        }
        // Binding rows must come from the registry, independently of the observed checkpoint expectation.
        var entries = originalEntries is null
            ? await ReadRegistryEntriesAtOperationBoundaryAsync(host, serviceId, cancellationToken).ConfigureAwait(false)
            : await ReadRegistryEntriesAsync(serviceId, host.ViewName, host.ViewVersion, cancellationToken).ConfigureAwait(false);
        MvVersionRetiredException.ThrowIfRetired(entries);
        var currentPosition = NormalizeRegistryPosition(originalEntries ?? entries);
        var orderedEvents = events
            .GroupBy(serializableEvent => serializableEvent.SortableUniqueIdValue)
            .Select(group => group.First())
            .Where(serializableEvent =>
                source == MvApplySource.Stream ||
                string.IsNullOrWhiteSpace(currentPosition) ||
                string.Compare(serializableEvent.SortableUniqueIdValue, currentPosition, StringComparison.Ordinal) > 0)
            .OrderBy(serializableEvent => serializableEvent.SortableUniqueIdValue, StringComparer.Ordinal)
            .ToList();

        if (orderedEvents.Count == 0)
        {
            return new ApplyResult(0, null);
        }

        MvApplyEvent apply = host is NativeMvApplyHost { RequiresPrefetch: true } native
            ? await native.PrepareAsync(orderedEvents, cancellationToken).ConfigureAwait(false)
            : host.ApplyEventAsync;

        if (capabilities.RequiresWholeBatchPolicyAuthorization)
        {
            return await ApplyVerifiedExecutionBatchAsync(
                    new ApplyContext(host, serviceId, CreateBindings(host, entries), source, capabilities, currentPosition, apply),
                    orderedEvents,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        MvLifecycleTestHooks.InvokeBeforeApplyOpen();
        await using var connection = await OpenLifecycleConnectionAsync(cancellationToken).ConfigureAwait(false);
        var appliedEvents = 0;
        string? lastApplied = null;
        var bindings = CreateBindings(host, entries);
        foreach (var serializableEvent in orderedEvents)
        {
            var applied = await ApplySerializableEventAsync(
                    connection,
                    new ApplyContext(host, serviceId, bindings, source, capabilities, currentPosition, apply),
                    serializableEvent,
                    cancellationToken)
                .ConfigureAwait(false);
            if (applied is null)
            {
                return new ApplyResult(appliedEvents, lastApplied, true);
            }
            if (!applied.Value)
            {
                break;
            }

            appliedEvents += 1;
            lastApplied = serializableEvent.SortableUniqueIdValue;
            // Stream replay keeps the original durable checkpoint for the entire batch, including
            // zero-row idempotent events. Only catch-up commits advance the next guard expectation.
            if (source == MvApplySource.CatchUp)
            {
                currentPosition = lastApplied;
            }
        }

        return new ApplyResult(appliedEvents, lastApplied);
    }

    private sealed record ApplyContext(
        IMvApplyHost Host, string ServiceId, MvTableBindings Bindings,
        MvApplySource Source, MvModeCapabilities Capabilities, string? ExpectedPosition, MvApplyEvent Apply);

    /// <summary>
    ///     Mode 2 is the execution path for a pre-provisioned database. Every projector statement in the requested
    ///     event batch is produced and authorized before the first DML or registry update is executed. This makes a
    ///     later policy denial atomic: no earlier event in the batch can have committed a row or checkpoint.
    /// </summary>
    private async Task<ApplyResult> ApplyVerifiedExecutionBatchAsync(
        ApplyContext context,
        IReadOnlyList<SerializableEvent> events,
        CancellationToken cancellationToken)
    {
        var (host, serviceId, bindings, source, capabilities, expectedPosition, apply) = context;
        MvLifecycleTestHooks.InvokeBeforeApplyOpen();
        await using var connection = await OpenLifecycleConnectionAsync(cancellationToken).ConfigureAwait(false);
        await MvLifecycleTestHooks.InvokeBeforeApplyTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(LifecycleIsolation, cancellationToken).ConfigureAwait(false);
        if (!await LockAndCheckApplyAsync(host, serviceId, transaction, expectedPosition,
                source != MvApplySource.Stream, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new ApplyResult(0, null, true);
        }

        var policyQueryPort = new MvPolicyEnforcingQueryPort(
            CreateQueryPort(connection, transaction),
            _options.SqlStatementPolicy,
            serviceId,
            host.ViewName,
            host.ViewVersion,
            bindings.Tables,
            DatabaseType);
        var batchQueryGuard = events.Count > 1
            ? new MvBatchQueryPortGuard(policyQueryPort, events.Count)
            : null;
        IMvApplyQueryPort queryPort = batchQueryGuard is null ? policyQueryPort : batchQueryGuard;
        var prepared = new List<(SerializableEvent Event, IReadOnlyList<MvSqlStatementDto> Statements)>();

        try
        {
            foreach (var serializableEvent in events)
            {
                var statements = await apply(
                        serializableEvent,
                        bindings,
                        queryPort,
                        serializableEvent.SortableUniqueIdValue,
                        cancellationToken)
                    .ConfigureAwait(false);
                prepared.Add((serializableEvent, statements));
            }

            if (batchQueryGuard?.QueryAttempted == true)
            {
                throw batchQueryGuard.CreateException();
            }

            await AuthorizeStatementsAsync(
                    serviceId,
                    host,
                    bindings,
                    prepared.SelectMany(item => item.Statements).ToList(),
                    MvSqlStatementPhase.Apply,
                    cancellationToken,
                    MvSqlStatementOrigin.ProjectorApply)
                .ConfigureAwait(false);
        }
        catch
        {
            await RollbackPreservingFailureAsync(transaction).ConfigureAwait(false);
            throw;
        }

        var appliedEvents = 0;
        foreach (var item in prepared)
        {
            var affectedRows = 0;
            foreach (var statement in item.Statements)
            {
                RecordProjectorCommandExecutionAttempt(statement.Sql);
                affectedRows += await ExecuteSqlAsync(
                        connection,
                        statement.Sql,
                        statement.Parameters,
                        transaction,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (source == MvApplySource.Stream && item.Statements.Count > 0 && affectedRows == 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new ApplyResult(0, null);
            }

            ThrowIfLifecycleDmlIsNotAllowed(
                capabilities,
                _options.InitializationMode,
                source == MvApplySource.CatchUp ? MvTransition.CatchUp : MvTransition.Apply,
                new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));
            await _registryStore.UpdatePositionAsync(
                    new MvPositionUpdate(
                        serviceId,
                        host.ViewName,
                        host.ViewVersion,
                        item.Event.SortableUniqueIdValue,
                        source),
                    transaction,
                    cancellationToken)
                .ConfigureAwait(false);
            appliedEvents++;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordTransactionCommitted();
        return new ApplyResult(appliedEvents, events[^1].SortableUniqueIdValue);
    }

    private async Task<bool?> ApplySerializableEventAsync(
        TConnection connection,
        ApplyContext context,
        SerializableEvent serializableEvent,
        CancellationToken cancellationToken)
    {
        var (host, serviceId, bindings, source, capabilities, currentPosition, apply) = context;
        await MvLifecycleTestHooks.InvokeBeforeApplyTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(LifecycleIsolation, cancellationToken).ConfigureAwait(false);
        if (!await LockAndCheckApplyAsync(host, serviceId, transaction, currentPosition,
                source != MvApplySource.Stream, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var queryPort = CreateQueryPort(connection, transaction);
        if (_options.SqlStatementPolicyMode == MvSqlStatementPolicyMode.Enforced)
        {
            queryPort = new MvPolicyEnforcingQueryPort(
                queryPort,
                _options.SqlStatementPolicy,
                serviceId,
                host.ViewName,
                host.ViewVersion,
                bindings.Tables,
                DatabaseType);
        }
        IReadOnlyList<MvSqlStatementDto> statements;
        try
        {
            statements = await apply(
                    serializableEvent,
                    bindings,
                    queryPort,
                    serializableEvent.SortableUniqueIdValue,
                    cancellationToken)
                .ConfigureAwait(false);
            await AuthorizeStatementsAsync(
                    serviceId,
                    host,
                    bindings,
                    statements,
                    MvSqlStatementPhase.Apply,
                    cancellationToken,
                    MvSqlStatementOrigin.ProjectorApply)
                .ConfigureAwait(false);
        }
        catch
        {
            await RollbackPreservingFailureAsync(transaction).ConfigureAwait(false);
            throw;
        }

        var affectedRows = 0;
        foreach (var statement in statements)
        {
            RecordProjectorCommandExecutionAttempt(statement.Sql);
            affectedRows += await ExecuteSqlAsync(
                    connection,
                    statement.Sql,
                    statement.Parameters,
                    transaction,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (source == MvApplySource.Stream && statements.Count > 0 && affectedRows == 0)
        {
            if (!string.IsNullOrWhiteSpace(currentPosition) &&
                string.Compare(serializableEvent.SortableUniqueIdValue, currentPosition, StringComparison.Ordinal) <= 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        ThrowIfLifecycleDmlIsNotAllowed(
            capabilities,
            _options.InitializationMode,
            source == MvApplySource.CatchUp ? MvTransition.CatchUp : MvTransition.Apply,
            new MvTransitionIdentity(serviceId, host.ViewName, host.ViewVersion));
        await _registryStore.UpdatePositionAsync(
                new MvPositionUpdate(
                    serviceId,
                    host.ViewName,
                    host.ViewVersion,
                    serializableEvent.SortableUniqueIdValue,
                    source),
                transaction,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        RecordTransactionCommitted();
        return true;
    }

    internal static string? NormalizeRegistryPosition(IReadOnlyList<MvRegistryEntry> entries) =>
        entries.Select(entry => entry.CurrentCheckpointTruth.IsKnown ? entry.CurrentCheckpointTruth.PositionValue : null)
            .FirstOrDefault(position => !string.IsNullOrWhiteSpace(position));

    private async Task<bool> LockAndCheckApplyAsync(IMvApplyHost host, string serviceId, DbTransaction transaction,
        string? expected, bool guardEnabled, CancellationToken cancellationToken)
    {
        if (!_registryStore.SupportsApplyLocking)
        {
            if (Interlocked.Exchange(ref _unsupportedApplyLockWarning, 1) == 0)
                _logger.LogWarning("Registry store {RegistryStore} does not support apply locking; view {ViewName} uses unguarded compatibility apply.",
                    _registryStore.GetType().FullName, host.ViewName);
            return true;
        }
        var locked = await _registryStore.LockEntriesForApplyAsync(
            serviceId, host.ViewName, host.ViewVersion, transaction, cancellationToken).ConfigureAwait(false);
        await MvLifecycleTestHooks.InvokeAfterRegistryLockAsync(MvLifecycleLockPoint.ApplyRegistry, cancellationToken).ConfigureAwait(false);
        MvVersionRetiredException.ThrowIfRetired(locked);
        return !guardEnabled || string.Equals(NormalizeRegistryPosition(locked), expected, StringComparison.Ordinal);
    }

    private int _unsupportedApplyLockWarning;

    private readonly Dictionary<(string Service, string View, int Version), (string? Position, int Count)> _superseded = new();

    private void ResetSuperseded(IMvApplyHost host, string serviceId)
    {
        lock (_superseded) _superseded.Remove((serviceId, host.ViewName, host.ViewVersion));
    }

    private MvCatchUpResult Superseded(IMvApplyHost host, string serviceId, string? position, MvProjectionStatusSnapshot status)
    {
        int count;
        lock (_superseded)
        {
            var key = (serviceId, host.ViewName, host.ViewVersion);
            count = _superseded.TryGetValue(key, out var previous) && previous.Position == position ? previous.Count + 1 : 1;
            _superseded[key] = (position, count);
        }
        return new MvCatchUpResult(0, false)
        {
            Outcome = count >= 3 ? MvCatchUpOutcome.RetryableFailure : MvCatchUpOutcome.Superseded,
            ErrorCode = count >= 3 ? "apply-superseded-without-progress" : null,
            ErrorMessage = count >= 3 ? "Three consecutive apply conflicts occurred without a change in the normalized registry position." : null,
            IsRetryable = true,
            ProjectionStatus = status
        };
    }

    protected MvTableBindings CreateBindings(IMvApplyHost host, IReadOnlyList<MvRegistryEntry> entries)
    {
        var bindings = new MvTableBindings(host.ViewName, host.ViewVersion, _options);
        foreach (var entry in entries)
        {
            bindings.RegisterTable(entry.LogicalTable, entry.PhysicalTable);
        }

        return bindings;
    }

    private static async Task RollbackPreservingFailureAsync(DbTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the policy/fault/cancellation outcome. Disposal still closes the transaction.
        }
    }

    protected static Dictionary<string, object?> ToParameterDictionary(IReadOnlyList<MvParam> parameters)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            values[parameter.Name] = MvParamConverter.ToClrValue(parameter);
        }

        return values;
    }

    private static SortableUniqueId CreateSafeThreshold(int safeWindowMs) =>
        new(SortableUniqueId.Generate(DateTime.UtcNow.AddMilliseconds(-safeWindowMs), Guid.Empty));

    internal static async Task<MvCheckpointTruth> CaptureTargetCheckpointFromStoreAsync(IEventStore eventStore)
    {
        string latestSortableUniqueId;
        try
        {
            latestSortableUniqueId = await eventStore.GetLatestSortableUniqueIdAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Any failed read is ReadUnavailable, as every failed read was in 10.x. No caller token reaches this read,
            // so an OperationCanceledException here is a provider timeout, not caller cancellation.
            return MvCheckpointTruth.Unknown(MvCheckpointUnknownReason.ReadUnavailable);
        }

        try
        {
            if (string.IsNullOrWhiteSpace(latestSortableUniqueId))
            {
                return MvCheckpointTruth.KnownZero(MvCheckpointProvenance.AuthoritativeTargetCapture());
            }

            return MvCheckpointTruth.Known(
                new SortableUniqueId(latestSortableUniqueId),
                MvCheckpointProvenance.AuthoritativeTargetCapture());
        }
        catch (MvCheckpointMalformedException)
        {
            return MvCheckpointTruth.Unknown(MvCheckpointUnknownReason.Malformed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return MvCheckpointTruth.Unknown(MvCheckpointUnknownReason.ReadUnavailable);
        }
    }
}
